using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace VimmBridge;

public enum JobState { Queued, WaitingForPc, Downloading, Extracting, Converting, Ready, Failed, Canceled }

public sealed class Job
{
    public string Id { get; init; } = "";
    public int GameId { get; init; }
    public string System { get; init; } = "";
    public string Title { get; set; } = "";
    public MediaOption Media { get; set; } = null!;
    public JobState State { get; set; } = JobState.Queued;
    public double Percent { get; set; }
    public string Message { get; set; } = "Waiting in queue";
    public long Bytes { get; set; }

    /// <summary>Expected download size, when known (0 = unknown).</summary>
    public long ExpectedBytes { get; set; }

    public DateTime Created { get; init; } = DateTime.UtcNow;
    public List<ManifestEntry> Files { get; set; } = new();
    public string Dir { get; init; } = "";

    [System.Text.Json.Serialization.JsonIgnore]
    public CancellationTokenSource Cts { get; } = new();

    public long TotalBytes => Files.Sum(f => f.Size);
    public bool Finished => State is JobState.Ready or JobState.Failed or JobState.Canceled;
}

/// <summary>Queues downloads (one at a time, which is also what Vimm allows) and caches game-page lookups.</summary>
public sealed class JobManager : BackgroundService
{
    private readonly BrowserSession _browser;
    private readonly Packager _packager;
    private readonly BridgeSettings _settings;
    private readonly ILogger<JobManager> _log;
    private readonly Channel<Job> _queue = Channel.CreateUnbounded<Job>();
    private readonly ConcurrentDictionary<string, Job> _jobs = new();
    private readonly ConcurrentDictionary<int, Inspection> _inspections = new();
    private readonly string _jobsRoot;

    public sealed class Inspection
    {
        public Task<GameInfo> Task { get; set; } = null!;
        public string Status { get; set; } = "Opening game page...";
        public DateTime At { get; } = DateTime.UtcNow;
    }

    public JobManager(BrowserSession browser, Packager packager, BridgeSettings settings, ILogger<JobManager> log)
    {
        _browser = browser;
        _packager = packager;
        _settings = settings;
        _log = log;
        _jobsRoot = Path.Combine(Path.GetFullPath(settings.WorkDir), "jobs");
        Directory.CreateDirectory(_jobsRoot);
        LoadFinishedJobs();
    }

    public IEnumerable<Job> Jobs => _jobs.Values.OrderByDescending(j => j.Created);
    public Job? Get(string id) => _jobs.TryGetValue(id, out var j) ? j : null;

    // ------------------------------------------------------------------ inspections

    /// <summary>Starts (or returns) a background read of a game page. Poll until the task completes.</summary>
    public Inspection Inspect(int gameId, string system)
    {
        var existing = _inspections.GetValueOrDefault(gameId);
        if (existing != null && !existing.Task.IsFaulted && DateTime.UtcNow - existing.At < TimeSpan.FromMinutes(30))
            return existing;

        var insp = new Inspection();
        insp.Task = Task.Run(() => _browser.InspectAsync(gameId, system, s => insp.Status = s, CancellationToken.None));
        _inspections[gameId] = insp;
        return insp;
    }

    // ------------------------------------------------------------------ jobs

    public const string ManualMediaId = "manual";

    public static MediaOption ManualMedia => new(ManualMediaId, false, "Version chosen on the PC", "", 0);

    public Job Enqueue(int gameId, string system, string title, MediaOption media)
    {
        // Same file already queued/ready? Hand that back instead of downloading twice.
        // (Manual jobs don't know their version until you pick it on the PC, so they only
        // match a job for the same game that's still waiting.)
        var dup = media.MediaId == ManualMediaId
            ? _jobs.Values.FirstOrDefault(j => j.GameId == gameId && j.Media.MediaId == ManualMediaId &&
                                               j.State is JobState.Queued or JobState.WaitingForPc)
            : _jobs.Values.FirstOrDefault(j => j.GameId == gameId && j.Media.MediaId == media.MediaId &&
                                               j.Media.Alt == media.Alt &&
                                               j.State is not (JobState.Failed or JobState.Canceled));
        if (dup != null) return dup;

        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var job = new Job
        {
            Id = id,
            GameId = gameId,
            System = system,
            Title = title,
            Media = media,
            Dir = Path.Combine(_jobsRoot, id),
        };
        Directory.CreateDirectory(job.Dir);
        _jobs[id] = job;
        _queue.Writer.TryWrite(job);
        _log.LogInformation("Queued {Title} ({Label}) as job {Id}", title, media.Label, id);
        return job;
    }

    public void Cancel(string id)
    {
        if (Get(id) is not { } job || job.Finished) return;
        job.Cts.Cancel();
        if (job.State == JobState.Queued) { job.State = JobState.Canceled; job.Message = "Canceled"; }
    }

    public bool Remove(string id)
    {
        if (Get(id) is not { } job) return false;
        job.Cts.Cancel();
        _jobs.TryRemove(id, out _);
        try { Directory.Delete(job.Dir, true); } catch { }
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await foreach (var job in _queue.Reader.ReadAllAsync(stop))
        {
            if (job.Cts.IsCancellationRequested || !_jobs.ContainsKey(job.Id)) continue;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, job.Cts.Token);
            try
            {
                await RunAsync(job, linked.Token);
            }
            catch (OperationCanceledException)
            {
                job.State = JobState.Canceled;
                job.Message = "Canceled";
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Job {Id} failed", job.Id);
                job.State = JobState.Failed;
                job.Message = ex.Message;
                Announce($"FAILED: {job.Title}. {job.Message}");
            }
            Save(job);
        }
    }

    private async Task RunAsync(Job job, CancellationToken ct)
    {
        // Disc games (Xbox 360 and original Xbox) always need iso2god: say so now rather than after a multi-GB download.
        if (Packager.IsDiscSystem(job.System))
        {
            var check = await Packager.CheckIso2GodAsync(Packager.FindTool(_settings.Iso2GodPath, "iso2god"));
            if (!check.Ok) throw new InvalidOperationException(check.Message);
        }

        string file = _settings.Browser.IsManual
            ? await DownloadManuallyAsync(job, ct)
            : await DownloadAutomatedAsync(job, ct);

        job.Files = await _packager.PrepareAsync(file, job.Dir, job.Title, (stage, pct) =>
        {
            job.State = stage.StartsWith("Convert") ? JobState.Converting : JobState.Extracting;
            job.Percent = pct;
            job.Message = stage;
        }, ct);

        job.State = JobState.Ready;
        job.Percent = 100;
        job.Message = $"{job.Files.Count} file(s), {Size(job.TotalBytes)}, ready to install";
        _log.LogInformation("Job {Id} ready: {Title}", job.Id, job.Title);
        Announce($"READY: {job.Title}. Open Vimm Browser on the Xbox and it will offer to install it.");
    }

    /// <summary>Opens the game page in your normal browser and waits for the file in your Downloads folder.</summary>
    private async Task<string> DownloadManuallyAsync(Job job, CancellationToken ct)
    {
        string folder = ManualDownload.Folder(_settings);
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException(
                $"Downloads folder not found: {folder}. Set Browser.DownloadsFolder in appsettings.json to where your browser saves files.");

        var before = ManualDownload.Snapshot(folder);
        job.State = JobState.WaitingForPc;
        job.Percent = 0;
        job.Message = "tick the human check if asked, pick a version, press Download";
        ManualDownload.Open($"{VimmCatalog.BaseUrl}/vault/{job.GameId}", _settings.Browser.OpenWith);
        _log.LogInformation("Opened {Title} in the browser; watching {Folder} for the download", job.Title, folder);

        string? probed = null;
        string got = await ManualDownload.WaitForFileAsync(folder, before, (bytes, partial) =>
        {
            job.State = JobState.Downloading;
            job.Bytes = bytes;
            // The browser is downloading, so read the archive's own header for the total size.
            if (partial != null && partial != probed && job.ExpectedBytes == 0)
            {
                long total = ArchiveProbe.TryGetTotalSize(partial);
                if (total > 0) { job.ExpectedBytes = total; probed = partial; }
            }
            if (job.ExpectedBytes > 0)
            {
                job.Percent = Math.Min(99, bytes * 100.0 / job.ExpectedBytes);
                job.Message = $"{Size(bytes)} of {Size(job.ExpectedBytes)} (in your browser)";
            }
            else
            {
                job.Message = $"{Size(bytes)} so far (in your browser)";
            }
        }, ct);

        string destDir = Path.Combine(job.Dir, "download");
        Directory.CreateDirectory(destDir);
        string dest = Path.Combine(destDir, Path.GetFileName(got));
        File.Move(got, dest, overwrite: true);   // takes it out of Downloads so it isn't picked up twice
        job.Media = job.Media with { Label = Path.GetFileNameWithoutExtension(got) };
        _log.LogInformation("Picked up {File} for job {Id}", Path.GetFileName(got), job.Id);
        return dest;
    }

    private async Task<string> DownloadAutomatedAsync(Job job, CancellationToken ct)
    {
        job.State = JobState.Downloading;
        job.Percent = 0;
        job.Message = "Starting download...";
        long approx = Math.Max(1, job.Media.ApproxBytes);

        return await _browser.DownloadAsync(job.GameId, job.System, job.Media, Path.Combine(job.Dir, "download"),
            bytes =>
            {
                job.Bytes = bytes;
                job.Percent = Math.Min(99, bytes * 100.0 / approx);
                job.ExpectedBytes = job.Media.ApproxBytes;
                job.Message = $"{Size(bytes)} of ~{Size(approx)}";
            },
            status => job.Message = status, ct);
    }

    /// <summary>A line that stands out in the VimmBridge window, so you can see from the PC when a game is done.</summary>
    private static void Announce(string text)
    {
        Console.WriteLine();
        Console.WriteLine("  ==> " + text);
        Console.WriteLine();
    }

    public static string Size(long b) =>
        b >= 1L << 30 ? $"{b / (double)(1L << 30):0.00} GB" :
        b >= 1L << 20 ? $"{b / (double)(1L << 20):0.0} MB" : $"{b / 1024.0:0} KB";

    // ------------------------------------------------------------------ persistence (finished jobs survive restarts)

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private void Save(Job job)
    {
        try { File.WriteAllText(Path.Combine(job.Dir, "job.json"), JsonSerializer.Serialize(job, JsonOpts)); }
        catch (Exception ex) { _log.LogWarning("Couldn't save job {Id}: {Msg}", job.Id, ex.Message); }
    }

    private void LoadFinishedJobs()
    {
        foreach (var dir in Directory.GetDirectories(_jobsRoot))
        {
            string meta = Path.Combine(dir, "job.json");
            if (!File.Exists(meta)) continue;
            try
            {
                var job = JsonSerializer.Deserialize<Job>(File.ReadAllText(meta));
                if (job == null || job.State != JobState.Ready || job.Files.Any(f => !File.Exists(f.FullPath))) continue;
                _jobs[job.Id] = job;
            }
            catch (Exception ex)
            {
                _log.LogWarning("Skipping unreadable job in {Dir}: {Msg}", dir, ex.Message);
            }
        }
    }
}

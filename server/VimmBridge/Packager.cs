using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace VimmBridge;

/// <summary>Where a file goes on the Xbox, relative to the chosen drive.</summary>
public enum InstallRoot
{
    /// <summary>&lt;drive&gt;\Content\0000000000000000\ (Games on Demand, XBLA, DLC, title updates).</summary>
    Content,
    /// <summary>&lt;drive&gt;\Games\ (extracted "folder" games with default.xex).</summary>
    Games,
}

public sealed record ManifestEntry(InstallRoot Root, string RelPath, long Size, string FullPath);

/// <summary>
/// Turns whatever Vimm handed us (usually a .7z holding an .iso) into files the Xbox 360
/// can use as-is, each under the FATX 4 GB file limit:
///   * disc ISO  → Games on Demand via iso2god  → Content\0000000000000000\{TitleID}\00007000\...
///   * STFS package (XBLA / DLC / TU: LIVE, PIRS, CON) → Content\0000000000000000\{TitleID}\{Type}\{ContentId}
///   * folder with default.xex → Games\{Title}\...
/// </summary>
public sealed partial class Packager
{
    private const long FatxMaxFile = 0xFFFFFFFFL; // 4 GB - 1

    /// <summary>
    /// Vault sections whose games are disc images. iso2god turns both kinds into Games on Demand:
    /// Xbox 360 discs → ...\{TitleID}\00007000\, original Xbox discs (full or XISO) → ...\{TitleID}\00005000\.
    /// </summary>
    public static bool IsDiscSystem(string system) =>
        system.Equals("Xbox360", StringComparison.OrdinalIgnoreCase) ||
        system.Equals("Xbox", StringComparison.OrdinalIgnoreCase);

    public const string Iso2GodMissing =
        "iso2god wasn't found on the PC. Download it from https://github.com/iliazeus/iso2god-rs/releases " +
        "and put it in the 'tools' folder next to VimmBridge (or set Iso2GodPath in appsettings.json).";
    private readonly BridgeSettings _settings;
    private readonly ILogger<Packager> _log;

    public Packager(BridgeSettings settings, ILogger<Packager> log)
    {
        _settings = settings;
        _log = log;
    }

    public async Task<List<ManifestEntry>> PrepareAsync(string downloaded, string jobDir, string title,
        Action<string, double> progress, CancellationToken ct)
    {
        string extractDir = Path.Combine(jobDir, "extract");
        string outDir = Path.Combine(jobDir, "out");
        if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
        if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
        Directory.CreateDirectory(extractDir);
        Directory.CreateDirectory(outDir);

        // 1) Unpack
        if (IsArchive(downloaded))
        {
            progress("Extracting", 0);
            await ExtractAsync(downloaded, extractDir, p => progress("Extracting", p), ct);
        }
        else
        {
            File.Copy(downloaded, Path.Combine(extractDir, Path.GetFileName(downloaded)));
        }

        var all = Directory.GetFiles(extractDir, "*", SearchOption.AllDirectories);
        var entries = new List<ManifestEntry>();

        // 2a) Disc images → Games on Demand
        var isos = all.Where(f => f.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) ||
                                  f.EndsWith(".xiso", StringComparison.OrdinalIgnoreCase))
                      .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        if (isos.Count > 0)
        {
            string godDir = Path.Combine(outDir, "content");
            for (int i = 0; i < isos.Count; i++)
            {
                string label = isos.Count > 1 ? $"Converting disc {i + 1}/{isos.Count} to Games on Demand" : "Converting to Games on Demand";
                await RunIso2GodAsync(isos[i], godDir, title, p => progress(label, p), ct);
            }
            entries.AddRange(Collect(godDir, InstallRoot.Content, ""));
        }
        else
        {
            // 2b) STFS packages (XBLA, DLC, title updates)
            string contentDir = Path.Combine(outDir, "content");
            foreach (var f in all)
            {
                var info = StfsInfo.TryRead(f);
                if (info == null) continue;
                string rel = Path.Combine(info.TitleIdHex, info.ContentTypeHex, info.FileName);
                string dest = Path.Combine(contentDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(f, dest, overwrite: true);
            }
            if (Directory.Exists(contentDir))
                entries.AddRange(Collect(contentDir, InstallRoot.Content, ""));

            // 2c) Extracted game folders (default.xex)
            if (entries.Count == 0)
            {
                var xex = all.FirstOrDefault(f => Path.GetFileName(f).Equals("default.xex", StringComparison.OrdinalIgnoreCase));
                if (xex != null)
                {
                    string gameRoot = Path.GetDirectoryName(xex)!;
                    entries.AddRange(Collect(gameRoot, InstallRoot.Games, FatxName(title)));
                }
            }
        }

        if (entries.Count == 0)
        {
            var names = string.Join(", ", all.Select(Path.GetFileName).Take(5));
            throw new InvalidOperationException($"Didn't recognise the downloaded files ({names}). Nothing to install.");
        }

        var tooBig = entries.FirstOrDefault(e => e.Size > FatxMaxFile);
        if (tooBig != null)
            throw new InvalidOperationException($"{tooBig.RelPath} is over 4 GB, which the Xbox's drive format can't store.");

        // 3) Tidy up the intermediates (the converted output is what the Xbox pulls).
        if (!_settings.KeepOriginalDownload)
        {
            TryDelete(downloaded);
            if (isos.Count > 0) TryDeleteDir(extractDir);
        }

        progress("Ready", 100);
        return entries;
    }

    private static IEnumerable<ManifestEntry> Collect(string root, InstallRoot kind, string prefix)
    {
        foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
        {
            string rel = Path.GetRelativePath(root, f);
            if (prefix.Length > 0) rel = Path.Combine(prefix, rel);
            yield return new ManifestEntry(kind, rel.Replace('/', '\\'), new FileInfo(f).Length, f);
        }
    }

    // ------------------------------------------------------------------ extraction

    public static bool IsArchive(string path)
    {
        Span<byte> head = stackalloc byte[6];
        using var fs = File.OpenRead(path);
        int n = fs.Read(head);
        if (n < 4) return false;
        return (n >= 6 && head[0] == 0x37 && head[1] == 0x7A && head[2] == 0xBC && head[3] == 0xAF && head[4] == 0x27 && head[5] == 0x1C) // 7z
            || (head[0] == 0x50 && head[1] == 0x4B && head[2] == 0x03 && head[3] == 0x04)                                               // zip
            || (head[0] == 0x52 && head[1] == 0x61 && head[2] == 0x72 && head[3] == 0x21);                                              // rar
    }

    private async Task ExtractAsync(string archive, string dest, Action<double> progress, CancellationToken ct)
    {
        string? sevenZip = FindTool(_settings.SevenZipPath, "7zz", "7z", "7za",
            @"C:\Program Files\7-Zip\7z.exe", @"C:\Program Files (x86)\7-Zip\7z.exe");
        if (sevenZip != null)
        {
            _log.LogInformation("Extracting with {Tool}", sevenZip);
            await RunToolAsync(sevenZip, new[] { "x", "-y", "-bsp1", "-bso0", "-o" + dest, archive },
                line => { var m = PercentRegex().Match(line); if (m.Success) progress(double.Parse(m.Groups[1].Value)); }, ct);
            return;
        }

        _log.LogInformation("7-Zip not found; using the built-in extractor (slower for big .7z files).");
        await Task.Run(() =>
        {
            using var arc = ArchiveFactory.OpenArchive(archive, new SharpCompress.Readers.ReaderOptions());
            long total = Math.Max(1, arc.Entries.Where(e => !e.IsDirectory).Sum(e => e.Size));
            long done = 0;
            string destFull = Path.GetFullPath(dest) + Path.DirectorySeparatorChar;
            using var reader = arc.ExtractAllEntries();
            var buf = new byte[1 << 20];
            while (reader.MoveToNextEntry())
            {
                ct.ThrowIfCancellationRequested();
                var e = reader.Entry;
                if (e.IsDirectory || e.Key == null) continue;
                string target = Path.GetFullPath(Path.Combine(dest, e.Key));
                if (!target.StartsWith(destFull, StringComparison.Ordinal))
                    throw new InvalidDataException("Archive entry points outside the extract folder: " + e.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var src = reader.OpenEntryStream();
                using var dst = File.Create(target);
                int read;
                while ((read = src.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    dst.Write(buf, 0, read);
                    done += read;
                    progress(Math.Min(99.0, done * 100.0 / total));
                }
            }
        }, ct);
    }

    // ------------------------------------------------------------------ ISO → GOD

    private async Task RunIso2GodAsync(string iso, string destDir, string title, Action<double> progress, CancellationToken ct)
    {
        string tool = FindTool(_settings.Iso2GodPath, "iso2god")
            ?? throw new FileNotFoundException(Iso2GodMissing);

        Directory.CreateDirectory(destDir);
        long isoSize = new FileInfo(iso).Length;
        long startSize = DirSize(destDir);

        var args = new List<string>();
        if (_settings.TrimIso) args.Add("--trim");
        args.AddRange(new[] { "-j", Math.Max(1, Environment.ProcessorCount / 2).ToString() });
        if (!string.IsNullOrWhiteSpace(title)) args.AddRange(new[] { "--game-title", title });
        args.Add(iso);
        args.Add(destDir);

        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watcher = Task.Run(async () =>
        {
            while (!watchCts.IsCancellationRequested)
            {
                long now = DirSize(destDir) - startSize;
                progress(Math.Min(99.0, now * 100.0 / Math.Max(1, isoSize)));
                try { await Task.Delay(1500, watchCts.Token); } catch { }
            }
        });
        var said = new List<string>();
        try
        {
            await RunToolAsync(tool, args, line =>
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                _log.LogInformation("iso2god: {Line}", line);
                lock (said) { said.Add(line.Trim()); if (said.Count > 12) said.RemoveAt(0); }
            }, ct);
        }
        finally
        {
            watchCts.Cancel();
            await watcher;
        }

        // A real iso2god run always writes a header file and data parts. Finishing "successfully"
        // with nothing written means the program in tools\ isn't iso2god-rs.
        if (DirSize(destDir) <= startSize)
        {
            string output;
            lock (said) output = said.Count == 0 ? "nothing" : string.Join(" / ", said);
            throw new InvalidOperationException(
                $"iso2god finished without writing anything (it printed: {output}). " +
                $"{tool} probably isn't iso2god-rs, the command-line converter. " + Iso2GodGet);
        }
    }

    // ------------------------------------------------------------------ is it the right iso2god?

    public const string Iso2GodGet =
        "Download the Windows file from https://github.com/iliazeus/iso2god-rs/releases (version 1.6.0 or newer), " +
        "rename it to iso2god.exe and put it in VimmBridge's tools folder, replacing what's there.";

    private static readonly Version Iso2GodMinimum = new(1, 6, 0);   // first version that converts original Xbox discs
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Stamp, Iso2GodCheck Result)> CheckCache = new();

    public sealed record Iso2GodCheck(bool Ok, string Message);

    /// <summary>
    /// Asks the tool for its version. iso2god-rs answers "iso2god 1.8.1". Anything else (another
    /// program, an old version, or no answer, as the old Iso2God Windows app gives) is reported.
    /// The answer is remembered until the file changes.
    /// </summary>
    public static async Task<Iso2GodCheck> CheckIso2GodAsync(string? tool)
    {
        if (tool == null) return new(false, Iso2GodMissing);
        DateTime stamp = File.GetLastWriteTimeUtc(tool);
        if (CheckCache.TryGetValue(tool, out var hit) && hit.Stamp == stamp) return hit.Result;

        var result = await RunVersionCheckAsync(tool);
        CheckCache[tool] = (stamp, result);
        return result;
    }

    // iso2god-rs prints "iso2god 1.8.1" (possibly "iso2god.exe 1.8.1" on Windows). Kept loose on purpose so the
    // real tool is never turned away; a program reporting an older version still fails the version test below.
    [GeneratedRegex(@"^\s*iso2god(?:-rs)?(?:\.exe)?\s+v?(\d+)\.(\d+)\.(\d+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex VersionRegex();

    private static async Task<Iso2GodCheck> RunVersionCheckAsync(string tool)
    {
        var psi = new ProcessStartInfo(tool)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--version");
        string text;
        try
        {
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("didn't start");
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await proc.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new(false, $"{tool} didn't answer when asked for its version. It looks like a different program " +
                                  "(the older Iso2God Windows app opens a window instead). " + Iso2GodGet);
            }
            text = ((await stdout) + "\n" + (await stderr)).Trim();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new(false, $"{tool} couldn't be run ({ex.Message}). " + Iso2GodGet);
        }

        var m = VersionRegex().Match(text);
        if (!m.Success)
        {
            string said = text.Length == 0 ? "nothing" : text.Split('\n')[0].Trim();
            return new(false, $"{tool} isn't iso2god-rs (asked for its version, it printed: {said}). " + Iso2GodGet);
        }
        var version = new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
        if (version < Iso2GodMinimum)
            return new(false, $"{tool} is iso2god {version}, which can't convert original Xbox discs (that needs {Iso2GodMinimum} or newer). " + Iso2GodGet);
        return new(true, $"iso2god {version}");
    }

    // ------------------------------------------------------------------ helpers

    private async Task RunToolAsync(string exe, IEnumerable<string> args, Action<string> onLine, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Couldn't start " + exe);
        var errors = new StringBuilder();
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) foreach (var l in e.Data.Split('\r', '\b')) onLine(l); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) { errors.AppendLine(e.Data); onLine(e.Data); } };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(exe)} failed (exit {proc.ExitCode}): {errors.ToString().Trim()}");
    }

    public static string? FindTool(string configured, params string[] candidates)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured) ? Path.GetFullPath(configured) : null;

        string[] exts = OperatingSystem.IsWindows() ? new[] { ".exe", "" } : new[] { "" };
        var dirs = new List<string> { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "tools"),
            Directory.GetCurrentDirectory(), Path.Combine(Directory.GetCurrentDirectory(), "tools") };
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

        foreach (var c in candidates)
        {
            if (Path.IsPathRooted(c)) { if (File.Exists(c)) return c; continue; }
            foreach (var d in dirs)
                foreach (var ext in exts)
                {
                    string p = Path.Combine(d, c + ext);
                    if (File.Exists(p)) return p;
                }
        }
        return null;
    }

    [GeneratedRegex(@"(\d{1,3})%")]
    private static partial Regex PercentRegex();

    [GeneratedRegex(@"[^A-Za-z0-9 !#$%&'()\-.@\[\]^_`{}~]")]
    private static partial Regex FatxBadChars();

    /// <summary>FATX names: max 42 chars, limited character set.</summary>
    public static string FatxName(string name)
    {
        name = FatxBadChars().Replace(name, "").Trim().TrimEnd('.');
        if (name.Length > 42) name = name[..42].TrimEnd(' ', '.');
        return name.Length == 0 ? "Game" : name;
    }

    private static long DirSize(string dir) =>
        Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } }) : 0;

    private static void TryDelete(string f) { try { File.Delete(f); } catch { } }
    private static void TryDeleteDir(string d) { try { Directory.Delete(d, true); } catch { } }
}

/// <summary>Minimal reader for Xbox 360 STFS package headers (CON / LIVE / PIRS).</summary>
public sealed record StfsInfo(string Magic, uint TitleId, uint ContentType, string ContentIdHex)
{
    public string TitleIdHex => TitleId.ToString("X8");
    public string ContentTypeHex => ContentType.ToString("X8");
    /// <summary>The console names packages after their 20-byte content id (40 hex chars).</summary>
    public string FileName => ContentIdHex;

    public static StfsInfo? TryRead(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            if (fs.Length < 0x971A) return null;
            var head = new byte[0x364];
            if (fs.Read(head, 0, head.Length) != head.Length) return null;
            string magic = Encoding.ASCII.GetString(head, 0, 4);
            if (magic is not ("CON " or "LIVE" or "PIRS")) return null;
            uint contentType = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(0x344));
            uint titleId = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(0x360));
            string contentId = Convert.ToHexString(head, 0x32C, 20);
            if (titleId == 0) return null;
            return new StfsInfo(magic.Trim(), titleId, contentType, contentId);
        }
        catch (IOException)
        {
            return null;
        }
    }
}

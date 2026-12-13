using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace VimmBridge;

/// <summary>One downloadable file on a Vimm game page (a version, a disc, or an alternate format).</summary>
public sealed record MediaOption(string MediaId, bool Alt, string Label, string SizeText, long ApproxBytes);

public sealed record GameInfo(int GameId, string Title, IReadOnlyList<MediaOption> Media);

/// <summary>
/// Drives a real, visible browser (installed Chrome by default) through Playwright.
/// Vimm's game pages and downloads only work in a browser: they sit behind Cloudflare's
/// "are you human" check. In a normal visible browser that check passes on its own, and
/// if it ever does ask for a click, you click it on the PC. Nothing here tries to defeat it.
/// </summary>
public sealed partial class BrowserSession : IAsyncDisposable
{
    private readonly BridgeSettings _settings;
    private readonly ILogger<BrowserSession> _log;
    private readonly SemaphoreSlim _launchLock = new(1, 1);
    private IPlaywright? _pw;
    private IBrowserContext? _ctx;

    public string DownloadsDir { get; }

    public BrowserSession(BridgeSettings settings, ILogger<BrowserSession> log)
    {
        _settings = settings;
        _log = log;
        DownloadsDir = Path.Combine(Path.GetFullPath(settings.WorkDir), "browser-downloads");
        Directory.CreateDirectory(DownloadsDir);
    }

    // ------------------------------------------------------------------ launch

    private async Task<IBrowserContext> GetContextAsync()
    {
        await _launchLock.WaitAsync();
        try
        {
            if (_ctx != null) return _ctx;
            _pw ??= await Playwright.CreateAsync();

            string profile = string.IsNullOrWhiteSpace(_settings.Browser.ProfileDir)
                ? Path.Combine(Path.GetFullPath(_settings.WorkDir), "browser-profile")
                : _settings.Browser.ProfileDir;
            Directory.CreateDirectory(profile);

            var opts = new BrowserTypeLaunchPersistentContextOptions
            {
                Headless = _settings.Browser.Headless,
                AcceptDownloads = true,
                DownloadsPath = DownloadsDir,
                Channel = string.IsNullOrWhiteSpace(_settings.Browser.Channel) ? null : _settings.Browser.Channel,
                ViewportSize = ViewportSize.NoViewport,
            };

            try
            {
                _ctx = await _pw.Chromium.LaunchPersistentContextAsync(profile, opts);
            }
            catch (PlaywrightException ex)
            {
                _log.LogWarning("Could not start browser channel '{Channel}' ({Message}). Using Playwright's Chromium instead.",
                    opts.Channel ?? "chromium", FirstLine(ex.Message));
                opts.Channel = null;
                InstallBundledChromium();
                _ctx = await _pw.Chromium.LaunchPersistentContextAsync(profile, opts);
            }

            _ctx.Close += (_, _) => { _ctx = null; };
            _log.LogInformation("Browser ready (profile: {Profile})", profile);
            return _ctx;
        }
        finally
        {
            _launchLock.Release();
        }
    }

    private void InstallBundledChromium()
    {
        _log.LogInformation("Making sure Playwright's Chromium is installed (first run only, ~150 MB)...");
        int code = Microsoft.Playwright.Program.Main(new[] { "install", "chromium" });
        if (code != 0) throw new InvalidOperationException($"Playwright browser install failed (exit code {code}).");
    }

    private async Task<IPage> OpenAsync(string url, string referer, Action<string> status, CancellationToken ct)
    {
        var ctx = await GetContextAsync();
        var page = await ctx.NewPageAsync();
        try
        {
            status("Opening page...");
            await page.GotoAsync(url, new PageGotoOptions
            {
                Referer = referer,
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 60_000,
            });
            await WaitPastHumanCheckAsync(page, status, ct);
            return page;
        }
        catch
        {
            await page.CloseAsync();
            throw;
        }
    }

    private async Task WaitPastHumanCheckAsync(IPage page, Action<string> status, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var limit = TimeSpan.FromSeconds(Math.Max(30, _settings.Browser.PageTimeoutSeconds));
        bool told = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string html;
            try { html = await page.ContentAsync(); }
            catch (PlaywrightException) { html = "cf-turnstile"; } // page mid-navigation; try again

            if (!VimmCatalog.LooksLikeChallenge(html)) return;

            var waited = DateTime.UtcNow - started;
            if (waited > limit)
                throw new TimeoutException("Vimm's human check didn't finish. Check the browser window on the PC.");
            if (!told && waited > TimeSpan.FromSeconds(8))
            {
                told = true;
                status("Vimm is checking you're human. If it asks, click the box in the browser on your PC.");
                await page.BringToFrontAsync();
            }
            await Task.Delay(1000, ct);
        }
    }

    // ------------------------------------------------------------------ public operations

    public async Task<string> GetHtmlAsync(string url, CancellationToken ct)
    {
        var page = await OpenAsync(url, VimmCatalog.BaseUrl + "/vault", _ => { }, ct);
        try { return await page.ContentAsync(); }
        finally { await page.CloseAsync(); }
    }

    public async Task<GameInfo> InspectAsync(int gameId, string system, Action<string> status, CancellationToken ct)
    {
        var page = await OpenAsync($"{VimmCatalog.BaseUrl}/vault/{gameId}",
            $"{VimmCatalog.BaseUrl}/vault/{system}", status, ct);
        try
        {
            status("Reading game page...");
            // Vimm's game page declares `let media = [...]` (one entry per version/disc) and a
            // download form (#dl_form). Read both straight from the page.
            var raw = await page.EvaluateAsync<JsonElement>(@"() => {
                const out = { title: '', media: null, formats: [] };
                const og = document.querySelector(""meta[property='og:title']"");
                out.title = og ? og.content : document.title;
                try { if (typeof media !== 'undefined') out.media = JSON.stringify(media); } catch (e) {}
                const f = document.getElementById('dl_form');
                if (f) {
                    const alt = f.querySelector('select[name=""alt""]') || document.getElementById('dl_format');
                    if (alt && alt.options) out.formats = Array.from(alt.options).map(o => o.text.trim());
                }
                out.hasForm = !!f;
                return out;
            }");

            string title = raw.GetProperty("title").GetString() ?? $"Game {gameId}";
            string? mediaJson = raw.GetProperty("media").ValueKind == JsonValueKind.String
                ? raw.GetProperty("media").GetString() : null;
            var formats = raw.GetProperty("formats").EnumerateArray().Select(e => e.GetString() ?? "").ToList();
            bool hasForm = raw.GetProperty("hasForm").GetBoolean();

            if (!hasForm)
                throw new InvalidOperationException("This game has no download on Vimm's Lair (it may be unavailable).");

            var options = mediaJson == null ? new List<MediaOption>() : ParseMedia(mediaJson, formats);
            if (options.Count == 0)
                throw new InvalidOperationException("Couldn't find any downloadable versions on the game page.");

            return new GameInfo(gameId, CleanTitle(title), options);
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    /// <summary>
    /// Opens the game page, selects the requested version/format and presses Vimm's own
    /// Download button, then waits for the browser to finish saving the file.
    /// Returns the full path of the downloaded file inside <paramref name="destDir"/>.
    /// </summary>
    public async Task<string> DownloadAsync(int gameId, string system, MediaOption media, string destDir,
        Action<long> bytes, Action<string> status, CancellationToken ct)
    {
        var page = await OpenAsync($"{VimmCatalog.BaseUrl}/vault/{gameId}",
            $"{VimmCatalog.BaseUrl}/vault/{system}", status, ct);
        var ctx = page.Context;
        var gotDownload = new TaskCompletionSource<IDownload>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDownload(object? _, IDownload d) => gotDownload.TrySetResult(d);
        void OnNewPage(object? _, IPage p) => p.Download += OnDownload;
        page.Download += OnDownload;
        ctx.Page += OnNewPage;

        var before = new HashSet<string>(Directory.GetFiles(DownloadsDir));
        try
        {
            bool ok = await page.EvaluateAsync<bool>(@"(a) => {
                const f = document.getElementById('dl_form');
                if (!f) return false;
                const m = f.querySelector('[name=""mediaId""]');
                if (m) m.value = String(a.mediaId);
                const alt = f.querySelector('[name=""alt""]');
                if (alt) alt.value = a.alt ? '1' : '0';
                return true;
            }", new { mediaId = media.MediaId, alt = media.Alt });
            if (!ok) throw new InvalidOperationException("The download button wasn't on the game page.");

            status("Starting download...");
            await page.Locator("#dl_form button, #dl_form input[type=submit]").First.ClickAsync();

            // Vimm sometimes shows a "Continue" acknowledgement before the file starts.
            var started = DateTime.UtcNow;
            while (!gotDownload.Task.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var p in ctx.Pages)
                {
                    var cont = p.Locator("input[value='Continue'], button:has-text('Continue')");
                    if (await cont.CountAsync() > 0 && await cont.First.IsVisibleAsync())
                        await cont.First.ClickAsync();
                    if (VimmCatalog.LooksLikeChallenge(await SafeContent(p)))
                        status("Vimm is checking you're human. If it asks, click the box in the browser on your PC.");
                }
                if (DateTime.UtcNow - started > TimeSpan.FromSeconds(_settings.Browser.PageTimeoutSeconds))
                    throw new TimeoutException("The download never started. Vimm may limit you to one download at a time; try again in a minute.");
                await Task.WhenAny(gotDownload.Task, Task.Delay(1000, ct));
            }

            var download = await gotDownload.Task;
            string name = SafeFileName(download.SuggestedFilename);
            status($"Downloading {name}");

            // Report progress by watching the browser's in-progress file grow.
            using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watcher = Task.Run(async () =>
            {
                while (!watchCts.IsCancellationRequested)
                {
                    long size = Directory.GetFiles(DownloadsDir)
                        .Where(f => !before.Contains(f))
                        .Select(f => { try { return new FileInfo(f).Length; } catch { return 0L; } })
                        .DefaultIfEmpty(0).Max();
                    bytes(size);
                    try { await Task.Delay(1000, watchCts.Token); } catch { }
                }
            });

            string? tmp;
            using (ct.Register(() => _ = download.CancelAsync()))
                tmp = await download.PathAsync();
            watchCts.Cancel();
            await watcher;

            string? failure = await download.FailureAsync();
            ct.ThrowIfCancellationRequested();
            if (failure != null || tmp == null || !File.Exists(tmp))
                throw new IOException("Browser download failed: " + (failure ?? "no file"));

            Directory.CreateDirectory(destDir);
            string dest = Path.Combine(destDir, name);
            File.Move(tmp, dest, overwrite: true);
            bytes(new FileInfo(dest).Length);
            return dest;
        }
        finally
        {
            page.Download -= OnDownload;
            ctx.Page -= OnNewPage;
            foreach (var p in ctx.Pages.ToList())
                if (p != page && p.Url.Contains("vimm.net")) await p.CloseAsync();
            await page.CloseAsync();
        }
    }

    // ------------------------------------------------------------------ helpers

    public static List<MediaOption> ParseMedia(string mediaJson, IReadOnlyList<string> formatNames)
    {
        var list = new List<MediaOption>();
        using var doc = JsonDocument.Parse(mediaJson);
        foreach (var m in doc.RootElement.EnumerateArray())
        {
            string id = Str(m, "ID");
            if (id.Length == 0) continue;

            string label = DecodeB64(Str(m, "GoodTitle"));
            if (label.Length == 0) label = $"Version {list.Count + 1}";

            string mainFormat = formatNames.Count > 0 ? formatNames[0] : "";
            string altFormat = formatNames.Count > 1 ? formatNames[1] : "alternate format";

            if (Num(m, "Zipped") > 0 || Num(m, "AltZipped") <= 0)
            {
                string size = Str(m, "ZippedText");
                list.Add(new MediaOption(id, false,
                    mainFormat.Length > 0 && formatNames.Count > 1 ? $"{label} [{mainFormat}]" : label,
                    size, ParseSize(size, Num(m, "Zipped"))));
            }
            if (Num(m, "AltZipped") > 0)
            {
                string size = Str(m, "AltZippedText");
                list.Add(new MediaOption(id, true, $"{label} [{altFormat}]", size, ParseSize(size, Num(m, "AltZipped"))));
            }
        }
        return list;

        static string Str(JsonElement e, string k) =>
            e.TryGetProperty(k, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";
        static long Num(JsonElement e, string k) =>
            long.TryParse(Str(e, k), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : 0;
    }

    private static string DecodeB64(string s)
    {
        if (s.Length == 0) return "";
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)).Trim(); }
        catch (FormatException) { return s.Trim(); }
    }

    [GeneratedRegex(@"(?<n>[\d.,]+)\s*(?<u>[KMGT]?B)", RegexOptions.IgnoreCase)]
    private static partial Regex SizeRegex();

    /// <summary>"6.85 GB" → bytes. Falls back to the numeric field (Vimm stores it in KB).</summary>
    public static long ParseSize(string text, long fallbackKb)
    {
        var m = SizeRegex().Match(text ?? "");
        if (m.Success && double.TryParse(m.Groups["n"].Value.Replace(",", ""), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double n))
        {
            double mult = m.Groups["u"].Value.ToUpperInvariant() switch
            {
                "KB" => 1024d, "MB" => 1024d * 1024, "GB" => 1024d * 1024 * 1024, "TB" => 1024d * 1024 * 1024 * 1024,
                _ => 1d,
            };
            return (long)(n * mult);
        }
        return fallbackKb > 0 ? fallbackKb * 1024 : 0;
    }

    private static string CleanTitle(string t)
    {
        t = t.Trim();
        foreach (var suffix in new[] { " - The Vault", " - Vimm's Lair" })
            if (t.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) t = t[..^suffix.Length];
        return t;
    }

    public static string SafeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars().Concat(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }))
            name = name.Replace(c, '_');
        name = name.Trim().Trim('.');
        return name.Length == 0 ? "download.bin" : name;
    }

    private static async Task<string> SafeContent(IPage p)
    {
        try { return await p.ContentAsync(); } catch { return ""; }
    }

    private static string FirstLine(string s) => s.Split('\n')[0].Trim();

    public async ValueTask DisposeAsync()
    {
        if (_ctx != null) await _ctx.CloseAsync();
        _pw?.Dispose();
    }
}

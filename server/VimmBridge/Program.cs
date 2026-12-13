using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using VimmBridge;

// VimmBridge: a small LAN server that lets an Xbox 360 (Aurora script) browse Vimm's Lair
// and pull ready-to-play files. The Xbox can't talk to the modern web itself (old TLS, and
// Vimm's game pages need a real browser), so this PC does that part and hands the console
// plain-text lists and finished files over local HTTP.

var builder = WebApplication.CreateBuilder(args);
var settings = builder.Configuration.GetSection("VimmBridge").Get<BridgeSettings>() ?? new BridgeSettings();
Directory.CreateDirectory(settings.WorkDir);
VimmCatalog.BaseUrl = settings.VimmBaseUrl.TrimEnd('/');

string logFile = Path.GetFullPath(Path.Combine(settings.WorkDir, "vimmbridge.log"));
builder.Logging.AddProvider(new FileLoggerProvider(logFile));
// Close every connection once its reply is sent. The Xbox polls every few seconds, and
// connections it leaves open would otherwise pile up until it has none left to make new
// ones (which looked like "install failed until everything was restarted").
builder.WebHost.ConfigureKestrel(k => k.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(5));
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<BrowserSession>();
builder.Services.AddSingleton<Packager>();
builder.Services.AddSingleton<JobManager>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<JobManager>());
builder.Services.AddHttpClient<VimmCatalog>(c =>
{
    c.DefaultRequestHeaders.UserAgent.ParseAdd(
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    c.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml");
    c.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AutomaticDecompression = DecompressionMethods.All,
});

var app = builder.Build();
var reqLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Xbox");

// Log what the Xbox asks for (except the frequent progress polls) and how each file transfer ended.
app.Use(async (ctx, next) =>
{
    string path = ctx.Request.Path.Value ?? "";
    bool isFile = path.StartsWith("/f/");
    bool quiet = path is "/x/job" or "/x/jobs" or "/x/inspect" or "/x/ping" or "/x/log" || path == "/";
    if (path.StartsWith("/x/") || isFile)
        ctx.Response.Headers.Connection = "close";
    var started = DateTime.UtcNow;
    try
    {
        await next();
    }
    catch (Exception ex)
    {
        reqLog.LogError(ex, "{Path} failed", path);
        throw;
    }
    finally
    {
        if (isFile)
            reqLog.LogInformation("File {Path}{Range} -> HTTP {Status}, {Size}, {Secs:0.0}s{Aborted}",
                path, ctx.Request.Headers.Range.Count > 0 ? " (range " + ctx.Request.Headers.Range + ")" : "",
                ctx.Response.StatusCode, JobManager.Size(ctx.Response.ContentLength ?? 0),
                (DateTime.UtcNow - started).TotalSeconds,
                ctx.RequestAborted.IsCancellationRequested ? ", CONNECTION DROPPED by the Xbox" : "");
        else if (!quiet)
            reqLog.LogInformation("{Path}{Query} -> HTTP {Status}", path, ctx.Request.QueryString, ctx.Response.StatusCode);
    }
});

// ---------------------------------------------------------------------------- text protocol
// Every /x/ response is plain text. Line 1 is "OK", "PENDING<TAB>message" or "ERR<TAB>message".
// Following lines are records with TAB-separated fields. Trivial to parse in Aurora's Lua.
// The last line is always "END": Aurora's Http.Get can leave stray bytes after the body,
// so the script stops reading there.

static IResult Text(StringBuilder sb) => Results.Text(sb.Append("END\n").ToString(), "text/plain; charset=utf-8");
static IResult Ok(params string[][] rows) => Text(Rows("OK", rows));
static IResult Err(string msg) => Text(new StringBuilder("ERR\t").Append(Field(msg)).Append('\n'));
static IResult Pending(string msg) => Text(new StringBuilder("PENDING\t").Append(Field(msg)).Append('\n'));

static StringBuilder Rows(string head, IEnumerable<string[]> rows)
{
    var sb = new StringBuilder(head).Append('\n');
    foreach (var r in rows) sb.Append(string.Join('\t', r.Select(Field))).Append('\n');
    return sb;
}

// Aurora's fonts and Lua strings are happiest with plain ASCII: fold accents, drop the rest.
static string Field(string? s)
{
    if (string.IsNullOrEmpty(s)) return "";
    var sb = new StringBuilder(s.Length);
    foreach (char c in s.Normalize(NormalizationForm.FormD))
    {
        if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
        if (c is '\t' or '\r' or '\n') sb.Append(' ');
        else if (c < 128) sb.Append(c);
        else if (c is '\u2018' or '\u2019') sb.Append('\'');
        else if (c is '\u201C' or '\u201D') sb.Append('"');
        else if (c is '\u2013' or '\u2014') sb.Append('-');
        else sb.Append('?');
    }
    return sb.ToString().Trim();
}

string? CheckSystem(string? system) =>
    system != null && settings.Systems.ContainsKey(system) ? system : null;

string JobLine(Job j) => string.Join('\t', new[]
{
    j.Id, j.State.ToString().ToLowerInvariant(), ((int)j.Percent).ToString(CultureInfo.InvariantCulture),
    Field(j.Title), Field(j.Media.Label), Field(j.Message),
});

// ---------------------------------------------------------------------------- endpoints

app.MapGet("/x/ping", () => Ok(new[] { "VimmBridge", "1" }));

// The Xbox script copies its own log lines here, so everything ends up in one file on the PC.
app.MapGet("/x/log", (string? m) =>
{
    if (!string.IsNullOrWhiteSpace(m))
        reqLog.LogInformation("Xbox script: {Line}", m.Length > 1000 ? m[..1000] : m);
    return Ok();
});

app.MapGet("/x/systems", () => Ok(settings.Systems.Select(kv => new[] { kv.Key, kv.Value }).ToArray()));

app.MapGet("/x/list", async (string system, string section, int? page, VimmCatalog vimm, CancellationToken ct) =>
{
    if (CheckSystem(system) is not { } sys) return Err("Unknown system");
    try
    {
        var p = await vimm.GetSectionAsync(sys, section, page ?? 1, ct);
        return ListResult(p);
    }
    catch (Exception ex) { return Err("Couldn't load the list from Vimm's Lair: " + ex.Message); }
});

app.MapGet("/x/search", async (string system, string q, int? page, VimmCatalog vimm, CancellationToken ct) =>
{
    if (CheckSystem(system) is not { } sys) return Err("Unknown system");
    if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 3) return Err("Type at least 3 letters to search.");
    try
    {
        var p = await vimm.SearchAsync(sys, q.Trim(), page ?? 1, ct);
        return ListResult(p);
    }
    catch (Exception ex) { return Err("Search failed: " + ex.Message); }
});

static IResult ListResult(ListPage p)
{
    var sb = Rows("OK", p.Rows.Select(r => new[]
    {
        r.Id.ToString(CultureInfo.InvariantCulture), r.Title, r.Region, r.Version, r.Rating, r.Tag,
    }));
    if (p.HasNext) sb.Append("MORE\n");
    return Text(sb);
}

// Reading a game page takes a few seconds (real browser), so the Xbox polls this until it isn't PENDING.
app.MapGet("/x/inspect", (int id, string? system, JobManager jobs) =>
{
    // Manual mode: the version is picked on the PC, so there's nothing to read up front.
    if (settings.Browser.IsManual) return Ok(new[] { "MANUAL", "" });

    var insp = jobs.Inspect(id, CheckSystem(system) ?? settings.Systems.Keys.First());
    if (!insp.Task.IsCompleted) return Pending(insp.Status);
    if (insp.Task.IsFaulted) return Err(insp.Task.Exception!.GetBaseException().Message);

    var info = insp.Task.Result;
    var sb = Rows("OK", new[] { new[] { "TITLE", info.Title } });
    for (int i = 0; i < info.Media.Count; i++)
    {
        var m = info.Media[i];
        sb.Append(string.Join('\t', new[] { "MEDIA", i.ToString(CultureInfo.InvariantCulture), Field(m.Label), Field(m.SizeText) })).Append('\n');
    }
    return Text(sb);
});

app.MapGet("/x/start", (int id, int media, string? system, string? title, JobManager jobs) =>
{
    if (settings.Browser.IsManual)
    {
        var manual = jobs.Enqueue(id, CheckSystem(system) ?? settings.Systems.Keys.First(),
            string.IsNullOrWhiteSpace(title) ? $"Game {id}" : title.Trim(), JobManager.ManualMedia);
        return Ok(new[] { manual.Id });
    }

    var insp = jobs.Inspect(id, CheckSystem(system) ?? settings.Systems.Keys.First());
    if (!insp.Task.IsCompletedSuccessfully) return Err("Open the game first so its versions are known.");
    var info = insp.Task.Result;
    if (media < 0 || media >= info.Media.Count) return Err("That version doesn't exist.");
    var job = jobs.Enqueue(id, CheckSystem(system) ?? settings.Systems.Keys.First(), info.Title, info.Media[media]);
    return Ok(new[] { job.Id });
});

app.MapGet("/x/job", (string id, JobManager jobs) =>
    jobs.Get(id) is { } j ? Text(new StringBuilder("OK\n").Append(JobLine(j)).Append('\n')) : Err("No such download."));

app.MapGet("/x/jobs", (JobManager jobs) =>
{
    var sb = new StringBuilder("OK\n");
    foreach (var j in jobs.Jobs) sb.Append(JobLine(j)).Append('\n');
    return Text(sb);
});

// The file list the Xbox installs. Files are fetched by index from /f/{job}/{index}.
app.MapGet("/x/manifest", (string id, JobManager jobs) =>
{
    if (jobs.Get(id) is not { } j) return Err("No such download.");
    if (j.State != JobState.Ready) return Err("That download isn't ready yet.");
    return Ok(j.Files.Select((f, i) => new[]
    {
        i.ToString(CultureInfo.InvariantCulture), f.Root.ToString().ToUpperInvariant(), f.RelPath,
        f.Size.ToString(CultureInfo.InvariantCulture),
    }).ToArray());
});

app.MapGet("/f/{id}/{index:int}", (string id, int index, JobManager jobs) =>
{
    if (jobs.Get(id) is not { State: JobState.Ready } j || index < 0 || index >= j.Files.Count)
    {
        reqLog.LogWarning("Xbox asked for file {Index} of job {Id}, which isn't available (job {State})",
            index, id, jobs.Get(id)?.State.ToString() ?? "not found");
        return Results.NotFound();
    }
    if (!File.Exists(j.Files[index].FullPath))
    {
        reqLog.LogError("File missing on the PC: {Path}", j.Files[index].FullPath);
        return Results.NotFound();
    }
    return Results.File(j.Files[index].FullPath, "application/octet-stream",
        Path.GetFileName(j.Files[index].RelPath), enableRangeProcessing: true);
});


app.MapGet("/x/cancel", (string id, JobManager jobs) => { jobs.Cancel(id); return Ok(); });
app.MapGet("/x/remove", (string id, JobManager jobs) => jobs.Remove(id) ? Ok() : Err("No such download."));

// A small status page for the PC side.
app.MapGet("/", (JobManager jobs) =>
{
    var sb = new StringBuilder("<!doctype html><meta charset=utf-8><meta http-equiv=refresh content=5>" +
        "<title>VimmBridge</title><style>body{font:15px system-ui;margin:2em;max-width:900px}" +
        "td,th{padding:4px 10px;text-align:left;border-bottom:1px solid #ddd}code{background:#eee;padding:2px 5px}</style>" +
        "<h1>VimmBridge is running</h1><p>On the Xbox, set the server address in the Vimm Browser script to:</p><ul>");
    foreach (var ip in LanAddresses()) sb.Append($"<li><code>{ip}:{PortOf(app)}</code></li>");
    sb.Append("</ul><h2>Downloads</h2><table><tr><th>Game</th><th>Version</th><th>State</th><th>%</th><th>Status</th></tr>");
    foreach (var j in jobs.Jobs)
        sb.Append($"<tr><td>{WebUtility.HtmlEncode(j.Title)}</td><td>{WebUtility.HtmlEncode(j.Media.Label)}</td>" +
                  $"<td>{j.State}</td><td>{(int)j.Percent}</td><td>{WebUtility.HtmlEncode(j.Message)}</td></tr>");
    sb.Append("</table>");
    return Results.Content(sb.ToString(), "text/html; charset=utf-8");
});

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine();
    Console.WriteLine("  VimmBridge is running. Enter one of these in the Xbox script's Settings > Server address:");
    foreach (var ip in LanAddresses()) Console.WriteLine($"     {ip}:{PortOf(app)}");
    Console.WriteLine(settings.Browser.IsManual
        ? $"  Mode:    Manual. Game pages open in {(string.IsNullOrWhiteSpace(settings.Browser.OpenWith) ? "your default browser" : settings.Browser.OpenWith)}; downloads are picked up from {ManualDownload.Folder(settings)}"
        : "  Mode:    Automated (browser driven by VimmBridge)");
    Console.WriteLine($"  Log:     {logFile}");
    string? iso2god = Packager.FindTool(settings.Iso2GodPath, "iso2god");
    Console.WriteLine($"  iso2god: {iso2god ?? "NOT FOUND (needed for disc games, see README)"}");
    if (iso2god != null)
        _ = Task.Run(async () =>
        {
            var check = await Packager.CheckIso2GodAsync(iso2god);
            Console.WriteLine(check.Ok ? $"  iso2god check: OK ({check.Message})" : $"\n  ==> PROBLEM: {check.Message}\n");
        });
    Console.WriteLine($"  7-Zip:   {Packager.FindTool(settings.SevenZipPath, "7zz", "7z", "7za", @"C:\Program Files\7-Zip\7z.exe") ?? "not found (built-in extractor will be used)"}");
    Console.WriteLine();
});

app.Run();

static IEnumerable<string> LanAddresses() =>
    NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
        .Select(a => a.Address.ToString())
        .Distinct();

static string PortOf(WebApplication app) =>
    app.Urls.Select(u => new Uri(u.Replace("*", "localhost").Replace("+", "localhost").Replace("0.0.0.0", "localhost")).Port.ToString())
        .FirstOrDefault() ?? "8360";

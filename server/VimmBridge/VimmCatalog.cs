using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;

namespace VimmBridge;

public sealed record GameRow(int Id, string Title, string Region, string Version, string Rating, string Tag);

public sealed record ListPage(IReadOnlyList<GameRow> Rows, bool HasNext);

/// <summary>
/// Reads Vimm's Vault list and search pages. These pages are plain HTML (no human check),
/// so they're fetched with HttpClient. If Vimm ever starts challenging them, we fall back
/// to the real browser.
/// </summary>
public sealed partial class VimmCatalog
{
    /// <summary>Site root. Only changed for testing against a local mock.</summary>
    public static string BaseUrl { get; set; } = "https://vimm.net";

    private readonly HttpClient _http;
    private readonly BrowserSession _browser;
    private readonly BridgeSettings _settings;
    private readonly ILogger<VimmCatalog> _log;
    private readonly ConcurrentDictionary<string, (DateTime At, ListPage Page)> _cache = new();
    private readonly SemaphoreSlim _politeness = new(1, 1);
    private DateTime _lastRequest = DateTime.MinValue;

    public VimmCatalog(HttpClient http, BrowserSession browser, BridgeSettings settings, ILogger<VimmCatalog> log)
    {
        _http = http;
        _browser = browser;
        _settings = settings;
        _log = log;
    }

    public static string SectionUrl(string system, string section, int page)
    {
        string sys = Uri.EscapeDataString(system);
        if (section == "#" || section.Equals("number", StringComparison.OrdinalIgnoreCase))
            return $"{BaseUrl}/vault/?p=list&system={sys}&section=number" + (page > 1 ? $"&page={page}" : "");
        string letter = Uri.EscapeDataString(section.ToUpperInvariant());
        return page > 1 ? $"{BaseUrl}/vault/{sys}/{letter}/?page={page}" : $"{BaseUrl}/vault/{sys}/{letter}";
    }

    public static string SearchUrl(string system, string query, int page) =>
        $"{BaseUrl}/vault/?p=list&system={Uri.EscapeDataString(system)}&q={Uri.EscapeDataString(query)}" +
        (page > 1 ? $"&page={page}" : "");

    public Task<ListPage> GetSectionAsync(string system, string section, int page, CancellationToken ct) =>
        GetListAsync(SectionUrl(system, section, page), $"{BaseUrl}/vault/{system}", ct);

    public Task<ListPage> SearchAsync(string system, string query, int page, CancellationToken ct) =>
        GetListAsync(SearchUrl(system, query, page), $"{BaseUrl}/vault/{system}", ct);

    private async Task<ListPage> GetListAsync(string url, string referer, CancellationToken ct)
    {
        if (_cache.TryGetValue(url, out var hit) &&
            DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(_settings.ListCacheMinutes))
            return hit.Page;

        string html = await FetchAsync(url, referer, ct);
        if (LooksLikeChallenge(html))
        {
            _log.LogInformation("List page is behind a human check; loading it in the browser instead: {Url}", url);
            html = await _browser.GetHtmlAsync(url, ct);
        }

        var page = ParseList(html);
        _cache[url] = (DateTime.UtcNow, page);
        return page;
    }

    private async Task<string> FetchAsync(string url, string referer, CancellationToken ct)
    {
        // One request at a time, at least 1s apart: keeps us a light, polite visitor.
        await _politeness.WaitAsync(ct);
        try
        {
            var wait = TimeSpan.FromSeconds(1) - (DateTime.UtcNow - _lastRequest);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Referrer = new Uri(referer);
            using var resp = await _http.SendAsync(req, ct);
            _lastRequest = DateTime.UtcNow;
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode && !LooksLikeChallenge(body))
                throw new HttpRequestException($"Vimm returned HTTP {(int)resp.StatusCode} for {url}");
            return body;
        }
        finally
        {
            _politeness.Release();
        }
    }

    public static bool LooksLikeChallenge(string html) =>
        html.Contains("cf-turnstile", StringComparison.OrdinalIgnoreCase) ||
        html.Contains("challenges.cloudflare.com", StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- parsing

    [GeneratedRegex(@"<tr>\s*<td[^>]*>(?<row>.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex RowRegex();

    [GeneratedRegex(@"<td[^>]*>(?<cell>.*?)</td>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex CellRegex();

    [GeneratedRegex(@"<a\s+href=""/vault/(?<id>\d+)""[^>]*>(?<title>[^<]+)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex GameLinkRegex();

    [GeneratedRegex(@"<span[^>]*class=""[^""]*redBorder[^""]*""[^>]*>(?<tag>[^<]+)</span>", RegexOptions.IgnoreCase)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"class=""flag""\s+title=""(?<r>[^""]+)""|title=""(?<r2>[^""]+)""\s+class=""flag""", RegexOptions.IgnoreCase)]
    private static partial Regex FlagRegex();

    [GeneratedRegex(@"<a[^>]+href=""[^""]*page=\d+[^""]*""[^>]*>\s*Next\s*</a>", RegexOptions.IgnoreCase)]
    private static partial Regex NextRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagStripRegex();

    public static ListPage ParseList(string html)
    {
        var rows = new List<GameRow>();
        var seen = new HashSet<int>();

        foreach (Match rm in RowRegex().Matches(html))
        {
            string rowHtml = rm.Value;
            var link = GameLinkRegex().Match(rowHtml);
            if (!link.Success) continue;
            int id = int.Parse(link.Groups["id"].Value);
            if (id == 999999 || !seen.Add(id)) continue;

            var cells = CellRegex().Matches(rowHtml).Select(c => c.Groups["cell"].Value).ToList();
            string region = string.Join("/", FlagRegex().Matches(rowHtml)
                .Select(f => f.Groups["r"].Success ? f.Groups["r"].Value : f.Groups["r2"].Value)
                .Where(s => s.Length > 0));
            string version = cells.Count > 2 ? CleanText(cells[2]) : "";
            string rating = cells.Count > 4 ? CleanText(cells[^1]) : "";
            var tag = TagRegex().Match(rowHtml);

            rows.Add(new GameRow(
                id,
                CleanText(link.Groups["title"].Value),
                region,
                version,
                rating.Equals("none", StringComparison.OrdinalIgnoreCase) ? "" : rating,
                tag.Success ? CleanText(tag.Groups["tag"].Value) : ""));
        }

        return new ListPage(rows, NextRegex().IsMatch(html));
    }

    public static string CleanText(string html) =>
        WebUtility.HtmlDecode(TagStripRegex().Replace(html, " ")).Replace(' ', ' ').Trim();
}

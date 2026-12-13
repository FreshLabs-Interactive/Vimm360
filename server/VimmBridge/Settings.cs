namespace VimmBridge;

/// <summary>Bound from the "VimmBridge" section of appsettings.json.</summary>
public sealed class BridgeSettings
{
    /// <summary>Where downloads, extracted files and converted GOD packages are kept.</summary>
    public string WorkDir { get; set; } = "VimmBridgeData";

    /// <summary>Path to iso2god(.exe). Empty = look next to the app, in ./tools and on PATH.</summary>
    public string Iso2GodPath { get; set; } = "";

    /// <summary>Path to 7z / 7zz / 7z.exe. Empty = auto-detect. Falls back to the built-in extractor.</summary>
    public string SevenZipPath { get; set; } = "";

    /// <summary>Pass --trim to iso2god (drops unused padding; smaller install, same game).</summary>
    public bool TrimIso { get; set; } = true;

    /// <summary>Keep the archive/ISO on the PC after conversion.</summary>
    public bool KeepOriginalDownload { get; set; } = false;

    /// <summary>How long Vimm list/search pages are cached, in minutes.</summary>
    public int ListCacheMinutes { get; set; } = 30;

    /// <summary>Vault systems offered to the Xbox. Code => label.</summary>
    public Dictionary<string, string> Systems { get; set; } = new()
    {
        ["Xbox360"] = "Xbox 360 (Discs)",
        ["X360-D"] = "Xbox 360 (Digital / XBLA)",
        ["Xbox"] = "Original Xbox",
    };

    public BrowserSettings Browser { get; set; } = new();


    /// <summary>Leave as is. Only used to point the bridge at a local mock site for testing.</summary>
    public string VimmBaseUrl { get; set; } = "https://vimm.net";
}

public sealed class BrowserSettings
{
    /// <summary>
    /// "Manual" (default): the game page opens in your normal browser; you pass Vimm's human
    /// check and press Download; VimmBridge picks the file up from DownloadsFolder.
    /// "Automated": VimmBridge drives a browser itself. Cloudflare usually rejects its human
    /// check in remote-controlled browsers, so this mostly won't work on Vimm.
    /// </summary>
    public string Mode { get; set; } = "Manual";

    /// <summary>Manual mode: where your browser saves downloads. Empty = your user Downloads folder.</summary>
    public string DownloadsFolder { get; set; } = "";

    /// <summary>Manual mode: browser to open pages in, e.g. "msedge" or "chrome". Empty = your default browser.</summary>
    public string OpenWith { get; set; } = "";

    public bool IsManual => !Mode.Equals("Automated", StringComparison.OrdinalIgnoreCase);

    /// <summary>Automated mode: "chrome", "msedge", or "" for Playwright's bundled Chromium.</summary>
    public string Channel { get; set; } = "chrome";

    /// <summary>
    /// Keep false. Vimm's game pages sit behind a Cloudflare "are you human" check, which
    /// normally passes on its own in a visible browser, and which you can click through
    /// on the PC if it ever asks.
    /// </summary>
    public bool Headless { get; set; } = false;

    /// <summary>Browser profile folder (keeps cookies between runs). Empty = WorkDir/browser-profile.</summary>
    public string ProfileDir { get; set; } = "";

    /// <summary>Seconds to wait for a game page to load (including any human check).</summary>
    public int PageTimeoutSeconds { get; set; } = 180;
}

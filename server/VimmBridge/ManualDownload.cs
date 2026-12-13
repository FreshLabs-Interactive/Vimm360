using System.Diagnostics;

namespace VimmBridge;

/// <summary>
/// "Manual" mode: VimmBridge opens the game page in your normal browser (no automation
/// attached), you complete Vimm's human check and press Download yourself, and VimmBridge
/// picks the finished file up from your Downloads folder.
///
/// Cloudflare rejects its check in any browser that's being remote-controlled, even when a
/// person ticks the box, so this is the dependable way to get past it: a real person in a
/// real browser.
/// </summary>
public static class ManualDownload
{
    private static readonly string[] Accepted = { ".7z", ".zip", ".rar", ".iso" };
    private static readonly string[] InProgress = { ".crdownload", ".part", ".partial", ".download", ".tmp" };

    public static string Folder(BridgeSettings s) =>
        !string.IsNullOrWhiteSpace(s.Browser.DownloadsFolder)
            ? Environment.ExpandEnvironmentVariables(s.Browser.DownloadsFolder)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>Opens a page in the default browser, or in <paramref name="openWith"/> (e.g. "msedge").</summary>
    public static void Open(string url, string openWith)
    {
        var psi = string.IsNullOrWhiteSpace(openWith)
            ? new ProcessStartInfo(url) { UseShellExecute = true }
            : new ProcessStartInfo(openWith) { Arguments = "\"" + url + "\"", UseShellExecute = true };
        Process.Start(psi);
    }

    /// <summary>Records what's already in the folder, so only new downloads are picked up.</summary>
    public static Dictionary<string, DateTime> Snapshot(string folder) =>
        Directory.GetFiles(folder).ToDictionary(f => f, File.GetLastWriteTimeUtc, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Waits for a new, finished game archive to appear in <paramref name="folder"/>.
    /// Reports the in-progress file (.crdownload / .part) and its size while the browser downloads.
    /// </summary>
    public static async Task<string> WaitForFileAsync(string folder, Dictionary<string, DateTime> before,
        Action<long, string?> downloading, CancellationToken ct, TimeSpan? settle = null)
    {
        var settleFor = settle ?? TimeSpan.FromSeconds(3);
        string? candidate = null;
        long lastSize = -1;
        DateTime stableSince = DateTime.UtcNow;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var files = Directory.GetFiles(folder);
            var names = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
            bool IsNew(string f) => !before.TryGetValue(f, out var t) || SafeWriteTime(f) != t;

            string? partialFile = files.Where(f => InProgress.Contains(Path.GetExtension(f).ToLowerInvariant()) && IsNew(f))
                                       .OrderByDescending(SafeSize).FirstOrDefault();
            long partial = partialFile == null ? 0 : SafeSize(partialFile);
            if (partial > 0) downloading(partial, partialFile);

            var finished = files
                .Where(f => Accepted.Contains(Path.GetExtension(f).ToLowerInvariant()) && IsNew(f))
                .Where(f => !InProgress.Any(ext => names.Contains(f + ext)))   // Firefox keeps an empty placeholder next to .part
                .OrderBy(SafeWriteTime)
                .FirstOrDefault();

            if (finished != null)
            {
                long size = SafeSize(finished);
                if (finished != candidate || size != lastSize)
                {
                    candidate = finished;
                    lastSize = size;
                    stableSince = DateTime.UtcNow;
                }
                else if (size > 0 && DateTime.UtcNow - stableSince >= settleFor && CanOpenExclusively(finished))
                {
                    downloading(size, finished);
                    return finished;
                }
            }

            await Task.Delay(1000, ct);
        }
    }

    private static long SafeSize(string f) { try { return new FileInfo(f).Length; } catch { return 0; } }
    private static DateTime SafeWriteTime(string f) { try { return File.GetLastWriteTimeUtc(f); } catch { return DateTime.MinValue; } }

    private static bool CanOpenExclusively(string f)
    {
        try { using var _ = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

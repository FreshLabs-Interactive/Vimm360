using VimmBridge;

namespace VimmBridge.Tests;

public class ManualDownloadTests
{
    private static string NewFolder()
    {
        string d = Path.Combine(Path.GetTempPath(), "vb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public async Task PicksUpChromiumStyleDownload_IgnoringOldAndUnrelatedFiles()
    {
        string dir = NewFolder();
        File.WriteAllBytes(Path.Combine(dir, "old game.7z"), new byte[10]);        // already there
        var before = ManualDownload.Snapshot(dir);
        long seen = 0;
        var wait = ManualDownload.WaitForFileAsync(dir, before, (b, _) => seen = Math.Max(seen, b),
            new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token, TimeSpan.FromSeconds(1));

        await Task.Delay(500);
        File.WriteAllBytes(Path.Combine(dir, "holiday photo.jpg"), new byte[50]);  // unrelated download
        string partial = Path.Combine(dir, "Unconfirmed 81234.crdownload");
        File.WriteAllBytes(partial, new byte[4000]);
        await Task.Delay(1500);
        Assert.False(wait.IsCompleted);
        Assert.Equal(4000, seen);

        File.Move(partial, Path.Combine(dir, "Halo 3 (World).7z"));
        string got = await wait;
        Assert.Equal("Halo 3 (World).7z", Path.GetFileName(got));
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task WaitsWhileFirefoxPlaceholderHasPartFile()
    {
        string dir = NewFolder();
        var before = ManualDownload.Snapshot(dir);
        string final = Path.Combine(dir, "Costume Quest.7z");
        File.WriteAllBytes(final, Array.Empty<byte>());           // Firefox's empty placeholder
        File.WriteAllBytes(final + ".part", new byte[3000]);
        var wait = ManualDownload.WaitForFileAsync(dir, before, (_, _) => { },
            new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token, TimeSpan.FromSeconds(1));

        await Task.Delay(2500);
        Assert.False(wait.IsCompleted);
        File.Delete(final);
        File.Move(final + ".part", final);
        Assert.Equal(final, await wait);
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task CanBeCanceled()
    {
        string dir = NewFolder();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ManualDownload.WaitForFileAsync(dir, ManualDownload.Snapshot(dir), (_, _) => { }, cts.Token));
        Directory.Delete(dir, true);
    }
}

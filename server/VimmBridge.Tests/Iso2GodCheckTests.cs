using Microsoft.Extensions.Logging.Abstractions;
using VimmBridge;

namespace VimmBridge.Tests;

/// <summary>
/// Telling the real iso2god-rs apart from other programs saved as tools\iso2god.exe.
/// The stand-in tools are shell scripts, so these run on Linux/macOS only.
/// </summary>
public class Iso2GodCheckTests
{
    private static string Tool(string script)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vb-tool-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "iso2god");
        File.WriteAllText(path, "#!/bin/sh\n" + script + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [Fact]
    public async Task AcceptsCurrentIso2God()
    {
        if (OperatingSystem.IsWindows()) return;
        var r = await Packager.CheckIso2GodAsync(Tool("echo 'iso2god 1.8.1'"));
        Assert.True(r.Ok, r.Message);
        Assert.Equal("iso2god 1.8.1", r.Message);
    }

    [Fact]
    public async Task RejectsVersionsWithoutOriginalXboxSupport()
    {
        if (OperatingSystem.IsWindows()) return;
        var r = await Packager.CheckIso2GodAsync(Tool("echo 'iso2god 1.5.0'"));
        Assert.False(r.Ok);
        Assert.Contains("can't convert original Xbox discs", r.Message);
    }

    [Theory]
    [InlineData("iso2god.exe 1.8.1")]
    [InlineData("iso2god-rs v1.6.0")]
    public async Task AcceptsOtherSpellingsOfTheRealTool(string printed)
    {
        if (OperatingSystem.IsWindows()) return;
        var r = await Packager.CheckIso2GodAsync(Tool($"echo '{printed}'"));
        Assert.True(r.Ok, r.Message);
    }

    [Fact]
    public async Task RejectsADifferentProgram()
    {
        if (OperatingSystem.IsWindows()) return;
        var r = await Packager.CheckIso2GodAsync(Tool("echo 'Usage: convert.exe [options]'"));
        Assert.False(r.Ok);
        Assert.Contains("isn't iso2god-rs", r.Message);
        Assert.Contains("iliazeus/iso2god-rs/releases", r.Message);
    }

    [Fact]
    public async Task OldWindowsAppReportingItsVersion_IsStillTurnedAway()
    {
        if (OperatingSystem.IsWindows()) return;
        var r = await Packager.CheckIso2GodAsync(Tool("echo 'Iso2God v1.3.8 by Chilano'"));
        Assert.False(r.Ok);
        Assert.Contains("iliazeus/iso2god-rs/releases", r.Message);
    }

    [Fact]
    public async Task RejectsAProgramThatNeverAnswers()
    {
        if (OperatingSystem.IsWindows()) return;
        var r = await Packager.CheckIso2GodAsync(Tool("sleep 60"));   // like a window app waiting to be closed
        Assert.False(r.Ok);
        Assert.Contains("didn't answer", r.Message);
    }

    [Fact]
    public async Task ConverterThatWritesNothing_IsAnError_WithWhatItPrinted()
    {
        if (OperatingSystem.IsWindows()) return;
        string tool = Tool("echo 'Iso2God 1.3.8'; exit 0");
        string jobDir = Path.Combine(Path.GetTempPath(), "vb-job-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(jobDir);
        string iso = Path.Combine(jobDir, "Dave Mirra Freestyle BMX 2 (USA).xiso.iso");
        File.WriteAllBytes(iso, new byte[100_000]);

        var packager = new Packager(new BridgeSettings { Iso2GodPath = tool, WorkDir = jobDir }, NullLogger<Packager>.Instance);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            packager.PrepareAsync(iso, jobDir, "Dave Mirra Freestyle BMX 2", (_, _) => { }, CancellationToken.None));
        Assert.Contains("finished without writing anything", ex.Message);
        Assert.Contains("Iso2God 1.3.8", ex.Message);
        Directory.Delete(jobDir, true);
    }
}

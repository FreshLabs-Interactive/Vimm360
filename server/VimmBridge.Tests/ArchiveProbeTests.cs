using System.Buffers.Binary;
using System.IO.Compression;
using VimmBridge;

namespace VimmBridge.Tests;

/// <summary>Reading a download's total size from the first bytes of the archive (for progress).</summary>
public class ArchiveProbeTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public void Reads7zTotalSize_FromWholeFileAndFromJustTheFirstBytes()
    {
        string path = Fixture("tiny.7z");
        long real = new FileInfo(path).Length;
        Assert.Equal(real, ArchiveProbe.TryGetTotalSize(path));

        // What the browser's .crdownload looks like a moment after the download starts.
        string partial = Path.GetTempFileName();
        File.WriteAllBytes(partial, File.ReadAllBytes(path).Take(100).ToArray());
        Assert.Equal(real, ArchiveProbe.TryGetTotalSize(partial));
        File.Delete(partial);
    }

    [Fact]
    public void EstimatesZipTotalSize()
    {
        string path = Path.GetTempFileName();
        File.Delete(path);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("Halo 3 (World).iso", CompressionLevel.Fastest);
            using var s = e.Open();
            var rnd = new Random(1);
            var buf = new byte[300_000];
            rnd.NextBytes(buf);
            s.Write(buf);
        }
        long real = new FileInfo(path).Length;
        long guess = ArchiveProbe.TryGetTotalSize(path);
        // .NET writes sizes after the data for streamed entries; if so it's unknown (0), otherwise close.
        Assert.True(guess == 0 || Math.Abs(guess - real) < 200, $"guess {guess} vs real {real}");
        File.Delete(path);
    }

    [Fact]
    public void ReadsZip64SizesFromTheExtraField()
    {
        var h = new byte[30 + 18 + 20];
        BinaryPrimitives.WriteUInt32LittleEndian(h, 0x04034B50);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(18), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(22), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(26), 18);   // name length
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(28), 20);   // extra length
        int x = 30 + 18;
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(x), 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(x + 2), 16);
        BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(x + 4), 7_900_000_000);   // uncompressed
        BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(x + 12), 6_500_000_000);  // compressed
        long total = ArchiveProbe.FromHeader(h);
        Assert.InRange(total, 6_500_000_000, 6_500_001_000);
    }

    [Fact]
    public void UnknownFormatsGiveZero()
    {
        Assert.Equal(0, ArchiveProbe.FromHeader(new byte[64]));
        Assert.Equal(0, ArchiveProbe.FromHeader(new byte[] { 0x37, 0x7A, 0xBC }));
    }
}

using System.Buffers.Binary;
using System.Text;
using VimmBridge;

namespace VimmBridge.Tests;

/// <summary>Parsers checked against real pages saved from vimm.net (see Fixtures/).</summary>
public class ParserTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void ParsesDiscLetterPage()
    {
        var page = VimmCatalog.ParseList(Fixture("list_Xbox360_H.html"));
        Assert.Equal(40, page.Rows.Count);
        Assert.False(page.HasNext);
        var halo = page.Rows.Single(r => r.Id == 78231);
        Assert.Equal("Halo 3", halo.Title);
        Assert.Equal("World", halo.Region);
        Assert.Equal("1.0", halo.Version);
        Assert.Equal("9.1", halo.Rating);
        Assert.Equal("USA/Asia", page.Rows.Single(r => r.Id == 78978).Region);
    }

    [Fact]
    public void ParsesDigitalPageWithTagsAndPaging()
    {
        var page = VimmCatalog.ParseList(Fixture("list_X360D_C.html"));
        // 200 rows on the page, but Vimm lists CastleMiner (111687) twice: one entry per game.
        Assert.Equal(199, page.Rows.Count);
        Assert.Single(page.Rows, r => r.Id == 111687);
        Assert.True(page.HasNext);
        Assert.Equal("XBLA", page.Rows.Single(r => r.Id == 112089).Tag);
        Assert.Equal("XBLIG", page.Rows.Single(r => r.Id == 111447).Tag);
    }

    [Fact]
    public void ParsesSearchResults_UnratedIsBlank()
    {
        var page = VimmCatalog.ParseList(Fixture("search_halo.html"));
        Assert.Contains(page.Rows, r => r.Id == 87234 && r.Title == "Halo 3" && r.Rating == "" && r.Region == "Asia");
        Assert.DoesNotContain(page.Rows, r => r.Title.Contains('<'));
    }

    [Fact]
    public void DetectsHumanCheckPage()
    {
        Assert.True(VimmCatalog.LooksLikeChallenge(Fixture("game_challenge.html")));
        Assert.False(VimmCatalog.LooksLikeChallenge(Fixture("list_Xbox360_H.html")));
    }

    [Theory]
    [InlineData("Xbox360", "H", 1, "https://vimm.net/vault/Xbox360/H")]
    [InlineData("X360-D", "C", 2, "https://vimm.net/vault/X360-D/C/?page=2")]
    [InlineData("Xbox360", "#", 1, "https://vimm.net/vault/?p=list&system=Xbox360&section=number")]
    public void BuildsSectionUrls(string system, string section, int page, string expected) =>
        Assert.Equal(expected, VimmCatalog.SectionUrl(system, section, page));

    [Fact]
    public void BuildsSearchUrl() =>
        Assert.Equal("https://vimm.net/vault/?p=list&system=Xbox360&q=halo%203",
            VimmCatalog.SearchUrl("Xbox360", "halo 3", 1));

    [Fact]
    public void ParsesMediaWithDiscsAndAlternateFormat()
    {
        string b64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
        string json = $$"""
            [{"ID":"5001","GoodTitle":"{{b64("Halo 3 (World)")}}","Zipped":"7000000","AltZipped":"0","ZippedText":"6.68 GB"},
             {"ID":5002,"GoodTitle":"{{b64("Halo 3 (World) (Disc 2)")}}","Zipped":"100","AltZipped":"200","ZippedText":"100 KB","AltZippedText":"1.5 MB"}]
            """;
        var m = BrowserSession.ParseMedia(json, new[] { ".7z", ".iso" });
        Assert.Equal(3, m.Count);
        Assert.Equal("Halo 3 (World) [.7z]", m[0].Label);
        Assert.InRange(m[0].ApproxBytes, 7_170_000_000L, 7_175_000_000L);
        Assert.Equal("5002", m[1].MediaId);
        Assert.False(m[1].Alt);
        Assert.True(m[2].Alt);
        Assert.Equal("Halo 3 (World) (Disc 2) [.iso]", m[2].Label);
        Assert.Equal(1572864L, m[2].ApproxBytes);
    }

    [Theory]
    [InlineData("6.85 GB", 0, 7355131494L)]
    [InlineData("294 KB", 0, 301056L)]
    [InlineData("", 2048, 2097152L)]
    public void ParsesSizes(string text, long fallbackKb, long expected) =>
        Assert.InRange(BrowserSession.ParseSize(text, fallbackKb), expected - 1000, expected + 1000);

    [Fact]
    public void ReadsStfsHeader()
    {
        string path = Path.GetTempFileName();
        var buf = new byte[0xA000];
        Encoding.ASCII.GetBytes("LIVE").CopyTo(buf, 0);
        for (int i = 0; i < 20; i++) buf[0x32C + i] = (byte)(0xA0 + i);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0x344), 0x000D0000);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0x360), 0x584111F7);
        File.WriteAllBytes(path, buf);

        var info = StfsInfo.TryRead(path);
        Assert.NotNull(info);
        Assert.Equal("584111F7", info!.TitleIdHex);
        Assert.Equal("000D0000", info.ContentTypeHex);
        Assert.Equal(40, info.FileName.Length);
        Assert.StartsWith("A0A1A2", info.FileName);

        File.WriteAllBytes(path, new byte[0xA000]);
        Assert.Null(StfsInfo.TryRead(path));
        File.Delete(path);
    }

    [Fact]
    public void MakesFatxSafeNames()
    {
        string n = Packager.FatxName("Tom Clancy's Rainbow Six: Vegas 2 \"Complete\" Edition / Special");
        Assert.True(n.Length <= 42);
        Assert.DoesNotContain(':', n);
        Assert.DoesNotContain('"', n);
        Assert.DoesNotContain('/', n);
        Assert.Equal("Game", Packager.FatxName("???"));
    }

    [Fact]
    public void RecognisesArchives()
    {
        string path = Path.GetTempFileName();
        File.WriteAllBytes(path, new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 4 });
        Assert.True(Packager.IsArchive(path));
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("MICROSOFT*XBOX*MEDIA"));
        Assert.False(Packager.IsArchive(path));
        File.Delete(path);
    }
}

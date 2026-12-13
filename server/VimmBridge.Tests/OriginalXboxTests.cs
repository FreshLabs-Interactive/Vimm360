using Microsoft.Extensions.Configuration;
using VimmBridge;

namespace VimmBridge.Tests;

public class OriginalXboxTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void ParsesOriginalXboxLetterPage()
    {
        // Saved from https://vimm.net/vault/Xbox/H
        var page = VimmCatalog.ParseList(Fixture("list_Xbox_H.html"));
        Assert.Equal(25, page.Rows.Count);
        Assert.False(page.HasNext);
        Assert.Contains(page.Rows, r => r.Id == 15481 && r.Title == "Halo 2");
        Assert.Contains(page.Rows, r => r.Id == 15479 && r.Title == "Half-Life 2" && r.Region.Contains("USA"));
        Assert.DoesNotContain(page.Rows, r => r.Region.Contains("Disc"));   // the disc icon isn't a region flag
    }

    [Fact]
    public void BuildsOriginalXboxUrls()
    {
        Assert.Equal("https://vimm.net/vault/Xbox/H", VimmCatalog.SectionUrl("Xbox", "H", 1));
        Assert.Equal("https://vimm.net/vault/?p=list&system=Xbox&q=halo", VimmCatalog.SearchUrl("Xbox", "halo", 1));
    }

    [Theory]
    [InlineData("Xbox", true)]
    [InlineData("Xbox360", true)]
    [InlineData("X360-D", false)]
    public void KnowsWhichSystemsAreDiscs(string system, bool disc) =>
        Assert.Equal(disc, Packager.IsDiscSystem(system));

    [Fact]
    public void OlderSettingsFileStillGetsOriginalXbox()
    {
        // An appsettings.json from before original Xbox support lists only the two 360 sections.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["VimmBridge:Systems:Xbox360"] = "Xbox 360 (Discs)",
            ["VimmBridge:Systems:X360-D"] = "Xbox 360 (Digital / XBLA)",
        }).Build();
        var settings = config.GetSection("VimmBridge").Get<BridgeSettings>()!;
        Assert.Equal(new[] { "Xbox360", "X360-D", "Xbox" }, settings.Systems.Keys.ToArray());
    }
}

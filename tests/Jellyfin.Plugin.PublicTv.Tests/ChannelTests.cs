using Jellyfin.Plugin.PublicTv.Services;
using Xunit;

namespace Jellyfin.Plugin.PublicTv.Tests;

public class ChannelTests
{
    [Theory]
    [InlineData("Das Erste HD", "Das Erste")]
    [InlineData("ZDF (720p)", "ZDF")]
    [InlineData("arte FHD", "ARTE")]
    public void DupKey_IgnoresQualityAndCase(string a, string b)
        => Assert.Equal(ChannelService.DupKeyOf(b), ChannelService.DupKeyOf(a));

    [Fact]
    public void DupKey_DistinguishesDifferentChannels()
        => Assert.NotEqual(ChannelService.DupKeyOf("ZDFneo"), ChannelService.DupKeyOf("ZDFinfo"));

    [Theory]
    [InlineData("ard:daserste", EpgSource.Ard, "daserste")]
    [InlineData("zdf:ZDFneo", EpgSource.Zdf, "ZDFneo")]
    [InlineData("src:ab12cd34:some.id", EpgSource.Source, "ab12cd34|some.id")]
    [InlineData("src:ab12cd34:name:Test One", EpgSource.Source, "ab12cd34|name:Test One")]
    [InlineData("DasErste.de", EpgSource.None, "")]
    [InlineData("", EpgSource.None, "")]
    public void ParseEpgId(string id, EpgSource kind, string key)
    {
        var (k, v) = ChannelService.ParseEpgId(id);
        Assert.Equal(kind, k);
        Assert.Equal(key, v);
    }

    [Fact]
    public void M3uImport_ReadsAttributes()
    {
        const string m3u = "#EXTM3U\n#EXTINF:-1 tvg-id=\"ard:wdr\" tvg-chno=\"7\" tvg-logo=\"https://example.com/l.png\" group-title=\"Regional\" x-enabled=\"0\",WDR\nhttps://example.com/wdr.m3u8\n#EXTINF:-1,No URL\nnot-a-url\n";
        var list = ChannelService.ParseM3uForImport(m3u);
        var c = Assert.Single(list);
        Assert.Equal("WDR", c.Name);
        Assert.Equal(7, c.Number);
        Assert.Equal("ard:wdr", c.EpgId);
        Assert.Equal("Regional", c.Group);
        Assert.False(c.Enabled);
    }

    [Fact]
    public void Catalog_HasUniqueIdsAndOnlyHttpsUrls()
    {
        var ids = ChannelCatalog.Channels.Select(c => c.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(ChannelCatalog.Channels, c => Assert.StartsWith("https://", c.Url, StringComparison.Ordinal));
        var urls = ChannelCatalog.Channels.SelectMany(c => c.Fallbacks.Append(c.Url)).ToList();
        Assert.Equal(urls.Count, urls.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}

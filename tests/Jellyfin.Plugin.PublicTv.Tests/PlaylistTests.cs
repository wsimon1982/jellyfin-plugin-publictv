using Jellyfin.Plugin.PublicTv.Services;
using Xunit;

namespace Jellyfin.Plugin.PublicTv.Tests;

public class PlaylistTests
{
    private const string Master = """
        #EXTM3U
        #EXT-X-VERSION:4
        #EXT-X-INDEPENDENT-SEGMENTS
        #EXT-X-STREAM-INF:BANDWIDTH=2147200,CODECS="avc1.4d401f,mp4a.40.2",RESOLUTION=640x360,AUDIO="aud",SUBTITLES="subs"
        low.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=8500800,CODECS="avc1.64002a,mp4a.40.2",RESOLUTION=1920x1080,AUDIO="aud",SUBTITLES="subs"
        hd1080.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=5491200,CODECS="avc1.640020,mp4a.40.2",RESOLUTION=1280x720,AUDIO="aud",SUBTITLES="subs"
        hd720.m3u8
        #EXT-X-MEDIA:TYPE=AUDIO,LANGUAGE="de",NAME="Deutsch",AUTOSELECT=YES,DEFAULT=YES,GROUP-ID="aud",URI="audio1.m3u8"
        #EXT-X-MEDIA:TYPE=AUDIO,LANGUAGE="de",NAME="Klare Sprache",DEFAULT=NO,GROUP-ID="aud",URI="audio2.m3u8"
        #EXT-X-MEDIA:TYPE=SUBTITLES,NAME="Deutsch",GROUP-ID="subs",URI="/subs.m3u8"
        """;

    private static readonly Uri Base = new("https://cdn.example.com/live/master.m3u8");

    [Fact]
    public void ReduceMaster_PicksBestVariantAndDefaultAudio()
    {
        var r = HlsPlaylist.ReduceMaster(Master, Base, 1080);
        Assert.Contains("https://cdn.example.com/live/hd1080.m3u8", r, StringComparison.Ordinal);
        Assert.DoesNotContain("low.m3u8", r, StringComparison.Ordinal);
        Assert.Contains("https://cdn.example.com/live/audio1.m3u8", r, StringComparison.Ordinal);
        Assert.DoesNotContain("audio2", r, StringComparison.Ordinal);
        Assert.DoesNotContain("SUBTITLES", r, StringComparison.Ordinal);
    }

    [Fact]
    public void ReduceMaster_RespectsMaxHeight()
    {
        var r = HlsPlaylist.ReduceMaster(Master, Base, 720);
        Assert.Contains("hd720.m3u8", r, StringComparison.Ordinal);
        Assert.DoesNotContain("hd1080", r, StringComparison.Ordinal);
    }

    [Fact]
    public void RewriteUris_MapsSegmentsAndKeys()
    {
        const string media = "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"\n#EXTINF:4,\nseg1.ts\n#EXTINF:4,\nhttps://other.example.com/seg2.ts\n";
        var r = HlsPlaylist.RewriteUris(media, Base, u => "P(" + u + ")");
        Assert.Contains("URI=\"P(https://cdn.example.com/live/key.bin)\"", r, StringComparison.Ordinal);
        Assert.Contains("P(https://cdn.example.com/live/seg1.ts)", r, StringComparison.Ordinal);
        Assert.Contains("P(https://other.example.com/seg2.ts)", r, StringComparison.Ordinal);
        Assert.Equal("https://cdn.example.com/live/seg1.ts", HlsPlaylist.LastSegmentUrl(media.Replace("https://other.example.com/seg2.ts\n", string.Empty, StringComparison.Ordinal), Base));
    }
}

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.PublicTv.Services;

/// <summary>HLS playlist helpers (reduce a master to the best variant, make URIs absolute).</summary>
public static partial class HlsPlaylist
{
    /// <summary>Checks whether text looks like a HLS playlist.</summary>
    /// <param name="text">Body.</param>
    /// <returns>True if playlist.</returns>
    public static bool IsPlaylist(string? text) => text is not null && text.TrimStart('﻿', ' ', '\r', '\n').StartsWith("#EXTM3U", StringComparison.Ordinal);

    /// <summary>Checks whether a playlist is a master playlist.</summary>
    /// <param name="text">Body.</param>
    /// <returns>True if master.</returns>
    public static bool IsMaster(string text) => text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal);

    /// <summary>Gets the URL of the best variant (highest bandwidth up to maxHeight).</summary>
    /// <param name="master">Master playlist.</param>
    /// <param name="baseUri">URL of the master.</param>
    /// <param name="maxHeight">Max height.</param>
    /// <returns>Absolute URL or null.</returns>
    public static string? BestVariantUrl(string master, Uri baseUri, int maxHeight)
    {
        var v = PickVariant(master, maxHeight);
        return v is null ? null : Resolve(baseUri, v.Value.Uri);
    }

    /// <summary>
    /// Reduces a master playlist to exactly one video variant (best quality up to maxHeight) and the
    /// Standard-Tonspur ihrer Audiogruppe. Untertitel-/CC-Gruppen fallen weg. Alle URIs werden absolut.
    /// </summary>
    /// <param name="master">Master playlist.</param>
    /// <param name="baseUri">URL of the master.</param>
    /// <param name="maxHeight">Max height.</param>
    /// <returns>New master playlist.</returns>
    public static string ReduceMaster(string master, Uri baseUri, int maxHeight)
    {
        var lines = SplitLines(master);
        var variant = PickVariant(master, maxHeight);
        if (variant is null)
        {
            return AbsolutizeMedia(master, baseUri);
        }

        var (attrs, uri) = variant.Value;
        attrs.TryGetValue("AUDIO", out var audioGroup);

        var sb = new StringBuilder("#EXTM3U\n");
        foreach (var l in lines)
        {
            if (l.StartsWith("#EXT-X-VERSION", StringComparison.Ordinal) || l.StartsWith("#EXT-X-INDEPENDENT-SEGMENTS", StringComparison.Ordinal))
            {
                sb.Append(l).Append('\n');
            }
        }

        if (!string.IsNullOrEmpty(audioGroup))
        {
            var media = lines
                .Where(l => l.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
                .Select(l => ParseAttributes(l["#EXT-X-MEDIA:".Length..]))
                .Where(a => a.TryGetValue("TYPE", out var t) && t == "AUDIO"
                            && a.TryGetValue("GROUP-ID", out var g) && g == audioGroup)
                .ToList();
            var chosen = media.FirstOrDefault(a => a.TryGetValue("DEFAULT", out var d) && d == "YES") ?? media.FirstOrDefault();
            if (chosen is not null)
            {
                chosen["DEFAULT"] = "YES";
                chosen["AUTOSELECT"] = "YES";
                if (chosen.TryGetValue("URI", out var au))
                {
                    chosen["URI"] = Resolve(baseUri, au);
                }

                sb.Append("#EXT-X-MEDIA:").Append(FormatAttributes(chosen, QuotedKeys)).Append('\n');
            }
            else
            {
                attrs.Remove("AUDIO");
            }
        }

        attrs.Remove("SUBTITLES");
        attrs.Remove("CLOSED-CAPTIONS");
        sb.Append("#EXT-X-STREAM-INF:").Append(FormatAttributes(attrs, QuotedKeys)).Append('\n');
        sb.Append(Resolve(baseUri, uri)).Append('\n');
        return sb.ToString();
    }

    /// <summary>Macht alle URIs einer Media-Playlist absolut.</summary>
    /// <param name="playlist">Playlist.</param>
    /// <param name="baseUri">Base.</param>
    /// <returns>Playlist.</returns>
    public static string AbsolutizeMedia(string playlist, Uri baseUri)
    {
        var sb = new StringBuilder();
        foreach (var l in SplitLines(playlist))
        {
            if (l.Length == 0)
            {
                continue;
            }

            if (!l.StartsWith('#'))
            {
                sb.Append(Resolve(baseUri, l)).Append('\n');
            }
            else if (l.Contains("URI=\"", StringComparison.Ordinal))
            {
                sb.Append(UriAttrRegex().Replace(l, m => "URI=\"" + Resolve(baseUri, m.Groups[1].Value) + "\"")).Append('\n');
            }
            else
            {
                sb.Append(l).Append('\n');
            }
        }

        return sb.ToString();
    }

    /// <summary>Resolves every URI of a playlist and maps it (used to route sub-playlists/segments through a proxy).</summary>
    /// <param name="playlist">Playlist.</param>
    /// <param name="baseUri">Base.</param>
    /// <param name="map">Maps an absolute URL to the new URL.</param>
    /// <returns>Playlist.</returns>
    public static string RewriteUris(string playlist, Uri baseUri, Func<string, string> map)
    {
        var sb = new StringBuilder();
        foreach (var l in SplitLines(playlist))
        {
            if (l.Length == 0)
            {
                continue;
            }

            if (!l.StartsWith('#'))
            {
                sb.Append(map(Resolve(baseUri, l))).Append('\n');
            }
            else if (l.Contains("URI=\"", StringComparison.Ordinal))
            {
                sb.Append(UriAttrRegex().Replace(l, m => "URI=\"" + map(Resolve(baseUri, m.Groups[1].Value)) + "\"")).Append('\n');
            }
            else
            {
                sb.Append(l).Append('\n');
            }
        }

        return sb.ToString();
    }

    /// <summary>Gets the newest segment URL of a media playlist.</summary>
    /// <param name="playlist">Media playlist.</param>
    /// <param name="baseUri">Base.</param>
    /// <returns>Absolute URL or null.</returns>
    public static string? LastSegmentUrl(string playlist, Uri baseUri)
    {
        var lines = SplitLines(playlist);
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (lines[i].Length > 0 && !lines[i].StartsWith('#'))
            {
                return Resolve(baseUri, lines[i]);
            }
        }

        return null;
    }

    /// <summary>Resolves a possibly relative URI.</summary>
    /// <param name="baseUri">Base.</param>
    /// <param name="value">Relative or absolute.</param>
    /// <returns>Absolute URI string.</returns>
    public static string Resolve(Uri baseUri, string value)
        => Uri.TryCreate(baseUri, value.Trim(), out var abs) ? abs.AbsoluteUri : value.Trim();

    private static readonly HashSet<string> QuotedKeys = new(StringComparer.Ordinal)
    {
        "URI", "GROUP-ID", "NAME", "LANGUAGE", "ASSOC-LANGUAGE", "CHARACTERISTICS", "CHANNELS", "INSTREAM-ID",
        "CODECS", "AUDIO", "VIDEO", "SUBTITLES", "CLOSED-CAPTIONS", "STABLE-VARIANT-ID", "STABLE-RENDITION-ID",
        "PATHWAY-ID", "SUPPLEMENTAL-CODECS", "ALLOWED-CPC"
    };

    private static (Dictionary<string, string> Attrs, string Uri)? PickVariant(string master, int maxHeight)
    {
        var lines = SplitLines(master);
        var variants = new List<(Dictionary<string, string> Attrs, string Uri, long Bw, int H)>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                continue;
            }

            var a = ParseAttributes(lines[i]["#EXT-X-STREAM-INF:".Length..]);
            var j = i + 1;
            while (j < lines.Count && (lines[j].Length == 0 || lines[j].StartsWith('#')))
            {
                j++;
            }

            if (j >= lines.Count)
            {
                break;
            }

            long.TryParse(a.GetValueOrDefault("BANDWIDTH"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bw);
            var h = 0;
            var res = a.GetValueOrDefault("RESOLUTION");
            if (res is not null)
            {
                var x = res.IndexOf('x', StringComparison.OrdinalIgnoreCase);
                if (x > 0)
                {
                    int.TryParse(res[(x + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out h);
                }
            }

            variants.Add((a, lines[j].Trim(), bw, h));
        }

        if (variants.Count == 0)
        {
            return null;
        }

        var allowed = variants.Where(v => maxHeight <= 0 || v.H == 0 || v.H <= maxHeight).ToList();
        if (allowed.Count == 0)
        {
            allowed = variants;
        }

        // Highest bandwidth; on ties the first one (primary before backup CDN).
        var best = allowed[0];
        foreach (var v in allowed)
        {
            if (v.Bw > best.Bw)
            {
                best = v;
            }
        }

        return (best.Attrs, best.Uri);
    }

    private static List<string> SplitLines(string text)
        => text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n').Select(l => l.Trim()).ToList();

    private static Dictionary<string, string> ParseAttributes(string s)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in AttrRegex().Matches(s))
        {
            var v = m.Groups[2].Value;
            if (v.Length >= 2 && v[0] == '"' && v[^1] == '"')
            {
                v = v[1..^1];
            }

            d[m.Groups[1].Value] = v;
        }

        return d;
    }

    private static string FormatAttributes(Dictionary<string, string> attrs, HashSet<string> quoted)
        => string.Join(',', attrs.Select(kv => kv.Key + "=" + (quoted.Contains(kv.Key) ? "\"" + kv.Value + "\"" : kv.Value)));

    [GeneratedRegex("([A-Z0-9-]+)=(\"[^\"]*\"|[^,]*)")]
    private static partial Regex AttrRegex();

    [GeneratedRegex("URI=\"([^\"]*)\"")]
    private static partial Regex UriAttrRegex();
}

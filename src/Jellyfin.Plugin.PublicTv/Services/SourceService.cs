using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Jellyfin.Plugin.PublicTv.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PublicTv.Services;

/// <summary>Plain-text form data for a source (only ever received from the admin UI, never returned).</summary>
public sealed class SourceUpdate
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? Type { get; set; }

    /// <summary>Gets or sets the server / playlist URL. Empty on edit = unchanged.</summary>
    public string? Url { get; set; }

    /// <summary>Gets or sets the user name. Null = unchanged, empty string with <see cref="ClearCredentials"/> = remove.</summary>
    public string? Username { get; set; }

    /// <summary>Gets or sets the password. Empty = unchanged.</summary>
    public string? Password { get; set; }

    public bool ClearCredentials { get; set; }

    /// <summary>Gets or sets the XMLTV URL (M3U only). Empty on edit = unchanged.</summary>
    public string? EpgUrl { get; set; }

    public bool ClearEpgUrl { get; set; }

    public bool Enabled { get; set; } = true;

    public bool NewChannelsVisible { get; set; } = true;

    /// <summary>Gets or sets the country/group selection (null = unchanged; new sources: all).</summary>
    public SelectionUpdate? Selection { get; set; }
}

/// <summary>Country/group selection from the source dialog.</summary>
public sealed class SelectionUpdate
{
    /// <summary>Gets or sets a value indicating whether all channels are taken over.</summary>
    public bool All { get; set; } = true;

    /// <summary>Gets or sets fully selected countries ("-" = without country).</summary>
    public List<string>? Countries { get; set; }

    /// <summary>Gets or sets single groups ("UK\tUK | Sports").</summary>
    public List<string>? Groups { get; set; }
}

/// <summary>
/// User-defined sources: M3U playlist (optional HTTP auth), Xtream Codes compatible API and TVHeadend.
/// Credentials are decrypted only in memory for outgoing requests; they are never logged or returned.
/// </summary>
public partial class SourceService
{
    private const string Ua = "Mozilla/5.0 (X11; Linux x86_64) Jellyfin-PublicTv/1.0";
    private static readonly string[] Types = ["m3u", "xtream", "tvheadend"];

    private readonly ChannelService _channels;
    private readonly SourceCache _cache;
    private readonly SecretProtector _protector;
    private readonly ILogger<SourceService> _logger;
    private readonly ConcurrentDictionary<string, (string Fingerprint, HttpClient Client)> _clients = new(StringComparer.Ordinal);

    public SourceService(ChannelService channels, SourceCache cache, SecretProtector protector, ILogger<SourceService> logger)
    {
        _channels = channels;
        _cache = cache;
        _protector = protector;
        _logger = logger;
    }

    /// <summary>Creates or updates a source from UI data.</summary>
    /// <param name="u">Update.</param>
    /// <returns>(error, source id).</returns>
    public (string? Error, string? Id) Save(SourceUpdate u)
    {
        var type = (u.Type ?? "m3u").Trim().ToLowerInvariant();
        if (!Types.Contains(type))
        {
            return ("Unknown type / Unbekannter Typ", null);
        }

        var url = (u.Url ?? string.Empty).Trim();
        if (url.Length > 0 && !ChannelService.IsValidStreamUrl(url))
        {
            return ("Invalid URL / Ungültige URL", null);
        }

        var epgUrl = (u.EpgUrl ?? string.Empty).Trim();
        if (epgUrl.Length > 0 && !ChannelService.IsValidStreamUrl(epgUrl))
        {
            return ("Invalid EPG URL / Ungültige EPG-URL", null);
        }

        string? error = null;
        string? id = null;
        _channels.Mutate(cfg =>
        {
            var s = string.IsNullOrEmpty(u.Id) ? null : cfg.Sources.FirstOrDefault(x => x.Id == u.Id);
            if (s is null)
            {
                if (url.Length == 0)
                {
                    error = "URL required / URL fehlt";
                    return;
                }

                s = new SourceEntry { Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant() };
                cfg.Sources.Add(s);
            }

            s.Name = string.IsNullOrWhiteSpace(u.Name) ? type : u.Name.Trim();
            s.Type = type;
            s.Enabled = u.Enabled;
            s.NewChannelsVisible = u.NewChannelsVisible;
            if (url.Length > 0)
            {
                s.ProtectedUrl = _protector.Protect(url);
                s.DisplayHost = DisplayHostOf(url);
            }

            if (u.ClearCredentials)
            {
                s.ProtectedUser = string.Empty;
                s.ProtectedPassword = string.Empty;
            }
            else
            {
                if (!string.IsNullOrEmpty(u.Username))
                {
                    s.ProtectedUser = _protector.Protect(u.Username.Trim());
                }

                if (!string.IsNullOrEmpty(u.Password))
                {
                    s.ProtectedPassword = _protector.Protect(u.Password);
                }
            }

            if (u.Selection is { } sel)
            {
                s.SelectionActive = !sel.All;
                s.SelectedCountries = sel.All ? new List<string>() : (sel.Countries ?? new List<string>()).Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                s.SelectedGroups = sel.All ? new List<string>() : (sel.Groups ?? new List<string>()).Where(x => x.Contains('\t', StringComparison.Ordinal)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }

            if (u.ClearEpgUrl)
            {
                s.ProtectedEpgUrl = string.Empty;
            }
            else if (epgUrl.Length > 0)
            {
                s.ProtectedEpgUrl = _protector.Protect(epgUrl);
            }

            id = s.Id;
        });

        if (id is not null && _clients.TryRemove(id, out var old))
        {
            old.Client.Dispose();
        }

        return (error, id);
    }

    /// <summary>
    /// Loads the channel list of a source without saving anything (login check + list for the selection dialog).
    /// For an existing source, empty fields use the stored values; if URL and credentials are unchanged, the
    /// cached list of the last refresh is used.
    /// </summary>
    /// <param name="u">Form data.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>(channels, error, existing source or null).</returns>
    public async Task<(List<SourceChannel> Channels, string? Error, SourceEntry? Existing)> PreviewAsync(SourceUpdate u, CancellationToken ct)
    {
        var type = (u.Type ?? "m3u").Trim().ToLowerInvariant();
        if (!Types.Contains(type))
        {
            return (new(), "Unknown type / Unbekannter Typ", null);
        }

        var url = (u.Url ?? string.Empty).Trim();
        if (url.Length > 0 && !ChannelService.IsValidStreamUrl(url))
        {
            return (new(), "Invalid URL / Ungültige URL", null);
        }

        var existing = string.IsNullOrEmpty(u.Id) ? null : _channels.GetConfig().Sources.FirstOrDefault(x => x.Id == u.Id);
        var changed = url.Length > 0 || !string.IsNullOrEmpty(u.Username) || !string.IsNullOrEmpty(u.Password) || u.ClearCredentials
                      || (existing is not null && existing.Type != type);
        if (existing is not null && !changed && _cache.Get(existing.Id).Count > 0)
        {
            return (_cache.Get(existing.Id).ToList(), null, existing);
        }

        if (existing is null && url.Length == 0)
        {
            return (new(), "URL required / URL fehlt", null);
        }

        var temp = new SourceEntry
        {
            Id = "preview-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant(),
            Type = type,
            ProtectedUrl = url.Length > 0 ? _protector.Protect(url) : existing!.ProtectedUrl,
            ProtectedUser = u.ClearCredentials ? string.Empty : !string.IsNullOrEmpty(u.Username) ? _protector.Protect(u.Username.Trim()) : existing?.ProtectedUser ?? string.Empty,
            ProtectedPassword = u.ClearCredentials ? string.Empty : !string.IsNullOrEmpty(u.Password) ? _protector.Protect(u.Password) : existing?.ProtectedPassword ?? string.Empty
        };
        try
        {
            var list = type switch
            {
                "xtream" => await FetchXtreamAsync(temp, ct).ConfigureAwait(false),
                "tvheadend" => await FetchM3uAsync(temp, TvhUrl(temp, "/playlist/channels.m3u"), ct).ConfigureAwait(false),
                _ => await FetchM3uAsync(temp, Url(temp), ct).ConfigureAwait(false)
            };
            return (list, null, existing);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or UriFormatException)
        {
            return (new(), SafeError(ex), existing);
        }
        finally
        {
            _m3uEpgHeaders.TryRemove(temp.Id, out _);
            if (_clients.TryRemove(temp.Id, out var c))
            {
                c.Client.Dispose();
            }
        }
    }

    /// <summary>Deletes a source together with its channels and cache.</summary>
    /// <param name="id">Source id.</param>
    public void Delete(string id)
    {
        _channels.Mutate(cfg =>
        {
            cfg.Sources.RemoveAll(s => s.Id == id);
            cfg.Channels.RemoveAll(c => c.SourceId == id);
        });
        _cache.Remove(id);
        if (_clients.TryRemove(id, out var old))
        {
            old.Client.Dispose();
        }
    }

    /// <summary>Refreshes all enabled sources.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Task.</returns>
    public async Task RefreshAllAsync(CancellationToken ct)
    {
        foreach (var s in _channels.GetConfig().Sources.Where(s => s.Enabled).ToList())
        {
            await RefreshAsync(s.Id, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Loads the channel list of a source and merges it into the channel list.</summary>
    /// <param name="id">Source id.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>(channels found, newly added, error).</returns>
    public async Task<(int Found, int Added, string? Error)> RefreshAsync(string id, CancellationToken ct)
    {
        var src = _channels.GetConfig().Sources.FirstOrDefault(s => s.Id == id);
        if (src is null)
        {
            return (0, 0, "unknown source");
        }

        List<SourceChannel> list;
        string? error = null;
        try
        {
            list = src.Type switch
            {
                "xtream" => await FetchXtreamAsync(src, ct).ConfigureAwait(false),
                "tvheadend" => await FetchM3uAsync(src, TvhUrl(src, "/playlist/channels.m3u"), ct).ConfigureAwait(false),
                _ => await FetchM3uAsync(src, Url(src), ct).ConfigureAwait(false)
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or UriFormatException)
        {
            list = new List<SourceChannel>();
            error = SafeError(ex);
            _logger.LogWarning("Public TV: source {Name} could not be loaded: {Error}", src.Name, error);
        }

        var added = 0;
        if (error is null)
        {
            _cache.Set(id, list);
        }

        _channels.Mutate(cfg =>
        {
            var s = cfg.Sources.FirstOrDefault(x => x.Id == id);
            if (s is null)
            {
                return;
            }

            s.LastRefreshUtc = DateTime.UtcNow;
            s.LastError = error ?? string.Empty;
            if (error is null)
            {
                s.ChannelCount = list.Count(c => !SeparatorDetector.IsSeparator(c.Name));
                s.SeparatorCount = list.Count - s.ChannelCount;
                added = _channels.MergeSourceChannels(cfg, s, list);
            }
        });

        if (error is null)
        {
            _logger.LogInformation("Public TV: source {Name}: {Count} channels, {Added} new", src.Name, list.Count, added);
        }

        return (list.Count, added, error);
    }

    /// <summary>Opens the upstream of a source channel (or a URL inside that source) with the source's credentials.</summary>
    /// <param name="channel">Source channel.</param>
    /// <param name="url">Absolute upstream URL (null = channel URL).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Response (caller disposes).</returns>
    public async Task<HttpResponseMessage> OpenAsync(EffectiveChannel channel, string? url, CancellationToken ct)
    {
        var src = _channels.GetConfig().Sources.First(s => s.Id == channel.SourceId);
        var target = new Uri(url ?? channel.Upstream!.Url);
        var req = new HttpRequestMessage(HttpMethod.Get, target);
        req.Headers.UserAgent.ParseAdd(Ua);
        return await Client(src).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    /// <summary>Checks whether a URL belongs to the same host as the channel (segment proxy guard).</summary>
    /// <param name="channel">Channel.</param>
    /// <param name="url">URL.</param>
    /// <returns>True if allowed.</returns>
    public static bool IsSameOrigin(EffectiveChannel channel, string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) && Uri.TryCreate(channel.Upstream?.Url, UriKind.Absolute, out var c)
           && string.Equals(u.Host, c.Host, StringComparison.OrdinalIgnoreCase) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    /// <summary>Probes a source channel for real data (HLS down to a segment, MPEG-TS sync bytes).</summary>
    /// <param name="channel">Channel.</param>
    /// <param name="maxHeight">Max height for HLS variant selection.</param>
    /// <param name="ct">Cancellation (carries the timeout).</param>
    /// <returns>Result.</returns>
    public async Task<ProbeResult> ProbeAsync(EffectiveChannel channel, int maxHeight, CancellationToken ct)
    {
        var src = _channels.GetConfig().Sources.FirstOrDefault(s => s.Id == channel.SourceId);
        if (src is null || channel.Upstream is null)
        {
            return ProbeResult.Fail("source missing / Quelle fehlt");
        }

        var client = Client(src);
        var r = await StreamService.ProbeStreamAsync(
            async (url, token) =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd(Ua);
                return await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            },
            channel.Upstream.Url,
            maxHeight,
            ct).ConfigureAwait(false);

        // Never leak upstream details: results only contain status codes and generic texts.
        return r;
    }

    /// <summary>Loads guide data of all sources for the requested channels.</summary>
    /// <param name="wanted">EPG keys ("sourceId|xmltvId" or "sourceId|name:Name").</param>
    /// <param name="from">Window start.</param>
    /// <param name="to">Window end.</param>
    /// <param name="result">Target (key = EPG key).</param>
    /// <param name="errors">Error list.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Task.</returns>
    public async Task FetchEpgAsync(IReadOnlyCollection<string> wanted, DateTimeOffset from, DateTimeOffset to, Dictionary<string, List<EpgProgramme>> result, List<string> errors, CancellationToken ct)
    {
        var bySource = wanted.GroupBy(k => k.Split('|', 2)[0]);
        var sources = _channels.GetConfig().Sources.ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var g in bySource)
        {
            if (!sources.TryGetValue(g.Key, out var src) || !src.Enabled)
            {
                continue;
            }

            var epgUrl = src.Type switch
            {
                "xtream" => XtreamUrl(src, "/xmltv.php"),
                "tvheadend" => TvhUrl(src, "/xmltv/channels"),
                _ => _protector.Unprotect(src.ProtectedEpgUrl) is { Length: > 0 } e ? e : _cache.Get(src.Id).Count > 0 ? M3uEpgHeader(src) : null
            };
            if (string.IsNullOrEmpty(epgUrl))
            {
                continue;
            }

            try
            {
                await ReadXmlTvAsync(src, epgUrl, g.ToList(), from, to, result, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or XmlException or IOException or InvalidDataException)
            {
                errors.Add(src.Name + ": " + SafeError(ex));
                _logger.LogWarning("Public TV: guide of source {Name} could not be loaded: {Error}", src.Name, SafeError(ex));
            }
        }
    }

    private readonly ConcurrentDictionary<string, string> _m3uEpgHeaders = new(StringComparer.Ordinal);

    private string? M3uEpgHeader(SourceEntry src) => _m3uEpgHeaders.TryGetValue(src.Id, out var u) ? u : null;

    private async Task ReadXmlTvAsync(SourceEntry src, string url, List<string> keys, DateTimeOffset from, DateTimeOffset to, Dictionary<string, List<EpgProgramme>> result, CancellationToken ct)
    {
        // key -> wanted xmltv id or name
        var byId = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var k in keys)
        {
            var part = k.Split('|', 2)[1];
            if (part.StartsWith("name:", StringComparison.Ordinal))
            {
                Add(byName, ChannelService.DupKeyOf(part[5..]), k);
            }
            else
            {
                Add(byId, part, k);
            }
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(5));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(Ua);
        using var resp = await Client(src).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var raw = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        var buffered = new BufferedStream(raw, 65536);
        var head = new byte[2];
        Stream input = buffered;
        // gzip detection without consuming: peek via a small read-ahead wrapper
        var peekStream = new PeekStream(buffered);
        var n = await peekStream.PeekAsync(head, cts.Token).ConfigureAwait(false);
        input = n == 2 && head[0] == 0x1f && head[1] == 0x8b ? new GZipStream(peekStream, CompressionMode.Decompress) : peekStream;

        // channel id -> keys (direct ids plus display-name matches)
        var idToKeys = new Dictionary<string, List<string>>(byId, StringComparer.OrdinalIgnoreCase);
        var settings = new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Ignore, IgnoreWhitespace = true, XmlResolver = null };
        using var reader = XmlReader.Create(input, settings);
        var count = 0;
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            if (reader.Name == "channel" && byName.Count > 0)
            {
                var cid = reader.GetAttribute("id") ?? string.Empty;
                using var sub = reader.ReadSubtree();
                while (sub.Read())
                {
                    if (sub.NodeType == XmlNodeType.Element && sub.Name == "display-name")
                    {
                        var dn = ChannelService.DupKeyOf(sub.ReadElementContentAsString());
                        if (byName.TryGetValue(dn, out var ks))
                        {
                            foreach (var k in ks)
                            {
                                Add(idToKeys, cid, k);
                            }
                        }
                    }
                }
            }
            else if (reader.Name == "programme")
            {
                var cid = reader.GetAttribute("channel") ?? string.Empty;
                if (!idToKeys.TryGetValue(cid, out var ks))
                {
                    await reader.SkipAsync().ConfigureAwait(false);
                    continue;
                }

                var start = ParseXmlTvDate(reader.GetAttribute("start"));
                var stop = ParseXmlTvDate(reader.GetAttribute("stop"));
                if (start is null || stop is null || stop <= from || start >= to)
                {
                    await reader.SkipAsync().ConfigureAwait(false);
                    continue;
                }

                var p = new EpgProgramme { Start = start.Value, Stop = stop.Value };
                using (var sub = reader.ReadSubtree())
                {
                    while (sub.Read())
                    {
                        if (sub.NodeType != XmlNodeType.Element)
                        {
                            continue;
                        }

                        switch (sub.Name)
                        {
                            case "title" when p.Title.Length == 0:
                                p.Title = sub.ReadElementContentAsString().Trim();
                                break;
                            case "sub-title" when p.SubTitle is null:
                                p.SubTitle = sub.ReadElementContentAsString().Trim();
                                break;
                            case "desc" when p.Description is null:
                                p.Description = sub.ReadElementContentAsString().Trim();
                                break;
                            case "icon" when p.Image is null:
                                p.Image = sub.GetAttribute("src");
                                break;
                        }
                    }
                }

                if (p.Title.Length == 0)
                {
                    continue;
                }

                foreach (var k in ks)
                {
                    if (!result.TryGetValue(k, out var l))
                    {
                        l = new List<EpgProgramme>();
                        result[k] = l;
                    }

                    l.Add(p);
                    count++;
                }

                if (count > 200_000)
                {
                    break;
                }
            }
        }
    }

    private async Task<List<SourceChannel>> FetchM3uAsync(SourceEntry src, string url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(Ua);
        using var resp = await Client(src).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        if (!HlsPlaylist.IsPlaylist(text))
        {
            throw new InvalidOperationException("not an M3U playlist / keine M3U-Playlist");
        }

        var baseUri = resp.RequestMessage?.RequestUri ?? new Uri(url);
        var list = new List<SourceChannel>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        string? extinf = null;
        foreach (var raw in text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            {
                var hdr = AttrRegex().Matches(line).ToDictionary(m => m.Groups[1].Value.ToLowerInvariant(), m => m.Groups[2].Value);
                if ((hdr.TryGetValue("url-tvg", out var tvg) || hdr.TryGetValue("x-tvg-url", out tvg)) && ChannelService.IsValidStreamUrl(tvg.Split(',')[0].Trim()))
                {
                    _m3uEpgHeaders[src.Id] = tvg.Split(',')[0].Trim();
                }

                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                extinf = line;
                continue;
            }

            if (line.Length == 0 || line.StartsWith('#') || extinf is null)
            {
                continue;
            }

            var attrs = AttrRegex().Matches(extinf).ToDictionary(m => m.Groups[1].Value.ToLowerInvariant(), m => m.Groups[2].Value);
            var comma = extinf.LastIndexOf(',');
            var name = comma >= 0 ? extinf[(comma + 1)..].Trim() : string.Empty;
            if (name.Length == 0)
            {
                name = attrs.GetValueOrDefault("tvg-name") ?? attrs.GetValueOrDefault("tvg-id") ?? "?";
            }

            var abs = HlsPlaylist.Resolve(baseUri, line);
            extinf = null;
            if (!ChannelService.IsValidStreamUrl(abs))
            {
                continue;
            }

            var epgId = attrs.GetValueOrDefault("tvg-id") ?? string.Empty;
            var key = epgId.Length > 0 ? "id:" + epgId : "name:" + name;
            var k2 = key;
            for (var i = 2; !keys.Add(k2); i++)
            {
                k2 = key + "#" + i.ToString(CultureInfo.InvariantCulture);
            }

            var path = new Uri(abs).AbsolutePath;
            list.Add(new SourceChannel
            {
                Key = k2,
                Name = name,
                Url = abs,
                Logo = attrs.GetValueOrDefault("tvg-logo") ?? string.Empty,
                EpgId = epgId,
                Group = attrs.GetValueOrDefault("group-title") ?? string.Empty,
                IsHls = path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase)
            });
        }

        return list;
    }

    private async Task<List<SourceChannel>> FetchXtreamAsync(SourceEntry src, CancellationToken ct)
    {
        var user = _protector.Unprotect(src.ProtectedUser);
        var pass = _protector.Unprotect(src.ProtectedPassword);
        if (user.Length == 0 || pass.Length == 0)
        {
            throw new InvalidOperationException("user name and password required / Benutzer und Passwort nötig");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        var client = Client(src);

        var categories = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var doc = await GetJsonAsync(client, XtreamUrl(src, "/player_api.php") + "&action=get_live_categories", cts.Token).ConfigureAwait(false))
        {
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in doc.RootElement.EnumerateArray())
                {
                    var id = JsonString(c, "category_id");
                    if (id is not null)
                    {
                        categories[id] = JsonString(c, "category_name") ?? string.Empty;
                    }
                }
            }
        }

        var list = new List<SourceChannel>();
        using (var doc = await GetJsonAsync(client, XtreamUrl(src, "/player_api.php") + "&action=get_live_streams", cts.Token).ConfigureAwait(false))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("login failed or no live streams / Anmeldung fehlgeschlagen");
            }

            var server = ServerBase(src);
            foreach (var c in doc.RootElement.EnumerateArray())
            {
                var sid = JsonString(c, "stream_id");
                var name = JsonString(c, "name");
                if (string.IsNullOrEmpty(sid) || string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                list.Add(new SourceChannel
                {
                    Key = "xc:" + sid,
                    Name = name.Trim(),
                    Url = server + "/live/" + Uri.EscapeDataString(user) + "/" + Uri.EscapeDataString(pass) + "/" + Uri.EscapeDataString(sid) + ".ts",
                    Logo = JsonString(c, "stream_icon") ?? string.Empty,
                    EpgId = JsonString(c, "epg_channel_id") ?? string.Empty,
                    Group = categories.GetValueOrDefault(JsonString(c, "category_id") ?? string.Empty) ?? string.Empty,
                    IsHls = false
                });
            }
        }

        return list;
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(Ua);
        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(s, default, ct).ConfigureAwait(false);
    }

    private static string? JsonString(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
        {
            return null;
        }

        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null
        };
    }

    /// <summary>HTTP client per source; HTTP Basic/Digest credentials are answered automatically for the source host.</summary>
    private HttpClient Client(SourceEntry src)
    {
        var fp = src.ProtectedUrl + "|" + src.ProtectedUser + "|" + src.ProtectedPassword + "|" + src.Type;
        if (_clients.TryGetValue(src.Id, out var e) && e.Fingerprint == fp)
        {
            return e.Client;
        }

        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AllowAutoRedirect = true
        };
        var user = _protector.Unprotect(src.ProtectedUser);
        var pass = _protector.Unprotect(src.ProtectedPassword);
        if (src.Type != "xtream" && user.Length > 0)
        {
            var cred = new NetworkCredential(user, pass);
            var cache = new CredentialCache();
            var hostUri = new Uri(ServerBase(src));
            cache.Add(hostUri, "Basic", cred);
            cache.Add(hostUri, "Digest", cred);
            handler.Credentials = cache;
            handler.PreAuthenticate = true;
        }

        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _clients[src.Id] = (fp, client);
        if (e.Client is not null)
        {
            e.Client.Dispose();
        }

        return client;
    }

    private string Url(SourceEntry src) => _protector.Unprotect(src.ProtectedUrl);

    /// <summary>scheme://host:port[/path-prefix] of the source without trailing slash.</summary>
    private string ServerBase(SourceEntry src)
    {
        var u = new Uri(Url(src));
        var path = src.Type == "m3u" ? string.Empty : u.AbsolutePath.TrimEnd('/');
        // Xtream/TVHeadend: a pasted ".../player_api.php" or ".../get.php" is reduced to the server root.
        if (path.EndsWith(".php", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..path.LastIndexOf('/')];
        }

        return u.GetLeftPart(UriPartial.Authority) + path;
    }

    private string XtreamUrl(SourceEntry src, string path)
        => ServerBase(src) + path + "?username=" + Uri.EscapeDataString(_protector.Unprotect(src.ProtectedUser))
           + "&password=" + Uri.EscapeDataString(_protector.Unprotect(src.ProtectedPassword));

    private string TvhUrl(SourceEntry src, string path) => ServerBase(src) + path;

    private static string DisplayHostOf(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Scheme + "://" + u.Host + (u.IsDefaultPort ? string.Empty : ":" + u.Port.ToString(CultureInfo.InvariantCulture)) : string.Empty;

    /// <summary>Error text without URLs (they may contain credentials).</summary>
    private static string SafeError(Exception ex)
    {
        if (ex is HttpRequestException h && h.StatusCode is not null)
        {
            return "HTTP " + (int)h.StatusCode.Value;
        }

        if (ex is TaskCanceledException)
        {
            return "timeout / Zeitüberschreitung";
        }

        if (ex is InvalidOperationException && !ex.Message.Contains("://", StringComparison.Ordinal))
        {
            return ex.Message;
        }

        return ex.GetType().Name;
    }

    private static DateTimeOffset? ParseXmlTvDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return null;
        }

        s = s.Trim();
        var formats = new[] { "yyyyMMddHHmmss zzz", "yyyyMMddHHmmsszzz", "yyyyMMddHHmmss", "yyyyMMddHHmm" };
        var withColon = s.Length > 15 ? TzRegex().Replace(s, "$1$2:$3") : s;
        return DateTimeOffset.TryParseExact(withColon, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
    }

    private static void Add(Dictionary<string, List<string>> d, string key, string value)
    {
        if (!d.TryGetValue(key, out var l))
        {
            l = new List<string>();
            d[key] = l;
        }

        if (!l.Contains(value))
        {
            l.Add(value);
        }
    }

    [GeneratedRegex(@"([A-Za-z0-9\-_]+)=""([^""]*)""")]
    private static partial Regex AttrRegex();

    [GeneratedRegex(@"(\s?)([+-]\d\d)(\d\d)$")]
    private static partial Regex TzRegex();

    /// <summary>Stream wrapper that allows peeking the first bytes.</summary>
    private sealed class PeekStream : Stream
    {
        private readonly Stream _inner;
        private byte[] _peeked = Array.Empty<byte>();
        private int _pos;

        public PeekStream(Stream inner) => _inner = inner;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public async Task<int> PeekAsync(byte[] buffer, CancellationToken ct)
        {
            var n = 0;
            while (n < buffer.Length)
            {
                var r = await _inner.ReadAsync(buffer.AsMemory(n), ct).ConfigureAwait(false);
                if (r == 0)
                {
                    break;
                }

                n += r;
            }

            _peeked = buffer[..n];
            _pos = 0;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos < _peeked.Length)
            {
                var n = Math.Min(count, _peeked.Length - _pos);
                Array.Copy(_peeked, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }

            return _inner.Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos < _peeked.Length)
            {
                var n = Math.Min(buffer.Length, _peeked.Length - _pos);
                _peeked.AsMemory(_pos, n).CopyTo(buffer);
                _pos += n;
                return n;
            }

            return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

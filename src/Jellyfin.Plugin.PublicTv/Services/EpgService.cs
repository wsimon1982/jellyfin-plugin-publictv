using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PublicTv.Services;

/// <summary>A programme.</summary>
public sealed class EpgProgramme
{
    public DateTimeOffset Start { get; set; }

    public DateTimeOffset Stop { get; set; }

    public string Title { get; set; } = string.Empty;

    public string? SubTitle { get; set; }

    public string? Description { get; set; }

    public string? Image { get; set; }

    public string? Rating { get; set; }
}

/// <summary>
/// Builds the XMLTV guide from the official programme APIs:
/// ARD (programm-api.ard.de: Das Erste, regional channels, 3sat, arte, ONE, phoenix, tagesschau24, KiKA, ARD alpha),
/// ZDF (api.zdf.de, public web token read from zdf.de/live-tv) and the XMLTV of user sources.
/// </summary>
public partial class EpgService
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(3);
    private const string BrowserUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ChannelService _channels;
    private readonly SourceService _sources;
    private readonly ILogger<EpgService> _logger;
    private readonly SemaphoreSlim _buildLock = new(1, 1);

    private Dictionary<string, List<EpgProgramme>> _programmes = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _builtUtc = DateTime.MinValue;
    private string? _zdfToken;

    public EpgService(IHttpClientFactory httpClientFactory, ChannelService channels, SourceService sources, ILogger<EpgService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _channels = channels;
        _sources = sources;
        _logger = logger;
    }

    /// <summary>Gets the time of the last successful build.</summary>
    public DateTime BuiltUtc => _builtUtc;

    /// <summary>Gets the error texts of the last build.</summary>
    public List<string> LastErrors { get; private set; } = new();

    /// <summary>Gets the number of programmes.</summary>
    /// <returns>Count.</returns>
    public int ProgrammeCount => _programmes.Values.Sum(v => v.Count);

    /// <summary>Returns the XMLTV (rebuilds when stale).</summary>
    /// <param name="force">Force rebuild.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>XMLTV text.</returns>
    public async Task<string> GetXmlTvAsync(string serverBase, bool includeSources, bool force, CancellationToken ct)
    {
        if (force || DateTime.UtcNow - _builtUtc > MaxAge)
        {
            await RefreshAsync(force, ct).ConfigureAwait(false);
        }

        return BuildXml(serverBase, includeSources);
    }

    /// <summary>Reloads the guide data.</summary>
    /// <param name="force">Auch wenn gerade erst gebaut.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Task.</returns>
    public async Task RefreshAsync(bool force, CancellationToken ct)
    {
        await _buildLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!force && DateTime.UtcNow - _builtUtc <= MaxAge)
            {
                return;
            }

            var errors = new List<string>();
            var channels = _channels.GetEffectiveChannels();
            var days = Math.Clamp(_channels.GetConfig().EpgDays, 1, 10);
            var berlin = GetBerlin();
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTime.UtcNow, berlin));
            var result = new Dictionary<string, List<EpgProgramme>>(StringComparer.OrdinalIgnoreCase);

            var srcKeys = channels.Where(c => c.Epg == EpgSource.Source && c.Enabled).Select(c => c.EpgKey).Distinct().ToList();
            if (srcKeys.Count > 0)
            {
                var raw = new Dictionary<string, List<EpgProgramme>>(StringComparer.Ordinal);
                var nowUtc = DateTimeOffset.UtcNow;
                try
                {
                    await _sources.FetchEpgAsync(srcKeys, nowUtc.AddDays(-1), nowUtc.AddDays(days + 1), raw, errors, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    errors.Add("Sources: " + ex.GetType().Name);
                }

                foreach (var kv in raw)
                {
                    result[Key(EpgSource.Source, kv.Key)] = kv.Value;
                }
            }

            var ardKeys = channels.Where(c => c.Epg == EpgSource.Ard).Select(c => c.EpgKey).Distinct().ToList();
            if (ardKeys.Count > 0)
            {
                try
                {
                    for (var d = -1; d < days; d++)
                    {
                        await FetchArdDayAsync(today.AddDays(d), ardKeys, result, ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
                {
                    errors.Add("ARD: " + ex.Message);
                    _logger.LogWarning(ex, "Public TV: ARD guide could not be loaded");
                }
            }

            var zdfKeys = channels.Where(c => c.Epg == EpgSource.Zdf).Select(c => c.EpgKey).Distinct().ToList();
            if (zdfKeys.Count > 0)
            {
                try
                {
                    var from = new DateTimeOffset(today.AddDays(-1).ToDateTime(new TimeOnly(5, 0)), berlin.GetUtcOffset(DateTime.UtcNow));
                    var to = from.AddDays(days + 1);
                    await FetchZdfAsync(from, to, zdfKeys, result, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
                {
                    errors.Add("ZDF: " + ex.Message);
                    _logger.LogWarning(ex, "Public TV: ZDF guide could not be loaded");
                }
            }

            // On partial failures keep the previous data of the failed source.
            foreach (var kv in _programmes)
            {
                if (!result.ContainsKey(kv.Key))
                {
                    result[kv.Key] = kv.Value;
                }
            }

            foreach (var key in result.Keys.ToList())
            {
                result[key] = Clean(result[key]);
            }

            _programmes = result;
            LastErrors = errors;
            if (result.Count > 0)
            {
                _builtUtc = DateTime.UtcNow;
            }

            _logger.LogInformation("Public TV: guide built, {Count} programmes, {Err} errors", ProgrammeCount, errors.Count);
        }
        finally
        {
            _buildLock.Release();
        }
    }

    private string BuildXml(string serverBase, bool includeSources)
    {
        // Same selection as the M3U: dead (auto-hidden) channels do not appear in the guide either.
        var channels = _channels.GetPlaylistChannels(includeSources);
        var sb = new StringBuilder();
        var settings = new XmlWriterSettings { Indent = false, Encoding = new UTF8Encoding(false), OmitXmlDeclaration = false };
        using (var sw = new Utf8StringWriter(sb))
        using (var w = XmlWriter.Create(sw, settings))
        {
            w.WriteStartDocument();
            w.WriteStartElement("tv");
            w.WriteAttributeString("generator-info-name", "Jellyfin Public TV plugin");
            w.WriteAttributeString("source-info-name", "ARD programm-api, ZDF cmdm-epg, user sources");

            foreach (var c in channels)
            {
                w.WriteStartElement("channel");
                w.WriteAttributeString("id", c.TvgId);
                w.WriteStartElement("display-name");
                w.WriteAttributeString("lang", "de");
                w.WriteString(c.Name);
                w.WriteEndElement();
                w.WriteElementString("display-name", c.Number.ToString(CultureInfo.InvariantCulture));
                if (!string.IsNullOrEmpty(c.Logo))
                {
                    w.WriteStartElement("icon");
                    w.WriteAttributeString("src", c.Logo);
                    w.WriteEndElement();
                }

                w.WriteEndElement();
            }

            foreach (var c in channels)
            {
                if (c.Epg == EpgSource.None || !_programmes.TryGetValue(Key(c.Epg, c.EpgKey), out var list))
                {
                    continue;
                }

                foreach (var p in list)
                {
                    w.WriteStartElement("programme");
                    w.WriteAttributeString("start", XmlTvDate(p.Start));
                    w.WriteAttributeString("stop", XmlTvDate(p.Stop));
                    w.WriteAttributeString("channel", c.TvgId);
                    WriteLang(w, "title", p.Title);
                    if (!string.IsNullOrWhiteSpace(p.SubTitle))
                    {
                        WriteLang(w, "sub-title", p.SubTitle!);
                    }

                    if (!string.IsNullOrWhiteSpace(p.Description))
                    {
                        WriteLang(w, "desc", p.Description!);
                    }

                    if (!string.IsNullOrEmpty(c.Category))
                    {
                        WriteLang(w, "category", c.Category!);
                    }

                    if (!string.IsNullOrEmpty(p.Image))
                    {
                        w.WriteStartElement("icon");
                        w.WriteAttributeString("src", ImageUrl(serverBase, p.Image!));
                        w.WriteEndElement();
                    }

                    if (!string.IsNullOrEmpty(p.Rating))
                    {
                        w.WriteStartElement("rating");
                        w.WriteAttributeString("system", "FSK");
                        w.WriteElementString("value", p.Rating);
                        w.WriteEndElement();
                    }

                    w.WriteEndElement();
                }
            }

            w.WriteEndElement();
            w.WriteEndDocument();
        }

        return sb.ToString();
    }

    /// <summary>Hosts whose images may be served through the plugin endpoint.</summary>
    public static readonly string[] ImageHosts = ["programm-api.ard.de", "epg-image.zdf.de"];

    /// <summary>
    /// ARD serves third-party images (/images/external/...) as application/octet-stream, which Jellyfin rejects.
    /// Such images are routed through /PublicTv/image which sets the right type.
    /// </summary>
    private static string ImageUrl(string serverBase, string img)
        => img.Contains("programm-api.ard.de/images/external/", StringComparison.OrdinalIgnoreCase)
            ? serverBase + "/PublicTv/image?url=" + Uri.EscapeDataString(img)
            : img;

    private async Task FetchArdDayAsync(DateOnly day, List<string> keys, Dictionary<string, List<EpgProgramme>> result, CancellationToken ct)
    {
        var url = "https://programm-api.ard.de/program/api/program?day=" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                  + "&channelIds=" + string.Join(',', keys.Select(Uri.EscapeDataString));
        using var doc = await GetJsonAsync(url, null, ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("channels", out var chans))
        {
            return;
        }

        foreach (var ch in chans.EnumerateArray())
        {
            var id = Str(ch, "id");
            if (id is null || !ch.TryGetProperty("timeSlots", out var slots))
            {
                continue;
            }

            var list = GetList(result, Key(EpgSource.Ard, id));
            foreach (var slot in slots.EnumerateArray())
            {
                foreach (var item in slot.EnumerateArray())
                {
                    var start = Date(item, "broadcastedOn");
                    var stop = Date(item, "broadcastEnd");
                    var title = Str(item, "coreTitle") ?? Str(item, "title");
                    if (start is null || stop is null || string.IsNullOrWhiteSpace(title) || stop <= start)
                    {
                        continue;
                    }

                    string? img = null;
                    if (item.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Object
                        && imgs.TryGetProperty("aspect16x9", out var a169) && a169.ValueKind == JsonValueKind.Object)
                    {
                        img = Str(a169, "src")?.Replace("{width}", "640", StringComparison.Ordinal);
                    }

                    var fsk = Str(item, "maturityContentRating");
                    list.Add(new EpgProgramme
                    {
                        Start = start.Value,
                        Stop = stop.Value,
                        Title = title!.Trim(),
                        SubTitle = NullIfEmpty(Str(item, "subline") ?? Str(item, "coreSubline")),
                        Description = NullIfEmpty(CleanText(Str(item, "synopsis"))),
                        Image = img,
                        Rating = fsk is not null && fsk.StartsWith("FSK", StringComparison.Ordinal) && fsk != "FSK0" && fsk.Length > 3 ? fsk[3..] : null
                    });
                }
            }
        }
    }

    private async Task FetchZdfAsync(DateTimeOffset from, DateTimeOffset to, List<string> keys, Dictionary<string, List<EpgProgramme>> result, CancellationToken ct)
    {
        var token = await GetZdfTokenAsync(false, ct).ConfigureAwait(false);
        const int Limit = 100;
        for (var page = 1; page <= 40; page++)
        {
            var url = "https://api.zdf.de/cmdm/epg/broadcasts?from=" + Uri.EscapeDataString(from.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture))
                      + "&to=" + Uri.EscapeDataString(to.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture))
                      + "&limit=" + Limit.ToString(CultureInfo.InvariantCulture) + "&page=" + page.ToString(CultureInfo.InvariantCulture)
                      + "&order=asc&tvServices=" + Uri.EscapeDataString(string.Join(',', keys));
            JsonDocument doc;
            try
            {
                doc = await GetJsonAsync(url, token, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                token = await GetZdfTokenAsync(true, ct).ConfigureAwait(false);
                doc = await GetJsonAsync(url, token, ct).ConfigureAwait(false);
            }

            int count;
            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("http://zdf.de/rels/cmdm/broadcasts", out var items) || items.ValueKind != JsonValueKind.Array)
                {
                    break;
                }

                count = items.GetArrayLength();
                foreach (var item in items.EnumerateArray())
                {
                    var service = Str(item, "tvService");
                    var start = Date(item, "airtimeBegin");
                    var stop = Date(item, "airtimeEnd");
                    var title = Str(item, "title");
                    if (service is null || start is null || stop is null || string.IsNullOrWhiteSpace(title) || stop <= start)
                    {
                        continue;
                    }

                    string? img = null;
                    if (item.TryGetProperty("http://zdf.de/rels/image", out var im) && im.ValueKind == JsonValueKind.Object
                        && im.TryGetProperty("layouts", out var layouts) && layouts.ValueKind == JsonValueKind.Object)
                    {
                        img = Str(layouts, "768x432") ?? Str(layouts, "1280x720") ?? Str(layouts, "640x360") ?? Str(layouts, "2400x1350");
                    }

                    var fsk = Str(item, "fsk");
                    GetList(result, Key(EpgSource.Zdf, service)).Add(new EpgProgramme
                    {
                        Start = start.Value,
                        Stop = stop.Value,
                        Title = title!.Trim(),
                        SubTitle = NullIfEmpty(Str(item, "subtitle")),
                        Description = NullIfEmpty(CleanText(Str(item, "text"))),
                        Image = img,
                        Rating = NullIfEmpty(fsk?.Replace("fsk", string.Empty, StringComparison.OrdinalIgnoreCase))
                    });
                }
            }

            if (count < Limit)
            {
                break;
            }
        }
    }

    private async Task<string> GetZdfTokenAsync(bool refresh, CancellationToken ct)
    {
        if (!refresh && !string.IsNullOrEmpty(_zdfToken))
        {
            return _zdfToken!;
        }

        var client = _httpClientFactory.CreateClient(StreamService.HttpClientName);
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.zdf.de/live-tv");
        req.Headers.UserAgent.ParseAdd(BrowserUa);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using var resp = await client.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var html = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        var candidates = ZdfTokenRegex().Matches(html).Select(m => m.Groups[1].Value).Distinct().ToList();
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("no ZDF web token found");
        }

        var probeFrom = DateTimeOffset.UtcNow;
        var probe = "https://api.zdf.de/cmdm/epg/broadcasts?from=" + Uri.EscapeDataString(probeFrom.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture))
                    + "&to=" + Uri.EscapeDataString(probeFrom.AddHours(1).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture))
                    + "&limit=1&page=1&tvServices=ZDF";
        foreach (var t in candidates)
        {
            try
            {
                using var d = await GetJsonAsync(probe, t, ct).ConfigureAwait(false);
                _zdfToken = t;
                return t;
            }
            catch (HttpRequestException)
            {
            }
        }

        throw new InvalidOperationException("no valid ZDF web token");
    }

    private async Task<JsonDocument> GetJsonAsync(string url, string? bearer, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient(StreamService.HttpClientName);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(BrowserUa);
        if (bearer is not null)
        {
            req.Headers.TryAddWithoutValidation("Api-Auth", "Bearer " + bearer);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using var resp = await client.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var s = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(s, default, cts.Token).ConfigureAwait(false);
    }

    private static List<EpgProgramme> Clean(List<EpgProgramme> list)
    {
        // Remove duplicate start times, sort, cut overlaps.
        var sorted = list.GroupBy(p => p.Start).Select(g => g.First()).OrderBy(p => p.Start).ToList();
        for (var i = 0; i < sorted.Count - 1; i++)
        {
            if (sorted[i].Stop > sorted[i + 1].Start)
            {
                sorted[i].Stop = sorted[i + 1].Start;
            }
        }

        return sorted.Where(p => p.Stop > p.Start).ToList();
    }

    private static List<EpgProgramme> GetList(Dictionary<string, List<EpgProgramme>> d, string key)
    {
        if (!d.TryGetValue(key, out var l))
        {
            l = new List<EpgProgramme>();
            d[key] = l;
        }

        return l;
    }

    private static string Key(EpgSource s, string k) => s + ":" + k;

    private static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? Date(JsonElement e, string name)
        => DateTimeOffset.TryParse(Str(e, name), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? CleanText(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return null;
        }

        s = BrRegex().Replace(s, "\n");
        s = TagRegex().Replace(s, string.Empty);
        return WebUtility.HtmlDecode(s).Trim();
    }

    private static string XmlTvDate(DateTimeOffset d)
        => d.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " " + (d.Offset < TimeSpan.Zero ? "-" : "+") + d.Offset.ToString("hhmm", CultureInfo.InvariantCulture);

    private static void WriteLang(XmlWriter w, string name, string value)
    {
        w.WriteStartElement(name);
        w.WriteAttributeString("lang", "de");
        w.WriteString(StripInvalidXml(value));
        w.WriteEndElement();
    }

    private static string StripInvalidXml(string s)
        => new string(s.Where(XmlConvert.IsXmlChar).ToArray());

    private static TimeZoneInfo GetBerlin()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    [GeneratedRegex(@"apiToken\\?""\s*:\s*\\?""([A-Za-z0-9]{20,})")]
    private static partial Regex ZdfTokenRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BrRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRegex();

    private sealed class Utf8StringWriter : StringWriter
    {
        public Utf8StringWriter(StringBuilder sb)
            : base(sb, CultureInfo.InvariantCulture)
        {
        }

        public override Encoding Encoding => new UTF8Encoding(false);
    }
}

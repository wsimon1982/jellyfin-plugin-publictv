using System.Globalization;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PublicTv.Services;

/// <summary>How a failed check counts.</summary>
public enum ProbeFailure
{
    /// <summary>No failure (stream ok).</summary>
    None,

    /// <summary>Possibly temporary (timeout, connection aborted, 5xx, unknown data): counts towards the fail threshold.</summary>
    Transient,

    /// <summary>Unambiguous (HTTP 404/410, host does not exist): the channel is dead after one failure.</summary>
    Definitive,

    /// <summary>HTTP 401/403: definitive only for a source whose login works and that is not busy streaming.</summary>
    Auth
}

/// <summary>Result of a stream check.</summary>
/// <param name="Ok">Stream delivers data.</param>
/// <param name="Detail">Short text.</param>
/// <param name="Failure">Failure class (None if ok).</param>
public sealed record ProbeResult(bool Ok, string Detail, ProbeFailure Failure = ProbeFailure.None)
{
    /// <summary>Creates a failed result.</summary>
    /// <param name="detail">Short text.</param>
    /// <param name="failure">Failure class.</param>
    /// <returns>Result.</returns>
    public static ProbeResult Fail(string detail, ProbeFailure failure = ProbeFailure.Transient) => new(false, detail, failure);
}

/// <summary>Result of checking one channel (all of its URLs).</summary>
/// <param name="Ok">A URL works.</param>
/// <param name="Fallback">A fallback URL works (primary failed).</param>
/// <param name="Detail">Short text.</param>
/// <param name="Active">Working URL (catalog/custom channels only).</param>
/// <param name="Failure">Failure class (None if ok).</param>
public sealed record ChannelCheckResult(bool Ok, bool Fallback, string Detail, string Active, ProbeFailure Failure);

/// <summary>Serves reduced playlists for catalog/custom channels and probes single channels (see <see cref="ChannelHealthService"/>).</summary>
public class StreamService
{
    /// <summary>Name of the HTTP client.</summary>
    public const string HttpClientName = "PublicTv";

    private const string BrowserUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ChannelService _channels;
    private readonly SourceService _sources;
    private readonly ILogger<StreamService> _logger;

    public StreamService(IHttpClientFactory httpClientFactory, ChannelService channels, SourceService sources, ILogger<StreamService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _channels = channels;
        _sources = sources;
        _logger = logger;
    }

    /// <summary>Returns the (reduced) playlist of a catalog/custom channel; tries all URLs in order.</summary>
    /// <param name="channelId">Channel id.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Playlist text or null.</returns>
    public async Task<string?> GetPlaylistAsync(string channelId, CancellationToken ct)
    {
        var channel = _channels.GetEffectiveChannels().FirstOrDefault(c => string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));
        if (channel is null || channel.IsSource)
        {
            return null;
        }

        var maxHeight = _channels.GetConfig().MaxVideoHeight;
        foreach (var url in channel.Urls)
        {
            try
            {
                var (body, finalUri) = await FetchTextAsync(url, ct).ConfigureAwait(false);
                if (!HlsPlaylist.IsPlaylist(body))
                {
                    continue;
                }

                return HlsPlaylist.IsMaster(body!)
                    ? HlsPlaylist.ReduceMaster(body!, finalUri, maxHeight)
                    : HlsPlaylist.AbsolutizeMedia(body!, finalUri);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                _logger.LogWarning("Public TV: {Channel} URL not reachable ({Url}): {Msg}", channel.Id, url, ex.Message);
            }
        }

        return null;
    }

    /// <summary>
    /// Checks a stream for real data: HLS → playlist, best variant, newest segment (first bytes);
    /// otherwise MPEG-TS sync bytes.
    /// </summary>
    /// <param name="open">Opens a URL (headers read).</param>
    /// <param name="url">URL.</param>
    /// <param name="maxHeight">Max height for variant selection.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Result.</returns>
    public static async Task<ProbeResult> ProbeStreamAsync(Func<string, CancellationToken, Task<HttpResponseMessage>> open, string url, int maxHeight, CancellationToken ct)
    {
        try
        {
            var current = url;
            for (var depth = 0; depth < 3; depth++)
            {
                using var resp = await open(current, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return ProbeResult.Fail("HTTP " + (int)resp.StatusCode, ClassifyStatus((int)resp.StatusCode));
                }

                var baseUri = resp.RequestMessage?.RequestUri ?? new Uri(current);
                await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var head = await ReadUpToAsync(s, 64 * 1024, ct).ConfigureAwait(false);
                if (head.Length >= 7 && head[0] == (byte)'#' && System.Text.Encoding.ASCII.GetString(head, 0, 7) == "#EXTM3U")
                {
                    // Playlist: read the rest (limited) and descend.
                    var rest = await ReadUpToAsync(s, 2 * 1024 * 1024, ct).ConfigureAwait(false);
                    var text = System.Text.Encoding.UTF8.GetString(head.Concat(rest).ToArray());
                    if (HlsPlaylist.IsMaster(text))
                    {
                        var v = HlsPlaylist.BestVariantUrl(text, baseUri, maxHeight);
                        if (v is null)
                        {
                            return ProbeResult.Fail("master without variant / Master ohne Variante");
                        }

                        current = v;
                        continue;
                    }

                    var seg = HlsPlaylist.LastSegmentUrl(text, baseUri);
                    if (seg is null)
                    {
                        return ProbeResult.Fail("playlist without segments / Playlist ohne Segmente");
                    }

                    // Segment errors are never definitive: live segments rotate and may vanish between requests.
                    using var sresp = await open(seg, ct).ConfigureAwait(false);
                    if (!sresp.IsSuccessStatusCode)
                    {
                        return ProbeResult.Fail("segment HTTP " + (int)sresp.StatusCode);
                    }

                    await using var ss = await sresp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    var data = await ReadUpToAsync(ss, 32 * 1024, ct).ConfigureAwait(false);
                    return data.Length >= 188
                        ? new ProbeResult(true, "segment ok (" + (data.Length / 1024).ToString(CultureInfo.InvariantCulture) + " KB+)")
                        : ProbeResult.Fail("segment empty / Segment leer");
                }

                var sync = Array.IndexOf(head, (byte)0x47, 0, Math.Min(head.Length, 188));
                if (sync >= 0 && sync + 188 < head.Length && head[sync + 188] == 0x47)
                {
                    return new ProbeResult(true, "MPEG-TS ok");
                }

                return ProbeResult.Fail(head.Length == 0 ? "no data / keine Daten" : "unknown format / unbekanntes Format");
            }

            return ProbeResult.Fail("too many playlist levels");
        }
        catch (HttpRequestException ex)
        {
            var kind = ClassifyException(ex);
            var detail = ex.StatusCode is not null ? "HTTP " + (int)ex.StatusCode
                : kind == ProbeFailure.Definitive ? "host not found (DNS) / Host unbekannt (DNS)"
                : "unreachable / nicht erreichbar";
            return ProbeResult.Fail(detail, kind);
        }
        catch (OperationCanceledException)
        {
            return ProbeResult.Fail("timeout / Zeitüberschreitung");
        }
        catch (IOException)
        {
            return ProbeResult.Fail("connection aborted / Verbindung abgebrochen");
        }
    }

    /// <summary>
    /// Classifies an HTTP status of a stream/playlist request: 404/410 are definitive, 401/403 depend on the
    /// source login (see <see cref="ProbeFailure.Auth"/>), everything else (429, 5xx, 509 …) is transient.
    /// </summary>
    /// <param name="status">HTTP status code.</param>
    /// <returns>Failure class.</returns>
    public static ProbeFailure ClassifyStatus(int status) => status switch
    {
        404 or 410 => ProbeFailure.Definitive,
        401 or 403 => ProbeFailure.Auth,
        _ => ProbeFailure.Transient
    };

    /// <summary>Classifies a transport error: "host not found" is definitive, temporary DNS/connect errors are transient.</summary>
    /// <param name="ex">Exception.</param>
    /// <returns>Failure class.</returns>
    public static ProbeFailure ClassifyException(HttpRequestException ex)
    {
        if (ex.StatusCode is { } status)
        {
            return ClassifyStatus((int)status);
        }

        if (ex.HttpRequestError != HttpRequestError.NameResolutionError)
        {
            return ProbeFailure.Transient;
        }

        // "Try again" (resolver unreachable) is temporary; only "host not found"/"no data" is definitive.
        for (Exception? e = ex.InnerException; e is not null; e = e.InnerException)
        {
            if (e is System.Net.Sockets.SocketException se)
            {
                return se.SocketErrorCode is System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData
                    ? ProbeFailure.Definitive
                    : ProbeFailure.Transient;
            }
        }

        return ProbeFailure.Definitive;
    }

    /// <summary>
    /// Combines the results of all URLs of a catalog/custom channel: definitive only if every URL failed
    /// definitively; 401/403 count as transient here (no login involved, e.g. temporary CDN/geo errors).
    /// </summary>
    /// <param name="failures">Failure classes of all tried URLs.</param>
    /// <returns>Combined class.</returns>
    public static ProbeFailure CombineUrlFailures(IReadOnlyCollection<ProbeFailure> failures)
        => failures.Count > 0 && failures.All(f => f == ProbeFailure.Definitive) ? ProbeFailure.Definitive : ProbeFailure.Transient;

    /// <summary>
    /// Checks one channel. Source channels: the source URL with the source's credentials. Catalog/custom channels:
    /// primary URL first, then the fallbacks. The caller applies the timeout via <paramref name="ct"/>.
    /// </summary>
    /// <param name="c">Channel.</param>
    /// <param name="maxHeight">Max height for HLS variant selection.</param>
    /// <param name="ct">Cancellation (carries the timeout).</param>
    /// <returns>Result; failures of source channels may carry <see cref="ProbeFailure.Auth"/>.</returns>
    public async Task<ChannelCheckResult> ProbeChannelAsync(EffectiveChannel c, int maxHeight, CancellationToken ct)
    {
        if (c.IsSource)
        {
            var sr = await _sources.ProbeAsync(c, maxHeight, ct).ConfigureAwait(false);
            return new ChannelCheckResult(sr.Ok, false, sr.Detail, string.Empty, sr.Ok ? ProbeFailure.None : sr.Failure);
        }

        var order = new List<string>();
        if (!string.IsNullOrEmpty(c.PrimaryUrl))
        {
            order.Add(c.PrimaryUrl);
        }

        order.AddRange(c.Urls.Where(u => !string.Equals(u, c.PrimaryUrl, StringComparison.OrdinalIgnoreCase)));
        string? firstError = null;
        var failures = new List<ProbeFailure>();
        foreach (var u in order)
        {
            var r = await ProbeStreamAsync(OpenPlain, u, maxHeight, ct).ConfigureAwait(false);
            if (r.Ok)
            {
                return string.Equals(u, c.PrimaryUrl, StringComparison.OrdinalIgnoreCase)
                    ? new ChannelCheckResult(true, false, r.Detail, u, ProbeFailure.None)
                    : new ChannelCheckResult(true, true, "primary / Haupt-URL: " + firstError + "; fallback active / Ersatz aktiv", u, ProbeFailure.None);
            }

            firstError ??= r.Detail;
            failures.Add(r.Failure);
            if (ct.IsCancellationRequested)
            {
                failures.Add(ProbeFailure.Transient);
                break;
            }
        }

        return new ChannelCheckResult(false, false, firstError ?? "no URL / keine URL", string.Empty, CombineUrlFailures(failures));
    }

    /// <summary>Loads an image (max 5 MB) and detects its type from the signature.</summary>
    /// <param name="uri">Image URL.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Data + type or null.</returns>
    public async Task<(byte[] Data, string ContentType)?> GetImageAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd(BrowserUa);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentLength > 5_000_000)
            {
                return null;
            }

            var data = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            string? type = data.Length switch
            {
                > 3 when data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF => "image/jpeg",
                > 8 when data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 => "image/png",
                > 12 when data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46 && data[8] == 0x57 && data[9] == 0x45 => "image/webp",
                _ => null
            };
            return type is null || data.Length > 5_000_000 ? null : (data, type);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>Snapshot of what tuner/guide list (ids + first URL).</summary>
    /// <returns>Snapshot.</returns>
    public string ListingSnapshot()
        => string.Join('|', _channels.GetPlaylistChannels(true).Select(c => c.Id + "=" + c.Number.ToString(CultureInfo.InvariantCulture) + "=" + (c.Urls.Count > 0 ? c.Urls[0] : string.Empty)));

    private async Task<HttpResponseMessage> OpenPlain(string url, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(BrowserUa);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        return await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadUpToAsync(Stream s, int max, CancellationToken ct)
    {
        var buf = new byte[max];
        var read = 0;
        while (read < max)
        {
            var n = await s.ReadAsync(buf.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        return buf[..read];
    }

    private async Task<(string? Body, Uri FinalUri)> FetchTextAsync(string url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        using var resp = await OpenPlain(url, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        return (body, resp.RequestMessage?.RequestUri ?? new Uri(url));
    }
}

using System.Net.Mime;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.PublicTv.Configuration;
using Jellyfin.Plugin.PublicTv.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PublicTv.Api;

/// <summary>
/// Endpoints: M3U, XMLTV, stream playlists and source proxy (anonymous; source channels only with the access key)
/// and administration (administrators only).
/// </summary>
[ApiController]
[Route("PublicTv")]
public class PublicTvController : ControllerBase
{
    private static readonly HashSet<string> SegmentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ts", "m4s", "mp4", "m4a", "m4v", "aac", "ac3", "ec3", "mp3", "vtt", "webvtt", "m3u8", "key", "bin", "cmfv", "cmfa"
    };

    private readonly ChannelService _channels;
    private readonly StreamService _streams;
    private readonly EpgService _epg;
    private readonly RegistrationService _registration;
    private readonly SourceService _sources;
    private readonly SecretProtector _protector;
    private readonly ChannelHealthService _health;
    private readonly SourceCache _sourceCache;
    private readonly ILogger<PublicTvController> _logger;

    public PublicTvController(ChannelService channels, StreamService streams, EpgService epg, RegistrationService registration, SourceService sources, SecretProtector protector, ChannelHealthService health, SourceCache sourceCache, ILogger<PublicTvController> logger)
    {
        _sourceCache = sourceCache;
        _health = health;
        _channels = channels;
        _streams = streams;
        _epg = epg;
        _registration = registration;
        _sources = sources;
        _protector = protector;
        _logger = logger;
    }

    /// <summary>M3U playlist for Jellyfin's M3U tuner. Source channels only with a valid key.</summary>
    /// <param name="k">Access key.</param>
    /// <returns>M3U.</returns>
    [HttpGet("playlist.m3u")]
    [AllowAnonymous]
    [Produces("audio/x-mpegurl")]
    public ActionResult GetPlaylist([FromQuery] string? k)
    {
        Response.Headers.CacheControl = "no-store";
        return Content(_channels.BuildM3u(_registration.GetInternalBase(), _channels.IsValidAccessKey(k)), "audio/x-mpegurl", Encoding.UTF8);
    }

    /// <summary>XMLTV guide.</summary>
    /// <param name="k">Access key.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>XML.</returns>
    [HttpGet("guide.xml")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Application.Xml)]
    public async Task<ActionResult> GetGuide([FromQuery] string? k, CancellationToken ct)
    {
        var xml = await _epg.GetXmlTvAsync(_registration.GetInternalBase(), _channels.IsValidAccessKey(k), false, ct).ConfigureAwait(false);
        Response.Headers.CacheControl = "no-store";
        return Content(xml, "application/xml", Encoding.UTF8);
    }

    /// <summary>Reduced HLS playlist of a catalog/custom channel (best quality, main audio, absolute CDN URLs).</summary>
    /// <param name="id">Channel id.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Playlist.</returns>
    [HttpGet("stream/{id}.m3u8")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult> GetStream([FromRoute] string id, CancellationToken ct)
    {
        var text = await _streams.GetPlaylistAsync(id, ct).ConfigureAwait(false);
        if (text is null)
        {
            if (!ct.IsCancellationRequested)
            {
                _health.RequestPlaybackCheck(id);
            }

            return StatusCode(StatusCodes.Status502BadGateway, "channel not reachable");
        }

        Response.Headers.CacheControl = "no-cache";
        return Content(text, "application/vnd.apple.mpegurl", Encoding.UTF8);
    }

    /// <summary>Programme image with a correct content type (ARD/ZDF image hosts only).</summary>
    /// <param name="url">Image URL.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Image.</returns>
    [HttpGet("image")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> GetImage([FromQuery] string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !EpgService.ImageHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
        {
            return BadRequest();
        }

        var img = await _streams.GetImageAsync(uri, ct).ConfigureAwait(false);
        if (img is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=86400";
        return File(img.Value.Data, img.Value.ContentType);
    }

    /// <summary>Source channel proxy (credentials stay on the server). Requires the access key.</summary>
    /// <param name="id">Channel id.</param>
    /// <param name="ext">"ts" or "m3u8".</param>
    /// <param name="k">Access key.</param>
    /// <returns>Stream or playlist.</returns>
    [HttpGet("src/{id}.{ext}")]
    [AllowAnonymous]
    public Task<ActionResult> GetSource([FromRoute] string id, [FromRoute] string ext, [FromQuery] string? k)
        => ProxyAsync(id, null, k);

    /// <summary>Segment/sub-playlist proxy for HLS source channels.</summary>
    /// <param name="id">Channel id.</param>
    /// <param name="token">Encrypted upstream URL.</param>
    /// <param name="ext">Extension (for ffmpeg's segment extension check).</param>
    /// <param name="k">Access key.</param>
    /// <returns>Data.</returns>
    [HttpGet("src/{id}/seg/{token}.{ext}")]
    [AllowAnonymous]
    public Task<ActionResult> GetSourceSegment([FromRoute] string id, [FromRoute] string token, [FromRoute] string ext, [FromQuery] string? k)
    {
        var url = _protector.UnprotectToken(token);
        return url.Length == 0 ? Task.FromResult<ActionResult>(NotFound()) : ProxyAsync(id, url, k);
    }

    /// <summary>State for the config page.</summary>
    /// <returns>State.</returns>
    [HttpGet("state")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> GetState() => Ok(BuildState());

    /// <summary>Saves the channel list (order, all fields) and triggers a guide refresh.</summary>
    /// <param name="updates">List.</param>
    /// <param name="rev">Revision the page was loaded with; a mismatch means the list changed meanwhile (409).</param>
    /// <returns>State.</returns>
    [HttpPost("channels")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> SaveChannels([FromBody] List<ChannelUpdate> updates, [FromQuery] long? rev)
    {
        if (updates is null)
        {
            return BadRequest(new { error = "empty list" });
        }

        if (rev is not null && rev != _channels.Revision)
        {
            return Conflict(new { error = "The channel list was changed meanwhile (other window, source refresh or bulk action). Please reload the page; unsaved changes were not saved. / Die Senderliste wurde inzwischen geändert (anderes Fenster, Quellen-Abruf oder Massenaktion). Bitte Seite neu laden; ungespeicherte Änderungen wurden nicht gespeichert." });
        }

        var (error, hidden) = _channels.SaveChannels(updates);
        if (error is not null)
        {
            return BadRequest(new { error });
        }

        var refreshed = QueueRefresh();
        _health.Enqueue(c => c.Status.Length == 0);
        return Ok(new { refreshQueued = refreshed, hiddenDuplicates = hidden, state = BuildState() });
    }

    /// <summary>
    /// Bulk action for many channels in one call (ids from the filter bar's selection): "disable", "enable",
    /// "group", "top", "bottom". Can be undone once via <c>channels/undo</c>.
    /// </summary>
    /// <param name="req">Request.</param>
    /// <returns>State.</returns>
    [HttpPost("channels/bulk")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> Bulk([FromBody] BulkRequest req)
    {
        var ids = req.Ids ?? new List<string>();
        if (ids.Count == 0 || ids.Count > 200_000)
        {
            return BadRequest(new { error = "no channels selected / keine Sender ausgewählt" });
        }

        var action = (req.Action ?? string.Empty).Trim().ToLowerInvariant();
        var (affected, hidden, error) = _channels.Bulk(action, ids, req.Group);
        if (error is not null)
        {
            return BadRequest(new { error });
        }

        if (action == "disable")
        {
            _health.ChannelsDisabled(ids);
        }
        else if (action == "enable")
        {
            var set = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
            _health.Enqueue(c => set.Contains(c.Id) && c.Status.Length == 0);
        }

        var refreshed = affected > 0 && QueueRefresh();
        return Ok(new { affected, hiddenDuplicates = hidden, refreshQueued = refreshed, state = BuildState() });
    }

    /// <summary>Uses a variant as main channel of its duplicate group (position, number, logo and EPG are kept).</summary>
    /// <param name="id">Channel id of the variant.</param>
    /// <returns>State.</returns>
    [HttpPost("channels/{id}/main")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> SetMain([FromRoute] string id)
    {
        var (oldMain, error) = _channels.SetMain(id);
        if (error is not null)
        {
            return BadRequest(new { error });
        }

        if (oldMain is not null)
        {
            _health.ChannelsDisabled([oldMain]);
        }

        _health.Enqueue(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase), urgent: true);
        var refreshed = QueueRefresh();
        return Ok(new { refreshQueued = refreshed, state = BuildState() });
    }

    /// <summary>Undoes the last bulk action.</summary>
    /// <returns>State.</returns>
    [HttpPost("channels/undo")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> UndoBulk()
    {
        var (changed, error) = _channels.UndoBulk();
        if (error is not null)
        {
            return BadRequest(new { error });
        }

        var effective = _channels.GetEffectiveChannels().ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        _health.ChannelsDisabled(changed.Where(id => effective.TryGetValue(id, out var c) && !c.Enabled).ToList());
        var refreshed = QueueRefresh();
        return Ok(new { restored = changed.Count, refreshQueued = refreshed, state = BuildState() });
    }

    /// <summary>Saves a rule: new channels of source refreshes that match it start disabled.</summary>
    /// <param name="rule">Rule (text/regex, source, group, country).</param>
    /// <returns>State.</returns>
    [HttpPost("rules")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> SaveRule([FromBody] FilterRule rule)
    {
        rule.Query = (rule.Query ?? string.Empty).Trim();
        rule.SourceId = rule.SourceId == "own" ? string.Empty : (rule.SourceId ?? string.Empty).Trim();
        rule.Group = (rule.Group ?? string.Empty).Trim();
        rule.Country = (rule.Country ?? string.Empty).Trim().ToUpperInvariant();
        rule.Name ??= string.Empty;
        var error = _channels.SaveRule(rule);
        return error is not null ? BadRequest(new { error }) : Ok(new { state = BuildState() });
    }

    /// <summary>Deletes a rule (channels it disabled stay as they are).</summary>
    /// <param name="id">Rule id.</param>
    /// <returns>State.</returns>
    [HttpPost("rules/{id}/delete")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> DeleteRule([FromRoute] string id)
    {
        _channels.DeleteRule(id);
        return Ok(new { state = BuildState() });
    }

    /// <summary>Small status (check progress, sources) for polling without the channel list.</summary>
    /// <returns>Status.</returns>
    [HttpGet("status")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> GetStatus()
    {
        var cfg = _channels.GetConfig();
        var pending = _health.PendingBySource();
        var effective = _channels.GetEffectiveChannels();
        var deadHidden = effective.Where(c => c.IsSource && c.Enabled && !c.Listed).GroupBy(c => c.SourceId).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return Ok(new
        {
            checking = _health.IsBusy,
            checkPending = pending.Values.Sum(),
            revision = _channels.Revision,
            lastCheck = cfg.LastCheckUtc,
            dead = cfg.Channels.Count(c => c.Status == "defekt"),
            sources = cfg.Sources.Select(s => new { id = s.Id, checkPending = pending.GetValueOrDefault(s.Id), deadHidden = deadHidden.GetValueOrDefault(s.Id) })
        });
    }

    /// <summary>
    /// Saves the user's changes field by field (three-way merge): only fields that someone else changed meanwhile
    /// are refused; background checks and automatic replacements never block saving.
    /// </summary>
    /// <param name="req">Changes.</param>
    /// <returns>State.</returns>
    [HttpPost("channels/merge")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> MergeChannels([FromBody] ChannelMergeRequest req)
    {
        var (applied, conflicts, hidden, error) = _channels.MergeChanges(req);
        if (error is not null)
        {
            return BadRequest(new { error });
        }

        if (req.Changes?.Any(c => string.Equals(c.Field, "enabled", StringComparison.OrdinalIgnoreCase) && c.Value.ValueKind == JsonValueKind.False) == true)
        {
            _health.ChannelsDisabled(req.Changes.Where(c => c.Value.ValueKind == JsonValueKind.False && string.Equals(c.Field, "enabled", StringComparison.OrdinalIgnoreCase)).Select(c => c.Id!).ToList());
        }

        var refreshed = applied > 0 && QueueRefresh();
        _health.Enqueue(c => c.Status.Length == 0);
        return Ok(new { applied, conflicts, hiddenDuplicates = hidden, refreshQueued = refreshed, state = BuildState() });
    }

    /// <summary>Saves further settings.</summary>
    /// <param name="s">Settings.</param>
    /// <returns>State.</returns>
    [HttpPost("settings")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> SaveSettings([FromBody] SettingsUpdate s)
    {
        var oldTitle = _channels.GetConfig().DisplayTitle;
        _channels.Mutate(c =>
        {
            c.DisplayTitle = string.IsNullOrWhiteSpace(s.DisplayTitle) ? "Public TV" : s.DisplayTitle.Trim();
            c.Theme = s.Theme == "gold" ? "gold" : "neutral";
            c.AutoRegister = s.AutoRegister;
            c.AutoHideDead = s.AutoHideDead;
            c.FailThreshold = Math.Clamp(s.FailThreshold, 1, 10);
            c.CheckIntervalHours = Math.Clamp(s.CheckIntervalHours, 1, 168);
            c.CheckParallel = Math.Clamp(s.CheckParallel, 1, 8);
            c.SourceParallel = Math.Clamp(s.SourceParallel, 1, 2);
            c.CheckTimeoutSeconds = Math.Clamp(s.CheckTimeoutSeconds, 5, 120);
            c.UseBestQualityProxy = s.UseBestQualityProxy;
            c.MaxVideoHeight = Math.Clamp(s.MaxVideoHeight, 0, 4320);
            c.EpgDays = Math.Clamp(s.EpgDays, 1, 10);
            c.InternalServerUrl = (s.InternalServerUrl ?? string.Empty).Trim();
        });
        _registration.ApplyCheckInterval(_channels.GetConfig().CheckIntervalHours);
        if (oldTitle != _channels.GetConfig().DisplayTitle && _channels.GetConfig().TunerHostId.Length > 0)
        {
            await _registration.EnsureRegisteredAsync().ConfigureAwait(false);
        }

        var refreshed = QueueRefresh();
        return Ok(new { refreshQueued = refreshed, state = BuildState() });
    }

    /// <summary>Replaces the channel list with the template (sources stay).</summary>
    /// <returns>State.</returns>
    [HttpPost("reset")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> Reset()
    {
        _channels.ResetToDefaults();
        var refreshed = QueueRefresh();
        _health.Enqueue(c => c.Status.Length == 0);
        return Ok(new { refreshQueued = refreshed, state = BuildState() });
    }

    /// <summary>Adds missing template channels (never changes existing ones).</summary>
    /// <returns>State.</returns>
    [HttpPost("template/add-missing")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> AddMissingTemplate()
    {
        var added = _channels.AddMissingTemplateChannels();
        var refreshed = added > 0 && QueueRefresh();
        _health.Enqueue(c => c.Status.Length == 0);
        return Ok(new { added, refreshQueued = refreshed, state = BuildState() });
    }

    /// <summary>
    /// Runs the channel check now (all channels). Waits up to 20 s for the result; larger lists keep running in the
    /// background (the config page polls the state). Dead/recovered channels refresh the guide automatically.
    /// </summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>State.</returns>
    [HttpPost("check")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> Check(CancellationToken ct)
    {
        var run = _health.RunAsync(null, null, CancellationToken.None);
        if (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20), ct)).ConfigureAwait(false) != run)
        {
            _ = run.ContinueWith(t => _logger.LogWarning("Public TV: channel check failed ({Type})", t.Exception?.InnerException?.GetType().Name), TaskContinuationOptions.OnlyOnFaulted);
            return Ok(new { running = true, state = BuildState() });
        }

        var r = await run.ConfigureAwait(false);
        return Ok(new { running = false, ok = r.Ok, fallback = r.Fallback, warning = r.Warning, dead = r.Dead, state = BuildState() });
    }

    /// <summary>Reloads guide data and refreshes Jellyfin's guide.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>State.</returns>
    [HttpPost("refresh")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> Refresh(CancellationToken ct)
    {
        await _epg.RefreshAsync(true, ct).ConfigureAwait(false);
        var refreshed = await _registration.InvalidateAndRefreshGuideAsync().ConfigureAwait(false);
        return Ok(new { refreshQueued = refreshed, state = BuildState() });
    }

    /// <summary>Registers tuner + guide provider in Jellyfin.</summary>
    /// <returns>State.</returns>
    [HttpPost("register")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> Register()
    {
        _channels.Mutate(c => c.AutoRegister = true);
        await _registration.EnsureRegisteredAsync().ConfigureAwait(false);
        return Ok(BuildState());
    }

    /// <summary>Removes tuner + guide provider from Jellyfin (rollback).</summary>
    /// <returns>State.</returns>
    [HttpPost("unregister")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> Unregister()
    {
        _registration.Unregister();
        return Ok(BuildState());
    }

    /// <summary>Creates or updates a source, loads its channels and checks them in the background.</summary>
    /// <param name="u">Source data (credentials are only received, never returned).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>State.</returns>
    [HttpPost("sources")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> SaveSource([FromBody] SourceUpdate u, CancellationToken ct)
    {
        var (error, id) = _sources.Save(u);
        if (error is not null || id is null)
        {
            return BadRequest(new { error = error ?? "error" });
        }

        var (found, added, refreshError) = await _sources.RefreshAsync(id, ct).ConfigureAwait(false);
        var queued = refreshError is null ? _health.CheckSource(id) : 0;

        var refreshed = QueueRefresh();
        return Ok(new { id, found, added, error = refreshError, checkQueued = queued, refreshQueued = refreshed, state = BuildState() });
    }

    /// <summary>
    /// Loads a source without saving (login check, channel list) and returns channel counts per country and group
    /// for the selection dialog. Nothing is registered in Jellyfin.
    /// </summary>
    /// <param name="u">Form data (credentials are only received, never returned).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Summary.</returns>
    [HttpPost("sources/preview")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> PreviewSource([FromBody] SourceUpdate u, CancellationToken ct)
    {
        var (list, error, existing) = await _sources.PreviewAsync(u, ct).ConfigureAwait(false);
        if (error is not null)
        {
            return BadRequest(new { error });
        }

        return Ok(new
        {
            total = list.Count(c => !SeparatorDetector.IsSeparator(c.Name)),
            separators = list.Count(c => SeparatorDetector.IsSeparator(c.Name)),
            countries = SourceSelection.Summarize(list).Select(c => new { code = c.Code, count = c.Count, groups = c.Groups.Select(g => new { name = g.Name, count = g.Count }) }),
            selection = existing is null ? null : new { active = existing.SelectionActive, countries = existing.SelectedCountries, groups = existing.SelectedGroups }
        });
    }

    /// <summary>Reloads a source.</summary>
    /// <param name="id">Source id.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>State.</returns>
    [HttpPost("sources/{id}/refresh")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> RefreshSource([FromRoute] string id, CancellationToken ct)
    {
        var (found, added, error) = await _sources.RefreshAsync(id, ct).ConfigureAwait(false);
        var queued = error is null ? _health.CheckSource(id) : 0;
        var refreshed = QueueRefresh();
        return Ok(new { found, added, error, checkQueued = queued, refreshQueued = refreshed, state = BuildState() });
    }

    /// <summary>Deletes a source and its channels.</summary>
    /// <param name="id">Source id.</param>
    /// <returns>State.</returns>
    [HttpPost("sources/{id}/delete")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> DeleteSource([FromRoute] string id)
    {
        _health.CancelSource(id);
        _sources.Delete(id);
        var refreshed = QueueRefresh();
        return Ok(new { refreshQueued = refreshed, state = BuildState() });
    }

    /// <summary>Exports the channel list as JSON (no credentials; source channels as reference).</summary>
    /// <returns>JSON file.</returns>
    [HttpGet("export.json")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult ExportJson()
    {
        var doc = new { format = "jellyfin-publictv-channels", version = 1, exported = DateTime.UtcNow, channels = _channels.ExportList() };
        var json = JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        return File(Encoding.UTF8.GetBytes(json), "application/json", "publictv-channels.json");
    }

    /// <summary>Exports catalog/custom channels as M3U (source channels are never exported).</summary>
    /// <returns>M3U file.</returns>
    [HttpGet("export.m3u")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult ExportM3u()
        => File(Encoding.UTF8.GetBytes(_channels.ExportM3u()), "audio/x-mpegurl", "publictv-channels.m3u");

    /// <summary>Imports a channel list (JSON from export or M3U).</summary>
    /// <param name="req">Import request.</param>
    /// <returns>State.</returns>
    [HttpPost("import")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> Import([FromBody] ImportRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Content) || req.Content.Length > 20_000_000)
        {
            return BadRequest(new { error = "empty or too large / leer oder zu groß" });
        }

        List<ChannelService.ExportChannel> items;
        try
        {
            var text = req.Content.TrimStart('﻿', ' ', '\r', '\n', '\t');
            if (text.StartsWith('{') || text.StartsWith('['))
            {
                using var doc = JsonDocument.Parse(text);
                var arr = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
                    : doc.RootElement.TryGetProperty("channels", out var ch) ? ch : default;
                if (arr.ValueKind != JsonValueKind.Array)
                {
                    return BadRequest(new { error = "JSON without channels / JSON ohne channels" });
                }

                items = arr.Deserialize<List<ChannelService.ExportChannel>>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
            }
            else if (text.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            {
                items = ChannelService.ParseM3uForImport(text);
            }
            else
            {
                return BadRequest(new { error = "unknown format (JSON or M3U) / unbekanntes Format" });
            }
        }
        catch (JsonException)
        {
            return BadRequest(new { error = "invalid JSON / ungültiges JSON" });
        }

        var (imported, skipped, error) = _channels.Import(items, req.Replace);
        if (error is not null)
        {
            return BadRequest(new { error });
        }

        var refreshed = QueueRefresh();
        _health.Enqueue(c => c.Status.Length == 0);
        return Ok(new { imported, skipped, refreshQueued = refreshed, state = BuildState() });
    }

    private async Task<ActionResult> ProxyAsync(string id, string? upstreamUrl, string? k)
    {
        if (!_channels.IsValidAccessKey(k))
        {
            return Unauthorized();
        }

        var channel = _channels.GetEffectiveChannels().FirstOrDefault(c => c.Id == id && c.IsSource);
        if (channel?.Upstream is null)
        {
            return NotFound();
        }

        if (upstreamUrl is not null && !SourceService.IsSameOrigin(channel, upstreamUrl))
        {
            return BadRequest();
        }

        var ct = HttpContext.RequestAborted;

        // Failed tuner opens (main URL only, not single segments) trigger an immediate check of this channel.
        void PlaybackFailed()
        {
            if (upstreamUrl is null && !ct.IsCancellationRequested)
            {
                _health.RequestPlaybackCheck(id);
            }
        }

        HttpResponseMessage resp;
        try
        {
            resp = await _sources.OpenAsync(channel, upstreamUrl, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("Public TV: source channel {Id} not reachable ({Type})", id, ex.GetType().Name);
            PlaybackFailed();
            return StatusCode(StatusCodes.Status502BadGateway);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                PlaybackFailed();
                return StatusCode((int)resp.StatusCode >= 500 ? StatusCodes.Status502BadGateway : (int)resp.StatusCode);
            }

            _health.TouchStream(channel.SourceId);

            var finalUri = resp.RequestMessage?.RequestUri ?? new Uri(upstreamUrl ?? channel.Upstream.Url);
            var type = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            var looksPlaylist = type.Contains("mpegurl", StringComparison.OrdinalIgnoreCase)
                                || finalUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                                || finalUri.AbsolutePath.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase);
            if (looksPlaylist)
            {
                var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (HlsPlaylist.IsPlaylist(text))
                {
                    var key = _channels.GetConfig().AccessKey;
                    if (HlsPlaylist.IsMaster(text))
                    {
                        text = HlsPlaylist.ReduceMaster(text, finalUri, _channels.GetConfig().MaxVideoHeight);
                    }

                    var baseUrl = _registration.GetInternalBase() + "/PublicTv/src/" + Uri.EscapeDataString(id) + "/seg/";
                    var rewritten = HlsPlaylist.RewriteUris(text, finalUri, abs =>
                    {
                        var ext = Path.GetExtension(new Uri(abs).AbsolutePath).TrimStart('.').ToLowerInvariant();
                        if (!SegmentExtensions.Contains(ext))
                        {
                            ext = abs.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ? "m3u8" : "ts";
                        }

                        return baseUrl + _protector.ProtectToken(abs) + "." + ext + "?k=" + Uri.EscapeDataString(key);
                    });
                    Response.Headers.CacheControl = "no-cache";
                    return Content(rewritten, "application/vnd.apple.mpegurl", Encoding.UTF8);
                }

                PlaybackFailed();
                return StatusCode(StatusCodes.Status502BadGateway);
            }

            // Pass-through (MPEG-TS live stream or HLS segment).
            Response.ContentType = type.Length > 0 ? type : "video/mp2t";
            Response.Headers.CacheControl = "no-cache";
            if (resp.Content.Headers.ContentLength is long len)
            {
                Response.ContentLength = len;
            }

            // While a source streams, its checks pause (providers often allow only one connection).
            using var streaming = _health.BeginStream(channel.SourceId);
            try
            {
                await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await s.CopyToAsync(Response.Body, 81920, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException)
            {
                // Client (Jellyfin/ffmpeg) closed the stream or upstream ended.
            }

            return new EmptyResult();
        }
    }

    /// <summary>Rebuilds guide data in the background, then lets Jellyfin re-read tuner and guide (coalesced).</summary>
    private bool QueueRefresh() => _health.RequestGuideRefresh(force: true);

    private object BuildState()
    {
        var cfg = _channels.GetConfig();
        var entries = cfg.Channels.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var sourceNames = cfg.Sources.ToDictionary(s => s.Id, s => s.Name, StringComparer.Ordinal);
        var tuners = _registration.FindTuners();
        var listings = _registration.FindListings();
        var effective = _channels.GetEffectiveChannels();
        var dupCounts = effective.GroupBy(c => c.DupKey).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var pending = _health.PendingBySource();
        var deadHidden = effective.Where(c => c.IsSource && c.Enabled && !c.Listed).GroupBy(c => c.SourceId).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var takenOver = effective.Where(c => c.IsSource).GroupBy(c => c.SourceId).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return new
        {
            channels = effective.Select(c =>
            {
                var e = entries[c.Id];
                var facts = ChannelService.FactsOf(c, e);
                return new
                {
                    id = c.Id,
                    number = c.Number,
                    fixedNumber = e.Number,
                    name = e.Name,
                    displayName = c.Name,
                    enabled = e.Enabled,
                    listed = c.Listed,
                    builtin = c.Builtin,
                    sourceId = c.SourceId,
                    sourceName = c.IsSource ? sourceNames.GetValueOrDefault(c.SourceId) : null,
                    sourceChannelName = c.Upstream?.Name,
                    sourceGroup = c.Upstream?.Group,
                    url = c.IsSource ? null : e.Url,
                    fallbackUrls = c.IsSource ? null : e.FallbackUrls,
                    logoUrl = e.LogoUrl,
                    logo = c.Logo,
                    epgId = e.EpgId,
                    effectiveEpgId = c.EpgId,
                    epg = c.Epg.ToString(),
                    group = e.Group,
                    category = e.Category,
                    forceShow = e.ForceShow,
                    status = e.Status,
                    statusDetail = e.StatusDetail,
                    failCount = e.FailCount,
                    deadSince = e.DeadSinceUtc,
                    activeUrl = c.IsSource ? null : e.ActiveUrl,
                    lastChecked = e.LastCheckedUtc,
                    dupKey = c.DupKey,
                    dupCount = dupCounts.GetValueOrDefault(c.DupKey),
                    country = facts.Country,
                    groupKey = facts.Group,
                    quality = QualityDetector.Detect(c.Upstream?.Name ?? c.Name).Label,
                    manualMain = e.ManualMain,
                    replacedFrom = e.ReplacedFromId.Length > 0 ? e.ReplacedFromId : null
                };
            }),
            sources = cfg.Sources.Select(s => new
            {
                id = s.Id,
                name = s.Name,
                type = s.Type,
                host = s.DisplayHost,
                hasCredentials = s.ProtectedUser.Length > 0 || s.ProtectedPassword.Length > 0,
                hasEpgUrl = s.ProtectedEpgUrl.Length > 0,
                enabled = s.Enabled,
                newChannelsVisible = s.NewChannelsVisible,
                lastRefresh = s.LastRefreshUtc,
                lastError = s.LastError,
                channelCount = s.ChannelCount,
                checkPending = pending.GetValueOrDefault(s.Id),
                selectionActive = s.SelectionActive,
                separatorCount = s.SeparatorCount,
                takenOver = takenOver.GetValueOrDefault(s.Id),
                deadHidden = deadHidden.GetValueOrDefault(s.Id)
            }),
            settings = new
            {
                displayTitle = cfg.DisplayTitle,
                theme = cfg.Theme,
                autoRegister = cfg.AutoRegister,
                autoHideDead = cfg.AutoHideDead,
                failThreshold = cfg.FailThreshold,
                checkIntervalHours = cfg.CheckIntervalHours,
                checkParallel = cfg.CheckParallel,
                sourceParallel = cfg.SourceParallel,
                checkTimeoutSeconds = cfg.CheckTimeoutSeconds,
                useBestQualityProxy = cfg.UseBestQualityProxy,
                maxVideoHeight = cfg.MaxVideoHeight,
                epgDays = cfg.EpgDays,
                internalServerUrl = cfg.InternalServerUrl
            },
            registration = new
            {
                internalBase = _registration.GetInternalBase(),
                tunerRegistered = tuners.Count > 0,
                listingsRegistered = listings.Count > 0
            },
            // Separator rows of the sources (read-only, status filter "separators").
            separators = cfg.Sources.SelectMany(s => _sourceCache.Get(s.Id).Where(c => SeparatorDetector.IsSeparator(c.Name))
                .Select(c => new { sourceId = s.Id, sourceName = s.Name, name = c.Name, group = c.Group })),
            rules = cfg.Rules.Select(r => new { id = r.Id, name = r.Name, query = r.Query, regex = r.Regex, sourceId = r.SourceId, group = r.Group, country = r.Country }),
            lastBulk = _channels.LastBulk is { } lb ? new { action = lb.Action, count = lb.Count, at = lb.At } : null,
            template = new { version = ChannelCatalog.Version, applied = cfg.CatalogVersion, missing = _channels.MissingTemplateCount() },
            lastCheck = cfg.LastCheckUtc,
            checking = _health.IsBusy,
            checkPending = pending.Values.Sum(),
            revision = _channels.Revision,
            epg = new
            {
                built = _epg.BuiltUtc == DateTime.MinValue ? (DateTime?)null : _epg.BuiltUtc,
                programmes = _epg.ProgrammeCount,
                errors = _epg.LastErrors
            }
        };
    }
}

/// <summary>Settings from the config page.</summary>
public sealed class SettingsUpdate
{
    public string? DisplayTitle { get; set; }

    public string? Theme { get; set; }

    public bool AutoRegister { get; set; } = true;

    public bool AutoHideDead { get; set; } = true;

    public int FailThreshold { get; set; } = 2;

    public int CheckIntervalHours { get; set; } = 24;

    public int CheckParallel { get; set; } = 4;

    public int SourceParallel { get; set; } = 1;

    public int CheckTimeoutSeconds { get; set; } = 20;

    public bool UseBestQualityProxy { get; set; } = true;

    public int MaxVideoHeight { get; set; } = 1080;

    public int EpgDays { get; set; } = 4;

    public string? InternalServerUrl { get; set; }
}

/// <summary>Bulk action request.</summary>
public sealed class BulkRequest
{
    /// <summary>Gets or sets the action: disable, enable, group, top, bottom.</summary>
    public string? Action { get; set; }

    /// <summary>Gets or sets the channel ids.</summary>
    public List<string>? Ids { get; set; }

    /// <summary>Gets or sets the group for "group".</summary>
    public string? Group { get; set; }
}

/// <summary>Import request.</summary>
public sealed class ImportRequest
{
    /// <summary>Gets or sets the file content (JSON export or M3U).</summary>
    public string? Content { get; set; }

    /// <summary>Gets or sets a value indicating whether the list is replaced (else appended).</summary>
    public bool Replace { get; set; }
}

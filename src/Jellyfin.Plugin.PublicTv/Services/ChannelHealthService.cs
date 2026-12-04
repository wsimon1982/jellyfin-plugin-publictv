using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.PublicTv.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PublicTv.Services;

/// <summary>
/// Channel health: queues channel checks (scheduled check, source added/refreshed, failed playback), applies the
/// results (fail counters, dead flags, recovery), saves them in small batches and makes Jellyfin forget dead
/// channels quickly (removes the channel item right away, then a coalesced guide refresh).
/// </summary>
public sealed class ChannelHealthService : IDisposable
{
    /// <summary>Minimum time between two checks of the same channel triggered by playback errors.</summary>
    public static readonly TimeSpan PlaybackCheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>A source counts as streaming until this long after its last proxied request.</summary>
    public static readonly TimeSpan StreamIdle = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan ListingFlushDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PeriodicFlush = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan GuideRefreshGap = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RemovalRetry = TimeSpan.FromSeconds(15);

    private readonly ChannelService _channels;
    private readonly StreamService _streams;
    private readonly EpgService _epg;
    private readonly RegistrationService _registration;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<ChannelHealthService> _logger;
    private readonly CheckQueue _queue;
    private readonly Timer _timer;
    private readonly object _state = new();
    private readonly HashSet<string> _newlyDead = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _removedFromJellyfin = new(StringComparer.OrdinalIgnoreCase);
    private readonly PlaybackDebouncer _playbackDebounce = new(PlaybackCheckInterval);
    private readonly ConcurrentDictionary<string, StreamActivity> _activity = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _variantChecks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _urgent = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;
    private bool _listingChanged;
    private DateTime _firstListingChange = DateTime.MaxValue;
    private DateTime _lastSave = DateTime.UtcNow;
    private DateTime _lastRemovalRetry = DateTime.MinValue;
    private bool _guidePending;
    private bool _guideForced;
    private int _guideRefreshing;
    private DateTime _lastGuideRefresh = DateTime.MinValue;
    private int _ticking;

    public ChannelHealthService(
        ChannelService channels,
        StreamService streams,
        EpgService epg,
        RegistrationService registration,
        ILibraryManager libraryManager,
        ILogger<ChannelHealthService> logger)
    {
        _channels = channels;
        _streams = streams;
        _epg = epg;
        _registration = registration;
        _libraryManager = libraryManager;
        _logger = logger;
        _queue = new CheckQueue(WorkAsync, () => GlobalLimit(_channels.RawConfig), g => GroupLimit(_channels.RawConfig, g), g => g.Length > 0 && IsSourceStreaming(g));
        _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>Gets a value indicating whether checks are queued or running.</summary>
    public bool IsBusy => _queue.Count > 0;

    /// <summary>Gets the maximum number of parallel checks overall (setting "parallel checks", 1–8).</summary>
    /// <param name="cfg">Configuration.</param>
    /// <returns>Limit.</returns>
    public static int GlobalLimit(PluginConfiguration cfg) => Math.Clamp(cfg.CheckParallel, 1, 8);

    /// <summary>Gets the limit for a check group: own channels share the global limit, a source gets 1–2.</summary>
    /// <param name="cfg">Configuration.</param>
    /// <param name="group">Group ("" = own/template channels, else source id).</param>
    /// <returns>Limit.</returns>
    public static int GroupLimit(PluginConfiguration cfg, string group)
        => group.Length == 0 ? GlobalLimit(cfg) : Math.Clamp(cfg.SourceParallel, 1, 2);

    /// <summary>
    /// Applies a check result to a channel entry. Definitive failures (404/410/unknown host, or 401/403 after a
    /// working source login) mark the channel dead at once; other failures need <paramref name="threshold"/>
    /// consecutive failures. Success resets everything (channel is shown again).
    /// </summary>
    /// <param name="e">Entry.</param>
    /// <param name="r">Result (Auth must already be resolved to Definitive or Transient).</param>
    /// <param name="threshold">Consecutive transient failures until dead.</param>
    /// <param name="now">Time (UTC).</param>
    public static void ApplyResult(ChannelEntry e, ChannelCheckResult r, int threshold, DateTime now)
    {
        threshold = Math.Clamp(threshold, 1, 10);
        e.LastCheckedUtc = now;
        e.StatusDetail = r.Detail;
        if (r.Ok)
        {
            e.FailCount = 0;
            e.DeadSinceUtc = null;
            e.Status = r.Fallback ? "ersatz" : "ok";
            e.ActiveUrl = r.Active;
            return;
        }

        e.ActiveUrl = string.Empty;
        e.FailCount = r.Failure == ProbeFailure.Definitive ? Math.Max(e.FailCount + 1, threshold) : e.FailCount + 1;
        if (e.FailCount >= threshold)
        {
            e.DeadSinceUtc ??= now;
            e.Status = "defekt";
        }
        else
        {
            e.Status = "warnung";
        }
    }

    /// <summary>
    /// Resolves a 401/403 of a source channel: definitive only if the source's login works (last refresh without
    /// error) and the source is not streaming right now (a provider connection limit also answers 401/403).
    /// </summary>
    /// <param name="failure">Raw failure.</param>
    /// <param name="sourceLoginOk">Last refresh of the source succeeded.</param>
    /// <param name="sourceStreaming">A channel of the source is being played.</param>
    /// <returns>Definitive or Transient (None stays None).</returns>
    public static ProbeFailure ResolveAuth(ProbeFailure failure, bool sourceLoginOk, bool sourceStreaming)
        => failure != ProbeFailure.Auth ? failure
            : sourceLoginOk && !sourceStreaming ? ProbeFailure.Definitive : ProbeFailure.Transient;

    /// <summary>Gets queued+running checks per source id ("" = own channels).</summary>
    /// <returns>Counts.</returns>
    public Dictionary<string, int> PendingBySource() => _queue.CountByGroup();

    /// <summary>Queues all checkable channels matching a filter.</summary>
    /// <param name="filter">Filter (null = all).</param>
    /// <param name="urgent">Front of the queue.</param>
    /// <returns>Channel id → completion.</returns>
    public Dictionary<string, Task<bool>> Enqueue(Func<EffectiveChannel, bool>? filter, bool urgent = false)
    {
        var result = new Dictionary<string, Task<bool>>(StringComparer.OrdinalIgnoreCase);
        // Disabled channels are not probed (they are not in Jellyfin; providers often limit connections).
        foreach (var c in _channels.GetEffectiveChannels().Where(c => c.Enabled).Where(c => filter is null || filter(c)))
        {
            result[c.Id] = _queue.Enqueue(c.Id, c.SourceId, urgent);
        }

        return result;
    }

    /// <summary>Checks the channels of one source right away (after adding/saving/refreshing it).</summary>
    /// <param name="sourceId">Source id.</param>
    /// <returns>Number of queued channels.</returns>
    public int CheckSource(string sourceId)
    {
        var n = Enqueue(c => c.SourceId == sourceId).Count;
        _logger.LogInformation("Public TV: {Count} channels of source {Id} queued for checking", n, sourceId);
        return n;
    }

    /// <summary>Removes queued checks of a source (source deleted).</summary>
    /// <param name="sourceId">Source id.</param>
    public void CancelSource(string sourceId) => _queue.Cancel((_, g) => g == sourceId);

    /// <summary>
    /// Playback of a channel failed (proxy/stream endpoint could not open it): check this channel right away,
    /// at most once per minute per channel.
    /// </summary>
    /// <param name="channelId">Channel id.</param>
    /// <returns>True if a check was queued.</returns>
    public bool RequestPlaybackCheck(string channelId)
    {
        if (!_playbackDebounce.TryEnter(channelId, DateTime.UtcNow))
        {
            return false;
        }

        var c = _channels.GetEffectiveChannel(channelId);
        if (c is null || !c.Enabled)
        {
            return false;
        }

        _logger.LogInformation("Public TV: playback of {Id} failed, checking the channel now", channelId);
        _urgent[c.Id] = DateTime.UtcNow;
        _queue.Enqueue(c.Id, c.SourceId, urgent: true);
        return true;
    }

    /// <summary>Marks a long-running proxied stream of a source (dispose when it ends).</summary>
    /// <param name="sourceId">Source id.</param>
    /// <returns>Handle.</returns>
    public IDisposable BeginStream(string sourceId)
    {
        var a = _activity.GetOrAdd(sourceId, _ => new StreamActivity());
        Interlocked.Increment(ref a.Open);
        a.Touch();
        return new StreamHandle(a);
    }

    /// <summary>Marks a short proxied request (HLS playlist/segment) of a source.</summary>
    /// <param name="sourceId">Source id.</param>
    public void TouchStream(string sourceId) => _activity.GetOrAdd(sourceId, _ => new StreamActivity()).Touch();

    /// <summary>Gets a value indicating whether a channel of the source is being played through the proxy.</summary>
    /// <param name="sourceId">Source id.</param>
    /// <returns>True while streaming (and <see cref="StreamIdle"/> after the last request).</returns>
    public bool IsSourceStreaming(string sourceId)
        => _activity.TryGetValue(sourceId, out var a)
           && (Volatile.Read(ref a.Open) > 0 || DateTime.UtcNow - new DateTime(Interlocked.Read(ref a.LastTicks), DateTimeKind.Utc) < StreamIdle);

    /// <summary>Checks channels and waits for the results (scheduled task, "check now").</summary>
    /// <param name="filter">Filter (null = all; also sets the time of the last full check).</param>
    /// <param name="progress">Progress.</param>
    /// <param name="ct">Cancellation (removes this run's queued checks).</param>
    /// <returns>(ok, fallback, warning, dead).</returns>
    public async Task<(int Ok, int Fallback, int Warning, int Dead)> RunAsync(Func<EffectiveChannel, bool>? filter, IProgress<double>? progress, CancellationToken ct)
    {
        var jobs = Enqueue(filter);
        if (filter is null)
        {
            // Manually chosen main channels that were replaced automatically: check them, so they can take over again.
            var cfgNow = _channels.GetConfig();
            foreach (var e in cfgNow.Channels.Where(e => e.ManualMain && !e.Enabled).ToList())
            {
                if (_channels.GetEffectiveChannel(e.Id) is { } ch && !jobs.ContainsKey(e.Id))
                {
                    _variantChecks[e.Id] = 1;
                    jobs[e.Id] = _queue.Enqueue(e.Id, ch.SourceId);
                }
            }
        }

        var total = Math.Max(1, jobs.Count);
        var done = 0;
        foreach (var t in jobs.Values)
        {
            _ = t.ContinueWith(_ => progress?.Report(100.0 * Interlocked.Increment(ref done) / total), TaskScheduler.Default);
        }

        try
        {
            await Task.WhenAll(jobs.Values).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var ids = new HashSet<string>(jobs.Keys, StringComparer.OrdinalIgnoreCase);
            _queue.Cancel((id, _) => ids.Contains(id));
            throw;
        }

        Flush(force: true);
        if (filter is null)
        {
            _channels.Update(c => c.LastCheckUtc = DateTime.UtcNow);
            _channels.Save();
            CatchUpDeadMains();
        }

        int ok = 0, fb = 0, warn = 0, dead = 0;
        foreach (var e in _channels.GetConfig().Channels.Where(e => jobs.ContainsKey(e.Id)))
        {
            switch (e.Status)
            {
                case "ok": ok++; break;
                case "ersatz": fb++; break;
                case "warnung": warn++; break;
                case "defekt": dead++; break;
            }
        }

        _logger.LogInformation("Public TV channel check: {Ok} ok, {Fb} fallback, {Warn} warning, {Dead} dead", ok, fb, warn, dead);
        return (ok, fb, warn, dead);
    }

    /// <summary>Requests a (coalesced) guide refresh: plugin guide rebuild + Jellyfin "Refresh Guide".</summary>
    /// <param name="force">
    /// User change: start within a second even if Jellyfin's refresh is running (it restarts with the new lineup).
    /// Otherwise (check results) wait until Jellyfin's refresh is idle and at least 30 s passed since the last one.
    /// </param>
    /// <returns>True if tuner/guide are registered (a refresh will happen).</returns>
    public bool RequestGuideRefresh(bool force = false)
    {
        lock (_state)
        {
            _guidePending = true;
            _guideForced |= force;
        }

        return _channels.RawConfig.TunerHostId.Length > 0;
    }

    /// <summary>
    /// Channels were disabled in bulk: drop their queued checks and remove them from Jellyfin's channel list right
    /// away (in the background; a guide refresh follows separately).
    /// </summary>
    /// <param name="ids">Channel ids.</param>
    public void ChannelsDisabled(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0)
        {
            return;
        }

        var set = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        _queue.Cancel((id, _) => set.Contains(id));
        _ = Task.Run(() =>
        {
            try
            {
                var n = RemoveFromJellyfin(ids);
                _logger.LogInformation("Public TV: {Count} disabled channels removed from Jellyfin's channel list", n);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Public TV: removing disabled channels failed ({Type})", ex.GetType().Name);
            }
        });
    }

    /// <summary>
    /// Catches up the automatic replacement for main channels that are already dead (e.g. died before the
    /// replacement existed): a variant known to work takes over right away, otherwise the variants are checked
    /// (only those not checked since the main channel died; best quality first, low priority).
    /// </summary>
    /// <returns>(replaced groups, queued variant checks).</returns>
    public (int Replaced, int Queued) CatchUpDeadMains()
    {
        var replaced = new List<string>();
        var toCheck = new List<string>();
        _channels.Update(cfg =>
        {
            foreach (var g in _channels.DuplicateGroups(cfg))
            {
                var main = g.FirstOrDefault(c => c.Enabled);
                if (main is null || main.Status != "defekt" || main.ForceShow)
                {
                    continue;
                }

                if (_channels.TryAutoReplace(cfg, g) is { } r)
                {
                    replaced.Add(r.OldMain.Id);
                    continue;
                }

                toCheck.AddRange(g.Where(c => c != main && !c.Enabled && (c.LastCheckedUtc is null || c.LastCheckedUtc < main.DeadSinceUtc))
                    .OrderByDescending(c => QualityDetector.Score(QualityDetector.Detect(_channels.EntryName(c)).Height, cfg.MaxVideoHeight))
                    .Select(c => c.Id));
            }

            return 0;
        });

        replaced.ForEach(OnReplaced);

        // Few checks go to the front (otherwise they would wait behind a running check of thousands of channels);
        // urgent jobs are put in front one by one, so enqueue in reverse to keep "best quality first".
        var urgent = toCheck.Count <= 50;
        foreach (var v in urgent ? Enumerable.Reverse(toCheck) : toCheck)
        {
            if (_channels.GetEffectiveChannel(v) is { } ch)
            {
                _variantChecks[v] = 1;
                _queue.Enqueue(v, ch.SourceId, urgent);
            }
        }

        if (replaced.Count + toCheck.Count > 0)
        {
            _logger.LogInformation("Public TV: dead main channels: {Replaced} replaced, {Queued} variants queued for checking", replaced.Count, toCheck.Count);
        }

        return (replaced.Count, toCheck.Count);
    }

    /// <summary>Queues unchecked channels (e.g. a check interrupted by a server restart).</summary>
    /// <returns>Number of queued channels.</returns>
    public int CheckUnchecked() => Enqueue(c => c.Status.Length == 0).Count;

    /// <inheritdoc />
    public void Dispose()
    {
        _timer.Dispose();
        _queue.Dispose();
        Flush(force: true);
    }

    /// <summary>MD5 as Jellyfin's string.GetMD5() (UTF-16, Guid "N" format).</summary>
    private static string JellyfinMd5(string s) => new Guid(MD5.HashData(Encoding.Unicode.GetBytes(s))).ToString("N");

    private async Task WorkAsync(string id, CancellationToken stop)
    {
        var c = _channels.GetEffectiveChannel(id);
        var variant = _variantChecks.TryRemove(id, out _);
        if (c is null || (!c.Enabled && !variant) || (c.IsSource && c.Upstream is null))
        {
            return;
        }

        var cfg = _channels.RawConfig;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(cfg.CheckTimeoutSeconds, 5, 120)));
        ChannelCheckResult r;
        try
        {
            r = await _streams.ProbeChannelAsync(c, cfg.MaxVideoHeight, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!stop.IsCancellationRequested)
        {
            r = new ChannelCheckResult(false, false, "check error / Prüffehler (" + ex.GetType().Name + ")", string.Empty, ProbeFailure.Transient);
        }

        if (stop.IsCancellationRequested)
        {
            return;
        }

        if (r.Failure == ProbeFailure.Auth)
        {
            var loginOk = cfg.Sources.FirstOrDefault(s => s.Id == c.SourceId) is { } src && src.LastError.Length == 0;
            r = r with { Failure = ResolveAuth(r.Failure, loginOk, IsSourceStreaming(c.SourceId)) };
        }

        Apply(id, r);
    }

    private void Apply(string id, ChannelCheckResult r)
    {
        var now = DateTime.UtcNow;
        List<string>? variants = null;
        (ChannelEntry NewMain, ChannelEntry OldMain)? replaced = null;
        var (found, listingChanged, nowDead) = _channels.Update(cfg =>
        {
            var e = cfg.Channels.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (e is null)
            {
                return (false, false, false);
            }

            var before = ChannelService.NotHiddenAsDead(cfg, e);
            ApplyResult(e, r, cfg.FailThreshold, now);
            var after = ChannelService.NotHiddenAsDead(cfg, e);
            if (e.Enabled && before && !after)
            {
                // Main channel died: check its variants (best quality first) so a working one can take over.
                variants = _channels.GroupOf(cfg, e).Where(c => c != e && !c.Enabled)
                    .OrderByDescending(c => QualityDetector.Score(QualityDetector.Detect(_channels.EntryName(c)).Height, cfg.MaxVideoHeight))
                    .Select(c => c.Id).ToList();
            }
            else if (!e.Enabled)
            {
                replaced = _channels.TryAutoReplace(cfg, e);
            }

            return (true, e.Enabled && before != after, !after);
        });

        if (!found)
        {
            return;
        }

        if (variants is { Count: > 0 })
        {
            var urgent = _urgent.TryRemove(id, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(5);

            // Urgent jobs go to the front one by one: enqueue in reverse so the best variant is still checked first.
            foreach (var v in urgent ? Enumerable.Reverse(variants) : variants)
            {
                var ch = _channels.GetEffectiveChannel(v);
                if (ch is not null)
                {
                    _variantChecks[v] = 1;
                    _queue.Enqueue(v, ch.SourceId, urgent);
                }
            }

            _logger.LogInformation("Public TV: main channel {Id} dead, checking {Count} variants", id, variants.Count);
        }

        if (replaced is { } rep)
        {
            OnReplaced(rep.OldMain.Id);
        }

        lock (_state)
        {
            _dirty = true;
            if (listingChanged)
            {
                _listingChanged = true;
                if (_firstListingChange == DateTime.MaxValue)
                {
                    _firstListingChange = now;
                }

                if (nowDead)
                {
                    _newlyDead.Add(id);
                }
                else
                {
                    _newlyDead.Remove(id);
                }
            }
        }

        if (listingChanged)
        {
            _logger.LogInformation("Public TV: channel {Id} {What} ({Detail})", id, nowDead ? "hidden as dead" : "works again, shown", r.Detail);
        }
    }

    private void OnReplaced(string oldMainId)
    {
        lock (_state)
        {
            _dirty = true;
            _listingChanged = true;
            if (_firstListingChange == DateTime.MaxValue)
            {
                _firstListingChange = DateTime.UtcNow;
            }

            _newlyDead.Add(oldMainId);
        }
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1 || Plugin.Instance is null)
        {
            return;
        }

        try
        {
            Flush(force: false);
            MaybeRefreshGuide();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Public TV: health tick failed ({Type}: {Msg})", ex.GetType().Name, ex.Message);
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    private void Flush(bool force)
    {
        List<string> dead;
        bool listing;
        var now = DateTime.UtcNow;
        lock (_state)
        {
            var due = _dirty && (force
                                 || (_listingChanged && now - _firstListingChange >= ListingFlushDelay)
                                 || now - _lastSave >= PeriodicFlush
                                 || _queue.Count == 0);
            if (!due)
            {
                return;
            }

            dead = _newlyDead.ToList();
            listing = _listingChanged;
            _newlyDead.Clear();
            _dirty = false;
            _listingChanged = false;
            _firstListingChange = DateTime.MaxValue;
            _lastSave = now;
        }

        if (Plugin.Instance is null)
        {
            return;
        }

        _channels.Save();
        if (!listing)
        {
            return;
        }

        if (dead.Count > 0)
        {
            var removed = RemoveFromJellyfin(dead);
            lock (_state)
            {
                foreach (var id in dead)
                {
                    _removedFromJellyfin[id] = DateTime.UtcNow;
                }
            }

            _logger.LogInformation("Public TV: {Dead} dead channels hidden, {Removed} removed from Jellyfin's channel list", dead.Count, removed);
        }

        RequestGuideRefresh();
    }

    private void MaybeRefreshGuide()
    {
        var (running, lastStart) = _registration.GetGuideRefreshState();

        // A guide refresh that started before a channel died still lists it and may create it again: keep removing
        // it until a refresh that started after the removal has finished (that one no longer knows the channel).
        List<string>? again = null;
        lock (_state)
        {
            if (_removedFromJellyfin.Count > 0)
            {
                var now = DateTime.UtcNow;
                foreach (var kv in _removedFromJellyfin.Where(kv => (!running && lastStart > kv.Value) || now - kv.Value > TimeSpan.FromHours(3)).ToList())
                {
                    _removedFromJellyfin.Remove(kv.Key);
                }

                if (_removedFromJellyfin.Count > 0 && now - _lastRemovalRetry >= RemovalRetry)
                {
                    _lastRemovalRetry = now;
                    again = _removedFromJellyfin.Keys.ToList();
                }
            }
        }

        if (again is not null)
        {
            var n = RemoveFromJellyfin(again);
            if (n > 0)
            {
                _logger.LogInformation("Public TV: {Count} dead channels re-created by a running guide refresh removed again", n);
            }
        }

        lock (_state)
        {
            // Check results never interrupt Jellyfin's running guide refresh (large lineups take many minutes);
            // user changes do (as before), but several changes within a second share one refresh.
            if (!_guidePending || Volatile.Read(ref _guideRefreshing) == 1 || _channels.RawConfig.TunerHostId.Length == 0
                || (!_guideForced && (running || DateTime.UtcNow - _lastGuideRefresh < GuideRefreshGap)))
            {
                return;
            }

            _guidePending = false;
            _guideForced = false;
            _lastGuideRefresh = DateTime.UtcNow;
            _guideRefreshing = 1;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _epg.RefreshAsync(true, CancellationToken.None).ConfigureAwait(false);
                await _registration.InvalidateAndRefreshGuideAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Public TV: guide refresh after channel check failed ({Type})", ex.GetType().Name);
            }
            finally
            {
                Volatile.Write(ref _guideRefreshing, 0);
            }
        });
    }

    /// <summary>
    /// Deletes the Jellyfin channel items of dead channels right away (like Jellyfin's own guide cleanup does for
    /// channels that vanished from the tuner), so they disappear from channel list and guide without waiting for
    /// a full guide refresh. Matches the exact item id/external id Jellyfin derives from tuner URL and stream URL;
    /// if that does not match (other Jellyfin version), nothing is deleted and the guide refresh does the work.
    /// </summary>
    private int RemoveFromJellyfin(IReadOnlyCollection<string> ids)
    {
        var tuner = _registration.FindTuners().FirstOrDefault();
        if (tuner is null || string.IsNullOrEmpty(tuner.Url))
        {
            return 0;
        }

        var cfg = _channels.GetConfig();
        var serverBase = _registration.GetInternalBase();
        var prefix = "m3u_" + JellyfinMd5(tuner.Url);
        var removed = 0;
        var all = _channels.GetEffectiveChannels().ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            // Only channels that are (still) not listed: dead and hidden, or disabled.
            if (!all.TryGetValue(id, out var c) || c.Listed)
            {
                continue;
            }

            foreach (var url in ChannelService.StreamUrlsOf(cfg, c, serverBase).Where(u => u.Length > 0))
            {
                var externalId = prefix + JellyfinMd5(url);
                try
                {
                    var itemId = _libraryManager.GetNewItemId(("Emby" + externalId + "4").ToLowerInvariant(), typeof(LiveTvChannel));
                    if (_libraryManager.GetItemById(itemId) is LiveTvChannel item && string.Equals(item.ExternalId, externalId, StringComparison.Ordinal))
                    {
                        _libraryManager.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false }, false);
                        removed++;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Public TV: could not remove channel {Id} from Jellyfin ({Type})", id, ex.GetType().Name);
                }
            }
        }

        return removed;
    }

    private sealed class StreamActivity
    {
        public int Open;
        public long LastTicks;

        public void Touch() => Interlocked.Exchange(ref LastTicks, DateTime.UtcNow.Ticks);
    }

    private sealed class StreamHandle(StreamActivity a) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                a.Touch();
                Interlocked.Decrement(ref a.Open);
            }
        }
    }
}

/// <summary>Allows an action per key at most once per interval (thread-safe).</summary>
public sealed class PlaybackDebouncer
{
    private readonly TimeSpan _interval;
    private readonly ConcurrentDictionary<string, DateTime> _last = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Initializes a new instance of the <see cref="PlaybackDebouncer"/> class.</summary>
    /// <param name="interval">Minimum interval per key.</param>
    public PlaybackDebouncer(TimeSpan interval) => _interval = interval;

    /// <summary>Returns true (and records the time) if the key was not used within the interval.</summary>
    /// <param name="key">Key.</param>
    /// <param name="now">Current time.</param>
    /// <returns>True if allowed.</returns>
    public bool TryEnter(string key, DateTime now)
    {
        while (true)
        {
            if (_last.TryGetValue(key, out var last))
            {
                if (now - last < _interval)
                {
                    return false;
                }

                if (_last.TryUpdate(key, now, last))
                {
                    return true;
                }
            }
            else if (_last.TryAdd(key, now))
            {
                if (_last.Count > 10_000)
                {
                    foreach (var kv in _last.Where(kv => now - kv.Value >= _interval).ToList())
                    {
                        _last.TryRemove(kv.Key, out _);
                    }
                }

                return true;
            }
        }
    }
}

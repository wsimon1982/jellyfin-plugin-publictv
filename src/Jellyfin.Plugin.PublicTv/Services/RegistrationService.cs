using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PublicTv.Services;

/// <summary>Registers tuner (M3U) and guide provider (XMLTV) in Jellyfin and triggers guide refreshes.</summary>
public class RegistrationService
{
    /// <summary>Path of the M3U.</summary>
    public const string PlaylistPath = "/PublicTv/playlist.m3u";

    /// <summary>Path of the XMLTV.</summary>
    public const string GuidePath = "/PublicTv/guide.xml";

    private readonly ITunerHostManager _tunerHostManager;
    private readonly IListingsManager _listingsManager;
    private readonly IConfigurationManager _configurationManager;
    private readonly IServerApplicationHost _appHost;
    private readonly ITaskManager _taskManager;
    private readonly ChannelService _channels;
    private readonly ILogger<RegistrationService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public RegistrationService(
        ITunerHostManager tunerHostManager,
        IListingsManager listingsManager,
        IConfigurationManager configurationManager,
        IServerApplicationHost appHost,
        ITaskManager taskManager,
        ChannelService channels,
        ILogger<RegistrationService> logger)
    {
        _tunerHostManager = tunerHostManager;
        _listingsManager = listingsManager;
        _configurationManager = configurationManager;
        _appHost = appHost;
        _taskManager = taskManager;
        _channels = channels;
        _logger = logger;
    }

    /// <summary>Gets the server-internal base URL used by Jellyfin to fetch M3U/XMLTV/streams.</summary>
    /// <returns>Base URL without trailing slash.</returns>
    public string GetInternalBase()
    {
        var cfg = _channels.GetConfig();
        if (!string.IsNullOrWhiteSpace(cfg.InternalServerUrl))
        {
            return cfg.InternalServerUrl.Trim().TrimEnd('/');
        }

        var baseUrl = _configurationManager.GetNetworkConfiguration().BaseUrl?.Trim().Trim('/') ?? string.Empty;
        return "http://127.0.0.1:" + _appHost.HttpPort + (baseUrl.Length > 0 ? "/" + baseUrl : string.Empty);
    }

    /// <summary>Gets the Jellyfin live tv options.</summary>
    /// <returns>Options.</returns>
    public LiveTvOptions GetLiveTvOptions() => (LiveTvOptions)_configurationManager.GetConfiguration("livetv");

    /// <summary>Finds our tuner hosts (by stored id or URL).</summary>
    /// <returns>Tuner hosts.</returns>
    public List<TunerHostInfo> FindTuners()
    {
        var id = _channels.GetConfig().TunerHostId;
        return GetLiveTvOptions().TunerHosts
            .Where(t => (id.Length > 0 && string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase))
                        || (t.Url ?? string.Empty).Contains(PlaylistPath, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>Finds our listings providers.</summary>
    /// <returns>Providers.</returns>
    public List<ListingsProviderInfo> FindListings()
    {
        var id = _channels.GetConfig().ListingsProviderId;
        return GetLiveTvOptions().ListingProviders
            .Where(l => (id.Length > 0 && string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase))
                        || (l.Path ?? string.Empty).Contains(GuidePath, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>Ensures exactly one tuner and one guide provider are registered.</summary>
    /// <returns>Task.</returns>
    public async Task EnsureRegisteredAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var baseUrl = GetInternalBase();
            var cfg = _channels.GetConfig();
            var title = string.IsNullOrWhiteSpace(cfg.DisplayTitle) ? "Public TV" : cfg.DisplayTitle.Trim();
            // The access key unlocks source channels in the playlist (only Jellyfin itself knows this URL).
            var m3uUrl = baseUrl + PlaylistPath + "?k=" + Uri.EscapeDataString(cfg.AccessKey);
            var xmlUrl = baseUrl + GuidePath + "?k=" + Uri.EscapeDataString(cfg.AccessKey);

            var tuners = FindTuners();
            TunerHostInfo tuner;
            if (tuners.Count == 0)
            {
                tuner = new TunerHostInfo
                {
                    Type = "m3u",
                    Url = m3uUrl,
                    FriendlyName = title,
                    TunerCount = 0,
                    AllowHWTranscoding = true,
                    AllowStreamSharing = true,
                    AllowFmp4TranscodingContainer = false,
                    EnableStreamLooping = false,
                    IgnoreDts = true,
                    ReadAtNativeFramerate = false,
                    ImportFavoritesOnly = false,
                    Source = "Public TV plugin"
                };
                tuner = await _tunerHostManager.SaveTunerHost(tuner, true).ConfigureAwait(false);
                _logger.LogInformation("Public TV: tuner registered ({Id})", tuner.Id);
            }
            else
            {
                tuner = tuners[0];
                foreach (var dup in tuners.Skip(1))
                {
                    _tunerHostManager.DeleteTunerHost(dup.Id);
                    _logger.LogWarning("Public TV: duplicate tuner {Id} removed", dup.Id);
                }

                if (!string.Equals(tuner.Url, m3uUrl, StringComparison.Ordinal) || !string.Equals(tuner.FriendlyName, title, StringComparison.Ordinal))
                {
                    tuner.Url = m3uUrl;
                    tuner.FriendlyName = title;
                    tuner = await _tunerHostManager.SaveTunerHost(tuner, true).ConfigureAwait(false);
                }
            }

            var listings = FindListings();
            ListingsProviderInfo provider;
            if (listings.Count == 0)
            {
                provider = new ListingsProviderInfo
                {
                    Type = "xmltv",
                    Path = xmlUrl,
                    EnableAllTuners = false,
                    EnabledTuners = [tuner.Id],
                    Country = "DE",
                    PreferredLanguage = "de",
                    NewsCategories = ["Nachrichten"],
                    KidsCategories = ["Kinder"],
                    SportsCategories = ["Sport"],
                    MovieCategories = ["Spielfilm"]
                };
                provider = await _listingsManager.SaveListingProvider(provider, false, false).ConfigureAwait(false);
                _logger.LogInformation("Public TV: guide provider registered ({Id})", provider.Id);
            }
            else
            {
                provider = listings[0];
                foreach (var dup in listings.Skip(1))
                {
                    _listingsManager.DeleteListingsProvider(dup.Id);
                    _logger.LogWarning("Public TV: duplicate guide provider {Id} removed", dup.Id);
                }

                if (!string.Equals(provider.Path, xmlUrl, StringComparison.Ordinal)
                    || provider.EnableAllTuners
                    || provider.EnabledTuners is null
                    || !provider.EnabledTuners.Contains(tuner.Id, StringComparer.OrdinalIgnoreCase))
                {
                    provider.Path = xmlUrl;
                    provider.EnableAllTuners = false;
                    provider.EnabledTuners = [tuner.Id];
                    provider = await _listingsManager.SaveListingProvider(provider, false, false).ConfigureAwait(false);
                }
            }

            var tunerId = tuner.Id;
            var providerId = provider.Id;
            _channels.Mutate(c =>
            {
                c.TunerHostId = tunerId;
                c.ListingsProviderId = providerId;
            });
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Removes the plugin's tuner and guide provider from Jellyfin.</summary>
    public void Unregister()
    {
        foreach (var l in FindListings())
        {
            _listingsManager.DeleteListingsProvider(l.Id);
        }

        foreach (var t in FindTuners())
        {
            _tunerHostManager.DeleteTunerHost(t.Id);
        }

        _channels.Mutate(c =>
        {
            c.TunerHostId = string.Empty;
            c.ListingsProviderId = string.Empty;
            c.AutoRegister = false;
        });
        _logger.LogInformation("Public TV: tuner and guide provider removed, auto registration disabled");
    }

    /// <summary>Builds the trigger for the channel check (24 h = daily at 05:15, else interval).</summary>
    /// <param name="hours">Interval in hours.</param>
    /// <returns>Trigger.</returns>
    public static TaskTriggerInfo CheckTrigger(int hours)
        => hours == 24
            ? new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = new TimeSpan(5, 15, 0).Ticks }
            : new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(Math.Clamp(hours, 1, 168)).Ticks };

    /// <summary>Applies the configured check interval to the scheduled task.</summary>
    /// <param name="hours">Interval in hours.</param>
    public void ApplyCheckInterval(int hours)
    {
        var worker = _taskManager.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == ScheduledTasks.ChannelCheckTask.TaskKey);
        if (worker is not null)
        {
            worker.Triggers = [CheckTrigger(hours)];
        }
    }

    /// <summary>
    /// Invalidates Jellyfin's cached copy of our XMLTV (re-saving the provider does exactly that) and queues
    /// "Refresh Guide". Falls back to a plain refresh if the provider is not registered.
    /// </summary>
    /// <returns>True if a refresh was queued.</returns>
    public async Task<bool> InvalidateAndRefreshGuideAsync()
    {
        if (_channels.GetConfig().TunerHostId.Length == 0)
        {
            return false;
        }

        var provider = FindListings().FirstOrDefault();
        if (provider is null)
        {
            return QueueGuideRefresh();
        }

        await _listingsManager.SaveListingProvider(provider, false, false).ConfigureAwait(false);
        return true;
    }

    /// <summary>Gets the state of Jellyfin's "Refresh Guide" task.</summary>
    /// <returns>(running, start of the last finished run in UTC).</returns>
    public (bool Running, DateTime? LastStartUtc) GetGuideRefreshState()
    {
        var worker = _taskManager.ScheduledTasks.FirstOrDefault(t => string.Equals(t.ScheduledTask.Key, "RefreshGuide", StringComparison.Ordinal));
        return worker is null ? (false, null) : (worker.State != TaskState.Idle, worker.LastExecutionResult?.StartTimeUtc);
    }

    /// <summary>Queues Jellyfin's "Refresh Guide" task.</summary>
    /// <returns>True wenn gefunden.</returns>
    public bool QueueGuideRefresh()
    {
        var worker = _taskManager.ScheduledTasks.FirstOrDefault(t => string.Equals(t.ScheduledTask.Key, "RefreshGuide", StringComparison.Ordinal));
        if (worker is null)
        {
            return false;
        }

        if (worker.State == TaskState.Running)
        {
            _taskManager.Cancel(worker);
        }

        _taskManager.QueueScheduledTask(worker.ScheduledTask, new TaskOptions());
        return true;
    }
}

using Jellyfin.Plugin.PublicTv.Services;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.PublicTv.ScheduledTasks;

/// <summary>
/// Channel check: refreshes sources, probes every channel (HLS down to a segment / MPEG-TS bytes) through the
/// shared check queue, hides dead channels automatically (404/410/unknown host at once, other errors after N
/// consecutive failures) and shows them again when they recover. Triggers a guide refresh when the listing changed.
/// </summary>
public class ChannelCheckTask : IScheduledTask
{
    /// <summary>Task key.</summary>
    public const string TaskKey = "PublicTvChannelCheck";

    private readonly StreamService _streams;
    private readonly SourceService _sources;
    private readonly ChannelHealthService _health;
    private readonly ChannelService _channels;
    private readonly EpgService _epg;
    private readonly IServerConfigurationManager _serverConfig;

    public ChannelCheckTask(StreamService streams, SourceService sources, ChannelHealthService health, ChannelService channels, EpgService epg, IServerConfigurationManager serverConfig)
    {
        _epg = epg;
        _streams = streams;
        _sources = sources;
        _health = health;
        _channels = channels;
        _serverConfig = serverConfig;
    }

    private bool German => (_serverConfig.Configuration.UICulture ?? string.Empty).StartsWith("de", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public string Name => German ? "Senderprüfung" : "Channel check";

    /// <inheritdoc />
    public string Key => TaskKey;

    /// <inheritdoc />
    public string Description => German
        ? "Prüft alle Sender (Stream liefert Daten), blendet tote Sender automatisch aus und wieder ein, aktiviert Ersatz-URLs."
        : "Checks all channels (stream delivers data), hides dead channels automatically and shows them again, activates fallback URLs.";

    /// <inheritdoc />
    public string Category => string.IsNullOrWhiteSpace(_channels.GetConfig().DisplayTitle) ? "Public TV" : _channels.GetConfig().DisplayTitle;

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var before = _streams.ListingSnapshot();
        await _sources.RefreshAllAsync(cancellationToken).ConfigureAwait(false);
        await _epg.RefreshAsync(true, cancellationToken).ConfigureAwait(false);
        progress.Report(5);
        await _health.RunAsync(null, new Progress<double>(p => progress.Report(5 + (p * 0.95))), cancellationToken).ConfigureAwait(false);

        // Dead/recovered channels already trigger a refresh; this covers channels added by the source refresh.
        if (!string.Equals(before, _streams.ListingSnapshot(), StringComparison.Ordinal))
        {
            _health.RequestGuideRefresh();
        }
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [RegistrationService.CheckTrigger(24)];
}

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PublicTv.Services;

/// <summary>After server start: loads sources, warms the guide cache, registers tuner + guide (if enabled) and checks unchecked channels.</summary>
public class StartupService : IHostedService
{
    private readonly IHostApplicationLifetime _lifetime;
    private readonly RegistrationService _registration;
    private readonly ChannelService _channels;
    private readonly EpgService _epg;
    private readonly SourceService _sources;
    private readonly ChannelHealthService _health;
    private readonly ILogger<StartupService> _logger;
    private CancellationTokenRegistration _reg;

    public StartupService(IHostApplicationLifetime lifetime, RegistrationService registration, ChannelService channels, EpgService epg, SourceService sources, ChannelHealthService health, ILogger<StartupService> logger)
    {
        _health = health;
        _sources = sources;
        _lifetime = lifetime;
        _registration = registration;
        _channels = channels;
        _epg = epg;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _reg = _lifetime.ApplicationStarted.Register(() => _ = Task.Run(RunAsync));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _reg.Dispose();
        return Task.CompletedTask;
    }

    private async Task RunAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), _lifetime.ApplicationStopping).ConfigureAwait(false);
            await _sources.RefreshAllAsync(_lifetime.ApplicationStopping).ConfigureAwait(false);
            await _epg.RefreshAsync(false, _lifetime.ApplicationStopping).ConfigureAwait(false);
            if (_channels.GetConfig().AutoRegister)
            {
                await _registration.EnsureRegisteredAsync().ConfigureAwait(false);
            }

            // Channels that were never checked (e.g. a check interrupted by a restart) are checked in the background.
            await Task.Delay(TimeSpan.FromSeconds(30), _lifetime.ApplicationStopping).ConfigureAwait(false);
            var n = _health.CheckUnchecked();
            if (n > 0)
            {
                _logger.LogInformation("Public TV: {Count} unchecked channels queued for checking", n);
            }

            _health.CatchUpDeadMains();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Public TV: startup registration failed");
        }
    }
}

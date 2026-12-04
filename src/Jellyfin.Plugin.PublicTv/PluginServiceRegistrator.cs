using Jellyfin.Plugin.PublicTv.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PublicTv;

/// <summary>Registers the plugin services.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient(StreamService.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(60));
        serviceCollection.AddSingleton<SecretProtector>();
        serviceCollection.AddSingleton<SourceCache>();
        serviceCollection.AddSingleton<ChannelService>();
        serviceCollection.AddSingleton<SourceService>();
        serviceCollection.AddSingleton<StreamService>();
        serviceCollection.AddSingleton<ChannelHealthService>();
        serviceCollection.AddSingleton<EpgService>();
        serviceCollection.AddSingleton<RegistrationService>();
        serviceCollection.AddHostedService<StartupService>();
    }
}

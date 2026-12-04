using Jellyfin.Plugin.PublicTv.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.PublicTv;

/// <summary>
/// Public TV: free-to-air public broadcasters (template: German ARD/ZDF channels) plus user-defined sources
/// as an M3U tuner with XMLTV guide, sortable channel list and automatic dead-channel handling.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>Fixed plugin id.</summary>
    public static readonly Guid PluginGuid = new("b7927131-0e61-4a89-b276-89c2757b21dd");

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>Gets the current plugin instance.</summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "Public TV";

    /// <inheritdoc />
    public override Guid Id => PluginGuid;

    /// <inheritdoc />
    public override string Description => "Free-to-air public TV channels and your own sources (M3U, Xtream Codes API, TVHeadend) with guide, sorting and channel check.";

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        var title = Configuration?.DisplayTitle;
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = string.IsNullOrWhiteSpace(title) ? Name : title,
                EmbeddedResourcePath = GetType().Namespace + ".Web.configPage.html",
                EnableInMainMenu = true,
                MenuIcon = "live_tv"
            }
        ];
    }
}

using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.PublicTv.Configuration;

/// <summary>
/// Plugin settings (stored as XML in config/plugins/configurations).
/// The order of <see cref="Channels"/> defines the channel numbers (visible channel #1 = number 1).
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the display title (menu, tuner name, M3U group). Purely cosmetic.</summary>
    public string DisplayTitle { get; set; } = "Public TV";

    /// <summary>Gets or sets the config page theme: "neutral" or "gold" (black/gold).</summary>
    public string Theme { get; set; } = "neutral";

    /// <summary>Gets or sets the ordered channel list (unique id per channel).</summary>
    public List<ChannelEntry> Channels { get; set; } = new();

    /// <summary>Gets or sets the user-defined sources (M3U, Xtream Codes API, TVHeadend).</summary>
    public List<SourceEntry> Sources { get; set; } = new();

    /// <summary>Gets or sets the template (catalog) version that was applied last. Plugin updates never apply it automatically.</summary>
    public int CatalogVersion { get; set; }

    /// <summary>Gets or sets the configuration schema version (for migrations).</summary>
    public int ConfigVersion { get; set; }

    /// <summary>Gets or sets a value indicating whether the template was applied once (first start).</summary>
    public bool Initialized { get; set; }

    /// <summary>Gets or sets a random key protecting the source proxy endpoints (generated automatically).</summary>
    public string AccessKey { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether tuner + guide are registered in Jellyfin automatically.</summary>
    public bool AutoRegister { get; set; } = true;

    /// <summary>Gets or sets the id of the Jellyfin tuner host created by this plugin.</summary>
    public string TunerHostId { get; set; } = string.Empty;

    /// <summary>Gets or sets the id of the Jellyfin listings provider created by this plugin.</summary>
    public string ListingsProviderId { get; set; } = string.Empty;

    /// <summary>Gets or sets an optional server-internal base URL (empty = http://127.0.0.1:port/baseurl).</summary>
    public string InternalServerUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the plugin serves a reduced master playlist (best variant, main audio only).</summary>
    public bool UseBestQualityProxy { get; set; } = true;

    /// <summary>Gets or sets the maximum video height selected from a master playlist.</summary>
    public int MaxVideoHeight { get; set; } = 1080;

    /// <summary>Gets or sets the number of days ahead fetched for the guide.</summary>
    public int EpgDays { get; set; } = 4;

    /// <summary>Gets or sets a value indicating whether dead channels are hidden automatically from tuner and guide.</summary>
    public bool AutoHideDead { get; set; } = true;

    /// <summary>Gets or sets the number of consecutive failed checks after which a channel counts as dead.</summary>
    public int FailThreshold { get; set; } = 2;

    /// <summary>Gets or sets the check interval in hours (24 = daily at 05:15).</summary>
    public int CheckIntervalHours { get; set; } = 24;

    /// <summary>Gets or sets the number of parallel checks overall (1–8).</summary>
    public int CheckParallel { get; set; } = 4;

    /// <summary>Gets or sets the number of parallel checks per source (1–2; providers often limit connections).</summary>
    public int SourceParallel { get; set; } = 1;

    /// <summary>Gets or sets the timeout per channel check in seconds.</summary>
    public int CheckTimeoutSeconds { get; set; } = 20;

    /// <summary>Gets or sets the time of the last stream check (UTC).</summary>
    public DateTime? LastCheckUtc { get; set; }

    /// <summary>Gets or sets saved rules: new source channels matching a rule start disabled (e.g. "country UK").</summary>
    public List<FilterRule> Rules { get; set; } = new();
}

/// <summary>A saved filter rule; applied to channels that a source refresh adds.</summary>
public class FilterRule
{
    /// <summary>Gets or sets the rule id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the text (substring, case-insensitive) or regular expression.</summary>
    public string Query { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether <see cref="Query"/> is a regular expression.</summary>
    public bool Regex { get; set; }

    /// <summary>Gets or sets the sources ("" = all; several separated by line breaks, first line "!" = all except).</summary>
    public string SourceId { get; set; } = string.Empty;

    /// <summary>Gets or sets the groups ("" = any; same list format as <see cref="SourceId"/>).</summary>
    public string Group { get; set; } = string.Empty;

    /// <summary>Gets or sets the country codes ("" = any; same list format, "-" = no country).</summary>
    public string Country { get; set; } = string.Empty;

    /// <summary>Gets or sets the action; currently only "disable".</summary>
    public string Action { get; set; } = "disable";
}

/// <summary>
/// A channel. Every field is user-owned: template channels are copied into the configuration on first start
/// and are never changed by plugin updates. Source channels take URL (and defaults for name/logo/EPG) from the
/// encrypted source cache; fields set here override them.
/// </summary>
public class ChannelEntry
{
    /// <summary>Gets or sets the unique channel id ("daserste", "custom-...", "src-...").</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the channel is visible in Jellyfin.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether the channel was created from the template (informational only).</summary>
    public bool Builtin { get; set; }

    /// <summary>Gets or sets a fixed channel number (0 = automatic, follows the list position).</summary>
    public int Number { get; set; }

    /// <summary>Gets or sets the EPG id: "ard:&lt;id&gt;", "zdf:&lt;service&gt;", "src:&lt;sourceId&gt;:&lt;xmltv id&gt;" or empty.</summary>
    public string EpgId { get; set; } = string.Empty;

    /// <summary>Gets or sets the M3U group (empty = display title).</summary>
    public string Group { get; set; } = string.Empty;

    /// <summary>Gets or sets the guide category for all programmes (e.g. "Kinder", "Nachrichten"; empty = none).</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>Gets or sets the id of the source this channel belongs to (empty = catalog/custom).</summary>
    public string SourceId { get; set; } = string.Empty;

    /// <summary>Gets or sets the key of the channel inside its source (tvg-id, stream id or name; never a URL).</summary>
    public string SourceKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the stream URL (not used for source channels).</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the logo URL (source channels: empty = logo from source).</summary>
    public string LogoUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets additional fallback URLs.</summary>
    public List<string> FallbackUrls { get; set; } = new();

    /// <summary>Gets or sets a value indicating whether the channel stays listed even when it is dead.</summary>
    public bool ForceShow { get; set; }

    /// <summary>Gets or sets the number of consecutive failed checks.</summary>
    public int FailCount { get; set; }

    /// <summary>Gets or sets the time since the channel is dead (UTC).</summary>
    public DateTime? DeadSinceUtc { get; set; }

    /// <summary>Gets or sets the last check status: "ok", "ersatz" (fallback active), "warnung" (failed once), "defekt" (dead) or "" (unchecked).</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Gets or sets a short detail text of the last check.</summary>
    public string StatusDetail { get; set; } = string.Empty;

    /// <summary>Gets or sets the URL that worked at the last check (catalog/custom channels only).</summary>
    public string ActiveUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the time of the last check (UTC).</summary>
    public DateTime? LastCheckedUtc { get; set; }

    /// <summary>Gets or sets a value indicating whether the user chose this channel as main channel of its duplicate group
    /// (it takes over again automatically when it works again after an automatic replacement).</summary>
    public bool ManualMain { get; set; }

    /// <summary>Gets or sets the id of the dead main channel this one replaced automatically (empty = none).</summary>
    public string ReplacedFromId { get; set; } = string.Empty;
}

/// <summary>A user-defined source. URL, user name, password and EPG URL are stored encrypted only.</summary>
public class SourceEntry
{
    /// <summary>Gets or sets the source id (8 hex chars).</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the type: "m3u", "xtream" or "tvheadend".</summary>
    public string Type { get; set; } = "m3u";

    /// <summary>Gets or sets the encrypted server / playlist URL.</summary>
    public string ProtectedUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the encrypted user name.</summary>
    public string ProtectedUser { get; set; } = string.Empty;

    /// <summary>Gets or sets the encrypted password.</summary>
    public string ProtectedPassword { get; set; } = string.Empty;

    /// <summary>Gets or sets the encrypted XMLTV URL (M3U sources only; optional).</summary>
    public string ProtectedEpgUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the host shown in the UI (scheme://host:port, never credentials).</summary>
    public string DisplayHost { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the source is active.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether newly discovered channels start visible.</summary>
    public bool NewChannelsVisible { get; set; } = true;

    /// <summary>Gets or sets the time of the last refresh (UTC).</summary>
    public DateTime? LastRefreshUtc { get; set; }

    /// <summary>Gets or sets the last error (no URLs/credentials).</summary>
    public string LastError { get; set; } = string.Empty;

    /// <summary>Gets or sets the number of channels found at the last refresh.</summary>
    public int ChannelCount { get; set; }

    /// <summary>Gets or sets the number of separator rows (no channels) skipped at the last refresh.</summary>
    public int SeparatorCount { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether only selected countries/groups are taken over (false = all channels).
    /// Applied at every refresh: new channels follow the same selection, unselected ones are never added.
    /// </summary>
    public bool SelectionActive { get; set; }

    /// <summary>Gets or sets the fully selected countries ("UK", "DE", "-" = no country detected); new groups of these countries are included.</summary>
    public List<string> SelectedCountries { get; set; } = new();

    /// <summary>Gets or sets single selected groups of partially selected countries ("UK&#9;UK | Sports").</summary>
    public List<string> SelectedGroups { get; set; } = new();
}

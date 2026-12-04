using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.PublicTv.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PublicTv.Services;

/// <summary>A resolved channel with channel number and all URLs.</summary>
public sealed class EffectiveChannel
{
    public required string Id { get; init; }

    public required int Number { get; init; }

    public required string Name { get; init; }

    public required bool Enabled { get; init; }

    public required bool Builtin { get; init; }

    /// <summary>Gets the source id (empty for catalog/custom channels).</summary>
    public string SourceId { get; init; } = string.Empty;

    /// <summary>Gets the cached source channel (source channels only; contains secrets, never expose).</summary>
    public SourceChannel? Upstream { get; init; }

    /// <summary>Gets the URLs in try order (catalog/custom channels only).</summary>
    public required IReadOnlyList<string> Urls { get; init; }

    public required string PrimaryUrl { get; init; }

    public required string Logo { get; init; }

    public required EpgSource Epg { get; init; }

    /// <summary>Gets the key inside the EPG source ("daserste", "ZDF" or "sourceId|xmltvId").</summary>
    public required string EpgKey { get; init; }

    public string? Category { get; init; }

    public string Group { get; init; } = string.Empty;

    public required string EpgId { get; init; }

    public required string Status { get; init; }

    /// <summary>Gets a value indicating whether the channel is listed in tuner and guide (visible and not auto-hidden as dead).</summary>
    public bool Listed { get; init; }

    /// <summary>Gets the duplicate group key (normalized name).</summary>
    public required string DupKey { get; init; }

    /// <summary>Gets the XMLTV/M3U id (prefix avoids collisions with other tuners).</summary>
    public string TvgId => "ptv." + Id;

    /// <summary>Gets a value indicating whether this is a source channel.</summary>
    public bool IsSource => SourceId.Length > 0;
}

/// <summary>State before a bulk action (for one undo).</summary>
/// <param name="Action">Action.</param>
/// <param name="Count">Number of selected channels.</param>
/// <param name="Order">Channel ids in the previous order (moves only, else null).</param>
/// <param name="Values">Previous visibility and group of the selected channels.</param>
/// <param name="At">Time (UTC).</param>
public sealed record BulkSnapshot(string Action, int Count, List<string>? Order, Dictionary<string, (bool Enabled, string Group)> Values, DateTime At);

/// <summary>One changed field of one channel (with the value the page was loaded with).</summary>
public sealed class ChannelFieldChange
{
    public string? Id { get; set; }

    /// <summary>Gets or sets the field: name, enabled, number, group, category, logoUrl, epgId, forceShow, url, fallbackUrls.</summary>
    public string? Field { get; set; }

    public JsonElement Base { get; set; }

    public JsonElement Value { get; set; }
}

/// <summary>Field-wise save of the channel list (see <see cref="ChannelService.MergeChanges"/>).</summary>
public sealed class ChannelMergeRequest
{
    public List<ChannelFieldChange>? Changes { get; set; }

    /// <summary>Gets or sets the new order (null = unchanged).</summary>
    public List<string>? Order { get; set; }

    /// <summary>Gets or sets the order the page was loaded with (only needed with <see cref="Order"/>).</summary>
    public List<string>? BaseOrder { get; set; }

    /// <summary>Gets or sets deleted own channels.</summary>
    public List<string>? Deleted { get; set; }

    /// <summary>Gets or sets new channels (<see cref="ChannelUpdate.AfterId"/> = predecessor).</summary>
    public List<ChannelUpdate>? Added { get; set; }
}

/// <summary>Save request from the config page.</summary>
public sealed class ChannelUpdate
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public bool Enabled { get; set; } = true;

    public string? Url { get; set; }

    public string? LogoUrl { get; set; }

    public List<string>? FallbackUrls { get; set; }

    public string? EpgId { get; set; }

    public int Number { get; set; }

    public string? Group { get; set; }

    public string? Category { get; set; }

    public bool ForceShow { get; set; }

    /// <summary>Gets or sets the predecessor of a new channel (field-wise save only).</summary>
    public string? AfterId { get; set; }
}

/// <summary>Manages the channel list (catalog + custom + source channels) without duplicates.</summary>
public partial class ChannelService
{
    private static readonly object _lock = new();
    private static long _revision;
    private BulkSnapshot? _undo;
    private readonly ILogger<ChannelService> _logger;
    private readonly SourceCache _sourceCache;

    public ChannelService(ILogger<ChannelService> logger, SourceCache sourceCache)
    {
        _logger = logger;
        _sourceCache = sourceCache;
    }

    private static Plugin PluginInstance => Plugin.Instance ?? throw new InvalidOperationException("Plugin not loaded.");

    /// <summary>Gets the configuration (merges the catalog if needed).</summary>
    /// <returns>Configuration.</returns>
    public PluginConfiguration GetConfig()
    {
        lock (_lock)
        {
            var cfg = PluginInstance.Configuration;
            if (Normalize(cfg))
            {
                PluginInstance.SaveConfiguration();
            }

            return cfg;
        }
    }

    /// <summary>Runs a change on the configuration under a lock and saves it.</summary>
    /// <param name="mutate">Change.</param>
    public void Mutate(Action<PluginConfiguration> mutate)
    {
        lock (_lock)
        {
            _revision++;
            var cfg = PluginInstance.Configuration;
            Normalize(cfg);
            mutate(cfg);
            Normalize(cfg);
            PluginInstance.SaveConfiguration();
        }
    }

    /// <summary>Gets the revision of the configuration (changes with every saved change; protects against saving a stale list).</summary>
    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>Checks the proxy access key in constant time.</summary>
    /// <param name="key">Key from the request.</param>
    /// <returns>True if valid.</returns>
    public bool IsValidAccessKey(string? key)
    {
        var expected = GetConfig().AccessKey;
        return !string.IsNullOrEmpty(key) && expected.Length > 0
               && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(expected));
    }

    /// <summary>Gets all channels in order. Number: fixed number or (previous number + 1).</summary>
    /// <returns>Channels.</returns>
    public List<EffectiveChannel> GetEffectiveChannels()
    {
        var cfg = GetConfig();
        var sources = cfg.Sources.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var list = new List<EffectiveChannel>();
        var last = 0;
        foreach (var e in cfg.Channels.ToList())
        {
            list.Add(Resolve(cfg, sources, e, ref last));
        }

        return list;
    }

    /// <summary>Resolves a single channel (channel number is not computed, 0) – cheap lookup for the check queue.</summary>
    /// <param name="id">Channel id.</param>
    /// <returns>Channel or null.</returns>
    public EffectiveChannel? GetEffectiveChannel(string id)
    {
        lock (_lock)
        {
            var cfg = PluginInstance.Configuration;
            var e = cfg.Channels.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
            if (e is null)
            {
                return null;
            }

            var sources = cfg.Sources.Where(s => s.Id == e.SourceId).ToDictionary(s => s.Id, StringComparer.Ordinal);
            var last = 0;
            return Resolve(cfg, sources, e, ref last);
        }
    }

    /// <summary>Gets the configuration without normalizing it (for cheap reads of scalar settings).</summary>
    public PluginConfiguration RawConfig => PluginInstance.Configuration;

    /// <summary>Changes the in-memory configuration under the lock without saving (see <see cref="Save"/>).</summary>
    /// <typeparam name="T">Result type.</typeparam>
    /// <param name="change">Change.</param>
    /// <returns>Result of the change.</returns>
    public T Update<T>(Func<PluginConfiguration, T> change)
    {
        lock (_lock)
        {
            return change(PluginInstance.Configuration);
        }
    }

    /// <summary>Saves the in-memory configuration.</summary>
    public void Save()
    {
        lock (_lock)
        {
            PluginInstance.SaveConfiguration();
        }
    }

    /// <summary>
    /// Gets a value indicating whether a channel entry is listed in tuner and guide, given that it is enabled
    /// (same rule as <see cref="EffectiveChannel.Listed"/>).
    /// </summary>
    /// <param name="cfg">Configuration.</param>
    /// <param name="e">Entry.</param>
    /// <returns>True if not hidden as dead.</returns>
    public static bool NotHiddenAsDead(PluginConfiguration cfg, ChannelEntry e)
        => !(cfg.AutoHideDead && e.Status == "defekt" && !e.ForceShow);

    private EffectiveChannel Resolve(PluginConfiguration cfg, Dictionary<string, SourceEntry> sources, ChannelEntry e, ref int last)
    {
        SourceChannel? up = null;
        var urls = new List<string>();
        bool enabled;
        string name;
        string logo;
        var epgId = e.EpgId.Trim();
        if (e.SourceId.Length > 0)
        {
            up = _sourceCache.Find(e.SourceId, e.SourceKey);
            enabled = e.Enabled && up is not null && sources.TryGetValue(e.SourceId, out var src) && src.Enabled;
            name = string.IsNullOrWhiteSpace(e.Name) ? up?.Name ?? e.SourceKey : e.Name.Trim();
            logo = !string.IsNullOrWhiteSpace(e.LogoUrl) ? e.LogoUrl.Trim() : up?.Logo ?? string.Empty;
            if (epgId.Length == 0 && up is not null)
            {
                epgId = "src:" + e.SourceId + ":" + (up.EpgId.Length > 0 ? up.EpgId : "name:" + up.Name);
            }
        }
        else
        {
            void Add(string? u)
            {
                if (!string.IsNullOrWhiteSpace(u) && !urls.Contains(u.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    urls.Add(u.Trim());
                }
            }

            if (string.Equals(e.Status, "ersatz", StringComparison.Ordinal))
            {
                Add(e.ActiveUrl);
            }

            Add(e.Url);
            foreach (var f in e.FallbackUrls)
            {
                Add(f);
            }

            enabled = e.Enabled && urls.Count > 0;
            name = string.IsNullOrWhiteSpace(e.Name) ? e.Id : e.Name.Trim();
            logo = e.LogoUrl.Trim();
        }

        var number = 0;
        if (enabled)
        {
            number = e.Number > 0 ? e.Number : last + 1;
            last = number;
        }

        var (kind, key) = ParseEpgId(epgId);
        return new EffectiveChannel
        {
            Id = e.Id,
            Number = number,
            Name = name,
            Enabled = enabled,
            Builtin = e.Builtin,
            SourceId = e.SourceId,
            Upstream = up,
            Urls = urls,
            PrimaryUrl = e.SourceId.Length > 0 ? string.Empty : e.Url.Trim(),
            Logo = logo,
            Epg = kind,
            EpgKey = key,
            EpgId = epgId,
            Category = string.IsNullOrWhiteSpace(e.Category) ? null : e.Category.Trim(),
            Group = e.Group.Trim(),
            Status = e.Status,
            Listed = enabled && NotHiddenAsDead(cfg, e),
            DupKey = DupKeyOf(name)
        };
    }

    /// <summary>Parses an EPG id ("ard:x", "zdf:x", "src:sourceId:xmltvId").</summary>
    /// <param name="epgId">EPG id.</param>
    /// <returns>Kind and key.</returns>
    public static (EpgSource Kind, string Key) ParseEpgId(string epgId)
    {
        if (epgId.StartsWith("ard:", StringComparison.OrdinalIgnoreCase) && epgId.Length > 4)
        {
            return (EpgSource.Ard, epgId[4..]);
        }

        if (epgId.StartsWith("zdf:", StringComparison.OrdinalIgnoreCase) && epgId.Length > 4)
        {
            return (EpgSource.Zdf, epgId[4..]);
        }

        if (epgId.StartsWith("src:", StringComparison.OrdinalIgnoreCase))
        {
            var rest = epgId[4..];
            var i = rest.IndexOf(':', StringComparison.Ordinal);
            if (i > 0 && i < rest.Length - 1)
            {
                return (EpgSource.Source, rest[..i] + "|" + rest[(i + 1)..]);
            }
        }

        return (EpgSource.None, string.Empty);
    }

    /// <summary>Gets the channels that appear in the M3U.</summary>
    /// <param name="includeSources">Include source channels (requires the access key).</param>
    /// <returns>Channels.</returns>
    public List<EffectiveChannel> GetPlaylistChannels(bool includeSources)
    {
        return GetEffectiveChannels()
            .Where(c => c.Listed && (includeSources || !c.IsSource))
            .ToList();
    }

    /// <summary>Saves the complete channel list from the config page (order, all fields; missing = deleted).</summary>
    /// <param name="updates">Complete list in the new order.</param>
    /// <returns>(error, number of duplicates that were hidden).</returns>
    public (string? Error, int HiddenDuplicates) SaveChannels(IReadOnlyList<ChannelUpdate> updates)
    {
        string? error = null;
        var hidden = 0;
        Mutate(cfg =>
        {
            var old = cfg.Channels.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
            var result = new List<ChannelEntry>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var u in updates)
            {
                var url = (u.Url ?? string.Empty).Trim();
                if (url.Length > 0 && !IsValidStreamUrl(url))
                {
                    error = "Invalid URL / Ungültige URL: " + url;
                    return;
                }

                if (u.Number < 0 || u.Number > 99999)
                {
                    error = "Invalid channel number / Ungültige Kanalnummer";
                    return;
                }

                ChannelEntry entry;
                if (!string.IsNullOrWhiteSpace(u.Id) && old.TryGetValue(u.Id, out var existing))
                {
                    entry = existing;
                }
                else
                {
                    if (url.Length == 0)
                    {
                        error = "New channel without URL / Neuer Sender ohne URL.";
                        return;
                    }

                    entry = new ChannelEntry { Id = NewCustomId(u.Name ?? "channel", url) };
                }

                if (!seenIds.Add(entry.Id))
                {
                    continue;
                }

                entry.Name = (u.Name ?? string.Empty).Trim();
                entry.Enabled = u.Enabled;
                entry.LogoUrl = (u.LogoUrl ?? string.Empty).Trim();
                entry.EpgId = (u.EpgId ?? string.Empty).Trim();
                entry.Number = u.Number;
                entry.Group = (u.Group ?? string.Empty).Trim();
                entry.Category = (u.Category ?? string.Empty).Trim();
                entry.ForceShow = u.ForceShow;

                if (entry.SourceId.Length == 0)
                {
                    if (url.Length == 0)
                    {
                        error = "Channel needs a URL / Sender braucht eine URL: " + entry.Name;
                        return;
                    }

                    if (!string.Equals(url, entry.Url, StringComparison.Ordinal))
                    {
                        entry.Url = url;
                        entry.FailCount = 0;
                        entry.DeadSinceUtc = null;
                        entry.Status = string.Empty;
                        entry.StatusDetail = string.Empty;
                        entry.ActiveUrl = string.Empty;
                    }

                    entry.FallbackUrls = (u.FallbackUrls ?? new List<string>())
                        .Select(x => x.Trim()).Where(IsValidStreamUrl)
                        .Where(x => !string.Equals(x, url, StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                    if (!seenUrls.Add(url))
                    {
                        error = "Duplicate stream URL / Doppelte Stream-URL: " + entry.Name;
                        return;
                    }
                }

                result.Add(entry);
            }

            // Source channels are managed by their source: missing ones are kept hidden.
            foreach (var c in cfg.Channels.Where(c => c.SourceId.Length > 0 && !seenIds.Contains(c.Id)))
            {
                c.Enabled = false;
                result.Add(c);
            }

            hidden = EnforceSingleDuplicate(result);
            error = NumberConflict(result);
            if (error is not null)
            {
                return;
            }

            cfg.Channels = result;
        });

        return (error, hidden);
    }

    /// <summary>Returns an error if two enabled channels end up with the same number.</summary>
    /// <param name="channels">Channels in order.</param>
    /// <returns>Error or null.</returns>
    public static string? NumberConflict(IEnumerable<ChannelEntry> channels)
    {
        var numbers = new HashSet<int>();
        var last = 0;
        foreach (var c in channels.Where(c => c.Enabled))
        {
            var n = c.Number > 0 ? c.Number : last + 1;
            last = n;
            if (!numbers.Add(n))
            {
                return "Channel number used twice / Kanalnummer doppelt: " + n.ToString(CultureInfo.InvariantCulture) + " (" + c.Name + ")";
            }
        }

        return null;
    }

    /// <summary>Gets the facts a filter/rule is matched against.</summary>
    /// <param name="c">Effective channel.</param>
    /// <param name="e">Entry.</param>
    /// <returns>Facts.</returns>
    public static ChannelFacts FactsOf(EffectiveChannel c, ChannelEntry e)
    {
        var upName = c.Upstream?.Name ?? string.Empty;
        var upGroup = c.Upstream?.Group ?? string.Empty;
        var group = e.Group.Trim().Length > 0 ? e.Group.Trim() : upGroup;
        var country = CountryDetector.Detect(upName.Length > 0 ? upName : c.Name, upGroup.Length > 0 ? upGroup : group);
        if (country.Length == 0 && upName.Length > 0)
        {
            country = CountryDetector.Detect(c.Name, group);
        }

        return new ChannelFacts(c.Name, upName, group, c.SourceId, country, e.Enabled, e.Status);
    }

    /// <summary>Gets the description of the last bulk action that can be undone (null = none).</summary>
    public (string Action, int Count, DateTime At)? LastBulk => _undo is { } u ? (u.Action, u.Count, u.At) : null;

    /// <summary>
    /// Applies a bulk action to many channels in one step: "disable", "enable", "group" (set group),
    /// "top"/"bottom" (move to the start/end, relative order kept). The previous state is kept for one undo.
    /// </summary>
    /// <param name="action">Action.</param>
    /// <param name="ids">Channel ids.</param>
    /// <param name="group">Group for "group".</param>
    /// <returns>(changed channels, duplicates hidden when enabling, error).</returns>
    public (int Affected, int HiddenDuplicates, string? Error) Bulk(string action, IReadOnlyCollection<string> ids, string? group)
    {
        if (action is not ("disable" or "enable" or "group" or "top" or "bottom"))
        {
            return (0, 0, "unknown action / unbekannte Aktion");
        }

        var set = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        int affected = 0, hidden = 0;
        string? error = null;
        Mutate(cfg =>
        {
            BulkSnapshot? snap;
            // A selected duplicate group stands for the whole group (main channel + variants).
            var keys = cfg.Channels.Where(c => set.Contains(c.Id)).Select(c => DupKeyOf(EntryName(c))).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal);
            if (keys.Count > 0)
            {
                foreach (var c in cfg.Channels.Where(c => keys.Contains(DupKeyOf(EntryName(c)))))
                {
                    set.Add(c.Id);
                }
            }

            (affected, hidden, error, snap) = ApplyBulk(cfg, action, set, group, EnforceSingleDuplicate, c => DupKeyOf(EntryName(c)));
            if (snap is not null)
            {
                _undo = snap;
            }
        });

        return (affected, hidden, error);
    }

    /// <summary>Applies a bulk action to the configuration (see <see cref="Bulk"/>); reverts itself on number conflicts.</summary>
    /// <param name="cfg">Configuration.</param>
    /// <param name="action">Action.</param>
    /// <param name="ids">Channel ids.</param>
    /// <param name="group">Group for "group".</param>
    /// <param name="enforceSingleDuplicate">Hides duplicates after enabling; returns the number hidden.</param>
    /// <returns>(changed, duplicates hidden, error, undo snapshot or null).</returns>
    /// <param name="groupKey">Duplicate key of an entry (null = no groups); "enable" enables one channel per group.</param>
    public static (int Affected, int HiddenDuplicates, string? Error, BulkSnapshot? Snapshot) ApplyBulk(
        PluginConfiguration cfg, string action, ISet<string> ids, string? group, Func<List<ChannelEntry>, int> enforceSingleDuplicate, Func<ChannelEntry, string>? groupKey = null)
    {
        var targets = cfg.Channels.Where(c => ids.Contains(c.Id)).ToList();
        if (targets.Count == 0)
        {
            return (0, 0, "no channels selected / keine Sender ausgewählt", null);
        }

        // Only the selected channels (and the order for moves) are recorded: undo never touches other channels,
        // so changes made meanwhile (other admin, checks, source refresh) survive.
        var snap = new BulkSnapshot(
            action,
            targets.Count,
            action is "top" or "bottom" ? cfg.Channels.Select(c => c.Id).ToList() : null,
            targets.ToDictionary(c => c.Id, c => (c.Enabled, c.Group), StringComparer.OrdinalIgnoreCase),
            DateTime.UtcNow);
        int affected, hidden = 0;
        switch (action)
        {
            case "disable":
                affected = targets.Count(c => c.Enabled);
                targets.ForEach(c => c.Enabled = false);
                break;
            case "enable":
                // Per duplicate group only one channel: the visible one, else the manually chosen, else the first.
                var toEnable = groupKey is null
                    ? targets
                    : targets.GroupBy(c => groupKey(c) is { Length: > 0 } k ? k : "\u0001" + c.Id)
                        .Select(g => g.FirstOrDefault(c => c.Enabled) ?? g.FirstOrDefault(c => c.ManualMain) ?? g.First()).ToList();
                affected = toEnable.Count(c => !c.Enabled);
                toEnable.ForEach(c => c.Enabled = true);
                hidden = enforceSingleDuplicate(cfg.Channels);
                break;
            case "group":
                var g = (group ?? string.Empty).Trim();
                affected = targets.Count(c => !string.Equals(c.Group, g, StringComparison.Ordinal));
                targets.ForEach(c => c.Group = g);
                break;
            default:
                var rest = cfg.Channels.Where(c => !ids.Contains(c.Id)).ToList();
                cfg.Channels = action == "top" ? targets.Concat(rest).ToList() : rest.Concat(targets).ToList();
                affected = targets.Count;
                break;
        }

        var error = NumberConflict(cfg.Channels);
        if (error is not null)
        {
            RestoreBulk(cfg, snap);
            return (0, 0, error, null);
        }

        return (affected, hidden, null, snap);
    }

    /// <summary>Gets the name a channel entry is grouped by (own name, else name in the source).</summary>
    /// <param name="e">Entry.</param>
    /// <returns>Name.</returns>
    public string EntryName(ChannelEntry e)
        => e.Name.Length > 0 ? e.Name : e.SourceId.Length > 0 ? _sourceCache.Find(e.SourceId, e.SourceKey)?.Name ?? e.SourceKey : e.Id;

    /// <summary>Gets all entries of the duplicate group of an entry (list order; just the entry if it has no key).</summary>
    /// <param name="cfg">Configuration.</param>
    /// <param name="e">Entry.</param>
    /// <returns>Members.</returns>
    public List<ChannelEntry> GroupOf(PluginConfiguration cfg, ChannelEntry e)
    {
        var key = DupKeyOf(EntryName(e));
        return key.Length == 0 ? [e] : cfg.Channels.Where(c => c == e || DupKeyOf(EntryName(c)) == key).ToList();
    }

    /// <summary>
    /// Makes a variant the main channel of its group: it takes over list position, channel number, logo, EPG
    /// assignment, group, category and own name of the current main channel, which is hidden.
    /// </summary>
    /// <param name="cfg">Configuration.</param>
    /// <param name="main">Current main channel.</param>
    /// <param name="v">Variant.</param>
    public void Promote(PluginConfiguration cfg, ChannelEntry main, ChannelEntry v)
    {
        if (main == v)
        {
            v.Enabled = true;
            return;
        }

        var up = main.SourceId.Length > 0 ? _sourceCache.Find(main.SourceId, main.SourceKey) : null;
        v.Number = main.Number;
        v.LogoUrl = main.LogoUrl.Length > 0 ? main.LogoUrl : up?.Logo ?? string.Empty;
        v.EpgId = main.EpgId.Length > 0 ? main.EpgId
            : up is not null ? "src:" + main.SourceId + ":" + (up.EpgId.Length > 0 ? up.EpgId : "name:" + up.Name) : string.Empty;
        v.Group = main.Group;
        v.Category = main.Category;
        if (main.Name.Length > 0)
        {
            v.Name = main.Name;
        }

        v.Enabled = true;
        main.Enabled = false;
        main.Number = 0;
        main.ReplacedFromId = string.Empty;
        var i = cfg.Channels.IndexOf(main);
        var j = cfg.Channels.IndexOf(v);
        if (i >= 0 && j >= 0)
        {
            (cfg.Channels[i], cfg.Channels[j]) = (cfg.Channels[j], cfg.Channels[i]);
        }
    }

    /// <summary>
    /// Automatic replacement inside a duplicate group: if the main channel is dead, the best working variant
    /// (status ok, highest quality up to the maximum resolution) becomes main channel. A manually chosen channel
    /// that works again takes over again; otherwise there is no automatic switch back.
    /// </summary>
    /// <param name="cfg">Configuration.</param>
    /// <param name="member">Any entry of the group.</param>
    /// <returns>(new main, old main) or null.</returns>
    public (ChannelEntry NewMain, ChannelEntry OldMain)? TryAutoReplace(PluginConfiguration cfg, ChannelEntry member)
        => TryAutoReplace(cfg, GroupOf(cfg, member));

    /// <summary>Automatic replacement for an already known group (see <see cref="TryAutoReplace(PluginConfiguration, ChannelEntry)"/>).</summary>
    /// <param name="cfg">Configuration.</param>
    /// <param name="group">Members of one duplicate group.</param>
    /// <returns>(new main, old main) or null.</returns>
    public (ChannelEntry NewMain, ChannelEntry OldMain)? TryAutoReplace(PluginConfiguration cfg, List<ChannelEntry> group)
    {
        if (group.Count < 2)
        {
            return null;
        }

        var main = group.FirstOrDefault(c => c.Enabled);
        if (main is null || main.ForceShow)
        {
            return null;
        }

        static bool Works(ChannelEntry c) => c.Status is "ok" or "ersatz";
        var manual = group.FirstOrDefault(c => c.ManualMain && c != main && Works(c));
        ChannelEntry? pick = manual;
        if (pick is null && main.Status == "defekt")
        {
            pick = group.Where(c => c != main && Works(c))
                .OrderByDescending(c => QualityDetector.Score(QualityDetector.Detect(EntryName(c)).Height, cfg.MaxVideoHeight))
                .FirstOrDefault();
        }

        if (pick is null)
        {
            return null;
        }

        Promote(cfg, main, pick);
        pick.ReplacedFromId = pick.ManualMain ? string.Empty : main.Id;
        _logger.LogInformation("Public TV: {New} replaces {Old} as main channel ({Why})", pick.Id, main.Id, pick.ManualMain ? "manually chosen channel works again" : "main channel dead");
        return (pick, main);
    }

    /// <summary>Gets all duplicate groups with more than one member (list order inside each group).</summary>
    /// <param name="cfg">Configuration.</param>
    /// <returns>Groups.</returns>
    public List<List<ChannelEntry>> DuplicateGroups(PluginConfiguration cfg)
        => cfg.Channels.GroupBy(c => DupKeyOf(EntryName(c)), StringComparer.Ordinal)
            .Where(g => g.Key.Length > 0 && g.Count() > 1).Select(g => g.ToList()).ToList();

    /// <summary>
    /// Saves the user's changes of the channel list field by field (three-way merge against the state the page
    /// was loaded with). A field is only refused if someone else changed the same field of the same channel
    /// meanwhile; check results, automatic replacements and other channels never block the save.
    /// </summary>
    /// <param name="req">Changes.</param>
    /// <returns>(applied changes, refused fields, duplicates hidden, error).</returns>
    public (int Applied, List<string> Conflicts, int HiddenDuplicates, string? Error) MergeChanges(ChannelMergeRequest req)
    {
        (int, List<string>, int, string?) result = default;
        Mutate(cfg => result = ApplyMerge(cfg, req, EnforceSingleDuplicate, EntryName));
        return result;
    }

    /// <summary>Applies a field-wise save to a configuration (see <see cref="MergeChanges"/>); reverts itself on errors.</summary>
    /// <param name="cfg">Configuration.</param>
    /// <param name="req">Changes.</param>
    /// <param name="enforceSingleDuplicate">Hides duplicates; returns the number hidden.</param>
    /// <param name="nameOf">Display name of an entry (for conflict messages).</param>
    /// <returns>(applied, refused fields, duplicates hidden, error).</returns>
    public static (int Applied, List<string> Conflicts, int HiddenDuplicates, string? Error) ApplyMerge(
        PluginConfiguration cfg, ChannelMergeRequest req, Func<List<ChannelEntry>, int> enforceSingleDuplicate, Func<ChannelEntry, string> nameOf)
    {
        var applied = 0;
        var hidden = 0;
        var conflicts = new List<string>();
        string? error = null;
        var undo = new List<Action>();
        var oldList = cfg.Channels.ToList();
        var byId = cfg.Channels.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var enabledTouched = false;

        foreach (var ch in req.Changes ?? new List<ChannelFieldChange>())
        {
            if (ch.Id is null || ch.Field is null || !byId.TryGetValue(ch.Id, out var e))
            {
                conflicts.Add((ch.Id ?? "?") + ": removed meanwhile / inzwischen entfernt");
                continue;
            }

            var field = ch.Field.ToLowerInvariant();
            var current = GetField(e, field);
            if (current is null)
            {
                continue;
            }

            if (!JsonElement.DeepEquals(current.Value, ch.Value) && !JsonElement.DeepEquals(current.Value, ch.Base))
            {
                conflicts.Add(nameOf(e) + ": " + field);
                continue;
            }

            if (JsonElement.DeepEquals(current.Value, ch.Value))
            {
                continue;
            }

            if (field == "url" && (e.SourceId.Length > 0 || ch.Value.ValueKind != JsonValueKind.String || !IsValidStreamUrl(ch.Value.GetString()!.Trim())))
            {
                error = "Invalid URL / Ungültige URL: " + nameOf(e);
                break;
            }

            var before = current.Value;
            SetField(e, field, ch.Value);
            undo.Add(() => SetField(e, field, before));
            enabledTouched |= field == "enabled";
            applied++;
        }

        var deleted = new HashSet<string>(req.Deleted ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        if (error is null && deleted.Count > 0)
        {
            applied += cfg.Channels.RemoveAll(c => c.SourceId.Length == 0 && deleted.Contains(c.Id));
        }

        if (error is null && req.Order is { Count: > 0 } order)
        {
            cfg.Channels = MergeOrder(cfg.Channels, order, req.BaseOrder ?? new List<string>());
            applied++;
        }

        foreach (var a in error is null ? req.Added ?? new List<ChannelUpdate>() : new List<ChannelUpdate>())
        {
            var url = (a.Url ?? string.Empty).Trim();
            if (!IsValidStreamUrl(url))
            {
                error = "New channel without valid URL / Neuer Sender ohne gültige URL: " + a.Name;
                break;
            }

            var entry = new ChannelEntry
            {
                Id = NewCustomId(a.Name ?? "channel", url),
                Name = (a.Name ?? string.Empty).Trim(),
                Enabled = a.Enabled,
                Url = url,
                LogoUrl = (a.LogoUrl ?? string.Empty).Trim(),
                EpgId = (a.EpgId ?? string.Empty).Trim(),
                Number = Math.Clamp(a.Number, 0, 99999),
                Group = (a.Group ?? string.Empty).Trim(),
                Category = (a.Category ?? string.Empty).Trim(),
                FallbackUrls = (a.FallbackUrls ?? new List<string>()).Select(x => x.Trim()).Where(IsValidStreamUrl).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            };
            var at = a.AfterId is null ? -1 : cfg.Channels.FindIndex(c => string.Equals(c.Id, a.AfterId, StringComparison.OrdinalIgnoreCase));
            cfg.Channels.Insert(at < 0 ? cfg.Channels.Count : at + 1, entry);
            enabledTouched = true;
            applied++;
        }

        if (error is null && enabledTouched)
        {
            hidden = enforceSingleDuplicate(cfg.Channels);
        }

        error ??= NumberConflict(cfg.Channels);
        if (error is not null)
        {
            undo.Reverse();
            undo.ForEach(u => u());
            cfg.Channels = oldList;
            applied = 0;
        }

        return (applied, conflicts, hidden, error);
    }

    /// <summary>
    /// Applies the user's order to the current list: channels added meanwhile keep their place after their
    /// predecessor; a main channel and the variant that replaced it automatically meanwhile swap places in the
    /// user's order as well (so the replacement keeps the position).
    /// </summary>
    /// <param name="current">Current list.</param>
    /// <param name="order">User order (ids).</param>
    /// <param name="baseOrder">Order the page was loaded with.</param>
    /// <returns>New list.</returns>
    public static List<ChannelEntry> MergeOrder(List<ChannelEntry> current, List<string> order, List<string> baseOrder)
    {
        var byId = current.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var user = order.Where(byId.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var basePos = baseOrder.Select((id, i) => (id, i)).GroupBy(x => x.id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().i, StringComparer.OrdinalIgnoreCase);
        var curPos = current.Select((c, i) => (c.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.OrdinalIgnoreCase);
        var userPos = user.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i, StringComparer.OrdinalIgnoreCase);
        foreach (var v in current.Where(c => c.ReplacedFromId.Length > 0))
        {
            var m = v.ReplacedFromId;
            if (basePos.TryGetValue(v.Id, out var bv) && basePos.TryGetValue(m, out var bm) && curPos.TryGetValue(m, out var cm)
                && (bv < bm) != (curPos[v.Id] < cm) && userPos.TryGetValue(v.Id, out var uv) && userPos.TryGetValue(m, out var um))
            {
                (user[uv], user[um]) = (user[um], user[uv]);
                userPos[user[uv]] = uv;
                userPos[user[um]] = um;
            }
        }

        var result = user.Select(id => byId[id]).ToList();
        var placed = new HashSet<string>(user, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < current.Count; i++)
        {
            var c = current[i];
            if (placed.Contains(c.Id))
            {
                continue;
            }

            // New on the server: after its current predecessor (or at the start).
            var prev = i > 0 ? current[i - 1].Id : null;
            var at = prev is null ? -1 : result.FindIndex(x => string.Equals(x.Id, prev, StringComparison.OrdinalIgnoreCase));
            result.Insert(at + 1, c);
            placed.Add(c.Id);
        }

        return result;
    }

    private static JsonElement? GetField(ChannelEntry e, string field) => field switch
    {
        "name" => JsonSerializer.SerializeToElement(e.Name),
        "enabled" => JsonSerializer.SerializeToElement(e.Enabled),
        "number" => JsonSerializer.SerializeToElement(e.Number),
        "group" => JsonSerializer.SerializeToElement(e.Group),
        "category" => JsonSerializer.SerializeToElement(e.Category),
        "logourl" => JsonSerializer.SerializeToElement(e.LogoUrl),
        "epgid" => JsonSerializer.SerializeToElement(e.EpgId),
        "forceshow" => JsonSerializer.SerializeToElement(e.ForceShow),
        "url" => JsonSerializer.SerializeToElement(e.Url),
        "fallbackurls" => JsonSerializer.SerializeToElement(e.FallbackUrls),
        _ => null
    };

    private static void SetField(ChannelEntry e, string field, JsonElement v)
    {
        string S() => v.ValueKind == JsonValueKind.String ? (v.GetString() ?? string.Empty).Trim() : string.Empty;
        switch (field)
        {
            case "name": e.Name = S(); break;
            case "enabled": e.Enabled = v.ValueKind == JsonValueKind.True; break;
            case "number": e.Number = v.ValueKind == JsonValueKind.Number ? Math.Clamp(v.GetInt32(), 0, 99999) : 0; break;
            case "group": e.Group = S(); break;
            case "category": e.Category = S(); break;
            case "logourl": e.LogoUrl = S(); break;
            case "epgid": e.EpgId = S(); break;
            case "forceshow": e.ForceShow = v.ValueKind == JsonValueKind.True; break;
            case "url":
                if (!string.Equals(e.Url, S(), StringComparison.Ordinal))
                {
                    e.Url = S();
                    e.FailCount = 0;
                    e.DeadSinceUtc = null;
                    e.Status = string.Empty;
                    e.StatusDetail = string.Empty;
                    e.ActiveUrl = string.Empty;
                }

                break;
            case "fallbackurls":
                e.FallbackUrls = v.ValueKind == JsonValueKind.Array
                    ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).Where(IsValidStreamUrl).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                    : new List<string>();
                break;
        }
    }

    /// <summary>Uses a variant as main channel of its group (manual choice, remembered).</summary>
    /// <param name="id">Channel id.</param>
    /// <returns>(old main id, error).</returns>
    public (string? OldMainId, string? Error) SetMain(string id)
    {
        string? old = null;
        string? error = null;
        Mutate(cfg =>
        {
            var v = cfg.Channels.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
            if (v is null)
            {
                error = "unknown channel / unbekannter Sender";
                return;
            }

            var group = GroupOf(cfg, v);
            var visible = group.Any(c => c.Enabled);
            var main = group.FirstOrDefault(c => c.Enabled) ?? group.FirstOrDefault(c => c.ManualMain) ?? group[0];
            group.ForEach(c => c.ManualMain = false);
            v.ManualMain = true;
            v.ReplacedFromId = string.Empty;
            old = main == v ? null : main.Id;
            Promote(cfg, main, v);
            v.Enabled = visible; // a hidden group stays hidden
            error = NumberConflict(cfg.Channels);
        });

        return (old, error);
    }

    /// <summary>Undoes the last bulk action (visibility, group and order of all channels as before).</summary>
    /// <returns>(ids whose visibility changed, error).</returns>
    public (List<string> Changed, string? Error) UndoBulk()
    {
        var changed = new List<string>();
        string? error = null;
        Mutate(cfg =>
        {
            var snap = _undo;
            if (snap is null)
            {
                error = "nothing to undo / nichts rückgängig zu machen";
                return;
            }

            changed = cfg.Channels.Where(c => snap.Values.TryGetValue(c.Id, out var v) && v.Enabled != c.Enabled).Select(c => c.Id).ToList();
            RestoreBulk(cfg, snap);
            _undo = null;
        });

        return (changed, error);
    }

    /// <summary>Saves a rule (new source channels matching it start disabled).</summary>
    /// <param name="rule">Rule.</param>
    /// <returns>Error or null.</returns>
    public string? SaveRule(FilterRule rule)
    {
        var f = new ChannelFilter { Query = rule.Query, Regex = rule.Regex, SourceId = rule.SourceId, Group = rule.Group, Country = rule.Country };
        if (f.Validate() is { } err)
        {
            return err;
        }

        if (string.IsNullOrWhiteSpace(rule.Query) && string.IsNullOrEmpty(rule.Group) && string.IsNullOrEmpty(rule.Country))
        {
            return "Rule needs text, group or country / Regel braucht Text, Gruppe oder Land";
        }

        rule.Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        rule.Action = "disable";
        rule.Name = string.IsNullOrWhiteSpace(rule.Name) ? DescribeRule(rule) : rule.Name.Trim();
        Mutate(cfg => cfg.Rules.Add(rule));
        return null;
    }

    /// <summary>Deletes a rule.</summary>
    /// <param name="id">Rule id.</param>
    public void DeleteRule(string id) => Mutate(cfg => cfg.Rules.RemoveAll(r => r.Id == id));

    /// <summary>Short text for a rule ("Land UK · Gruppe Sport · Text "news"").</summary>
    /// <param name="r">Rule.</param>
    /// <returns>Text.</returns>
    public static string DescribeRule(FilterRule r)
    {
        var parts = new List<string>();
        if (r.Country.Length > 0)
        {
            parts.Add("Country/Land " + ListSpec.Parse(r.Country).Describe());
        }

        if (r.Group.Length > 0)
        {
            parts.Add("Group/Gruppe " + ListSpec.Parse(r.Group).Describe());
        }

        if (r.Query.Length > 0)
        {
            parts.Add((r.Regex ? "Regex " : "Text ") + "\"" + r.Query + "\"");
        }

        return string.Join(" · ", parts);
    }

    /// <summary>Compiles the rules into one predicate (invalid rules are skipped).</summary>
    /// <param name="rules">Rules.</param>
    /// <returns>Predicate (null if there is no rule).</returns>
    public static Func<ChannelFacts, bool>? CompileRules(IEnumerable<FilterRule> rules)
    {
        var list = new List<Func<ChannelFacts, bool>>();
        foreach (var r in rules)
        {
            var f = new ChannelFilter { Query = r.Query, Regex = r.Regex, SourceId = r.SourceId, Group = r.Group, Country = r.Country };
            if (f.Validate() is null && !f.IsEmpty)
            {
                list.Add(f.Compile());
            }
        }

        return list.Count == 0 ? null : facts => list.Any(m => m(facts));
    }

    /// <summary>Restores order, visibility and group from a bulk snapshot (channels added since then go to the end).</summary>
    /// <param name="cfg">Configuration.</param>
    /// <param name="snap">Snapshot.</param>
    public static void RestoreBulk(PluginConfiguration cfg, BulkSnapshot snap)
    {
        var result = cfg.Channels;
        if (snap.Order is not null)
        {
            var byId = cfg.Channels.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
            result = new List<ChannelEntry>();
            foreach (var id in snap.Order)
            {
                if (byId.Remove(id, out var c))
                {
                    result.Add(c);
                }
            }

            result.AddRange(cfg.Channels.Where(c => byId.ContainsKey(c.Id)));
        }

        foreach (var c in result)
        {
            if (snap.Values.TryGetValue(c.Id, out var v))
            {
                c.Enabled = v.Enabled;
                c.Group = v.Group;
            }
        }

        cfg.Channels = result;
    }

    /// <summary>Replaces the channel list with the template. Sources and their channels stay (appended).</summary>
    public void ResetToDefaults()
    {
        Mutate(cfg =>
        {
            var result = ChannelCatalog.Channels.Select(FromTemplate).ToList();
            result.AddRange(cfg.Channels.Where(c => c.SourceId.Length > 0));
            EnforceSingleDuplicate(result);
            cfg.Channels = result;
            cfg.CatalogVersion = ChannelCatalog.Version;
        });
    }

    /// <summary>Adds template channels whose id is missing (appended, never changes existing channels).</summary>
    /// <returns>Number of added channels.</returns>
    public int AddMissingTemplateChannels()
    {
        var added = 0;
        Mutate(cfg =>
        {
            var ids = new HashSet<string>(cfg.Channels.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var cat in ChannelCatalog.Channels.Where(c => !ids.Contains(c.Id)))
            {
                var e = FromTemplate(cat);
                cfg.Channels.Add(e);
                added++;
            }

            EnforceSingleDuplicate(cfg.Channels);
            cfg.CatalogVersion = ChannelCatalog.Version;
        });
        return added;
    }

    /// <summary>Gets the number of template channels not present in the list.</summary>
    /// <returns>Count.</returns>
    public int MissingTemplateCount()
    {
        var ids = new HashSet<string>(GetConfig().Channels.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
        return ChannelCatalog.Channels.Count(c => !ids.Contains(c.Id));
    }

    /// <summary>Creates a channel entry from a template entry.</summary>
    /// <param name="cat">Template.</param>
    /// <returns>Entry.</returns>
    public static ChannelEntry FromTemplate(CatalogChannel cat) => new()
    {
        Id = cat.Id,
        Name = cat.Name,
        Builtin = true,
        Enabled = cat.EnabledByDefault,
        Url = cat.Url,
        FallbackUrls = cat.Fallbacks.ToList(),
        LogoUrl = cat.Logo,
        EpgId = cat.Epg switch
        {
            EpgSource.Ard => "ard:" + cat.EpgKey,
            EpgSource.Zdf => "zdf:" + cat.EpgKey,
            _ => string.Empty
        },
        Category = cat.Category ?? string.Empty
    };

    /// <summary>
    /// Merges the channel list of a source into the configuration: new channels are appended (hidden if a visible
    /// duplicate already exists), vanished channels are removed. Must be called inside <see cref="Mutate"/>.
    /// </summary>
    /// <param name="cfg">Configuration.</param>
    /// <param name="source">Source.</param>
    /// <param name="channels">Channels of the source.</param>
    /// <returns>Number of newly added channels.</returns>
    public int MergeSourceChannels(PluginConfiguration cfg, SourceEntry source, IReadOnlyList<SourceChannel> channels)
    {
        // Country/group selection of the source: unselected channels are not taken over (and removed if present).
        // Separator rows of the provider ("##### DE #####") are no channels: never taken over (removed if present).
        channels = channels.Where(c => !SeparatorDetector.IsSeparator(c.Name)).ToList();
        if (source.SelectionActive)
        {
            channels = channels.Where(c => SourceSelection.IsSelected(source, c)).ToList();
        }

        var keys = new HashSet<string>(channels.Select(c => c.Key), StringComparer.Ordinal);
        cfg.Channels.RemoveAll(c => c.SourceId == source.Id && !keys.Contains(c.SourceKey));
        var existing = new HashSet<string>(cfg.Channels.Where(c => c.SourceId == source.Id).Select(c => c.SourceKey), StringComparer.Ordinal);
        var visibleDupKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in cfg.Channels.Where(c => c.Enabled))
        {
            var name = c.Name;
            if (name.Length == 0 && c.SourceId.Length > 0)
            {
                name = _sourceCache.Find(c.SourceId, c.SourceKey)?.Name ?? string.Empty;
            }

            visibleDupKeys.Add(DupKeyOf(name));
        }

        var added = 0;
        var ruleHidden = 0;
        var rules = CompileRules(cfg.Rules);
        foreach (var sc in channels)
        {
            if (existing.Contains(sc.Key))
            {
                continue;
            }

            var dk = DupKeyOf(sc.Name);
            var visible = source.NewChannelsVisible && !visibleDupKeys.Contains(dk);
            if (visible && rules is not null
                && rules(new ChannelFacts(sc.Name, sc.Name, sc.Group, source.Id, CountryDetector.Detect(sc.Name, sc.Group), true, string.Empty)))
            {
                visible = false;
                ruleHidden++;
            }

            if (visible)
            {
                visibleDupKeys.Add(dk);
            }

            cfg.Channels.Add(new ChannelEntry
            {
                Id = "src-" + source.Id + "-" + ShortHash(sc.Key),
                SourceId = source.Id,
                SourceKey = sc.Key,
                Name = string.Empty,
                Enabled = visible
            });
            added++;
        }

        if (ruleHidden > 0)
        {
            _logger.LogInformation("Public TV: {Count} new channels of source {Name} disabled by saved rules", ruleHidden, source.Name);
        }

        return added;
    }

    /// <summary>Builds the M3U playlist.</summary>
    /// <param name="serverBase">Base URL for stream endpoints (no trailing slash).</param>
    /// <param name="withSources">Include source channels (request carried a valid access key).</param>
    /// <returns>M3U text.</returns>
    public string BuildM3u(string serverBase, bool withSources)
    {
        var cfg = GetConfig();
        var group = Attr(string.IsNullOrWhiteSpace(cfg.DisplayTitle) ? "Public TV" : cfg.DisplayTitle.Trim());
        var sb = new StringBuilder();
        sb.Append("#EXTM3U\n");
        foreach (var c in GetPlaylistChannels(withSources))
        {
            var url = StreamUrlsOf(cfg, c, serverBase)[0];

            sb.Append("#EXTINF:-1")
                .Append(" tvg-id=\"").Append(Attr(c.TvgId)).Append('"')
                .Append(" tvg-chno=\"").Append(c.Number.ToString(CultureInfo.InvariantCulture)).Append('"')
                .Append(" tvg-name=\"").Append(Attr(c.Name)).Append('"');
            if (!string.IsNullOrEmpty(c.Logo))
            {
                sb.Append(" tvg-logo=\"").Append(Attr(c.Logo)).Append('"');
            }

            sb.Append(" group-title=\"").Append(c.Group.Length > 0 ? Attr(c.Group) : group).Append("\",").Append(c.Name.Replace(',', ' ')).Append('\n');
            sb.Append(url).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// Gets the URL(s) under which a channel appears in the M3U (first = current). Catalog/custom channels without
    /// the quality proxy may have appeared under any of their URLs (fallback activation changes the first URL).
    /// </summary>
    /// <param name="cfg">Configuration.</param>
    /// <param name="c">Channel.</param>
    /// <param name="serverBase">Base URL for stream endpoints (no trailing slash).</param>
    /// <returns>URLs (never empty for listed channels).</returns>
    public static IReadOnlyList<string> StreamUrlsOf(PluginConfiguration cfg, EffectiveChannel c, string serverBase)
    {
        if (c.IsSource)
        {
            return [serverBase + "/PublicTv/src/" + Uri.EscapeDataString(c.Id) + (c.Upstream?.IsHls == true ? ".m3u8" : ".ts")
                    + "?k=" + Uri.EscapeDataString(cfg.AccessKey)];
        }

        return cfg.UseBestQualityProxy
            ? [serverBase + "/PublicTv/stream/" + Uri.EscapeDataString(c.Id) + ".m3u8"]
            : c.Urls.Count > 0 ? c.Urls : [string.Empty];
    }

    /// <summary>Exportable channel (no secrets: source channels are exported as reference only).</summary>
    public sealed class ExportChannel
    {
        public string? Id { get; set; }

        public string? Name { get; set; }

        public bool Enabled { get; set; } = true;

        public int Number { get; set; }

        public string? Url { get; set; }

        public List<string>? FallbackUrls { get; set; }

        public string? LogoUrl { get; set; }

        public string? EpgId { get; set; }

        public string? Group { get; set; }

        public string? Category { get; set; }

        public string? SourceId { get; set; }

        public string? SourceKey { get; set; }
    }

    /// <summary>Exports the channel list.</summary>
    /// <returns>Channels.</returns>
    public List<ExportChannel> ExportList()
        => GetConfig().Channels.Select(c => new ExportChannel
        {
            Id = c.Id,
            Name = c.Name,
            Enabled = c.Enabled,
            Number = c.Number,
            Url = c.SourceId.Length > 0 ? null : c.Url,
            FallbackUrls = c.SourceId.Length > 0 ? null : c.FallbackUrls.ToList(),
            LogoUrl = c.LogoUrl,
            EpgId = c.EpgId,
            Group = c.Group,
            Category = c.Category,
            SourceId = c.SourceId.Length > 0 ? c.SourceId : null,
            SourceKey = c.SourceId.Length > 0 ? c.SourceKey : null
        }).ToList();

    /// <summary>Exports all non-source channels as M3U with direct URLs (hidden ones carry x-enabled="0").</summary>
    /// <returns>M3U.</returns>
    public string ExportM3u()
    {
        var sb = new StringBuilder("#EXTM3U\n");
        foreach (var c in GetEffectiveChannels().Where(c => !c.IsSource))
        {
            var e = GetConfig().Channels.First(x => x.Id == c.Id);
            sb.Append("#EXTINF:-1 tvg-id=\"").Append(Attr(c.EpgId)).Append('"');
            if (e.Number > 0)
            {
                sb.Append(" tvg-chno=\"").Append(e.Number.ToString(CultureInfo.InvariantCulture)).Append('"');
            }

            sb.Append(" tvg-logo=\"").Append(Attr(c.Logo)).Append('"')
              .Append(" group-title=\"").Append(Attr(c.Group)).Append('"')
              .Append(" x-category=\"").Append(Attr(c.Category ?? string.Empty)).Append('"')
              .Append(" x-enabled=\"").Append(e.Enabled ? "1" : "0").Append('"')
              .Append(" x-fallbacks=\"").Append(Attr(string.Join(' ', e.FallbackUrls))).Append("\",")
              .Append(c.Name.Replace(',', ' ')).Append('\n')
              .Append(e.Url).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>Parses an M3U into importable channels.</summary>
    /// <param name="text">M3U text.</param>
    /// <returns>Channels.</returns>
    public static List<ExportChannel> ParseM3uForImport(string text)
    {
        var list = new List<ExportChannel>();
        string? extinf = null;
        foreach (var raw in text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                extinf = line;
                continue;
            }

            if (line.Length == 0 || line.StartsWith('#') || extinf is null || !IsValidStreamUrl(line))
            {
                continue;
            }

            var a = ImportAttrRegex().Matches(extinf).ToDictionary(m => m.Groups[1].Value.ToLowerInvariant(), m => m.Groups[2].Value);
            var comma = extinf.LastIndexOf(',');
            var name = comma >= 0 ? extinf[(comma + 1)..].Trim() : string.Empty;
            var tvgId = a.GetValueOrDefault("tvg-id") ?? string.Empty;
            int.TryParse(a.GetValueOrDefault("tvg-chno"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chno);
            list.Add(new ExportChannel
            {
                Name = name.Length > 0 ? name : a.GetValueOrDefault("tvg-name") ?? tvgId,
                Url = line,
                LogoUrl = a.GetValueOrDefault("tvg-logo"),
                EpgId = ParseEpgId(tvgId).Kind == EpgSource.None ? string.Empty : tvgId,
                Number = chno > 0 ? chno : 0,
                Group = a.GetValueOrDefault("group-title"),
                Category = a.GetValueOrDefault("x-category"),
                Enabled = a.GetValueOrDefault("x-enabled") != "0",
                FallbackUrls = (a.GetValueOrDefault("x-fallbacks") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList()
            });
            extinf = null;
        }

        return list;
    }

    /// <summary>Imports channels (JSON or parsed M3U).</summary>
    /// <param name="items">Channels.</param>
    /// <param name="replace">Replace the list (source channels stay) or append (existing URLs are skipped).</param>
    /// <returns>(imported, skipped, error).</returns>
    public (int Imported, int Skipped, string? Error) Import(IReadOnlyList<ExportChannel> items, bool replace)
    {
        var imported = 0;
        var skipped = 0;
        string? error = null;
        Mutate(cfg =>
        {
            var keep = replace ? cfg.Channels.Where(c => c.SourceId.Length > 0).ToList() : cfg.Channels.ToList();
            var ids = new HashSet<string>(keep.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
            var urls = new HashSet<string>(keep.Where(c => c.SourceId.Length == 0).Select(c => c.Url), StringComparer.OrdinalIgnoreCase);
            var bySource = keep.Where(c => c.SourceId.Length > 0).ToDictionary(c => c.SourceId + "|" + c.SourceKey, StringComparer.Ordinal);
            var result = replace ? new List<ChannelEntry>() : keep;
            var placedSource = new HashSet<string>(StringComparer.Ordinal);

            foreach (var it in items)
            {
                if (!string.IsNullOrEmpty(it.SourceId))
                {
                    // Reference to an existing source channel: apply overrides, keep position.
                    if (bySource.TryGetValue(it.SourceId + "|" + it.SourceKey, out var sc))
                    {
                        sc.Name = it.Name ?? string.Empty;
                        sc.Enabled = it.Enabled;
                        sc.Number = Math.Max(0, it.Number);
                        sc.LogoUrl = it.LogoUrl ?? string.Empty;
                        sc.EpgId = it.EpgId ?? string.Empty;
                        sc.Group = it.Group ?? string.Empty;
                        sc.Category = it.Category ?? string.Empty;
                        if (replace && placedSource.Add(sc.Id))
                        {
                            result.Add(sc);
                        }

                        imported++;
                    }
                    else
                    {
                        skipped++;
                    }

                    continue;
                }

                var url = (it.Url ?? string.Empty).Trim();
                if (!IsValidStreamUrl(url) || !urls.Add(url))
                {
                    skipped++;
                    continue;
                }

                var id = !string.IsNullOrWhiteSpace(it.Id) && IdRegex().IsMatch(it.Id!) && !it.Id!.StartsWith("src-", StringComparison.Ordinal) && !ids.Contains(it.Id!)
                    ? it.Id! : NewCustomId(it.Name ?? "channel", url);
                ids.Add(id);
                result.Add(new ChannelEntry
                {
                    Id = id,
                    Name = (it.Name ?? string.Empty).Trim(),
                    Enabled = it.Enabled,
                    Builtin = ChannelCatalog.Find(id) is not null,
                    Number = Math.Clamp(it.Number, 0, 99999),
                    Url = url,
                    FallbackUrls = (it.FallbackUrls ?? new List<string>()).Where(IsValidStreamUrl).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    LogoUrl = (it.LogoUrl ?? string.Empty).Trim(),
                    EpgId = (it.EpgId ?? string.Empty).Trim(),
                    Group = (it.Group ?? string.Empty).Trim(),
                    Category = (it.Category ?? string.Empty).Trim()
                });
                imported++;
            }

            if (replace)
            {
                result.AddRange(keep.Where(c => !placedSource.Contains(c.Id)));
            }

            if (result.Count == 0)
            {
                error = "Nothing to import / Nichts zu importieren";
                return;
            }

            EnforceSingleDuplicate(result);
            cfg.Channels = result;
        });

        return (imported, skipped, error);
    }

    /// <summary>Checks whether a URL is an absolute http(s) URL.</summary>
    /// <param name="url">URL.</param>
    /// <returns>True if valid.</returns>
    public static bool IsValidStreamUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u)
           && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    /// <summary>
    /// Duplicate key: lower case, without quality suffixes (HD, FHD, UHD, 4K, SD), bracketed parts and punctuation.
    /// "Das Erste HD" and "Das Erste" share a key.
    /// </summary>
    /// <param name="name">Channel name.</param>
    /// <returns>Key.</returns>
    public static string DupKeyOf(string name)
    {
        var s = name.ToLowerInvariant();
        s = BracketRegex().Replace(s, " ");
        s = QualityRegex().Replace(s, " ");
        s = NonAlnumRegex().Replace(s, string.Empty);
        return s;
    }

    /// <summary>Short stable hash (8 hex chars).</summary>
    /// <param name="value">Value.</param>
    /// <returns>Hash.</returns>
    public static string ShortHash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8].ToLowerInvariant();

    /// <summary>Within each duplicate group only the first visible channel (list order) stays visible.</summary>
    private int EnforceSingleDuplicate(List<ChannelEntry> channels)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hidden = 0;
        foreach (var c in channels.Where(c => c.Enabled))
        {
            var name = c.Name;
            if (name.Length == 0)
            {
                name = c.SourceId.Length > 0 ? _sourceCache.Find(c.SourceId, c.SourceKey)?.Name ?? c.SourceKey : c.Id;
            }

            var key = DupKeyOf(name);
            if (key.Length > 0 && !seen.Add(key))
            {
                c.Enabled = false;
                hidden++;
            }
        }

        return hidden;
    }

    private static string Attr(string s) => s.Replace("\"", "'", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static string NewCustomId(string name, string url)
    {
        var slug = SlugRegex().Replace(name.ToLowerInvariant(), "-").Trim('-');
        if (slug.Length > 24)
        {
            slug = slug[..24];
        }

        return "custom-" + (slug.Length > 0 ? slug + "-" : string.Empty) + ShortHash(url);
    }

    /// <summary>
    /// Applies the template on first start only, migrates old configurations, removes duplicate ids and creates
    /// the access key. Never overwrites user data. Returns true if something changed.
    /// </summary>
    private bool Normalize(PluginConfiguration cfg)
    {
        var changed = false;
        cfg.Channels ??= new List<ChannelEntry>();
        cfg.Sources ??= new List<SourceEntry>();
        cfg.Rules ??= new List<FilterRule>();

        if (string.IsNullOrEmpty(cfg.AccessKey))
        {
            cfg.AccessKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            changed = true;
        }

        if (!cfg.Initialized)
        {
            if (cfg.Channels.Count == 0)
            {
                cfg.Channels = ChannelCatalog.Channels.Select(FromTemplate).ToList();
                cfg.CatalogVersion = ChannelCatalog.Version;
                _logger.LogInformation("Public TV: template with {Count} channels applied (first start)", cfg.Channels.Count);
            }

            cfg.Initialized = true;
            changed = true;
        }

        if (cfg.ConfigVersion < 2)
        {
            // v1 stored template channels as references to the catalog: copy the values once.
            foreach (var c in cfg.Channels.Where(c => c.Builtin && c.SourceId.Length == 0))
            {
                var cat = ChannelCatalog.Find(c.Id);
                if (cat is null)
                {
                    continue;
                }

                var t = FromTemplate(cat);
                if (c.Url.Length == 0)
                {
                    c.Url = t.Url;
                    foreach (var f in t.FallbackUrls.Where(f => !c.FallbackUrls.Contains(f, StringComparer.OrdinalIgnoreCase)))
                    {
                        c.FallbackUrls.Add(f);
                    }
                }

                if (c.LogoUrl.Length == 0)
                {
                    c.LogoUrl = t.LogoUrl;
                }

                if (c.EpgId.Length == 0)
                {
                    c.EpgId = t.EpgId;
                }

                if (c.Category.Length == 0)
                {
                    c.Category = t.Category;
                }

                if (c.Name.Length == 0)
                {
                    c.Name = t.Name;
                }
            }

            cfg.ConfigVersion = 2;
            changed = true;
        }

        var sourceIds = new HashSet<string>(cfg.Sources.Select(s => s.Id), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dedup = new List<ChannelEntry>();
        foreach (var c in cfg.Channels)
        {
            if (string.IsNullOrWhiteSpace(c.Id) || !seen.Add(c.Id)
                || (c.SourceId.Length > 0 && !sourceIds.Contains(c.SourceId)))
            {
                changed = true;
                continue;
            }

            c.FallbackUrls ??= new List<string>();
            c.EpgId ??= string.Empty;
            c.Group ??= string.Empty;
            c.Category ??= string.Empty;
            dedup.Add(c);
        }

        if (dedup.Count != cfg.Channels.Count)
        {
            cfg.Channels = dedup;
        }

        return changed;
    }

    [GeneratedRegex(@"([A-Za-z0-9\-_]+)=""([^""]*)""")]
    private static partial Regex ImportAttrRegex();



    [GeneratedRegex("^[a-z0-9][a-z0-9_.-]{0,63}$")]
    private static partial Regex IdRegex();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugRegex();

    [GeneratedRegex(@"[\(\[\{][^\)\]\}]*[\)\]\}]")]
    private static partial Regex BracketRegex();

    [GeneratedRegex(@"\b(hd|fhd|uhd|sd|4k|hevc|h265|720p|1080p|2160p|50fps)\b")]
    private static partial Regex QualityRegex();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonAlnumRegex();
}

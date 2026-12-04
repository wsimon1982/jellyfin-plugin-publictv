using System.Text.RegularExpressions;
using Jellyfin.Plugin.PublicTv.Configuration;

namespace Jellyfin.Plugin.PublicTv.Services;

/// <summary>Detects a country/region code from channel name prefixes ("UK|", "DE┃", "[US]", "FR:") or the group.</summary>
public static partial class CountryDetector
{
    // Uppercase tokens that look like a prefix but are no country.
    private static readonly HashSet<string> NotCountries = new(StringComparer.Ordinal)
    {
        "HD", "FHD", "UHD", "SD", "HQ", "LQ", "VIP", "PPV", "VOD", "NEW", "TV", "THE", "MIX", "ALL", "XXX", "EPG", "RAW", "LIVE", "BBC", "ITV", "CNN", "RTL", "ARD", "ZDF", "NDR", "WDR", "MDR", "SWR", "TNT", "ESPN", "HBO", "AMC", "FOX", "NBC", "CBS", "ABC", "MTV", "VH1", "SKY", "DAZN", "NHL", "NBA", "NFL", "MLB", "UFC", "WWE"
    };

    // Three-letter prefixes are only accepted when known ("USA|", "GER:"), everything else may be a channel name.
    private static readonly Dictionary<string, string> ThreeLetter = new(StringComparer.Ordinal)
    {
        ["USA"] = "US", ["GER"] = "DE", ["DEU"] = "DE", ["GBR"] = "UK", ["ENG"] = "UK", ["FRA"] = "FR", ["ITA"] = "IT", ["ESP"] = "ES",
        ["POL"] = "PL", ["TUR"] = "TR", ["NLD"] = "NL", ["AUT"] = "AT", ["SUI"] = "CH", ["CHE"] = "CH", ["POR"] = "PT", ["PRT"] = "PT",
        ["CAN"] = "CA", ["BEL"] = "BE", ["SWE"] = "SE", ["NOR"] = "NO", ["DEN"] = "DK", ["DNK"] = "DK", ["GRE"] = "GR", ["ARA"] = "AR"
    };

    // Full names in group titles ("UNITED KINGDOM", "Deutschland").
    private static readonly (string Word, string Code)[] Names =
    [
        ("UNITED KINGDOM", "UK"), ("ENGLAND", "UK"), ("BRITISH", "UK"), ("GERMANY", "DE"), ("DEUTSCHLAND", "DE"), ("GERMAN", "DE"),
        ("UNITED STATES", "US"), ("USA", "US"), ("AMERICA", "US"), ("FRANCE", "FR"), ("FRENCH", "FR"), ("ITALY", "IT"), ("ITALIA", "IT"),
        ("SPAIN", "ES"), ("ESPAÑA", "ES"), ("ESPANA", "ES"), ("NETHERLANDS", "NL"), ("NEDERLAND", "NL"), ("POLAND", "PL"), ("POLSKA", "PL"),
        ("TURKEY", "TR"), ("TÜRKIYE", "TR"), ("TURKIYE", "TR"), ("AUSTRIA", "AT"), ("ÖSTERREICH", "AT"), ("SWITZERLAND", "CH"), ("SCHWEIZ", "CH"),
        ("PORTUGAL", "PT"), ("CANADA", "CA"), ("BELGIUM", "BE"), ("SWEDEN", "SE"), ("NORWAY", "NO"), ("DENMARK", "DK"), ("GREECE", "GR"),
        ("ARABIC", "AR"), ("INDIA", "IN"), ("ALBANIA", "AL"), ("ROMANIA", "RO")
    ];

    /// <summary>Gets the detected code (upper case, "GB" → "UK") or an empty string.</summary>
    /// <param name="name">Channel name.</param>
    /// <param name="group">Group title / category.</param>
    /// <returns>Code or "".</returns>
    public static string Detect(string? name, string? group)
    {
        var c = FromPrefix(name);
        if (c.Length == 0)
        {
            c = FromPrefix(group);
        }

        if (c.Length == 0 && !string.IsNullOrEmpty(group))
        {
            var g = group.ToUpperInvariant();
            var words = WordRegex().Matches(g).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
            foreach (var (word, code) in Names)
            {
                if (word.Contains(' ', StringComparison.Ordinal) ? g.Contains(word, StringComparison.Ordinal) : words.Contains(word))
                {
                    c = code;
                    break;
                }
            }
        }

        return Aliases.TryGetValue(c, out var alias) ? alias : c;
    }

    // Prefixes that providers use for something else: GB = UK, EN = English-language (UK) channels, KU = Kuwait.
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["GB"] = "UK", ["EN"] = "UK", ["KU"] = "KW"
    };

    private static string FromPrefix(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return string.Empty;
        }

        var m = BracketRegex().Match(s);
        if (!m.Success)
        {
            m = SeparatorRegex().Match(s);
        }

        if (!m.Success)
        {
            return string.Empty;
        }

        var code = m.Groups[1].Value;
        if (code.Length == 3)
        {
            return ThreeLetter.TryGetValue(code, out var two) ? two : string.Empty;
        }

        return NotCountries.Contains(code) ? string.Empty : code;
    }

    // "[UK] BBC", "(DE) ARD"
    [GeneratedRegex(@"^\s*[\[(]\s*([A-Z]{2,3})\s*[\])]")]
    private static partial Regex BracketRegex();

    // "UK| BBC", "|UK| BBC", "DE┃ ARD", "FR: TF1", "US - CNN", "UK » ITV"
    [GeneratedRegex(@"^\s*[|┃│]?\s*([A-Z]{2,3})\s*(?:[|┃│:»•]|\s-\s)")]
    private static partial Regex SeparatorRegex();

    [GeneratedRegex(@"[\p{L}]+")]
    private static partial Regex WordRegex();
}

/// <summary>Detects the quality of a channel variant from its name ("4K", "FHD", "HD", "SD").</summary>
public static partial class QualityDetector
{
    /// <summary>Gets a short quality label and the assumed video height (unknown = "", 720).</summary>
    /// <param name="name">Channel name.</param>
    /// <returns>(label, height).</returns>
    public static (string Label, int Height) Detect(string? name)
    {
        var n = (name ?? string.Empty).ToUpperInvariant();
        var hevc = HevcRegex().IsMatch(n) ? " HEVC" : string.Empty;
        if (UhdRegex().IsMatch(n))
        {
            return ("4K" + hevc, 2160);
        }

        if (FhdRegex().IsMatch(n))
        {
            return ("FHD" + hevc, 1080);
        }

        if (HdRegex().IsMatch(n))
        {
            return ("HD" + hevc, 720);
        }

        if (SdRegex().IsMatch(n))
        {
            return ("SD" + hevc, 576);
        }

        return (hevc.Trim(), 720);
    }

    /// <summary>Ranks a variant for automatic replacement: the highest height up to the configured maximum wins,
    /// heavier ones (above the maximum) come after all that fit.</summary>
    /// <param name="height">Variant height.</param>
    /// <param name="maxHeight">Configured maximum (0 = unlimited).</param>
    /// <returns>Score (higher = better).</returns>
    public static int Score(int height, int maxHeight) => maxHeight <= 0 || height <= maxHeight ? height : maxHeight - (height - maxHeight) / 10 - 1000;

    [GeneratedRegex(@"\b(4K|UHD|2160P?)\b")]
    private static partial Regex UhdRegex();

    [GeneratedRegex(@"\b(FHD|1080P?|FULL ?HD)\b")]
    private static partial Regex FhdRegex();

    [GeneratedRegex(@"\b(HD|720P?)\b")]
    private static partial Regex HdRegex();

    [GeneratedRegex(@"\b(SD|576P?|480P?)\b")]
    private static partial Regex SdRegex();

    [GeneratedRegex(@"\b(HEVC|H\.?265)\b")]
    private static partial Regex HevcRegex();
}

/// <summary>
/// Multi-value filter field: values separated by line breaks; a first line "!" means "all except these".
/// A single value without line break (older rules) is a one-element include list.
/// </summary>
public sealed class ListSpec
{
    private ListSpec(bool exclude, HashSet<string> values)
    {
        Exclude = exclude;
        Values = values;
    }

    /// <summary>Gets a value indicating whether the values are excluded (else included).</summary>
    public bool Exclude { get; }

    /// <summary>Gets the values.</summary>
    public HashSet<string> Values { get; }

    /// <summary>Gets a value indicating whether the spec matches everything.</summary>
    public bool IsAll => Exclude && Values.Count == 0;

    /// <summary>Parses a spec (null/empty = all).</summary>
    /// <param name="spec">Text.</param>
    /// <returns>Spec.</returns>
    public static ListSpec Parse(string? spec)
    {
        var lines = (spec ?? string.Empty).Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');
        var exclude = lines.Length > 0 && lines[0].Trim() == "!";
        var values = new HashSet<string>(lines.Skip(exclude ? 1 : 0).Select(l => l.Trim()).Where(l => l.Length > 0), StringComparer.OrdinalIgnoreCase);
        return new ListSpec(exclude || values.Count == 0, values);
    }

    /// <summary>Checks a value.</summary>
    /// <param name="value">Value.</param>
    /// <returns>True if it matches.</returns>
    public bool Matches(string value) => Values.Contains(value) != Exclude;

    /// <summary>Short text ("DE, AT" or "all except DE, AT").</summary>
    /// <returns>Text.</returns>
    public string Describe() => (Exclude ? "≠ " : string.Empty) + string.Join(", ", Values.OrderBy(v => v, StringComparer.OrdinalIgnoreCase));
}

/// <summary>What a filter/rule is matched against.</summary>
/// <param name="Name">Display name.</param>
/// <param name="SourceName">Name of the channel in its source (may be empty).</param>
/// <param name="Group">Group (own group, else group-title / Xtream category).</param>
/// <param name="SourceId">Source id ("" = own list).</param>
/// <param name="Country">Detected country code ("" = none).</param>
/// <param name="Enabled">Channel is enabled.</param>
/// <param name="Status">Check status.</param>
public sealed record ChannelFacts(string Name, string SourceName, string Group, string SourceId, string Country, bool Enabled, string Status);

/// <summary>
/// Channel filter (config page + saved rules). Empty fields match everything. Same semantics as the filter bar:
/// text = case-insensitive substring of name/source name (or regex), source "own" = own list.
/// </summary>
public sealed class ChannelFilter
{
    public string? Query { get; set; }

    public bool Regex { get; set; }

    /// <summary>Gets or sets the sources (<see cref="ListSpec"/>; "own" = own list).</summary>
    public string? SourceId { get; set; }

    public string? Group { get; set; }

    /// <summary>Gets or sets the countries (<see cref="ListSpec"/>; "-" = channels without detected country).</summary>
    public string? Country { get; set; }

    /// <summary>Gets or sets the status: "" = all, "active", "disabled", "dead".</summary>
    public string? Status { get; set; }

    /// <summary>Gets a value indicating whether the filter restricts anything.</summary>
    public bool IsEmpty => string.IsNullOrWhiteSpace(Query) && string.IsNullOrEmpty(SourceId) && string.IsNullOrEmpty(Group)
                           && string.IsNullOrEmpty(Country) && string.IsNullOrEmpty(Status);

    /// <summary>Validates the filter (regex syntax).</summary>
    /// <returns>Error or null.</returns>
    public string? Validate()
    {
        if (!Regex || string.IsNullOrWhiteSpace(Query))
        {
            return null;
        }

        try
        {
            _ = new Regex(Query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            return null;
        }
        catch (ArgumentException)
        {
            return "Invalid regular expression / Ungültiger regulärer Ausdruck";
        }
    }

    /// <summary>Builds a matcher (compiles the regex once).</summary>
    /// <returns>Predicate.</returns>
    public Func<ChannelFacts, bool> Compile()
    {
        var q = (Query ?? string.Empty).Trim();
        Regex? rx = null;
        if (Regex && q.Length > 0)
        {
            rx = new Regex(q, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        }

        var src = ListSpec.Parse(SourceId);
        var group = ListSpec.Parse(Group);
        var country = ListSpec.Parse(Country);
        var status = Status ?? string.Empty;
        return f =>
        {
            if (q.Length > 0)
            {
                bool hit;
                if (rx is not null)
                {
                    try
                    {
                        hit = rx.IsMatch(f.Name) || (f.SourceName.Length > 0 && rx.IsMatch(f.SourceName));
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        hit = false;
                    }
                }
                else
                {
                    hit = f.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || f.SourceName.Contains(q, StringComparison.OrdinalIgnoreCase);
                }

                if (!hit)
                {
                    return false;
                }
            }

            if (!src.IsAll && !src.Matches(f.SourceId.Length == 0 ? "own" : f.SourceId))
            {
                return false;
            }

            if (!group.IsAll && !group.Matches(f.Group))
            {
                return false;
            }

            if (!country.IsAll && !country.Matches(f.Country.Length == 0 ? "-" : f.Country))
            {
                return false;
            }

            return status switch
            {
                "active" => f.Enabled,
                "disabled" => !f.Enabled,
                "dead" => f.Status == "defekt",
                _ => true
            };
        };
    }
}

/// <summary>Country/group selection of a source (preview dialog when adding/editing a source).</summary>
public static class SourceSelection
{
    /// <summary>Country code for channels without detected country.</summary>
    public const string NoCountry = "-";

    /// <summary>Gets the country code of a source channel ("-" if none).</summary>
    /// <param name="c">Channel.</param>
    /// <returns>Code.</returns>
    public static string CountryOf(SourceChannel c)
    {
        var code = CountryDetector.Detect(c.Name, c.Group);
        return code.Length == 0 ? NoCountry : code;
    }

    /// <summary>Gets the key of a group inside a country ("UK\tUK | Sports").</summary>
    /// <param name="country">Country code.</param>
    /// <param name="group">Group.</param>
    /// <returns>Key.</returns>
    public static string GroupKey(string country, string group) => country + "\t" + group;

    /// <summary>Checks whether a channel is selected (always true without active selection).</summary>
    /// <param name="s">Source.</param>
    /// <param name="c">Channel.</param>
    /// <returns>True if taken over.</returns>
    public static bool IsSelected(SourceEntry s, SourceChannel c)
    {
        if (!s.SelectionActive)
        {
            return true;
        }

        var country = CountryOf(c);
        return s.SelectedCountries.Contains(country, StringComparer.OrdinalIgnoreCase)
               || s.SelectedGroups.Contains(GroupKey(country, c.Group), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Counts channels per country and group (largest first) for the selection dialog.</summary>
    /// <param name="channels">Channels.</param>
    /// <returns>Countries with groups.</returns>
    public static List<CountrySummary> Summarize(IEnumerable<SourceChannel> channels)
        => channels
            .Where(c => !SeparatorDetector.IsSeparator(c.Name))
            .GroupBy(CountryOf, StringComparer.OrdinalIgnoreCase)
            .Select(g => new CountrySummary(
                g.Key,
                g.Count(),
                g.GroupBy(c => c.Group, StringComparer.OrdinalIgnoreCase)
                    .Select(x => new GroupSummary(x.Key, x.Count()))
                    .OrderByDescending(x => x.Count).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList()))
            .OrderBy(c => c.Code == NoCountry ? 1 : 0).ThenByDescending(c => c.Count).ThenBy(c => c.Code, StringComparer.Ordinal)
            .ToList();
}

/// <summary>Channels of one country in a source.</summary>
/// <param name="Code">Country code ("-" = none).</param>
/// <param name="Count">Number of channels.</param>
/// <param name="Groups">Groups.</param>
public sealed record CountrySummary(string Code, int Count, List<GroupSummary> Groups);

/// <summary>Channels of one group.</summary>
/// <param name="Name">Group name ("" = without group).</param>
/// <param name="Count">Number of channels.</param>
public sealed record GroupSummary(string Name, int Count);

/// <summary>
/// Detects provider separator rows that are no channels ("☰☰☰☰ UK┃ MOTOR SPORTS ☰☰☰☰", "##### DE #####",
/// "----- SPORT -----", "★★★ SPORT ★★★", "▬▬▬▬▬▬").
/// </summary>
public static class SeparatorDetector
{
    // Characters that belong to normal channel names and never count as frame characters.
    private const string ContentPunctuation = "()[]{}&'’!?,.%$€£@\"+:/";

    /// <summary>Checks whether a name is a separator row: no letters/digits at all, mostly frame characters, frame
    /// runs at both ends (2+ each), or a run of 3+ frame characters at the start or the end.</summary>
    /// <param name="name">Name.</param>
    /// <returns>True for a separator row.</returns>
    public static bool IsSeparator(string? name)
    {
        var s = (name ?? string.Empty).Trim();
        if (s.Length == 0)
        {
            return false;
        }

        var alnum = s.Count(char.IsLetterOrDigit);
        if (alnum == 0)
        {
            return true;
        }

        var frame = s.Count(IsFrame);
        var nonSpace = s.Count(c => !char.IsWhiteSpace(c));
        if (frame >= 4 && frame * 2 >= nonSpace)
        {
            return true;
        }

        var lead = Run(s);
        var trail = Run(new string(s.Reverse().ToArray()));
        return (lead >= 2 && trail >= 2) || lead >= 3 || trail >= 3;
    }

    /// <summary>Gets a value indicating whether a character is a frame/separator character.</summary>
    /// <param name="c">Character.</param>
    /// <returns>True if frame character.</returns>
    public static bool IsFrame(char c)
        => !char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c) && !char.IsSurrogate(c) && ContentPunctuation.IndexOf(c) < 0;

    // Number of frame characters at the start (spaces between them are skipped).
    private static int Run(string s)
    {
        var n = 0;
        foreach (var c in s)
        {
            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            if (!IsFrame(c))
            {
                break;
            }

            n++;
        }

        return n;
    }
}

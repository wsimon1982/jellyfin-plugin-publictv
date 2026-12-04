using Jellyfin.Plugin.PublicTv.Configuration;
using Jellyfin.Plugin.PublicTv.Services;
using Xunit;

namespace Jellyfin.Plugin.PublicTv.Tests;

public class BulkTests
{
    [Theory]
    [InlineData("UK| BBC One", "", "UK")]
    [InlineData("UK: Sports One", "", "UK")]
    [InlineData("DE┃ Das Erste", "", "DE")]
    [InlineData("[US] CNN", "", "US")]
    [InlineData("|FR| TF1", "", "FR")]
    [InlineData("GB | ITV", "", "UK")]
    [InlineData("USA| Fox", "", "US")]
    [InlineData("US - ESPN", "", "US")]
    [InlineData("BBC One", "UK | Entertainment", "UK")]
    [InlineData("Rai 1", "ITALIA", "IT")]
    [InlineData("Das Erste", "Deutschland HD", "DE")]
    [InlineData("HD| Something", "", "")]
    [InlineData("BBC: News", "", "")]
    [InlineData("TOP| Mix", "Music", "")]
    [InlineData("Das Erste HD", "", "")]
    [InlineData("ZDF", "", "")]
    public void Country_FromPrefixOrGroup(string name, string group, string expected)
        => Assert.Equal(expected, CountryDetector.Detect(name, group));

    [Fact]
    public void Filter_CombinesTextSourceGroupCountryStatus()
    {
        var uk = new ChannelFacts("UK| BBC One", "UK| BBC One", "UK | Entertainment", "src1", "UK", true, "ok");
        var de = new ChannelFacts("DE┃ ZDF", "DE┃ ZDF", "DE | News", "src1", "DE", false, "defekt");
        var own = new ChannelFacts("Das Erste", string.Empty, string.Empty, string.Empty, string.Empty, true, "ok");

        Assert.True(new ChannelFilter { Query = "bbc" }.Compile()(uk));
        Assert.False(new ChannelFilter { Query = "bbc" }.Compile()(de));
        Assert.True(new ChannelFilter { Query = "^(UK|DE)", Regex = true }.Compile()(de));
        Assert.False(new ChannelFilter { Query = "^(UK|DE)", Regex = true }.Compile()(own));
        Assert.True(new ChannelFilter { SourceId = "own" }.Compile()(own));
        Assert.False(new ChannelFilter { SourceId = "own" }.Compile()(uk));
        Assert.True(new ChannelFilter { Group = "uk | entertainment" }.Compile()(uk));
        Assert.True(new ChannelFilter { Country = "-" }.Compile()(own));
        Assert.False(new ChannelFilter { Country = "UK", Status = "disabled" }.Compile()(uk));
        Assert.True(new ChannelFilter { Status = "dead" }.Compile()(de));
        Assert.True(new ChannelFilter().IsEmpty);
        Assert.NotNull(new ChannelFilter { Query = "([", Regex = true }.Validate());
    }

    [Fact]
    public void Rules_MatchNewChannels_InvalidOrEmptyRulesIgnored()
    {
        var rules = ChannelService.CompileRules(
        [
            new FilterRule { Country = "UK" },
            new FilterRule { Query = "([", Regex = true },
            new FilterRule()
        ]);
        Assert.NotNull(rules);
        Assert.True(rules!(new ChannelFacts("UK| Sports One", "UK| Sports One", "UK | Sports", "s", "UK", true, string.Empty)));
        Assert.False(rules(new ChannelFacts("DE┃ ARD", "DE┃ ARD", "DE | Sport", "s", "DE", true, string.Empty)));
        Assert.Null(ChannelService.CompileRules([]));
    }

    [Fact]
    public void Bulk_DisableEnableGroupMove_AndUndo()
    {
        var cfg = new PluginConfiguration
        {
            Channels = Enumerable.Range(1, 6).Select(i => new ChannelEntry { Id = "c" + i, Name = "Channel " + i, Enabled = true }).ToList()
        };
        var ids = new HashSet<string>(["c2", "c4"], StringComparer.OrdinalIgnoreCase);

        var (affected, _, error, snap) = ChannelService.ApplyBulk(cfg, "disable", ids, null, _ => 0);
        Assert.Null(error);
        Assert.Equal(2, affected);
        Assert.False(cfg.Channels.Single(c => c.Id == "c4").Enabled);

        // A change made meanwhile to another channel survives the undo.
        cfg.Channels.Single(c => c.Id == "c6").Enabled = false;
        ChannelService.RestoreBulk(cfg, snap!);
        Assert.True(cfg.Channels.Single(c => c.Id == "c4").Enabled);
        Assert.False(cfg.Channels.Single(c => c.Id == "c6").Enabled);
        cfg.Channels.Single(c => c.Id == "c6").Enabled = true;

        (affected, _, _, snap) = ChannelService.ApplyBulk(cfg, "bottom", ids, null, _ => 0);
        Assert.Equal(["c1", "c3", "c5", "c6", "c2", "c4"], cfg.Channels.Select(c => c.Id));
        ChannelService.RestoreBulk(cfg, snap!);
        Assert.Equal(["c1", "c2", "c3", "c4", "c5", "c6"], cfg.Channels.Select(c => c.Id));

        ChannelService.ApplyBulk(cfg, "top", new HashSet<string>(["c5"]), null, _ => 0);
        Assert.Equal("c5", cfg.Channels[0].Id);

        ChannelService.ApplyBulk(cfg, "group", ids, " UK ", _ => 0);
        Assert.Equal("UK", cfg.Channels.Single(c => c.Id == "c2").Group);
        Assert.Equal(string.Empty, cfg.Channels.Single(c => c.Id == "c1").Group);

        Assert.NotNull(ChannelService.ApplyBulk(cfg, "disable", new HashSet<string>(["nope"]), null, _ => 0).Error);
    }

    [Fact]
    public void Bulk_EnableRevertsOnNumberConflict()
    {
        var cfg = new PluginConfiguration
        {
            Channels =
            [
                new ChannelEntry { Id = "a", Enabled = true, Number = 5 },
                new ChannelEntry { Id = "b", Enabled = false, Number = 5 }
            ]
        };
        var (affected, _, error, snap) = ChannelService.ApplyBulk(cfg, "enable", new HashSet<string>(["b"]), null, _ => 0);
        Assert.NotNull(error);
        Assert.Equal(0, affected);
        Assert.Null(snap);
        Assert.False(cfg.Channels[1].Enabled);
    }

    [Fact]
    public void Bulk_TwelveThousandChannelsIsFast()
    {
        var cfg = new PluginConfiguration
        {
            Channels = Enumerable.Range(0, 12_000).Select(i => new ChannelEntry { Id = "src-x-" + i, Enabled = true }).ToList()
        };
        var ids = new HashSet<string>(cfg.Channels.Where((_, i) => i % 2 == 0).Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (affected, _, _, snap) = ChannelService.ApplyBulk(cfg, "disable", ids, null, _ => 0);
        ChannelService.RestoreBulk(cfg, snap!);
        sw.Stop();
        Assert.Equal(6000, affected);
        Assert.All(cfg.Channels, c => Assert.True(c.Enabled));
        Assert.True(sw.ElapsedMilliseconds < 2000, "bulk took " + sw.ElapsedMilliseconds + " ms");
    }

    [Fact]
    public void SourceSelection_SummaryAndWholeCountryOrSingleGroups()
    {
        var list = new List<SourceChannel>
        {
            new() { Key = "1", Name = "UK| BBC One", Group = "UK | Entertainment" },
            new() { Key = "2", Name = "UK| Sports One", Group = "UK | Sports" },
            new() { Key = "3", Name = "DE┃ ARD", Group = "DE | Sport" },
            new() { Key = "4", Name = "DE┃ ZDF", Group = "DE | News" },
            new() { Key = "5", Name = "[US] CNN", Group = "US | News" },
            new() { Key = "6", Name = "Music One", Group = "Music" }
        };
        var sum = SourceSelection.Summarize(list);
        Assert.Equal(["DE", "UK", "US", "-"], sum.Select(c => c.Code)); // largest first, ties by code, "no country" last
        Assert.Equal(2, sum[0].Count);
        Assert.Equal(2, sum[0].Groups.Count);

        var src = new SourceEntry { SelectionActive = false };
        Assert.All(list, c => Assert.True(SourceSelection.IsSelected(src, c)));

        src = new SourceEntry { SelectionActive = true, SelectedCountries = ["UK"], SelectedGroups = [SourceSelection.GroupKey("DE", "DE | Sport")] };
        Assert.Equal(["1", "2", "3"], list.Where(c => SourceSelection.IsSelected(src, c)).Select(c => c.Key));

        // A new group of a fully selected country is taken over, a new group of a partially selected one is not.
        Assert.True(SourceSelection.IsSelected(src, new SourceChannel { Name = "UK| New", Group = "UK | Kids" }));
        Assert.False(SourceSelection.IsSelected(src, new SourceChannel { Name = "DE┃ New", Group = "DE | Kinder" }));
    }
}

public class VariantTests
{
    [Theory]
    [InlineData("UK┃ MOTOR SPORTS 4K", "4K", 2160)]
    [InlineData("UK┃ MOTOR SPORTS HEVC FHD", "FHD HEVC", 1080)]
    [InlineData("DE┃ MAGENTA SPORT 17 HD", "HD", 720)]
    [InlineData("UK┃ MOTOR SPORTS SD", "SD", 576)]
    [InlineData("UK┃ FOOD NETWORK", "", 720)]
    public void Quality_FromName(string name, string label, int height)
        => Assert.Equal((label, height), QualityDetector.Detect(name));

    [Fact]
    public void Quality_ScorePrefersHighestWithinLimit()
    {
        Assert.True(QualityDetector.Score(1080, 1080) > QualityDetector.Score(720, 1080));
        Assert.True(QualityDetector.Score(720, 1080) > QualityDetector.Score(2160, 1080));
        Assert.True(QualityDetector.Score(2160, 0) > QualityDetector.Score(1080, 0));
    }

    [Theory]
    [InlineData("EN┃ TNT SPORTS BOX OFFICE FHD", "UK")]
    [InlineData("KU┃ KUWAIT TV 1 4K", "KW")]
    [InlineData("SU┃ SUDAN TV", "SU")]
    public void Country_Aliases(string name, string code) => Assert.Equal(code, CountryDetector.Detect(name, string.Empty));

    [Fact]
    public void ListSpec_IncludeExcludeAndLegacySingleValue()
    {
        Assert.True(ListSpec.Parse(string.Empty).IsAll);
        var inc = ListSpec.Parse("DE\nAT");
        Assert.True(inc.Matches("de"));
        Assert.False(inc.Matches("UK"));
        var exc = ListSpec.Parse("!\nDE\nAT\nCH\nUK");
        Assert.False(exc.Matches("DE"));
        Assert.True(exc.Matches("AR"));
        Assert.True(ListSpec.Parse("UK").Matches("UK"));
        var f = new ChannelFilter { Country = "!\nDE\nAT\nCH\nUK" }.Compile();
        Assert.True(f(new ChannelFacts("AR┃ X", "AR┃ X", "AR", "s", "AR", true, "ok")));
        Assert.False(f(new ChannelFacts("DE┃ X", "DE┃ X", "DE", "s", "DE", true, "ok")));
        Assert.True(new ChannelFilter { SourceId = "own" }.Compile()(new ChannelFacts("A", string.Empty, string.Empty, string.Empty, string.Empty, true, "ok")));
    }
}

public sealed class ReplaceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ptv-rep-" + Guid.NewGuid().ToString("N"));
    private readonly ChannelService _svc;

    public ReplaceTests()
    {
        var paths = new SecretTests.FakePaths(_dir);
        var cache = new SourceCache(new SecretProtector(paths), paths, Microsoft.Extensions.Logging.Abstractions.NullLogger<SourceCache>.Instance);
        _svc = new ChannelService(Microsoft.Extensions.Logging.Abstractions.NullLogger<ChannelService>.Instance, cache);
    }

    private static PluginConfiguration Cfg() => new()
    {
        MaxVideoHeight = 1080,
        Channels =
        [
            new ChannelEntry { Id = "other", Name = "Other", Enabled = true },
            new ChannelEntry { Id = "main", Name = "Motor Sports HD", Enabled = true, Number = 7, LogoUrl = "http://l/f1.png", EpgId = "src:x:f1", Status = "defekt" },
            new ChannelEntry { Id = "sd", Name = "Motor Sports SD", Enabled = false, Status = "ok" },
            new ChannelEntry { Id = "fhd", Name = "Motor Sports FHD", Enabled = false, Status = "ok" },
            new ChannelEntry { Id = "uhd", Name = "Motor Sports 4K", Enabled = false, Status = "ok" },
            new ChannelEntry { Id = "dead", Name = "Motor Sports HEVC", Enabled = false, Status = "defekt" }
        ]
    };

    [Fact]
    public void DeadMain_BestWorkingVariantTakesOverPositionNumberLogoEpg()
    {
        var cfg = Cfg();
        Assert.Equal(5, _svc.GroupOf(cfg, cfg.Channels[1]).Count);
        var r = _svc.TryAutoReplace(cfg, cfg.Channels.Single(c => c.Id == "sd"));
        Assert.NotNull(r);
        var fhd = r!.Value.NewMain;
        Assert.Equal("fhd", fhd.Id); // FHD within 1080 beats 4K and SD
        Assert.Equal(1, cfg.Channels.IndexOf(fhd));
        Assert.True(fhd.Enabled);
        Assert.Equal(7, fhd.Number);
        Assert.Equal("http://l/f1.png", fhd.LogoUrl);
        Assert.Equal("src:x:f1", fhd.EpgId);
        Assert.Equal("main", fhd.ReplacedFromId);
        Assert.False(cfg.Channels.Single(c => c.Id == "main").Enabled);

        // The original works again but was not chosen manually: no switch back.
        cfg.Channels.Single(c => c.Id == "main").Status = "ok";
        Assert.Null(_svc.TryAutoReplace(cfg, cfg.Channels.Single(c => c.Id == "main")));
    }

    [Fact]
    public void ManuallyChosenMain_TakesOverAgainWhenItWorks()
    {
        var cfg = Cfg();
        cfg.Channels.Single(c => c.Id == "main").ManualMain = true;
        _svc.TryAutoReplace(cfg, cfg.Channels.Single(c => c.Id == "sd"));
        var orig = cfg.Channels.Single(c => c.Id == "main");
        Assert.False(orig.Enabled);
        orig.Status = "ok";
        var back = _svc.TryAutoReplace(cfg, orig);
        Assert.NotNull(back);
        Assert.Equal("main", back!.Value.NewMain.Id);
        Assert.True(orig.Enabled);
        Assert.Equal(1, cfg.Channels.IndexOf(orig));
        Assert.Equal(7, orig.Number);
    }

    [Fact]
    public void NoWorkingVariant_OrForceShow_NoReplacement()
    {
        var cfg = Cfg();
        cfg.Channels.Where(c => c.Id is "sd" or "fhd" or "uhd").ToList().ForEach(c => c.Status = "warnung");
        Assert.Null(_svc.TryAutoReplace(cfg, cfg.Channels[2]));
        cfg = Cfg();
        cfg.Channels.Single(c => c.Id == "main").ForceShow = true;
        Assert.Null(_svc.TryAutoReplace(cfg, cfg.Channels[2]));
    }

    [Fact]
    public void BulkEnableOnGroup_EnablesOneChannel()
    {
        var cfg = Cfg();
        cfg.Channels.ForEach(c => c.Enabled = false);
        var ids = new HashSet<string>(cfg.Channels.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
        ChannelService.ApplyBulk(cfg, "enable", ids, null, _ => 0, c => ChannelService.DupKeyOf(c.Name));
        Assert.Equal(2, cfg.Channels.Count(c => c.Enabled)); // "Other" + one of the F1 group
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }
}

public class SeparatorTests
{
    [Theory]
    [InlineData("☰☰☰☰ UK┃ MOTOR SPORTS ☰☰☰☰")]
    [InlineData("##### DE #####")]
    [InlineData("----- SPORT -----")]
    [InlineData("★★★ HIGHLIGHTS ★★★")]
    [InlineData("★★★ SPORT")]
    [InlineData("SPORT ======")]
    [InlineData("▬▬▬▬▬▬▬▬")]
    [InlineData("UK┃ ☰☰☰☰ ┃UK┃ LIGUE 1 ☰☰☰☰")]
    [InlineData("== == == DE == == ==")]
    [InlineData("☰☰☰☰ UFC EVENT┃ ☰☰☰☰")]
    public void Separators(string name) => Assert.True(SeparatorDetector.IsSeparator(name));

    [Theory]
    [InlineData("UK┃ MOTOR SPORTS HD")]
    [InlineData("|UK| BBC One")]
    [InlineData("DE┃ PPV LIVE EVENT 2 |")]
    [InlineData("IE┃ RTE ONE +1")]
    [InlineData("MLB 18 :")]
    [InlineData("[US] CNN")]
    [InlineData("A&E (East)")]
    [InlineData("★ Star TV")]
    [InlineData("UK - BBC One")]
    [InlineData("Das Erste")]
    [InlineData("AR┃ الجزيرة")]
    [InlineData("")]
    public void RealChannels(string name) => Assert.False(SeparatorDetector.IsSeparator(name));

    [Fact]
    public void SelectionSummary_IgnoresSeparators()
    {
        var list = new List<SourceChannel>
        {
            new() { Name = "UK| BBC One", Group = "UK | General" },
            new() { Name = "##### UK #####", Group = "UK | General" }
        };
        Assert.Equal(1, SourceSelection.Summarize(list).Sum(c => c.Count));
    }
}

public class MergeTests
{
    private static System.Text.Json.JsonElement J(object v) => System.Text.Json.JsonSerializer.SerializeToElement(v);

    private static PluginConfiguration Cfg() => new()
    {
        Channels = Enumerable.Range(1, 5).Select(i => new ChannelEntry { Id = "c" + i, Name = "Channel " + i, Enabled = true, Url = "https://x/" + i + ".m3u8" }).ToList()
    };

    private static (int Applied, List<string> Conflicts, int Hidden, string? Error) Merge(PluginConfiguration cfg, ChannelMergeRequest r)
        => ChannelService.ApplyMerge(cfg, r, _ => 0, e => e.Name);

    [Fact]
    public void BackgroundStatusChanges_DoNotBlock_UserFieldsApplied()
    {
        var cfg = Cfg();
        // Meanwhile: checks write status, dead flags, counters (runtime state).
        cfg.Channels[0].Status = "defekt";
        cfg.Channels[0].FailCount = 3;
        cfg.Channels[1].LastCheckedUtc = DateTime.UtcNow;
        var r = Merge(cfg, new ChannelMergeRequest
        {
            Changes =
            [
                new() { Id = "c1", Field = "enabled", Base = J(true), Value = J(false) },
                new() { Id = "c2", Field = "name", Base = J("Channel 2"), Value = J("Zwei") }
            ]
        });
        Assert.Null(r.Error);
        Assert.Empty(r.Conflicts);
        Assert.Equal(2, r.Applied);
        Assert.False(cfg.Channels[0].Enabled);
        Assert.Equal("Zwei", cfg.Channels[1].Name);
        Assert.Equal("defekt", cfg.Channels[0].Status);
    }

    [Fact]
    public void SameFieldChangedElsewhere_IsRefused_OtherFieldsStillApplied()
    {
        var cfg = Cfg();
        cfg.Channels[2].Name = "Other window";
        cfg.Channels[3].Group = "Sport"; // other field of another channel changed elsewhere: no conflict
        var r = Merge(cfg, new ChannelMergeRequest
        {
            Changes =
            [
                new() { Id = "c3", Field = "name", Base = J("Channel 3"), Value = J("Mine") },
                new() { Id = "c4", Field = "number", Base = J(0), Value = J(44) }
            ]
        });
        Assert.Single(r.Conflicts);
        Assert.Equal("Other window", cfg.Channels[2].Name);
        Assert.Equal(44, cfg.Channels[3].Number);
        Assert.Equal("Sport", cfg.Channels[3].Group);
    }

    [Fact]
    public void Order_AutoReplacementSwapIsKept_NewServerChannelKeepsPlace()
    {
        var baseOrder = new List<string> { "a", "main", "b", "var" };
        // Server meanwhile: automatic replacement swapped main/var, and a new channel "n" arrived after "b".
        var current = new List<ChannelEntry>
        {
            new() { Id = "a" }, new() { Id = "var", ReplacedFromId = "main" }, new() { Id = "b" }, new() { Id = "n" }, new() { Id = "main" }
        };
        // User moved "b" to the top.
        var result = ChannelService.MergeOrder(current, ["b", "a", "main", "var"], baseOrder);
        Assert.Equal(["b", "n", "a", "var", "main"], result.Select(c => c.Id));
    }

    [Fact]
    public void NumberConflict_RevertsEverything()
    {
        var cfg = Cfg();
        cfg.Channels[0].Number = 7;
        var r = Merge(cfg, new ChannelMergeRequest
        {
            Changes =
            [
                new() { Id = "c2", Field = "name", Base = J("Channel 2"), Value = J("Zwei") },
                new() { Id = "c3", Field = "number", Base = J(0), Value = J(7) }
            ]
        });
        Assert.NotNull(r.Error);
        Assert.Equal("Channel 2", cfg.Channels[1].Name);
        Assert.Equal(0, cfg.Channels[2].Number);
    }

    [Fact]
    public void AddAndDelete_OwnChannelsOnly()
    {
        var cfg = Cfg();
        cfg.Channels.Add(new ChannelEntry { Id = "src-x-1", SourceId = "x", Enabled = true });
        var r = Merge(cfg, new ChannelMergeRequest
        {
            Deleted = ["c5", "src-x-1"],
            Added = [new ChannelUpdate { Name = "Neu", Url = "https://n/1.m3u8", Enabled = true, AfterId = "c1" }]
        });
        Assert.Null(r.Error);
        Assert.DoesNotContain(cfg.Channels, c => c.Id == "c5");
        Assert.Contains(cfg.Channels, c => c.Id == "src-x-1");
        Assert.Equal("Neu", cfg.Channels[1].Name);
    }
}

using System.Net;
using System.Net.Sockets;
using Jellyfin.Plugin.PublicTv.Configuration;
using Jellyfin.Plugin.PublicTv.Services;
using Xunit;

namespace Jellyfin.Plugin.PublicTv.Tests;

public class HealthTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 8, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(404, ProbeFailure.Definitive)]
    [InlineData(410, ProbeFailure.Definitive)]
    [InlineData(401, ProbeFailure.Auth)]
    [InlineData(403, ProbeFailure.Auth)]
    [InlineData(429, ProbeFailure.Transient)]
    [InlineData(500, ProbeFailure.Transient)]
    [InlineData(503, ProbeFailure.Transient)]
    [InlineData(509, ProbeFailure.Transient)]
    public void ClassifyStatus(int status, ProbeFailure expected)
        => Assert.Equal(expected, StreamService.ClassifyStatus(status));

    [Fact]
    public void ClassifyException_DnsHostNotFoundIsDefinitive_TemporaryErrorsAreNot()
    {
        var notFound = new HttpRequestException(HttpRequestError.NameResolutionError, "dns", new SocketException((int)SocketError.HostNotFound));
        var tryAgain = new HttpRequestException(HttpRequestError.NameResolutionError, "dns", new SocketException((int)SocketError.TryAgain));
        var refused = new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException((int)SocketError.ConnectionRefused));
        Assert.Equal(ProbeFailure.Definitive, StreamService.ClassifyException(notFound));
        Assert.Equal(ProbeFailure.Transient, StreamService.ClassifyException(tryAgain));
        Assert.Equal(ProbeFailure.Transient, StreamService.ClassifyException(refused));
        Assert.Equal(ProbeFailure.Definitive, StreamService.ClassifyException(new HttpRequestException("x", null, HttpStatusCode.Gone)));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, ProbeFailure.Definitive)]
    [InlineData(HttpStatusCode.Forbidden, ProbeFailure.Auth)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ProbeFailure.Transient)]
    public async Task Probe_ClassifiesHttpErrors(HttpStatusCode status, ProbeFailure expected)
    {
        var r = await StreamService.ProbeStreamAsync((_, _) => Task.FromResult(new HttpResponseMessage(status)), "http://x/a.ts", 1080, CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Equal(expected, r.Failure);
    }

    [Fact]
    public async Task Probe_SegmentErrorIsTransient_TsIsOk_DnsIsDefinitive()
    {
        Task<HttpResponseMessage> Open(string url, CancellationToken ct) => Task.FromResult(url.EndsWith(".m3u8", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n#EXTINF:4,\nseg1.ts\n") }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var seg = await StreamService.ProbeStreamAsync(Open, "http://x/live.m3u8", 1080, CancellationToken.None);
        Assert.Equal(ProbeFailure.Transient, seg.Failure);

        var ts = new byte[188 * 4];
        for (var i = 0; i < ts.Length; i += 188)
        {
            ts[i] = 0x47;
        }

        var ok = await StreamService.ProbeStreamAsync((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ts) }), "http://x/a.ts", 1080, CancellationToken.None);
        Assert.True(ok.Ok);
        Assert.Equal(ProbeFailure.None, ok.Failure);

        var dns = await StreamService.ProbeStreamAsync(
            (_, _) => throw new HttpRequestException(HttpRequestError.NameResolutionError, "dns", new SocketException((int)SocketError.HostNotFound)),
            "http://gone.invalid/a.ts",
            1080,
            CancellationToken.None);
        Assert.Equal(ProbeFailure.Definitive, dns.Failure);
    }

    [Fact]
    public async Task Probe_TimeoutIsTransient()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var r = await StreamService.ProbeStreamAsync(
            async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            },
            "http://x/a.ts",
            1080,
            cts.Token);
        Assert.Equal(ProbeFailure.Transient, r.Failure);
    }

    [Fact]
    public void ApplyResult_DefinitiveFailureHidesAtOnce_TransientNeedsThreshold_SuccessRecovers()
    {
        var e = new ChannelEntry { Id = "a" };
        HealthServiceApply(e, false, ProbeFailure.Definitive);
        Assert.Equal("defekt", e.Status);
        Assert.Equal(Now, e.DeadSinceUtc);

        var t = new ChannelEntry { Id = "b" };
        HealthServiceApply(t, false, ProbeFailure.Transient);
        Assert.Equal("warnung", t.Status);
        Assert.Null(t.DeadSinceUtc);
        HealthServiceApply(t, false, ProbeFailure.Transient);
        Assert.Equal("defekt", t.Status);

        HealthServiceApply(t, true, ProbeFailure.None);
        Assert.Equal("ok", t.Status);
        Assert.Equal(0, t.FailCount);
        Assert.Null(t.DeadSinceUtc);
    }

    [Fact]
    public void Listing_HidesDeadUnlessForcedOrDisabled()
    {
        var cfg = new PluginConfiguration { AutoHideDead = true };
        Assert.False(ChannelService.NotHiddenAsDead(cfg, new ChannelEntry { Status = "defekt" }));
        Assert.True(ChannelService.NotHiddenAsDead(cfg, new ChannelEntry { Status = "defekt", ForceShow = true }));
        Assert.True(ChannelService.NotHiddenAsDead(cfg, new ChannelEntry { Status = "warnung" }));
        cfg.AutoHideDead = false;
        Assert.True(ChannelService.NotHiddenAsDead(cfg, new ChannelEntry { Status = "defekt" }));
    }

    [Theory]
    [InlineData(true, false, ProbeFailure.Definitive)]
    [InlineData(false, false, ProbeFailure.Transient)]
    [InlineData(true, true, ProbeFailure.Transient)]
    public void ResolveAuth_OnlyDefinitiveWithWorkingLoginAndIdleSource(bool loginOk, bool streaming, ProbeFailure expected)
    {
        Assert.Equal(expected, ChannelHealthService.ResolveAuth(ProbeFailure.Auth, loginOk, streaming));
        Assert.Equal(ProbeFailure.Definitive, ChannelHealthService.ResolveAuth(ProbeFailure.Definitive, false, true));
    }

    [Fact]
    public void CombineUrlFailures_DefinitiveOnlyIfAllUrlsAre()
    {
        Assert.Equal(ProbeFailure.Definitive, StreamService.CombineUrlFailures([ProbeFailure.Definitive, ProbeFailure.Definitive]));
        Assert.Equal(ProbeFailure.Transient, StreamService.CombineUrlFailures([ProbeFailure.Definitive, ProbeFailure.Transient]));
        Assert.Equal(ProbeFailure.Transient, StreamService.CombineUrlFailures([ProbeFailure.Auth]));
        Assert.Equal(ProbeFailure.Transient, StreamService.CombineUrlFailures([]));
    }

    [Fact]
    public void Limits_AreClamped()
    {
        var cfg = new PluginConfiguration { CheckParallel = 16, SourceParallel = 5 };
        Assert.Equal(8, ChannelHealthService.GlobalLimit(cfg));
        Assert.Equal(2, ChannelHealthService.GroupLimit(cfg, "src1"));
        Assert.Equal(8, ChannelHealthService.GroupLimit(cfg, string.Empty));
        Assert.Equal(1, ChannelHealthService.GroupLimit(new PluginConfiguration(), "src1"));
    }

    [Fact]
    public void PlaybackDebouncer_OncePerMinutePerChannel()
    {
        var d = new PlaybackDebouncer(TimeSpan.FromMinutes(1));
        Assert.True(d.TryEnter("a", Now));
        Assert.False(d.TryEnter("a", Now.AddSeconds(59)));
        Assert.True(d.TryEnter("b", Now.AddSeconds(1)));
        Assert.True(d.TryEnter("a", Now.AddSeconds(61)));
    }

    [Fact]
    public async Task Queue_RespectsGlobalAndGroupLimits()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int running = 0, maxRunning = 0, maxBig = 0, big = 0;
        using var q = new CheckQueue(
            async (id, _) =>
            {
                var isBig = id.StartsWith("big", StringComparison.Ordinal);
                var r = Interlocked.Increment(ref running);
                InterlockedMax(ref maxRunning, r);
                if (isBig)
                {
                    InterlockedMax(ref maxBig, Interlocked.Increment(ref big));
                }

                await gate.Task;
                await Task.Delay(5);
                if (isBig)
                {
                    Interlocked.Decrement(ref big);
                }

                Interlocked.Decrement(ref running);
            },
            () => 3,
            g => g == "big" ? 2 : 3);

        var tasks = Enumerable.Range(0, 20).Select(i => q.Enqueue("big" + i, "big"))
            .Concat(Enumerable.Range(0, 10).Select(i => q.Enqueue("own" + i, string.Empty))).ToList();
        await WaitUntil(() => q.Running == 3);
        Assert.Equal(30, q.Count);
        gate.SetResult();
        Assert.All(await Task.WhenAll(tasks), Assert.True);
        Assert.Equal(3, maxRunning);
        Assert.Equal(2, maxBig);
        Assert.Equal(0, q.Count);
    }

    [Fact]
    public async Task Queue_NewSourceIsNotStarvedByLargeSource_UrgentGoesFirst()
    {
        var order = new List<string>();
        var release = new SemaphoreSlim(0);
        using var q = new CheckQueue(
            async (id, _) =>
            {
                lock (order)
                {
                    order.Add(id);
                }

                await release.WaitAsync();
            },
            () => 1,
            _ => 1);

        var bigTasks = Enumerable.Range(0, 50).Select(i => q.Enqueue("big" + i, "big")).ToList();
        await WaitUntil(() => q.Running == 1);
        var n1 = q.Enqueue("new1", "new");
        var n2 = q.Enqueue("new2", "new");
        var urgent = q.Enqueue("big40", "big", urgent: true);
        release.Release(5);
        await Task.WhenAll(n1, n2).WaitAsync(TimeSpan.FromSeconds(10));
        lock (order)
        {
            // big0 ran first; then the groups alternate (big, new, big, new), so the new source does not wait for
            // the 49 queued checks of the large one, and the urgent job jumped ahead of big1..big39.
            Assert.Equal(["big0", "big40", "new1", "big1", "new2"], order.Take(5));
        }

        Assert.True(q.Cancel((_, g) => g == "big") > 0);
        release.Release(100);
        Assert.True(await urgent);
        Assert.Contains(false, await Task.WhenAll(bigTasks));
    }

    [Fact]
    public async Task Queue_DeduplicatesAndPausesGroups()
    {
        var runs = 0;
        var paused = true;
        using var q = new CheckQueue((_, _) => { Interlocked.Increment(ref runs); return Task.CompletedTask; }, () => 4, _ => 2, g => g == "src" && Volatile.Read(ref paused));
        var a = q.Enqueue("ch1", "src");
        var b = q.Enqueue("ch1", "src");
        Assert.Same(a, b);
        Assert.True(await q.Enqueue("own", string.Empty));
        await Task.Delay(1200);
        Assert.False(a.IsCompleted);
        Volatile.Write(ref paused, false);
        Assert.True(await a.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, runs);
    }

    private static void HealthServiceApply(ChannelEntry e, bool ok, ProbeFailure failure)
        => ChannelHealthService.ApplyResult(e, new ChannelCheckResult(ok, false, ok ? "ok" : "HTTP 404", string.Empty, failure), 2, Now);

    private static void InterlockedMax(ref int target, int value)
    {
        int cur;
        while (value > (cur = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, cur) != cur)
        {
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }
}

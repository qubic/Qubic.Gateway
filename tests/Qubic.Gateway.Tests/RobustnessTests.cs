using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>
/// 0.0.3 robustness work surfaced by the 22h epoch-transition stress run:
///   b1 — coalesce concurrent tick reads so N in-flight trackers don't each fan a
///        full multi-source read every poll (the load that tripped RPC rate limits);
///   b2 — park a source that returns HTTP 429 for a cooldown instead of hammering it
///        on every poll.
/// Each test fails against the pre-0.0.3 code (no coalescing / no cooldown).
/// </summary>
public class RobustnessTests
{
    private static GatewayConfig Cfg() => new()
    {
        RpcUrl = "x",
        BobUrls = new[] { "a", "b" },
        MinAgreeingSources = 2,
        TickAgreementTolerance = 3,
    };

    // ---------- b1: coalesced tick reads -------------------------------------

    [Fact]
    public async Task Cached_tick_reads_within_the_ttl_collapse_to_one_underlying_read()
    {
        var s1 = new FakeSource(SourceKind.Rpc) { Tick = 100 };
        var s2 = new FakeSource(SourceKind.Bob) { Tick = 100 };
        var v = new MultiSourceVerifier(new IChainSource[] { s1, s2 }, Cfg());

        for (int i = 0; i < 50; i++)
            await v.GetTickCachedAsync(TimeSpan.FromSeconds(30), default);

        Assert.Equal(1, s1.TickCalls);   // one shared read, not 50
        Assert.Equal(1, s2.TickCalls);
    }

    [Fact]
    public async Task Uncached_reads_hit_every_source_every_time_the_discriminator()
    {
        var s1 = new FakeSource(SourceKind.Rpc) { Tick = 100 };
        var v = new MultiSourceVerifier(new IChainSource[] { s1 }, Cfg());

        for (int i = 0; i < 50; i++)
            await v.GetTickAsync(default);

        Assert.Equal(50, s1.TickCalls);  // the raw path is exactly what the cache spares the endpoints
    }

    [Fact]
    public async Task A_zero_ttl_disables_the_cache()
    {
        var s1 = new FakeSource(SourceKind.Rpc) { Tick = 100 };
        var v = new MultiSourceVerifier(new IChainSource[] { s1 }, Cfg());

        for (int i = 0; i < 10; i++)
            await v.GetTickCachedAsync(TimeSpan.Zero, default);

        Assert.Equal(10, s1.TickCalls);
    }

    [Fact]
    public async Task The_cache_refreshes_after_the_ttl_elapses()
    {
        var s1 = new FakeSource(SourceKind.Rpc) { Tick = 100 };
        var v = new MultiSourceVerifier(new IChainSource[] { s1 }, Cfg());

        await v.GetTickCachedAsync(TimeSpan.FromMilliseconds(40), default);
        await v.GetTickCachedAsync(TimeSpan.FromMilliseconds(40), default);   // still cached
        Assert.Equal(1, s1.TickCalls);

        await Task.Delay(90);
        await v.GetTickCachedAsync(TimeSpan.FromMilliseconds(40), default);   // TTL passed → refreshed
        Assert.Equal(2, s1.TickCalls);
    }

    [Fact]
    public async Task Concurrent_cache_misses_are_single_flighted()
    {
        var s1 = new FakeSource(SourceKind.Rpc) { Tick = 100, TickDelay = TimeSpan.FromMilliseconds(60) };
        var v = new MultiSourceVerifier(new IChainSource[] { s1 }, Cfg());

        var tasks = Enumerable.Range(0, 25)
            .Select(_ => v.GetTickCachedAsync(TimeSpan.FromSeconds(30), default))
            .ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(1, s1.TickCalls);   // 25 concurrent misses → ONE underlying read
        Assert.All(tasks, t => Assert.Equal(100u, t.Result.SafeHead));
    }

    // ---------- tick-agreement tolerance (QG_TICK_TOLERANCE) -----------------

    [Theory]
    [InlineData(3u, false)]    // the historical default refused the real two-Bob drift
    [InlineData(10u, true)]    // the raised tolerance accepts it
    public async Task Tolerance_governs_agreement_at_the_real_five_tick_two_source_drift(uint tolerance, bool expectedAgreement)
    {
        // The exact readings from a live "sources not in agreement" refusal on bob01:
        // RPC was 429'd out, leaving two Bobs 5 ticks apart. tol=3 refuses, tol=10 agrees.
        var a = new FakeSource(SourceKind.Bob, "Bob(a)") { Tick = 92567895 };
        var b = new FakeSource(SourceKind.Bob, "Bob(b)") { Tick = 92567890 };
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = new[] { "a", "b" }, MinAgreeingSources = 2, TickAgreementTolerance = tolerance };
        var v = new MultiSourceVerifier(new IChainSource[] { a, b }, cfg);

        var tick = await v.GetTickAsync(default);
        Assert.Equal(expectedAgreement, tick.InAgreement);
    }

    // ---------- b2: per-source rate-limit cooldown ---------------------------

    private sealed class Clock { public DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc); }

    [Fact]
    public async Task A_rate_limited_source_is_parked_and_not_hit_again_during_cooldown()
    {
        var clock = new Clock();
        var inner = new FakeSource(SourceKind.Rpc) { RateLimited = true };
        var guarded = new CooldownChainSource(inner, TimeSpan.FromSeconds(10), () => clock.Now);

        var first = await guarded.GetTickAsync(default);   // reaches inner, sees 429, parks
        Assert.False(first.Live);
        Assert.Equal(1, inner.TickCalls);

        for (int i = 0; i < 20; i++)                        // every call served from the cooldown
            Assert.False((await guarded.GetTickAsync(default)).Live);

        Assert.Equal(1, inner.TickCalls);                  // STILL 1 — the throttled node wasn't hammered
        Assert.True(guarded.InCooldown);
    }

    [Fact]
    public async Task The_source_is_retried_after_the_cooldown_window()
    {
        var clock = new Clock();
        var inner = new FakeSource(SourceKind.Rpc) { RateLimited = true };
        var guarded = new CooldownChainSource(inner, TimeSpan.FromSeconds(10), () => clock.Now);

        await guarded.GetTickAsync(default);               // parks until +10s
        Assert.Equal(1, inner.TickCalls);

        clock.Now = clock.Now.AddSeconds(11);              // past the window
        inner.RateLimited = false; inner.Tick = 500;
        var r = await guarded.GetTickAsync(default);       // reaches inner again
        Assert.Equal(2, inner.TickCalls);
        Assert.True(r.Live);
        Assert.Equal(500u, r.Tick);
    }

    [Fact]
    public async Task A_healthy_reading_never_trips_the_cooldown()
    {
        var clock = new Clock();
        var inner = new FakeSource(SourceKind.Rpc) { Tick = 42 };
        var guarded = new CooldownChainSource(inner, TimeSpan.FromSeconds(10), () => clock.Now);

        for (int i = 0; i < 5; i++) await guarded.GetTickAsync(default);
        Assert.Equal(5, inner.TickCalls);                  // every call reached inner — never parked
        Assert.False(guarded.InCooldown);
    }

    [Fact]
    public void Only_rate_limit_errors_trip_the_cooldown()
    {
        Assert.True(CooldownChainSource.IsRateLimited("HTTP 429 (Too Many Requests)"));
        Assert.True(CooldownChainSource.IsRateLimited("Response status code does not indicate success: 429 (Too Many Requests)."));
        Assert.False(CooldownChainSource.IsRateLimited("down"));
        Assert.False(CooldownChainSource.IsRateLimited("timeout after 5s"));
        Assert.False(CooldownChainSource.IsRateLimited(null));
    }

    [Fact]
    public async Task A_parked_source_skips_broadcast_instead_of_hammering_it()
    {
        var clock = new Clock();
        var inner = new FakeSource(SourceKind.Rpc) { RateLimited = true };
        var guarded = new CooldownChainSource(inner, TimeSpan.FromSeconds(10), () => clock.Now);

        await guarded.GetTickAsync(default);               // park it
        var signed = new SignedTx("h", new byte[] { 1 }, null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => guarded.BroadcastAsync(signed, default));
        lock (inner.Broadcasts) Assert.Empty(inner.Broadcasts);   // never reached the throttled endpoint
    }
}

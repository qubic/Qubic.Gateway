using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

public class TickAndConfigTests
{
    private static GatewayConfig Cfg() =>
        new() { RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3, AutoTickOffset = false, TickOffset = 5 };

    [Fact]
    public async Task NextTargetTick_manual_is_head_plus_offset()
    {
        var cfg = Cfg();
        var v = new MultiSourceVerifier(new[] { new FakeSource(SourceKind.Rpc) { Tick = 1000 }, new FakeSource(SourceKind.Bob) { Tick = 1000 } }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 5 };
        Assert.Equal(1005u, await tp.NextTargetTickAsync(default));
    }

    [Fact]
    public async Task NextTargetTick_throws_when_sources_disagree()
    {
        var cfg = Cfg();
        var v = new MultiSourceVerifier(new[] { new FakeSource(SourceKind.Rpc) { Tick = 1000 }, new FakeSource(SourceKind.Bob) { Tick = 1050 } }, cfg);
        var tp = new TickProvider(v, cfg);
        // Transient (retryable) condition — a subclass of InvalidOperationException so existing
        // catchers still work, but the submitter's waiting path catches this specific type (#5).
        await Assert.ThrowsAsync<TransientTickException>(() => tp.NextTargetTickAsync(default));
    }

    [Fact]
    public void Manual_offset_never_below_hard_floor_of_3()
    {
        var cfg = Cfg();
        var v = new MultiSourceVerifier(new[] { new FakeSource(SourceKind.Rpc) }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 1 };
        Assert.Equal(GatewayConfig.MinSafeOffset, tp.PreviewOffset().offset);
        Assert.Equal(3u, tp.PreviewOffset().offset);
    }

    [Fact]
    public void Validate_rejects_offset_below_3()
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 1, TickOffset = 2 };
        Assert.Throws<ArgumentException>(() => cfg.Validate());
    }

    [Fact]
    public void Validate_rejects_min_sources_exceeding_available()
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = Array.Empty<string>(), MinAgreeingSources = 2 };
        Assert.Throws<ArgumentException>(() => cfg.Validate());
    }

    [Fact]
    public void Validate_accepts_sane_config()
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = new[] { "a", "b" }, MinAgreeingSources = 2, TickOffset = 8 };
        cfg.Validate(); // no throw
    }

    // M1: Validate must count sources the way the engine builds them (post-dedup). A Bob URL
    // equal to the RPC URL, or a repeated Bob, must not inflate the count past a reachable quorum.
    [Fact]
    public void Validate_rejects_a_quorum_unreachable_after_dedup()
    {
        // Bob == RPC endpoint → 1 distinct source, but MinAgreeingSources=2. Raw count (1+1=2)
        // would have passed; the engine collapses it to 1 and the quorum could never be met.
        var cfg = new GatewayConfig
        {
            RpcUrl = "https://rpc.qubic.org", BobUrls = new[] { "https://rpc.qubic.org/" },
            MinAgreeingSources = 2, TickOffset = 8
        };
        Assert.Throws<ArgumentException>(() => cfg.Validate());
    }

    [Fact]
    public void Validate_counts_distinct_sources_after_dedup()
    {
        // Same Bob listed twice → only 2 distinct sources (RPC + one Bob); 2-of-2 is reachable.
        var cfg = new GatewayConfig
        {
            RpcUrl = "https://rpc.qubic.org", BobUrls = new[] { "https://bob.example/qubic", "https://bob.example/qubic/" },
            MinAgreeingSources = 2, TickOffset = 8
        };
        cfg.Validate(); // no throw: distinct = { rpc, bob } = 2
        // …but 3-of-{2 distinct} is not reachable.
        var tooStrict = new GatewayConfig
        {
            RpcUrl = "https://rpc.qubic.org", BobUrls = new[] { "https://bob.example/qubic", "https://bob.example/qubic/" },
            MinAgreeingSources = 3, TickOffset = 8
        };
        Assert.Throws<ArgumentException>(() => tooStrict.Validate());
    }
}

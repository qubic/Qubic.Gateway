using Qubic.Core;
using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>
/// Authoritative mode: an own, trusted Bob is the SOLE source of truth for all verification
/// while healthy; public sources fall to broadcast-only. On the authoritative source going
/// down/out-of-sync the configured fallback applies — Wait (return not-accepted, callers
/// retry) or Quorum (revert to the public multi-source quorum). Each test fails against the
/// pre-change quorum-only verifier.
/// </summary>
public class AuthoritativeModeTests
{
    private static GatewayConfig Cfg(AuthoritativeFallbackMode fallback = AuthoritativeFallbackMode.Wait, TimeSpan? staleness = null, int minSources = 2) => new()
    {
        RpcUrl = "x",
        BobUrls = new[] { "a", "b" },
        MinAgreeingSources = minSources,
        TickAgreementTolerance = 3,
        AuthoritativeFallback = fallback,
        AuthoritativeMaxStaleness = staleness ?? TimeSpan.FromSeconds(30),
    };

    private static QubicIdentity Id() => QubicIdentity.FromSeed(QubicSeed.Generate());

    // ---- healthy: authoritative decides alone -------------------------------

    [Fact]
    public async Task Healthy_authoritative_decides_the_tick_alone_and_never_reads_public_sources()
    {
        var auth = new FakeSource(SourceKind.Bob, "auth") { Tick = 1000 };
        var pub1 = new FakeSource(SourceKind.Rpc, "pub1") { Tick = 1 };     // wildly different — must be ignored
        var pub2 = new FakeSource(SourceKind.Bob, "pub2") { Tick = 1 };
        var v = new MultiSourceVerifier(new IChainSource[] { auth, pub1, pub2 }, Cfg(), authoritative: auth);

        var tick = await v.GetTickAsync(default);

        Assert.True(tick.InAgreement);
        Assert.Equal(1000u, tick.AgreedTick);
        Assert.Equal(0, pub1.TickCalls);   // pure authoritative — public sources untouched
        Assert.Equal(0, pub2.TickCalls);
    }

    [Fact]
    public async Task Healthy_authoritative_confirms_tx_and_balance_from_itself()
    {
        var auth = new FakeSource(SourceKind.Bob, "auth") { Tick = 1000, Balance = 777 };
        auth.SetTx("h1", TxState.Confirmed);
        var pub = new FakeSource(SourceKind.Rpc, "pub") { Tick = 1000, Balance = 5 };   // disagreeing public view
        var v = new MultiSourceVerifier(new IChainSource[] { auth, pub }, Cfg(), authoritative: auth);

        var tx = await v.VerifyTxAsync("h1", default);
        var bal = await v.VerifyBalanceAsync(Id(), default);

        Assert.True(tx.Accepted);
        Assert.Equal(TxState.Confirmed, tx.State);
        Assert.True(bal.Accepted);
        Assert.Equal(777, bal.Amount);     // the authoritative balance, not the public one
    }

    [Fact]
    public async Task Healthy_authoritative_credits_a_deposit_on_its_own_word()
    {
        var id = Id();
        var auth = new FakeSource(SourceKind.Bob, "auth") { Tick = 1000 };
        auth.Incoming = new List<IncomingTransfer> { new("dh", "FROM", id.Identity, 100, 500) };
        var pub = new FakeSource(SourceKind.Rpc, "pub") { Tick = 1000 };   // sees no such transfer
        var v = new MultiSourceVerifier(new IChainSource[] { auth, pub }, Cfg(), authoritative: auth);

        var dep = await v.VerifyIncomingTransferAsync(id, "dh", 500, 5, default);

        Assert.True(dep.Accepted);         // all-facts: a single trusted node credits
        Assert.Equal(100, dep.Amount);
    }

    [Fact]
    public async Task A_miss_is_decided_by_the_authoritative_source_alone()
    {
        var auth = new FakeSource(SourceKind.Bob, "auth") { Tick = 1000 };  // indexed to 1000, tx absent
        var pub = new FakeSource(SourceKind.Rpc, "pub") { Tick = 1000 };
        var v = new MultiSourceVerifier(new IChainSource[] { auth, pub }, Cfg(), authoritative: auth);

        Assert.True(await v.IsDefinitivelyMissedAsync("ghost", 500, default));
    }

    // ---- down: wait vs quorum fallback --------------------------------------

    [Fact]
    public async Task Down_authoritative_with_WAIT_returns_not_accepted_and_ignores_public()
    {
        var auth = new FakeSource(SourceKind.Bob, "auth") { Live = false };
        var pub1 = new FakeSource(SourceKind.Rpc, "pub1") { Tick = 500 };
        var pub2 = new FakeSource(SourceKind.Bob, "pub2") { Tick = 500 };
        pub1.SetTx("h", TxState.Confirmed); pub2.SetTx("h", TxState.Confirmed);
        var v = new MultiSourceVerifier(new IChainSource[] { auth, pub1, pub2 }, Cfg(AuthoritativeFallbackMode.Wait), authoritative: auth);

        var tick = await v.GetTickAsync(default);
        var tx = await v.VerifyTxAsync("h", default);
        var miss = await v.IsDefinitivelyMissedAsync("ghost", 100, default);

        Assert.False(tick.InAgreement);    // waiting — no consensus
        Assert.False(tx.Accepted);         // public "Confirmed" is NOT trusted while waiting
        Assert.False(miss);                // never a miss while waiting (no unsafe resend)
        Assert.Equal(0, pub1.TickCalls);   // public sources not consulted
        Assert.Equal(0, pub2.TickCalls);
    }

    [Fact]
    public async Task Down_authoritative_with_QUORUM_falls_back_to_the_public_quorum()
    {
        var auth = new FakeSource(SourceKind.Bob, "auth") { Live = false };
        var pub1 = new FakeSource(SourceKind.Rpc, "pub1") { Tick = 500 };
        var pub2 = new FakeSource(SourceKind.Bob, "pub2") { Tick = 500 };
        var v = new MultiSourceVerifier(new IChainSource[] { auth, pub1, pub2 }, Cfg(AuthoritativeFallbackMode.Quorum, minSources: 2), authoritative: auth);

        var tick = await v.GetTickAsync(default);

        Assert.True(tick.InAgreement);     // reverted to the public 2-of-N quorum
        Assert.Equal(500u, tick.AgreedTick);
        Assert.True(pub1.TickCalls > 0);   // public sources ARE used in fallback
    }

    [Fact]
    public async Task A_frozen_authoritative_tick_past_the_staleness_window_is_treated_as_out_of_sync()
    {
        var auth = new FakeSource(SourceKind.Bob, "auth") { Tick = 100 };   // live but never advances
        var pub = new FakeSource(SourceKind.Rpc, "pub") { Tick = 100 };
        var v = new MultiSourceVerifier(new IChainSource[] { auth, pub }, Cfg(AuthoritativeFallbackMode.Wait, staleness: TimeSpan.FromMilliseconds(150)), authoritative: auth);

        var first = await v.GetTickAsync(default);      // first read seeds health → healthy
        Assert.True(first.InAgreement);

        await Task.Delay(230);                           // frozen past the 150ms staleness window
        var second = await v.GetTickAsync(default);
        Assert.False(second.InAgreement);                // now out of sync → waiting
    }

    [Fact]
    public void SafetyWarnings_announces_authoritative_mode()
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = new[] { "a" }, AuthoritativeUrl = "https://my.bob", AuthoritativeFallback = AuthoritativeFallbackMode.Wait };
        Assert.Contains(cfg.SafetyWarnings(), w => w.Contains("AUTHORITATIVE MODE"));
    }

    // ---- H1: /health readiness must key off InAgreement, not LiveSources >= MinAgreeingSources
    [Fact]
    public async Task Healthy_authoritative_is_in_agreement_even_though_LiveSources_is_below_the_configured_quorum()
    {
        var auth = new FakeSource(SourceKind.Bob, "auth") { Tick = 1000 };
        var pub1 = new FakeSource(SourceKind.Rpc, "pub1") { Tick = 1000 };
        var pub2 = new FakeSource(SourceKind.Bob, "pub2") { Tick = 1000 };
        var cfg = Cfg(minSources: 2);   // the default quorum
        var v = new MultiSourceVerifier(new IChainSource[] { auth, pub1, pub2 }, cfg, authoritative: auth);

        var tick = await v.GetTickAsync(default);

        // The crux of H1: a healthy 1-of-1 authoritative decision agrees, but only ONE source is
        // consulted — so a /health check of `LiveSources >= MinAgreeingSources` (1 >= 2) would peg
        // it at 503 forever. Readiness must be `InAgreement`, which already honors the effective
        // (gate-resolved) threshold.
        Assert.True(tick.InAgreement);
        Assert.Equal(1, tick.LiveSources);
        Assert.True(tick.LiveSources < cfg.MinAgreeingSources);
    }
}

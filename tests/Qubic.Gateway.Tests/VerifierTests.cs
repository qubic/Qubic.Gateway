using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

public class VerifierTests
{
    private static GatewayConfig Cfg(int min = 2, uint tol = 3) =>
        new() { RpcUrl = "x", BobUrls = new[] { "a", "b" }, MinAgreeingSources = min, TickAgreementTolerance = tol };

    private static MultiSourceVerifier V(GatewayConfig cfg, params FakeSource[] s) => new(s, cfg);

    [Fact]
    public async Task Tick_all_agree_uses_cluster_min_and_is_in_agreement()
    {
        var cfg = Cfg();
        var v = V(cfg,
            new FakeSource(SourceKind.Rpc) { Tick = 1000 },
            new FakeSource(SourceKind.Bob) { Tick = 1000 },
            new FakeSource(SourceKind.Bob) { Tick = 1001 });

        var c = await v.GetTickAsync(default);

        Assert.True(c.InAgreement);
        Assert.Equal(1000u, c.AgreedTick);   // conservative head = min of the agreeing cluster
        Assert.Equal(3, c.LiveSources);
    }

    [Fact]
    public async Task Tick_one_lagging_still_agrees_two_of_three()
    {
        var cfg = Cfg(min: 2, tol: 3);
        var v = V(cfg,
            new FakeSource(SourceKind.Rpc) { Tick = 1000 },
            new FakeSource(SourceKind.Bob) { Tick = 1000 },
            new FakeSource(SourceKind.Bob) { Tick = 900 });   // lagging node outvoted

        var c = await v.GetTickAsync(default);

        Assert.True(c.InAgreement);
        Assert.Equal(1000u, c.AgreedTick);   // the healthy cluster, not the lagger
    }

    [Fact]
    public async Task Tick_no_quorum_is_not_in_agreement()
    {
        var cfg = Cfg(min: 2, tol: 3);
        var v = V(cfg,
            new FakeSource(SourceKind.Rpc) { Tick = 1000 },
            new FakeSource(SourceKind.Bob) { Tick = 1005 },
            new FakeSource(SourceKind.Bob) { Tick = 1010 });   // all spread > tolerance

        var c = await v.GetTickAsync(default);
        Assert.False(c.InAgreement);
    }

    [Fact]
    public async Task Tick_down_sources_excluded()
    {
        var cfg = Cfg(min: 2);
        var v = V(cfg,
            new FakeSource(SourceKind.Rpc) { Tick = 1000 },
            new FakeSource(SourceKind.Bob) { Tick = 1000 },
            new FakeSource(SourceKind.Bob) { Live = false });

        var c = await v.GetTickAsync(default);
        Assert.Equal(2, c.LiveSources);
        Assert.True(c.InAgreement);
    }

    [Fact]
    public async Task VerifyTx_requires_quorum_confirmed()
    {
        var cfg = Cfg(min: 2);
        var a = new FakeSource(SourceKind.Rpc); var b = new FakeSource(SourceKind.Bob); var c = new FakeSource(SourceKind.Bob);
        a.SetTx("h", TxState.Confirmed);
        // only 1 confirmed -> not accepted
        var v = V(cfg, a, b, c);
        var verdict = await v.VerifyTxAsync("h", default);
        Assert.False(verdict.Accepted);

        b.SetTx("h", TxState.Confirmed);   // now 2 confirmed
        verdict = await v.VerifyTxAsync("h", default);
        Assert.True(verdict.Accepted);
        Assert.Equal(TxState.Confirmed, verdict.State);
    }

    [Fact]
    public async Task VerifyTx_quorum_failed_is_accepted_failed()
    {
        var cfg = Cfg(min: 2);
        var a = new FakeSource(SourceKind.Rpc); var b = new FakeSource(SourceKind.Bob); var c = new FakeSource(SourceKind.Bob);
        a.SetTx("h", TxState.Failed); b.SetTx("h", TxState.Failed);
        var v = V(cfg, a, b, c);
        var verdict = await v.VerifyTxAsync("h", default);
        Assert.True(verdict.Accepted);
        Assert.Equal(TxState.Failed, verdict.State);
    }

    [Fact]
    public async Task IsDefinitivelyMissed_true_when_all_pending_and_tick_past()
    {
        var cfg = Cfg(min: 2);
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1100 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1100 };
        var v = V(cfg, a, b);
        // target 1000, head 1100 > 1000 + grace, nobody saw the tx
        Assert.True(await v.IsDefinitivelyMissedAsync("ghost", 1000, default));
    }

    [Fact]
    public async Task IsDefinitivelyMissed_false_when_any_confirmed()
    {
        var cfg = Cfg(min: 2);
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1100 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1100 };
        a.SetTx("h", TxState.Confirmed);
        var v = V(cfg, a, b);
        Assert.False(await v.IsDefinitivelyMissedAsync("h", 1000, default));
    }

    [Fact]
    public async Task IsDefinitivelyMissed_false_when_tick_not_past()
    {
        var cfg = Cfg(min: 2);
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1000 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1000 };
        var v = V(cfg, a, b);
        Assert.False(await v.IsDefinitivelyMissedAsync("ghost", 1000, default)); // target == head, not safely past
    }

    [Fact]
    public async Task IsDefinitivelyMissed_false_when_a_source_still_reports_pending()
    {
        // Fix #5: an ambiguous Pending (seen-but-not-final / not-yet-indexed) is
        // NOT explicit absence, so it must block the miss even with the tick past —
        // otherwise a tx that is still landing could be resent and double-pay.
        var cfg = Cfg(min: 2);
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1100 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1100 };
        a.SetTx("h", TxState.Pending);   // one source: seen, not yet final
        // b: unknown => NotFound
        var v = V(cfg, a, b);
        Assert.False(await v.IsDefinitivelyMissedAsync("h", 1000, default));
    }

    [Fact]
    public async Task IsDefinitivelyMissed_true_only_on_explicit_absence_quorum()
    {
        // Both sources explicitly report NotFound (looked, not there) and the tick is past → a real miss.
        var cfg = Cfg(min: 2);
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1100 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1100 };
        var v = V(cfg, a, b);
        Assert.True(await v.IsDefinitivelyMissedAsync("ghost", 1000, default)); // unknown => NotFound from both
    }

    [Fact]
    public async Task IsDefinitivelyMissed_false_when_a_sources_index_has_not_reached_the_tick()
    {
        // Third-round fix #1: a source's SYNC head being past the target tick is NOT
        // proof of absence — its transaction INDEX can lag. An absence vote only
        // counts if that source has INDEXED past the target tick.
        var cfg = Cfg(min: 2);
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1100 };                        // indexed 1100 (covers)
        var b = new FakeSource(SourceKind.Bob) { Tick = 1100, IndexedTickOverride = 990 }; // synced 1100 but indexed only 990
        var v = V(cfg, a, b);
        // target 1000: only ONE source has indexed past it → no quorum of covering absence.
        Assert.False(await v.IsDefinitivelyMissedAsync("ghost", 1000, default));

        // Once b's index catches up, the miss is real.
        b.IndexedTickOverride = 1100;
        Assert.True(await v.IsDefinitivelyMissedAsync("ghost", 1000, default));
    }

    /// <summary>
    /// A source that is BEHIND when it answers the tx status (returns NotFound), and
    /// only catches its index up afterwards — modeling the real race where a parallel
    /// index read would observe the caught-up value and pair it with the stale absence.
    /// </summary>
    private sealed class IndexRaceSource : IChainSource
    {
        private readonly uint _behind, _caughtUp;
        private uint _indexed;
        public IndexRaceSource(SourceKind kind, string name, uint behind, uint caughtUp)
        { Kind = kind; Name = name; _behind = behind; _caughtUp = caughtUp; _indexed = behind; }
        public SourceKind Kind { get; }
        public string Name { get; }
        public Task<TickReading> GetTickAsync(CancellationToken ct) => Task.FromResult(new TickReading(Kind, Name, _caughtUp, 1, true));
        public Task<uint?> GetIndexedTickAsync(CancellationToken ct) => Task.FromResult<uint?>(_indexed);
        public Task<TxStatusReading> GetTxStatusAsync(string h, CancellationToken ct)
        {
            // Answer absence while still behind, THEN catch the index up (the race).
            var reading = new TxStatusReading(Kind, Name, TxState.NotFound, null, null, true);
            _indexed = _caughtUp;
            return Task.FromResult(reading);
        }
        public Task<BalanceReading> GetBalanceAsync(QubicIdentity id, CancellationToken ct) => Task.FromResult(new BalanceReading(Kind, Name, 0, 0, 0, true));
        public Task<IReadOnlyList<IncomingTransfer>> GetIncomingTransfersAsync(QubicIdentity id, uint f, uint t, CancellationToken ct) => Task.FromResult<IReadOnlyList<IncomingTransfer>>(Array.Empty<IncomingTransfer>());
        public Task<string> BroadcastAsync(SignedTx s, CancellationToken ct) => Task.FromResult(s.Hash);
    }

    [Fact]
    public async Task IsDefinitivelyMissed_false_when_index_only_catches_up_after_the_status_read()
    {
        // Third-round fix #1: index coverage is read BEFORE the status on the same
        // source, so a source that was behind when it answered NotFound does NOT get
        // its absence counted just because its index caught up a moment later.
        var cfg = Cfg(min: 2);
        var a = new IndexRaceSource(SourceKind.Rpc, "rpc", behind: 990, caughtUp: 1100);
        var b = new IndexRaceSource(SourceKind.Bob, "bob", behind: 990, caughtUp: 1100);
        var v = new MultiSourceVerifier(new IChainSource[] { a, b }, cfg);
        // target 1000: both were behind (990) at status time → no covering absence → NOT a miss.
        Assert.False(await v.IsDefinitivelyMissedAsync("ghost", 1000, default));
    }

    [Fact]
    public async Task VerifyBalance_requires_majority_agreement()
    {
        var cfg = Cfg(min: 2);
        var a = new FakeSource(SourceKind.Rpc) { Balance = 500 };
        var b = new FakeSource(SourceKind.Bob) { Balance = 500 };
        var c = new FakeSource(SourceKind.Bob) { Balance = 999 };
        var v = V(cfg, a, b, c);
        var verdict = await v.VerifyBalanceAsync(TestIds.New(), default);
        Assert.True(verdict.Accepted);
        Assert.Equal(500, verdict.Amount);   // the agreeing pair, not the outlier
    }
}

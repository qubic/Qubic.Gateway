using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

public class SubmitterTests
{
    private sealed record Rig(GatewayConfig Cfg, FakeSource A, FakeSource B, TransactionSubmitter Sub);

    private static Rig Build(int maxResends = 3)
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, ExpiryGraceTicks = 1, AutoResend = true, MaxResends = maxResends,
            TrackPollInterval = TimeSpan.FromMilliseconds(25), BroadcastRetryDelay = TimeSpan.FromMilliseconds(20),
            BroadcastTimeout = TimeSpan.FromMilliseconds(150)
        };
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1000 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1000 };
        var v = new MultiSourceVerifier(new[] { a, b }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 3 };
        var sub = new TransactionSubmitter(v, tp, new FakeSigner(TestIds.New()), cfg);
        return new Rig(cfg, a, b, sub);
    }

    // advance both fakes' ticks in the background until disposed
    private static IDisposable TickAdvancer(FakeSource a, FakeSource b)
    {
        var cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested) { a.Advance(1); b.Advance(1); try { await Task.Delay(8, cts.Token); } catch { } }
        });
        return cts;
    }

    [Fact]
    public async Task Confirmed_on_first_try()
    {
        var r = Build();
        r.A.OnBroadcast = s => { r.A.SetTx(s.Hash, TxState.Confirmed); r.B.SetTx(s.Hash, TxState.Confirmed); };
        var res = await r.Sub.SendAndConfirmAsync(TestIds.New(), 1, null, default);
        Assert.Equal(TxState.Confirmed, res.State);
        Assert.Equal(0, res.Resends);
        Assert.Single(res.AllHashes);
    }

    [Fact]
    public async Task Missed_tick_resends_then_confirms()
    {
        var r = Build();
        int broadcasts = 0;
        r.A.OnBroadcast = s =>
        {
            if (Interlocked.Increment(ref broadcasts) >= 2) { r.A.SetTx(s.Hash, TxState.Confirmed); r.B.SetTx(s.Hash, TxState.Confirmed); }
        };
        using var _ = TickAdvancer(r.A, r.B);
        var res = await r.Sub.SendAndConfirmAsync(TestIds.New(), 1, null, default);
        Assert.Equal(TxState.Confirmed, res.State);
        Assert.Equal(1, res.Resends);               // first missed, second landed
        Assert.Equal(2, res.AllHashes.Count);
    }

    [Fact]
    public async Task Included_but_failed_does_not_resend()
    {
        var r = Build();
        r.A.OnBroadcast = s => { r.A.SetTx(s.Hash, TxState.Failed); r.B.SetTx(s.Hash, TxState.Failed); };
        var res = await r.Sub.SendAndConfirmAsync(TestIds.New(), 1, null, default);
        Assert.Equal(TxState.Failed, res.State);
        Assert.Equal(0, res.Resends);               // a failed execution must NOT be resent
    }

    [Fact]
    public async Task Broadcast_that_throws_everywhere_is_tracked_not_failed()
    {
        // Third-round fix #2: every broadcast call throws (timeouts), but a node may
        // have ACCEPTED the tx before its response failed. The submitter must TRACK
        // the persisted hash to chain truth, not conclude failure. Here the tx does
        // confirm — the result must be Confirmed, never a false Failed/throw.
        var r = Build();
        r.A.ThrowOnBroadcast = true; r.B.ThrowOnBroadcast = true;
        r.A.OnBroadcastAttempt = s => { r.A.SetTx(s.Hash, TxState.Confirmed); r.B.SetTx(s.Hash, TxState.Confirmed); };

        var res = await r.Sub.SendAndConfirmAsync(TestIds.New(), 1, null, default);

        Assert.Equal(TxState.Confirmed, res.State);  // tracked to confirmation despite broadcast errors
        Assert.Empty(r.A.Broadcasts);                // no source acked, yet not failed
    }

    [Fact]
    public async Task All_routes_failing_then_recovering_rebroadcasts_the_same_tx()
    {
        // All routes fail on the first round; a source recovers on the quick retry.
        // The SAME signed bytes are re-sent (same tick) and land — no new tick, one hash.
        var r = Build();
        r.A.ThrowOnBroadcast = true; r.B.ThrowOnBroadcast = true;
        int attempts = 0;
        Action<SignedTx> recover = s =>
        {
            if (Interlocked.Increment(ref attempts) >= 3)   // round 2 (first retry)
            {
                r.A.ThrowOnBroadcast = false; r.B.ThrowOnBroadcast = false;
                r.A.SetTx(s.Hash, TxState.Confirmed); r.B.SetTx(s.Hash, TxState.Confirmed);
            }
        };
        r.A.OnBroadcastAttempt = recover; r.B.OnBroadcastAttempt = recover;

        var res = await r.Sub.SendAndConfirmAsync(TestIds.New(), 1, null, default);

        Assert.Equal(TxState.Confirmed, res.State);
        Assert.Single(res.AllHashes);        // ← same tx re-sent, NOT a resend at a new tick
        Assert.Equal(0, res.Resends);
    }

    // ---- Fifth-round fix #3: attempt NUMBER persisted before broadcast ----
    [Fact]
    public async Task On_prepared_receives_the_attempt_number_before_each_broadcast()
    {
        var r = Build(maxResends: 2);
        var prepared = new List<int>();
        Task OnPrep(string h, uint t, int attempt) { lock (prepared) prepared.Add(attempt); return Task.CompletedTask; }
        using var _ = TickAdvancer(r.A, r.B);   // never confirms → resends to the max

        var res = await r.Sub.SendAndConfirmAsync(TestIds.New(), 1, null, default, OnPrep);

        Assert.Equal(TxState.Expired, res.State);
        Assert.Equal(new[] { 0, 1, 2 }, prepared);   // each attempt's number recorded BEFORE its broadcast
    }

    [Fact]
    public async Task On_prepared_uses_the_carried_forward_start_attempt_number()
    {
        // On a resume, startAttempt carries the real attempt number (e.g. 6). Persisting
        // it before broadcast means a crash before the first progress write can't
        // undercount the resend budget.
        var r = Build();
        var prepared = new List<int>();
        Task OnPrep(string h, uint t, int attempt) { lock (prepared) prepared.Add(attempt); return Task.CompletedTask; }
        r.A.OnBroadcast = s => { r.A.SetTx(s.Hash, TxState.Confirmed); r.B.SetTx(s.Hash, TxState.Confirmed); };

        await r.Sub.SendAndConfirmAsync(TestIds.New(), 1, null, default, OnPrep, startAttempt: 6);

        Assert.Equal(6, Assert.Single(prepared));   // numbered from the carried-forward attempt, not 0
    }

    [Fact]
    public async Task A_hung_route_does_not_delay_the_broadcast_past_its_timeout()
    {
        // Fourth-round fix #4: one route hangs for 5s, but the per-route timeout
        // (150ms) abandons it while the fast route acks and confirms — so the send
        // doesn't burn the tick-lead waiting on the slow route.
        var r = Build();
        r.A.BroadcastDelay = TimeSpan.FromSeconds(5);                       // hung route
        r.B.OnBroadcast = s => { r.A.SetTx(s.Hash, TxState.Confirmed); r.B.SetTx(s.Hash, TxState.Confirmed); };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = await r.Sub.SendAndConfirmAsync(TestIds.New(), 1, null, default);
        sw.Stop();

        Assert.Equal(TxState.Confirmed, res.State);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"broadcast waited {sw.Elapsed.TotalSeconds:0.#}s on the hung route");
    }

    [Fact]
    public async Task Never_landing_expires_after_max_resends()
    {
        var r = Build(maxResends: 2);
        // OnBroadcast never confirms
        using var _ = TickAdvancer(r.A, r.B);
        var res = await r.Sub.SendAndConfirmAsync(TestIds.New(), 1, null, default);
        Assert.Equal(TxState.Expired, res.State);
        Assert.Equal(2, res.Resends);
        Assert.Equal(3, res.AllHashes.Count);       // initial + 2 resends
    }
}

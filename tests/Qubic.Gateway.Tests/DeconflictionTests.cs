using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>
/// Collision fix: on Qubic a transfer is (source, dest, amount, tick) with NO
/// nonce, so two identical transfers in the same tick are byte-identical and the
/// network dedups them to ONE — which would make two distinct withdrawals collapse
/// into a single payment while both look confirmed. The gateway owns the tick, so
/// it de-conflicts: every in-flight transfer gets a unique (dest, amount, tick).
/// </summary>
public class DeconflictionTests
{
    [Fact]
    public void Identical_transfers_get_bumped_to_distinct_ticks()
    {
        var d = new TransferDeconflicter();
        var dest = TestIds.New();

        using var r1 = d.Reserve(dest, 1, 1000);
        using var r2 = d.Reserve(dest, 1, 1000);
        using var r3 = d.Reserve(dest, 1, 1000);

        Assert.Equal(1000u, r1.Tick);
        Assert.Equal(1001u, r2.Tick);   // bumped — would otherwise be byte-identical
        Assert.Equal(1002u, r3.Tick);
    }

    [Fact]
    public void A_different_amount_or_destination_does_not_collide()
    {
        var d = new TransferDeconflicter();
        var dest = TestIds.New();

        using var r1 = d.Reserve(dest, 1, 1000);
        using var r2 = d.Reserve(dest, 2, 1000);              // different amount
        using var r3 = d.Reserve(TestIds.New(), 1, 1000);    // different destination

        Assert.Equal(1000u, r1.Tick);
        Assert.Equal(1000u, r2.Tick);   // no collision — distinct tuple
        Assert.Equal(1000u, r3.Tick);
    }

    [Fact]
    public void Releasing_a_reservation_frees_its_tick_again()
    {
        var d = new TransferDeconflicter();
        var dest = TestIds.New();

        var r1 = d.Reserve(dest, 1, 1000);
        Assert.Equal(1000u, r1.Tick);
        r1.Dispose();                                   // the earlier attempt settled / was superseded

        using var r2 = d.Reserve(dest, 1, 1000);
        Assert.Equal(1000u, r2.Tick);                   // tick is free to reuse in a later send
    }

    // ---- Third-round fix #5: reservations restored on restart ----
    [Fact]
    public void A_restored_exact_reservation_blocks_a_new_withdrawal_from_reusing_the_tick()
    {
        var d = new TransferDeconflicter();
        var dest = TestIds.New();

        // Restart: restore a still-in-flight attempt's reservation at its tick.
        using var restored = d.ReserveExact(dest, 5, 1005);
        // A new withdrawal for the same (dest, amount) whose base tick collides is bumped.
        using var fresh = d.Reserve(dest, 5, 1005);
        Assert.Equal(1006u, fresh.Tick);   // ← can't reuse the live attempt's tick
    }

    [Fact]
    public void A_restored_reservation_frees_the_tick_once_disposed()
    {
        var d = new TransferDeconflicter();
        var dest = TestIds.New();
        var restored = d.ReserveExact(dest, 5, 1005);
        restored.Dispose();                           // the prior attempt reached terminal
        using var fresh = d.Reserve(dest, 5, 1005);
        Assert.Equal(1005u, fresh.Tick);              // tick free again
    }

    [Fact]
    public async Task Restored_reservations_bump_a_concurrent_send_to_a_distinct_tick()
    {
        // End-to-end: restoring an attempt's tick via the submitter makes a new send
        // for the same (dest, amount) target a different tick (so they can't dedup).
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, ExpiryGraceTicks = 1, AutoResend = false, MaxResends = 0,
            TrackPollInterval = TimeSpan.FromMilliseconds(20)
        };
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1000 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1000 };
        a.OnBroadcast = s => { a.SetTx(s.Hash, TxState.Confirmed); b.SetTx(s.Hash, TxState.Confirmed); };
        var v = new MultiSourceVerifier(new[] { a, b }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 3 };
        var signer = new FakeSigner(TestIds.New());
        var sub = new TransactionSubmitter(v, tp, signer, cfg);
        var dest = TestIds.New();

        // Base target = head(1000) + offset(3) = 1003. Restore a live attempt at 1003.
        using var restored = sub.ReserveAttemptTicks(dest, 1, new uint[] { 1003 });
        var res = await sub.SendAndConfirmAsync(dest, 1, null, default);

        Assert.Equal(TxState.Confirmed, res.State);
        Assert.Equal(1004u, signer.Signed.Single(x => x.Dest == dest.Identity).Tick); // bumped off the restored tick
    }

    [Fact]
    public async Task Concurrent_identical_withdrawals_are_signed_at_distinct_ticks()
    {
        // Two withdrawals of the same amount to the same destination, racing. Both
        // resolve the same base target tick (head + offset). The submitter must sign
        // them at DIFFERENT ticks so they never collapse into one on-chain tx.
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, ExpiryGraceTicks = 1, AutoResend = true, MaxResends = 1,
            TrackPollInterval = TimeSpan.FromMilliseconds(20)
        };
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1000 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1000 };
        a.OnBroadcast = s => { a.SetTx(s.Hash, TxState.Confirmed); b.SetTx(s.Hash, TxState.Confirmed); };
        var v = new MultiSourceVerifier(new[] { a, b }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 3 };
        var signer = new FakeSigner(TestIds.New());

        // Hold both sign calls until both have reserved, so their reservations are
        // live at the same instant (the real race the dedup hazard needs).
        var gate = new TaskCompletionSource();
        int waiting = 0;
        signer.BeforeSign = async () =>
        {
            if (Interlocked.Increment(ref waiting) >= 2) gate.TrySetResult();
            await gate.Task;
        };

        var sub = new TransactionSubmitter(v, tp, signer, cfg);
        var dest = TestIds.New();
        var t1 = sub.SendAndConfirmAsync(dest, 1, null, default);
        var t2 = sub.SendAndConfirmAsync(dest, 1, null, default);
        var results = await Task.WhenAll(t1, t2);

        Assert.All(results, r => Assert.Equal(TxState.Confirmed, r.State));

        // Two first-attempt signings of the same (dest, amount) → two DISTINCT ticks.
        var firstTwo = signer.Signed.Where(x => x.Dest == dest.Identity && x.Amount == 1).Take(2).Select(x => x.Tick).ToList();
        Assert.Equal(2, firstTwo.Distinct().Count());
    }
}

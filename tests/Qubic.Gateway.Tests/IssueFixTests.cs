using System.Text.Json;
using Qubic.Bob.Models;
using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Qubic.Gateway.Host;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>
/// Regression tests for the reported issues #2–#8. Each asserts the fixed behavior and fails
/// against the pre-fix code.
/// </summary>
public class IssueFixTests
{
    // ---------- #2: idempotency-key charset ----------------------------------

    [Theory]
    [InlineData("payout-1", true)]
    [InlineData("4f9a1c2e-0b3d-4a5e-8c7f-1d2e3f4a5b6c", true)]
    [InlineData("inv:2026.12-00042", true)]
    [InlineData("payout-müller-1", false)]   // non-ASCII → would crash the Location header
    [InlineData("a\nb", false)]              // control char → would crash the Location header
    [InlineData("inv/2026/12", false)]       // '/' → breaks GET /v1/withdrawals/{key}
    [InlineData("", false)]
    public void Idempotency_key_charset_is_enforced(string key, bool valid)
        => Assert.Equal(valid, InputLimits.ValidateIdempotencyKey(key) is null);

    // ---------- #3: conflicting verdicts / balance ties ----------------------

    private static GatewayConfig Q(int min) => new() { RpcUrl = "x", BobUrls = new[] { "a", "b", "c" }, MinAgreeingSources = min, TickAgreementTolerance = 3 };

    [Fact]
    public async Task Conflicting_terminal_tx_verdicts_are_indeterminate_not_Confirmed()
    {
        var s = new[]
        {
            Tx(SourceKind.Rpc, "c1", TxState.Confirmed), Tx(SourceKind.Bob, "c2", TxState.Confirmed),
            Tx(SourceKind.Bob, "f1", TxState.Failed),    Tx(SourceKind.Bob, "f2", TxState.Failed),
        };
        var v = new MultiSourceVerifier(s, Q(2));
        var verdict = await v.VerifyTxAsync("h", default);
        Assert.False(verdict.Accepted);                 // 2 Confirmed + 2 Failed → NOT a coin-flip Confirmed
        Assert.Equal(TxState.Pending, verdict.State);
    }

    [Fact]
    public async Task Tied_balances_each_reaching_quorum_are_not_accepted()
    {
        var s = new[]
        {
            Bal(SourceKind.Rpc, 100), Bal(SourceKind.Bob, 100),
            Bal(SourceKind.Bob, 200), Bal(SourceKind.Bob, 200),
        };
        var v = new MultiSourceVerifier(s, Q(2));
        var verdict = await v.VerifyBalanceAsync(TestIds.New(), default);
        Assert.False(verdict.Accepted);                 // 100×2 vs 200×2 → unverifiable, not resolved by order
    }

    private static IChainSource Tx(SourceKind k, string name, TxState st) { var f = new FakeSource(k, name); f.SetTx("h", st); return f; }
    private static IChainSource Bal(SourceKind k, long amt) => new FakeSource(k) { Balance = amt };

    // ---------- #4: sum QU_TRANSFER legs to the identity ---------------------
    // Built on the typed Qubic.Bob receipt (TransactionReceiptResponse/BobReceiptLog),
    // not a gateway-local RPC shape — the base library now surfaces the logs.

    private static JsonElement Amt(long v) => JsonSerializer.SerializeToElement(v);
    private static BobReceiptLog Leg(string dst, long amt, string src = "FROMX")
        => new() { LogTypeName = "QU_TRANSFER", Source = src, Destination = dst, Amount = Amt(amt) };
    private static TransactionReceiptResponse Receipt(string? to, long amount, params BobReceiptLog[] logs)
        => new() { Tick = 500, To = to, Amount = Amt(amount), Logs = logs.ToList() };

    [Fact]
    public void A_contract_payout_leg_to_the_identity_is_counted()
    {
        // SendMany shape: tx destination is the CONTRACT (to != me, amount 0), the credit is a log.
        var me = "MEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var r = Receipt("CONTRACT", 0, Leg(me, 100), Leg("SOMEONEELSE", 999));
        var (amount, from) = BobChainSource.SumQuTransfersTo(r, me);
        Assert.Equal(100, amount);
        Assert.Equal("FROMX", from);
    }

    [Fact]
    public void Multiple_legs_to_the_same_identity_are_summed()
    {
        var me = "MEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var r = Receipt("CONTRACT", 0, Leg(me, 100), Leg(me, 50));
        Assert.Equal(150, BobChainSource.SumQuTransfersTo(r, me).amount);
    }

    [Fact]
    public void A_plain_transfer_with_no_matching_log_falls_back_to_the_top_level()
    {
        var me = "MEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var r = Receipt(me, 70);
        Assert.Equal(70, BobChainSource.SumQuTransfersTo(r, me).amount);
    }

    [Fact]
    public void Nothing_to_the_identity_sums_to_zero()
    {
        var me = "MEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var r = Receipt("OTHER", 5, Leg("OTHER", 5));
        Assert.Equal(0, BobChainSource.SumQuTransfersTo(r, me).amount);
    }

    // ---------- #5: wait on tick disagreement instead of throwing ------------

    [Fact]
    public async Task Target_tick_selection_waits_through_a_transient_disagreement()
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3, AutoTickOffset = false, TickOffset = 3 };
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1000 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1050 };   // 50 apart → not in agreement
        var tp = new TickProvider(new MultiSourceVerifier(new[] { a, b }, cfg), cfg) { AutoOffset = false, ManualOffset = 3 };

        var task = tp.NextTargetTickWaitingAsync(default, TimeSpan.FromMilliseconds(10));
        await Task.Delay(60);
        Assert.False(task.IsCompleted);          // still waiting, NOT thrown/finalized

        b.Tick = 1000;                            // sources now agree
        var target = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1003u, target);              // 1000 + offset 3
    }

    [Fact]
    public async Task Waiting_target_tick_selection_still_honors_cancellation()
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3, AutoTickOffset = false, TickOffset = 3 };
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1000 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1050 };
        var tp = new TickProvider(new MultiSourceVerifier(new[] { a, b }, cfg), cfg) { AutoOffset = false, ManualOffset = 3 };
        using var cts = new CancellationTokenSource(80);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tp.NextTargetTickWaitingAsync(cts.Token, TimeSpan.FromMilliseconds(10)));
    }

    // ---------- #6: polling scan merges Bob legs the RPC can't see -----------

    [Fact]
    public async Task Polling_scan_captures_a_contract_payout_the_RPC_source_cannot_see()
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, DepositMode = DepositDetectionMode.Polling,
            DepositConfirmTicks = 3, DepositScanLookbackTicks = 200, DepositVerifyWindowTicks = 5,
            TrackPollInterval = TimeSpan.FromMilliseconds(20),
        };
        var rpc = new FakeSource(SourceKind.Rpc) { Tick = 1100 };   // deepest-indexed, but returns nothing (contract payout)
        var bob = new FakeSource(SourceKind.Bob) { Tick = 1100 };
        var id = TestIds.New();
        bob.Incoming = new() { new IncomingTransfer("sendmany", TestIds.New().Identity, id.Identity, 42, 1000) };
        var store = new InMemoryStateStore();
        var mon = new DepositMonitor(new MultiSourceVerifier(new[] { rpc, bob }, cfg), new TickProvider(new MultiSourceVerifier(new[] { rpc, bob }, cfg), cfg), store, cfg);

        await mon.WatchAsync(new DepositAddress("alice", "", id), default);
        await mon.ScanOnceAsync(default);

        var deps = await store.GetDepositsAsync(default);
        Assert.Contains(deps, d => d.TxHash == "sendmany" && d.Identity == id.Identity);  // merged from Bob, not dropped
    }

    // ---------- #7: one tx paying two watched addresses credits both ---------

    [Fact]
    public async Task Two_recipients_in_one_tx_are_both_stored_composite_key()
    {
        var store = new InMemoryStateStore();
        var a = new DepositRecord { TxHash = "tx", UserId = "ua", Identity = TestIds.New().Identity, Amount = 10, Tick = 5 };
        var b = new DepositRecord { TxHash = "tx", UserId = "ub", Identity = TestIds.New().Identity, Amount = 20, Tick = 5 };
        Assert.True(await store.TryInsertDepositAsync(a, default));
        Assert.True(await store.TryInsertDepositAsync(b, default));   // same tx hash, different recipient → NOT dropped
        Assert.Equal(2, (await store.GetDepositsAsync(default)).Count);
        Assert.NotEqual(a.Key, b.Key);
    }

    [Fact]
    public async Task Sqlite_keys_deposits_by_tx_hash_and_recipient()
    {
        var path = Path.Combine(Path.GetTempPath(), "qg-dep-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var store = new SqliteStateStore(path);
            var a = new DepositRecord { TxHash = "tx", UserId = "ua", Identity = TestIds.New().Identity, Amount = 10, Tick = 5 };
            var b = new DepositRecord { TxHash = "tx", UserId = "ub", Identity = TestIds.New().Identity, Amount = 20, Tick = 5 };
            Assert.True(await store.TryInsertDepositAsync(a, default));
            Assert.True(await store.TryInsertDepositAsync(b, default));
            Assert.Equal(2, (await store.GetDepositsAsync(default)).Count);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    // ---------- #8.2: resubscribe does not flap discovery health -------------

    [Fact]
    public void A_resubscribe_keeps_discovery_healthy_through_the_reconnect()
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = new[] { "n1" }, MinAgreeingSources = 2, DepositMode = DepositDetectionMode.Subscription };
        var a = new FakeSource(SourceKind.Rpc) { Tick = 100 };
        var mon = new DepositMonitor(new MultiSourceVerifier(new[] { a }, cfg), new TickProvider(new MultiSourceVerifier(new[] { a }, cfg), cfg), new InMemoryStateStore(), cfg, bobNodes: new[] { "n1" });

        mon.SetNodeConnectedForTest("n1", false);
        Assert.False(mon.IsDiscoveryHealthy());        // genuinely down, no recent resubscribe
        mon.SignalResubscribeForTest();
        Assert.True(mon.IsDiscoveryHealthy());          // expected brief reconnect → healthy within the grace
    }

    // ---------- #8.4: epoch-aware resume cursor ------------------------------
    // The cursor itself (encoding, ordering, resume options) is owned and unit-tested by the
    // base library (Qubic.Bob BobTransferCursorTests); here we assert the gateway's persisted
    // long resumes the subscription epoch-aware, and that a legacy bare logId still works.

    [Fact]
    public void A_persisted_cursor_resumes_after_the_last_log_epoch_aware()
    {
        var stored = new BobTransferCursor(244, 10690609).ToInt64();
        var opts = BobTransferCursor.FromInt64(stored).ToResumeOptions(new[] { "A" });
        Assert.Equal(244u, opts.StartEpoch);
        Assert.Equal(10690610, opts.StartLogId);     // resume AFTER the last processed log
    }

    [Fact]
    public void A_legacy_bare_logid_resumes_without_an_epoch()
    {
        var opts = BobTransferCursor.FromInt64(10690609).ToResumeOptions(new[] { "A" });
        Assert.Null(opts.StartEpoch);                 // epoch 0 → omit, exactly the old behavior
        Assert.Equal(10690610, opts.StartLogId);
    }

    [Fact]
    public void A_new_epoch_cursor_outranks_the_previous_epochs_larger_logid()
    {
        // The whole point: after a flip, epoch 245 logId 1 must outrank epoch 244 logId 9_999_999.
        Assert.True(new BobTransferCursor(245, 1) > new BobTransferCursor(244, 9_999_999));
    }

    // ---------- #9: a completed sweep links back to the deposits it moved ----

    private static DepositRecord Credited(string user, string identity, string txHash, long amount, uint tick = 1) => new()
    {
        TxHash = txHash, UserId = user, Identity = identity, Amount = amount,
        Tick = tick, State = DepositState.Credited, CreditedUtc = DateTime.UtcNow,
    };

    [Fact]
    public async Task A_completed_sweep_stamps_its_hash_and_Swept_state_onto_the_addresss_credited_deposits()
    {
        var store = new InMemoryStateStore();
        const string id = "ZVIUJTJPWPOIQGJDCDFIANVGYLACCTNFXGLCNBVJFCKZQWBNMDDCOJSERLJE";
        await store.UpsertDepositAsync(Credited("u1", id, "hashA", 1000, tick: 50), default);
        await store.UpsertDepositAsync(Credited("u1", id, "hashB", 250, tick: 90), default);

        var n = await SweepDepositLinker.LinkCompletedSweepAsync(store, id, "sweephash", sweptAsOfTick: 100, default);

        Assert.Equal(2, n);
        foreach (var d in await store.GetDepositsAsync(default))
        {
            Assert.Equal(DepositState.Swept, d.State);
            Assert.Equal("sweephash", d.SweepTxHash);     // the reported null is now populated
        }
    }

    [Fact]
    public async Task A_deposit_that_arrived_after_the_swept_balance_was_read_stays_Credited()
    {
        // M3: the swept amount was fixed at the as-of tick; a deposit that settled later was not
        // part of it and must NOT be reported as moved to the hot wallet.
        var store = new InMemoryStateStore();
        const string id = "ZVIUJTJPWPOIQGJDCDFIANVGYLACCTNFXGLCNBVJFCKZQWBNMDDCOJSERLJE";
        await store.UpsertDepositAsync(Credited("u1", id, "early", 1000, tick: 90), default);
        await store.UpsertDepositAsync(Credited("u1", id, "late", 500, tick: 150), default);   // arrived mid-sweep

        var n = await SweepDepositLinker.LinkCompletedSweepAsync(store, id, "sweephash", sweptAsOfTick: 100, default);

        Assert.Equal(1, n);
        var all = await store.GetDepositsAsync(default);
        Assert.Equal(DepositState.Swept, all.Single(d => d.TxHash == "early").State);
        var late = all.Single(d => d.TxHash == "late");
        Assert.Equal(DepositState.Credited, late.State);   // still on the deposit address
        Assert.Null(late.SweepTxHash);
    }

    [Fact]
    public async Task An_unknown_asof_tick_links_nothing_the_safe_direction()
    {
        var store = new InMemoryStateStore();
        const string id = "ZVIUJTJPWPOIQGJDCDFIANVGYLACCTNFXGLCNBVJFCKZQWBNMDDCOJSERLJE";
        await store.UpsertDepositAsync(Credited("u1", id, "hashA", 1000, tick: 50), default);

        Assert.Equal(0, await SweepDepositLinker.LinkCompletedSweepAsync(store, id, "sweephash", sweptAsOfTick: 0, default));
        Assert.Equal(DepositState.Credited, (await store.GetDepositsAsync(default)).Single().State);
    }

    [Fact]
    public async Task A_sweep_only_touches_its_own_addresss_deposits()
    {
        var store = new InMemoryStateStore();
        const string swept = "ZVIUJTJPWPOIQGJDCDFIANVGYLACCTNFXGLCNBVJFCKZQWBNMDDCOJSERLJE";
        const string other = "ZSSQQQIUMYQNKEJQERZKQYPAMVXCRCDFRPPPXJVANFZKSFNDEEOCEGIFKIFL";
        await store.UpsertDepositAsync(Credited("u1", swept, "hashA", 1000, tick: 50), default);
        await store.UpsertDepositAsync(Credited("u2", other, "hashB", 1500, tick: 50), default);

        await SweepDepositLinker.LinkCompletedSweepAsync(store, swept, "sweephash", sweptAsOfTick: 100, default);

        var all = await store.GetDepositsAsync(default);
        Assert.Equal(DepositState.Swept, all.Single(d => d.Identity == swept).State);
        var untouched = all.Single(d => d.Identity == other);
        Assert.Equal(DepositState.Credited, untouched.State);   // a different address is left alone
        Assert.Null(untouched.SweepTxHash);
    }

    [Fact]
    public async Task Linking_is_a_noop_without_a_sweep_hash()
    {
        var store = new InMemoryStateStore();
        const string id = "ZVIUJTJPWPOIQGJDCDFIANVGYLACCTNFXGLCNBVJFCKZQWBNMDDCOJSERLJE";
        await store.UpsertDepositAsync(Credited("u1", id, "hashA", 1000, tick: 50), default);

        Assert.Equal(0, await SweepDepositLinker.LinkCompletedSweepAsync(store, id, null, sweptAsOfTick: 100, default));
        Assert.Equal(DepositState.Credited, (await store.GetDepositsAsync(default)).Single().State);
    }

    [Fact]
    public async Task Linking_does_not_resweep_an_already_swept_deposit()
    {
        var store = new InMemoryStateStore();
        const string id = "ZVIUJTJPWPOIQGJDCDFIANVGYLACCTNFXGLCNBVJFCKZQWBNMDDCOJSERLJE";
        var already = Credited("u1", id, "hashA", 1000, tick: 50);
        already.State = DepositState.Swept;
        already.SweepTxHash = "firstsweep";
        await store.UpsertDepositAsync(already, default);

        // A later sweep of the same address (e.g. new funds) must not relabel the old record.
        Assert.Equal(0, await SweepDepositLinker.LinkCompletedSweepAsync(store, id, "secondsweep", sweptAsOfTick: 100, default));
        Assert.Equal("firstsweep", (await store.GetDepositsAsync(default)).Single().SweepTxHash);
    }

    // ---------- #10: catch-up progress ping must not reset the resume cursor -----
    // Bob emits a catchUpProgress ping every 100k logs while backfilling. It has an epoch but no
    // logId, so TransferNotification.LogId deserializes to 0. Before the fix, that (epoch, 0) could
    // replace an absent in-memory checkpoint and, once persisted, make the next (re)subscribe resume
    // at startLogId=1 — replaying the whole epoch and missing a live deposit.

    // NOTE: the `node` string below (e.g. "https://bob.example", an RFC 2606 reserved placeholder)
    // is only a dictionary KEY for the per-node checkpoint map — it is never dialed. These tests
    // drive the handler and the preload directly and never call StartAsync, so no WebSocket client
    // is created and no network connection is ever opened.
    private static DepositMonitor SubMonitor(IStateStore store, string node)
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = new[] { node }, DepositMode = DepositDetectionMode.Subscription };
        var a = new FakeSource(SourceKind.Rpc) { Tick = 100 };
        var v = new MultiSourceVerifier(new[] { a }, cfg);
        return new DepositMonitor(v, new TickProvider(v, cfg), store, cfg, bobNodes: new[] { node });
    }

    [Fact]
    public async Task A_catchup_progress_ping_does_not_move_the_resume_checkpoint()
    {
        const string node = "https://bob.example";
        var store = new InMemoryStateStore();
        var start = new BobTransferCursor(244, 11_146_565).ToInt64();
        await store.SetDepositLogCursorAsync(node, start, default);

        var mon = SubMonitor(store, node);
        await mon.PreloadNodeCheckpointsForTestAsync();

        // A catchUpProgress ping: epoch present, no logId (=> 0), not complete, no transfer body.
        await mon.HandleTransferForTestAsync(node, new TransferNotification { Epoch = 244, LogId = 0 });

        Assert.Equal(start, mon.NodeCheckpointForTest(node));
        var opts = BobTransferCursor.FromInt64(mon.NodeCheckpointForTest(node)!.Value).ToResumeOptions(new[] { "A" });
        Assert.Equal(11_146_566, opts.StartLogId);   // resumes AFTER the last real log, NOT at 1
    }

    [Fact]
    public async Task A_catchup_progress_ping_before_any_transfer_cannot_seed_the_checkpoint_at_one()
    {
        // The reported path: fresh process, empty in-memory map, a progress ping arrives first.
        const string node = "https://bob.example";
        var mon = SubMonitor(new InMemoryStateStore(), node);

        await mon.HandleTransferForTestAsync(node, new TransferNotification { Epoch = 244, LogId = 0 });

        Assert.Null(mon.NodeCheckpointForTest(node));   // the ping was ignored entirely — nothing stored
    }

    [Fact]
    public async Task A_real_transfer_advances_the_checkpoint()
    {
        const string node = "https://bob.example";
        var mon = SubMonitor(new InMemoryStateStore(), node);

        await mon.HandleTransferForTestAsync(node, new TransferNotification { Epoch = 244, LogId = 11_146_570 });

        Assert.Equal(new BobTransferCursor(244, 11_146_570).ToInt64(), mon.NodeCheckpointForTest(node));
    }

    [Fact]
    public async Task Preloaded_checkpoint_plus_Max_rejects_a_lower_out_of_order_logid()
    {
        // Preload restores the stored high-water mark so even a lower real logId (replay / reorder)
        // cannot regress the checkpoint.
        const string node = "https://bob.example";
        var store = new InMemoryStateStore();
        var high = new BobTransferCursor(244, 11_146_565).ToInt64();
        await store.SetDepositLogCursorAsync(node, high, default);

        var mon = SubMonitor(store, node);
        await mon.PreloadNodeCheckpointsForTestAsync();

        await mon.HandleTransferForTestAsync(node, new TransferNotification { Epoch = 244, LogId = 10_000_000 });

        Assert.Equal(high, mon.NodeCheckpointForTest(node));   // Max kept the higher stored value
    }
}

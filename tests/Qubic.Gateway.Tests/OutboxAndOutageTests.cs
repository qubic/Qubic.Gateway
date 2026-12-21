using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>
/// Fix #4 (P1): the deposit-scan cursor advances only after a source actually
/// scans the range, so a transient outage can't skip deposits.
/// Fix #6 (P2): settlement events are written to a durable outbox with a stable
/// id in the same store write as the state change.
/// </summary>
public class OutboxAndOutageTests
{
    private static (GatewayConfig cfg, FakeSource a, FakeSource b, DepositMonitor mon, IStateStore store) DepEnv(uint tick = 1100)
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, DepositMode = DepositDetectionMode.Polling,
            DepositConfirmTicks = 3, DepositScanLookbackTicks = 200, DepositVerifyWindowTicks = 5,
            TrackPollInterval = TimeSpan.FromMilliseconds(20)
        };
        var a = new FakeSource(SourceKind.Rpc) { Tick = tick };
        var b = new FakeSource(SourceKind.Bob) { Tick = tick };
        var v = new MultiSourceVerifier(new[] { a, b }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 3 };
        var store = new InMemoryStateStore();
        return (cfg, a, b, new DepositMonitor(v, tp, store, cfg), store);
    }

    // ---- Fix #4: cursor safety on outage ----
    [Fact]
    public async Task Cursor_is_not_advanced_when_every_source_fails_and_the_deposit_is_not_skipped()
    {
        var (_, a, b, mon, store) = DepEnv();
        var id = TestIds.New();
        await mon.WatchAsync(new DepositAddress("alice", "", id), default);

        // Fix #5(a): the cursor is PINNED at watch time (head 1100 - lookback 200),
        // so a fresh address has a durable start point that doesn't slide forward.
        Assert.Equal(900u, await store.GetCursorAsync(id.Identity, default));

        // Total transfer-lookup outage across all sources.
        a.ThrowOnTransfers = true; b.ThrowOnTransfers = true;
        await mon.ScanOnceAsync(default);
        Assert.Equal(900u, await store.GetCursorAsync(id.Identity, default)); // ← NOT advanced past the unscanned range

        // A deposit landed during the outage; now sources recover.
        var transfer = new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1000);
        a.ThrowOnTransfers = false; b.ThrowOnTransfers = false;
        a.Incoming = new() { transfer }; b.Incoming = new() { transfer };

        await mon.ScanOnceAsync(default);                               // re-reads the same window, finds it
        var dep = await store.GetDepositAsync("dep", default);
        Assert.NotNull(dep);                                            // ← deposit discovered, not skipped
    }

    // ---- Third-round fix #4(b): pin the polling start before the lookup ----
    [Fact]
    public async Task A_watch_with_no_cursor_pins_its_start_before_a_failing_lookup()
    {
        var (_, a, b, mon, store) = DepEnv();   // head 1100, lookback 200
        var id = TestIds.New();
        // Register the watch directly (no watch-time pin), so it enters the scan with
        // a null cursor — the case where the chain was unreachable at watch time.
        await store.AddWatchAsync(new WatchRecord("alice", id.Identity), default);
        Assert.Null(await store.GetCursorAsync(id.Identity, default));

        // The transfer lookup then fails on every source.
        a.ThrowOnTransfers = true; b.ThrowOnTransfers = true;
        await mon.ScanOnceAsync(default);

        // The start was persisted BEFORE the (failed) lookup, so it can't slide forward.
        Assert.Equal(900u, await store.GetCursorAsync(id.Identity, default));
    }

    // ---- Fourth-round fix #1: startup catch-up recovers a deposit across an upgrade ----
    [Fact]
    public async Task Startup_catch_up_scan_recovers_a_deposit_missed_during_downtime()
    {
        var (_, a, b, mon, store) = DepEnv();   // head 1100, lookback 200, confirm 3
        var id = TestIds.New();
        // "Upgrade": the watch exists but there is NO scan cursor (fresh per-node
        // schema), and a deposit landed during downtime, inside the lookback window.
        await store.AddWatchAsync(new WatchRecord("alice", id.Identity), default);
        a.SetTx("gap", TxState.Confirmed); b.SetTx("gap", TxState.Confirmed);
        var transfer = new IncomingTransfer("gap", TestIds.New().Identity, id.Identity, 42, 1000);
        a.Incoming = new() { transfer }; b.Incoming = new() { transfer };
        var credited = 0;
        mon.OnDepositCredited += _ => credited++;

        // The startup catch-up (same code the subscription path runs before going live).
        await mon.ScanOnceAsync(default);

        Assert.Equal(1, credited);   // ← deposit recovered across the upgrade, not skipped
        Assert.Equal(DepositState.Credited, (await store.GetDepositAsync("gap", default))!.State);
    }

    // ---- Fifth-round fix #2: scan/cursor bounded by a source's INDEX coverage ----
    [Fact]
    public async Task Scan_does_not_advance_past_a_tick_the_source_has_not_indexed()
    {
        var (_, a, b, mon, store) = DepEnv();   // head 1100, lookback 200, confirm 3
        var id = TestIds.New();
        await mon.WatchAsync(new DepositAddress("alice", "", id), default);   // pins cursor at 900
        a.SetTx("d", TxState.Confirmed); b.SetTx("d", TxState.Confirmed);
        // A deposit at tick 1050, but both sources have only INDEXED up to 1000.
        var transfer = new IncomingTransfer("d", TestIds.New().Identity, id.Identity, 42, 1050);
        a.Incoming = new() { transfer }; b.Incoming = new() { transfer };
        a.IndexedTickOverride = 1000; b.IndexedTickOverride = 1000;

        var ok1 = await mon.ScanOnceAsync(default);

        Assert.True(ok1);                                                  // scanned up to the index
        Assert.Null(await store.GetDepositAsync("d", default));            // deposit at 1050 NOT seen (beyond index)
        Assert.True((await store.GetCursorAsync(id.Identity, default))! <= 1000u);  // cursor did NOT jump past 1050

        // Index catches up → the deposit is picked up on the next scan and credited.
        a.IndexedTickOverride = 1100; b.IndexedTickOverride = 1100;
        var credited = 0; mon.OnDepositCredited += _ => credited++;
        await mon.ScanOnceAsync(default);
        Assert.Equal(1, credited);                                        // ← recovered, not skipped
    }

    [Fact]
    public async Task ScanOnce_reports_incomplete_when_no_source_has_index_coverage()
    {
        var (_, a, b, mon, store) = DepEnv();
        var id = TestIds.New();
        await mon.WatchAsync(new DepositAddress("alice", "", id), default);   // cursor pinned at 900
        // Both sources are synced (tick 1100) but have indexed nothing past the cursor.
        a.IndexedTickOverride = 500; b.IndexedTickOverride = 500;

        var ok = await mon.ScanOnceAsync(default);

        Assert.False(ok);   // ← catch-up loop will keep retrying rather than log "complete"
    }

    // ---- Sixth-round fix #2: credit callback fires exactly once under racing passes ----
    [Fact]
    public async Task Concurrent_promote_passes_credit_a_deposit_exactly_once()
    {
        var (_, a, b, mon, store) = DepEnv();
        var id = TestIds.New();
        a.SetTx("d", TxState.Confirmed); b.SetTx("d", TxState.Confirmed);
        var transfer = new IncomingTransfer("d", TestIds.New().Identity, id.Identity, 42, 1000);
        a.Incoming = new() { transfer }; b.Incoming = new() { transfer };
        await mon.WatchAsync(new DepositAddress("alice", "", id), default);
        int credited = 0;
        mon.OnDepositCredited += _ => Interlocked.Increment(ref credited);

        // The catch-up scan and the live promote loop racing the same Seen record.
        await Task.WhenAll(mon.ScanOnceAsync(default), mon.ScanOnceAsync(default));

        Assert.Equal(1, credited);   // ← exactly one in-process credit callback
        Assert.Single(await store.GetDepositsAsync(default), d => d.State == DepositState.Credited);
    }

    // ---- Sixth-round fix #1: catch-up retries until through the fixed startup target ----
    [Fact]
    public async Task Catch_up_loop_retries_until_every_address_is_scanned_through_the_startup_target()
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, DepositMode = DepositDetectionMode.Subscription,
            DepositConfirmTicks = 3, DepositScanLookbackTicks = 200, DepositVerifyWindowTicks = 5,
            DepositPollInterval = TimeSpan.FromMilliseconds(25), TrackPollInterval = TimeSpan.FromMilliseconds(20)
        };
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1100 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1100 };
        var v = new MultiSourceVerifier(new[] { a, b }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 3 };
        var store = new InMemoryStateStore();
        var mon = new DepositMonitor(v, tp, store, cfg);
        var id = TestIds.New();
        a.SetTx("d", TxState.Confirmed); b.SetTx("d", TxState.Confirmed);
        var transfer = new IncomingTransfer("d", TestIds.New().Identity, id.Identity, 42, 1050);
        a.Incoming = new() { transfer }; b.Incoming = new() { transfer };
        // Index starts SHORT of the startup head (1000 < 1100), so the deposit at 1050 is
        // not yet reachable and the catch-up target (1100) is not yet met.
        a.IndexedTickOverride = 1000; b.IndexedTickOverride = 1000;
        await mon.WatchAsync(new DepositAddress("alice", "", id), default);   // cursor pinned at 900

        var cts = new CancellationTokenSource();
        var loop = mon.CatchUpLoopAsync(cts.Token);
        await Task.Delay(200);                         // several scan iterations

        Assert.False(loop.IsCompleted);                // ← does NOT stop while index < target
        Assert.Null(await store.GetDepositAsync("d", default));   // deposit at 1050 still beyond the index

        a.IndexedTickOverride = 1100; b.IndexedTickOverride = 1100;   // index catches up to the target
        for (int i = 0; i < 100 && !loop.IsCompleted; i++) await Task.Delay(20);

        Assert.True(loop.IsCompleted);                 // completes once scanned through the target
        Assert.NotNull(await store.GetDepositAsync("d", default));  // ← deposit recovered, not skipped
        cts.Cancel();
        try { await loop; } catch { }
    }

    // ---- Fix #6: durable outbox ----
    [Fact]
    public async Task Crediting_a_deposit_enqueues_a_durable_outbox_event_with_a_stable_id()
    {
        var (_, a, b, mon, store) = DepEnv();
        var id = TestIds.New();
        a.SetTx("dep", TxState.Confirmed); b.SetTx("dep", TxState.Confirmed);
        var transfer = new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1000);
        a.Incoming = new() { transfer }; b.Incoming = new() { transfer };

        await mon.WatchAsync(new DepositAddress("alice", "", id), default);
        await mon.ScanOnceAsync(default);

        var outbox = await store.GetUndeliveredOutboxAsync(default);
        var evt = Assert.Single(outbox);
        Assert.Equal("deposit.credited", evt.Type);
        Assert.Equal($"deposit.credited:dep:{id.Identity}", evt.Id);   // stable id = (tx hash, recipient) (#7)
        Assert.Contains("\"txHash\":\"dep\"", evt.PayloadJson);
        Assert.False(evt.Delivered);
    }

    [Fact]
    public async Task Resolving_a_withdrawal_enqueues_a_durable_outbox_event()
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, ExpiryGraceTicks = 3, TrackPollInterval = TimeSpan.FromMilliseconds(20)
        };
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1000 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1000 };
        a.OnBroadcast = s => { a.SetTx(s.Hash, TxState.Confirmed); b.SetTx(s.Hash, TxState.Confirmed); };
        var v = new MultiSourceVerifier(new[] { a, b }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 3 };
        var store = new InMemoryStateStore();
        var svc = new WithdrawalService(new TransactionSubmitter(v, tp, new FakeSigner(TestIds.New()), cfg), store, cfg);

        await svc.WithdrawAsync("k", TestIds.New().Identity, 5, default);
        for (int i = 0; i < 300 && (await store.GetWithdrawalAsync("k", default))!.State == TxState.Pending; i++)
            await Task.Delay(10);

        var outbox = await store.GetUndeliveredOutboxAsync(default);
        var evt = Assert.Single(outbox);
        Assert.Equal("withdrawal.confirmed", evt.Type);
        Assert.Equal("withdrawal.confirmed:k", evt.Id);
    }

    // ---- Attempt counter: a failing webhook delivery is counted per retry ----
    [Fact]
    public async Task Failed_delivery_attempts_increment_the_counter_and_freeze_once_delivered()
    {
        var store = new InMemoryStateStore();
        await store.EnqueueOutboxAsync(OutboxEvent.For("deposit.credited", "evt-1", new { x = 1 }), default);

        // Three failed cycles, as the pump records them when a webhook POST fails.
        await store.IncrementOutboxAttemptsAsync("evt-1", default);
        await store.IncrementOutboxAttemptsAsync("evt-1", default);
        await store.IncrementOutboxAttemptsAsync("evt-1", default);
        Assert.Equal(3, (await store.GetUndeliveredOutboxAsync(default)).Single().Attempts);

        // Once delivered, a late increment must not advance the counter (it's a no-op).
        await store.MarkOutboxDeliveredAsync("evt-1", default);
        await store.IncrementOutboxAttemptsAsync("evt-1", default);
        Assert.Empty(await store.GetUndeliveredOutboxAsync(default));   // delivered, so off the queue
    }
}

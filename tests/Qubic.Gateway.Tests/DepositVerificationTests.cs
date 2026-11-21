using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>
/// Fix #3 (P1): a deposit's amount/recipient/tick come from whichever source
/// discovered it first and must not be trusted on their own. Before crediting,
/// the transfer details are cross-verified across sources and the QUORUM-agreed
/// amount is credited — so a wrong or malicious discovery can't credit a wrong
/// value, and a status-confirmed tx with unverifiable details isn't credited.
/// </summary>
public class DepositVerificationTests
{
    // Three sources (a=rpc first in order, b,c=bob). 'a' is the discovery source in polling.
    private static (GatewayConfig cfg, FakeSource a, FakeSource b, FakeSource c, DepositMonitor mon, IStateStore store)
        Env(uint tick = 1100)
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "b", "c" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, DepositMode = DepositDetectionMode.Polling,
            DepositConfirmTicks = 3, DepositScanLookbackTicks = 200, DepositVerifyWindowTicks = 5,
            TrackPollInterval = TimeSpan.FromMilliseconds(20)
        };
        var a = new FakeSource(SourceKind.Rpc) { Tick = tick };
        var b = new FakeSource(SourceKind.Bob) { Tick = tick };
        var c = new FakeSource(SourceKind.Bob) { Tick = tick };
        var v = new MultiSourceVerifier(new[] { a, b, c }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 3 };
        var store = new InMemoryStateStore();
        return (cfg, a, b, c, new DepositMonitor(v, tp, store, cfg), store);
    }

    [Fact]
    public async Task Credits_the_quorum_amount_when_the_discovery_source_disagrees()
    {
        var (_, a, b, c, mon, store) = Env();
        var id = TestIds.New();
        a.SetTx("dep", TxState.Confirmed); b.SetTx("dep", TxState.Confirmed); c.SetTx("dep", TxState.Confirmed);

        // Discovery source 'a' LIES about the amount; the other two agree on the truth (42).
        a.Incoming = new() { new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 999, 1000) };
        b.Incoming = new() { new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1000) };
        c.Incoming = new() { new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1000) };

        await mon.WatchAsync(new DepositAddress("alice", "", id), default);
        var credited = new List<DepositRecord>();
        mon.OnDepositCredited += d => credited.Add(d);

        await mon.ScanOnceAsync(default);

        Assert.Single(credited);
        Assert.Equal(42, credited[0].Amount);   // ← quorum value, NOT the discovery source's 999
    }

    [Fact]
    public async Task Does_not_credit_when_transfer_details_lack_a_quorum()
    {
        var (_, a, b, c, mon, store) = Env();
        var id = TestIds.New();
        // Status is confirmed by all three…
        a.SetTx("dep", TxState.Confirmed); b.SetTx("dep", TxState.Confirmed); c.SetTx("dep", TxState.Confirmed);
        // …but only ONE source can produce the transfer details → no quorum on amount/recipient/tick.
        a.Incoming = new() { new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1000) };

        await mon.WatchAsync(new DepositAddress("alice", "", id), default);
        var credited = 0;
        mon.OnDepositCredited += _ => credited++;

        await mon.ScanOnceAsync(default);

        Assert.Equal(0, credited);               // status-confirmed is not enough without detail quorum
        Assert.Equal(DepositState.Seen, (await store.GetDepositAsync("dep", default))!.State);
    }

    // ---- Second-round fix #6 (P2): confirm delay applies to the VERIFIED tick ----
    [Fact]
    public async Task Does_not_credit_until_the_quorum_verified_tick_is_past_the_confirm_delay()
    {
        // Head is 1100, confirm delay 3. Discovery reported tick 1096 (past the delay),
        // but the QUORUM places the real inclusion at tick 1099 — only 1 tick in the
        // past, INSIDE the confirm delay. Crediting now would skip the data-
        // availability buffer against the true tick, so the monitor must wait.
        // (Both ticks sit within the ±5 detail-verification window.)
        var (_, a, b, c, mon, store) = Env(tick: 1100);
        var id = TestIds.New();
        a.SetTx("dep", TxState.Confirmed); b.SetTx("dep", TxState.Confirmed); c.SetTx("dep", TxState.Confirmed);
        // Discovery (source a) reports tick 1096; the quorum (b, c) says 1099.
        a.Incoming = new() { new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1096) };
        b.Incoming = new() { new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1099) };
        c.Incoming = new() { new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1099) };

        await mon.WatchAsync(new DepositAddress("alice", "", id), default);
        var credited = new List<DepositRecord>();
        mon.OnDepositCredited += d => credited.Add(d);

        await mon.ScanOnceAsync(default);
        Assert.Empty(credited);   // verified tick 1099 is within the confirm delay of head 1100
        var dep = await store.GetDepositAsync("dep", default);
        Assert.Equal(DepositState.Seen, dep!.State);   // still Seen — NOT credited, and NOT reverted/rewritten
        // The waiting pass no longer issues its own write (that unconditional write could
        // clobber a concurrent Seen→Credited commit). The corrected tick we observe here is
        // the in-process object the promote pass mutated; a durable store keeps the discovery
        // value until credit, when the quorum tick is written atomically (asserted below).
        Assert.Equal(1099u, dep.Tick);

        // Head advances past the verified tick + delay → now it credits the QUORUM tick.
        a.Tick = 1200; b.Tick = 1200; c.Tick = 1200;
        await mon.ScanOnceAsync(default);
        Assert.Single(credited);
        Assert.Equal(1099u, credited[0].Tick);   // corrected to the quorum tick at credit time
    }

    // ---- Latest round, finding 1 (P1): a waiting promote pass must not revert a concurrent credit ----
    [Fact]
    public async Task A_concurrent_credit_is_not_reverted_by_a_waiting_promote_pass()
    {
        // Discovery (source a) reports tick 1096; the quorum (b, c) places the real
        // inclusion at 1099 — inside the confirm delay of head 1100, so this promote
        // pass takes the "wait" branch. DURING its detail lookup a concurrent pass
        // commits the credit (Seen→Credited). The waiting pass must NOT write its stale
        // Seen snapshot back over that credit (which would revert it and re-credit later).
        var (_, a, b, c, mon, store) = Env(tick: 1100);
        var id = TestIds.New();
        a.SetTx("dep", TxState.Confirmed); b.SetTx("dep", TxState.Confirmed); c.SetTx("dep", TxState.Confirmed);
        a.Incoming = new() { new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1096) };
        b.Incoming = new() { new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1099) };
        c.Incoming = new() { new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1099) };

        await mon.WatchAsync(new DepositAddress("alice", "", id), default);

        // Inject a racing credit the first time the deposit is looked up while still Seen
        // (i.e. during the waiting pass's detail verification). CommitDepositCreditAsync is
        // conditional, so it fires at most once.
        a.OnGetIncoming = () =>
        {
            var d = store.GetDepositAsync("dep", default).GetAwaiter().GetResult();
            if (d is { State: DepositState.Seen })
            {
                // Commit a DISTINCT record instance (as a real store does — the in-memory
                // fake otherwise hands back the very object the promote loop holds, which
                // would mask the clobber). After this, the stored record is Credited while
                // the waiting pass still holds its own Seen snapshot.
                var concurrent = new DepositRecord
                {
                    TxHash = d.TxHash, UserId = d.UserId, Identity = d.Identity,
                    Amount = d.Amount, Tick = d.Tick, State = DepositState.Seen, CreditedUtc = DateTime.UtcNow
                };
                store.CommitDepositCreditAsync(concurrent, OutboxEvent.For("deposit.credited", "deposit.credited:dep", new { }), default).GetAwaiter().GetResult();
            }
        };

        await mon.ScanOnceAsync(default);

        // The concurrent credit survives: the waiting pass did not clobber it back to Seen.
        Assert.Equal(DepositState.Credited, (await store.GetDepositAsync("dep", default))!.State);
    }

    // ---- Latest round, finding 2 (P2): scan the deepest-indexed source, not merely the first ----
    [Fact]
    public async Task Scans_the_deepest_indexed_source_not_merely_the_first()
    {
        // Source a is indexed only a confirmation buffer past the cursor; a scan from it
        // "succeeds" yet cannot advance the cursor. A fully-indexed source (b) sits later
        // in the list. Stopping at the first source would repeat the same range forever and
        // never see a deposit at tick 1050; ranking by coverage consults b and finds it.
        var (_, a, b, c, mon, store) = Env(tick: 1100);
        var id = TestIds.New();
        await mon.WatchAsync(new DepositAddress("alice", "", id), default);   // pins cursor at 900 (head 1100 - lookback 200)

        a.IndexedTickOverride = 903;    // only 'confirm' ticks past the cursor → cannot move it
        b.IndexedTickOverride = 1100;   // fully caught up
        c.IndexedTickOverride = 1100;

        a.SetTx("dep", TxState.Confirmed); b.SetTx("dep", TxState.Confirmed); c.SetTx("dep", TxState.Confirmed);
        foreach (var s in new[] { a, b, c })
            s.Incoming = new() { new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1050) };

        var credited = new List<DepositRecord>();
        mon.OnDepositCredited += d => credited.Add(d);

        await mon.ScanOnceAsync(default);

        Assert.Single(credited);          // the deposit at 1050 was found via the deeper-indexed source
        Assert.Equal(42, credited[0].Amount);
    }
}

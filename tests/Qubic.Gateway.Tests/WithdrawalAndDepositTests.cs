using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

public class WithdrawalAndDepositTests
{
    private static (GatewayConfig cfg, FakeSource a, FakeSource b, MultiSourceVerifier v, TickProvider tp) Env()
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, DepositMode = DepositDetectionMode.Polling,
            DepositConfirmTicks = 3, DepositScanLookbackTicks = 200, TrackPollInterval = TimeSpan.FromMilliseconds(25)
        };
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1100 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1100 };
        var v = new MultiSourceVerifier(new[] { a, b }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 3 };
        return (cfg, a, b, v, tp);
    }

    // ---- Withdrawal idempotency ----
    [Fact]
    public async Task Repeated_idempotency_key_returns_existing_and_does_not_broadcast()
    {
        var (cfg, a, b, v, tp) = Env();
        var store = new InMemoryStateStore();
        var dest = TestIds.New().Identity;
        await store.UpsertWithdrawalAsync(new WithdrawalRecord
        { IdempotencyKey = "k1", ToIdentity = dest, Amount = 5, State = TxState.Confirmed, FinalHash = "h" }, default);

        var submitter = new TransactionSubmitter(v, tp, new FakeSigner(TestIds.New()), cfg);
        var svc = new WithdrawalService(submitter, store, cfg);

        var rec = await svc.WithdrawAsync("k1", dest, 5, default);   // SAME key, same amount+dest

        Assert.Equal(TxState.Confirmed, rec.State);     // returned the existing settled record
        Assert.Equal("h", rec.FinalHash);
        Assert.Empty(a.Broadcasts);                      // no second broadcast => no double-pay
        Assert.Empty(b.Broadcasts);
    }

    [Theory]
    [InlineData("", "VALID", 1)]       // missing key
    [InlineData("k", "not-an-id", 1)]  // bad destination
    public async Task Rejects_invalid_requests(string key, string to, long amount)
    {
        var (cfg, _, _, v, tp) = Env();
        var svc = new WithdrawalService(new TransactionSubmitter(v, tp, new FakeSigner(TestIds.New()), cfg), new InMemoryStateStore(), cfg);
        var dest = to == "VALID" ? TestIds.New().Identity : to;
        await Assert.ThrowsAsync<ArgumentException>(() => svc.WithdrawAsync(key, dest, amount, default));
    }

    [Fact]
    public async Task Rejects_non_positive_amount()
    {
        var (cfg, _, _, v, tp) = Env();
        var svc = new WithdrawalService(new TransactionSubmitter(v, tp, new FakeSigner(TestIds.New()), cfg), new InMemoryStateStore(), cfg);
        await Assert.ThrowsAsync<ArgumentException>(() => svc.WithdrawAsync("k", TestIds.New().Identity, 0, default));
    }

    // ---- Deposit polling: detect + credit, and dedup ----
    [Fact]
    public async Task Polling_detects_and_credits_once()
    {
        var (cfg, a, b, v, tp) = Env();
        var store = new InMemoryStateStore();
        var id = TestIds.New();
        a.SetTx("dep", TxState.Confirmed); b.SetTx("dep", TxState.Confirmed);
        // Both sources report the transfer so its amount/recipient/tick are quorum-verifiable.
        var incoming = new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1000);
        a.Incoming = new() { incoming };
        b.Incoming = new() { incoming };

        var mon = new DepositMonitor(v, tp, store, cfg);
        await mon.WatchAsync(new DepositAddress("alice", "", id), default);

        var credited = new List<DepositRecord>();
        var seen = 0;
        mon.OnDepositCredited += d => credited.Add(d);
        mon.OnDepositSeen += _ => Interlocked.Increment(ref seen);

        await mon.ScanOnceAsync(default);   // detect (seen) + promote (credited)
        await mon.ScanOnceAsync(default);   // second scan must NOT re-detect or re-credit

        Assert.Single(credited);
        Assert.Equal(42, credited[0].Amount);
        Assert.Equal("alice", credited[0].UserId);
        Assert.Equal(1, seen);              // dedup: seen fired exactly once
        Assert.Single(await store.GetDepositsAsync(default));
    }

    [Fact]
    public async Task Deposit_not_credited_until_confirmed_by_quorum()
    {
        var (cfg, a, b, v, tp) = Env();
        var store = new InMemoryStateStore();
        var id = TestIds.New();
        a.SetTx("dep", TxState.Confirmed);   // only ONE source confirms (< min 2)
        a.Incoming = new() { new IncomingTransfer("dep", TestIds.New().Identity, id.Identity, 42, 1000) };

        var mon = new DepositMonitor(v, tp, store, cfg);
        await mon.WatchAsync(new DepositAddress("alice", "", id), default);
        var credited = 0;
        mon.OnDepositCredited += _ => credited++;

        await mon.ScanOnceAsync(default);

        Assert.Equal(0, credited);           // seen, but not credited without quorum
        Assert.Equal(DepositState.Seen, (await store.GetDepositAsync("dep", default))!.State);
    }
}

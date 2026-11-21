using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>
/// Fix #2 (P1): the idempotency key is claimed with an ATOMIC insert, so racing
/// requests can't both execute, and reusing a key for a different amount or
/// destination is rejected rather than silently treated as idempotent.
/// </summary>
public class WithdrawalIdempotencyTests
{
    private static (GatewayConfig cfg, FakeSource a, FakeSource b, WithdrawalService svc, InMemoryStateStore store) Env()
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, ExpiryGraceTicks = 3, TrackPollInterval = TimeSpan.FromMilliseconds(20)
        };
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1000 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1000 };
        var v = new MultiSourceVerifier(new[] { a, b }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 3 };
        // Any broadcast confirms immediately, so a winner resolves quickly.
        a.OnBroadcast = s => { a.SetTx(s.Hash, TxState.Confirmed); b.SetTx(s.Hash, TxState.Confirmed); };
        var sub = new TransactionSubmitter(v, tp, new FakeSigner(TestIds.New()), cfg);
        var store = new InMemoryStateStore();
        return (cfg, a, b, new WithdrawalService(sub, store, cfg), store);
    }

    [Fact]
    public async Task Concurrent_requests_with_the_same_key_broadcast_exactly_once()
    {
        var (_, a, _, svc, store) = Env();
        var dest = TestIds.New().Identity;

        // 12 racing callers, same key/amount/destination.
        var tasks = Enumerable.Range(0, 12).Select(_ => svc.WithdrawAsync("same-key", dest, 5, default)).ToArray();
        await Task.WhenAll(tasks);

        // Let the single winner's background execution finish.
        for (int i = 0; i < 300 && (await store.GetWithdrawalAsync("same-key", default))!.State == TxState.Pending; i++)
            await Task.Delay(10);

        Assert.Single(await store.GetWithdrawalsAsync(default));    // one record for the key
        Assert.Single(a.Broadcasts);                               // ← exactly one broadcast, no double-pay
        Assert.All(tasks, t => Assert.Equal("same-key", t.Result.IdempotencyKey));
    }

    [Fact]
    public async Task Reusing_a_key_with_a_different_destination_is_rejected()
    {
        var (_, _, _, svc, _) = Env();
        await svc.WithdrawAsync("k", TestIds.New().Identity, 5, default);
        await Assert.ThrowsAsync<ArgumentException>(() => svc.WithdrawAsync("k", TestIds.New().Identity, 5, default));
    }

    [Fact]
    public async Task Reusing_a_key_with_a_different_amount_is_rejected()
    {
        var (_, _, _, svc, _) = Env();
        var dest = TestIds.New().Identity;
        await svc.WithdrawAsync("k", dest, 5, default);
        await Assert.ThrowsAsync<ArgumentException>(() => svc.WithdrawAsync("k", dest, 6, default));
    }
}

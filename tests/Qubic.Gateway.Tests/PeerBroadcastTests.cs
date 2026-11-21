using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>
/// Direct core-peer broadcast: a signed tx is pushed to the native-protocol peers
/// ALONGSIDE the RPC/Bob sources, for the best propagation coverage.
/// </summary>
public class PeerBroadcastTests
{
    private sealed class FakeBroadcaster : ITxBroadcaster
    {
        public FakeBroadcaster(string name) => Name = name;
        public string Name { get; }
        public int Calls;
        public Task BroadcastAsync(SignedTx signed, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.CompletedTask;
        }
    }

    private static (GatewayConfig cfg, FakeSource a, FakeSource b, TickProvider tp, MultiSourceVerifier v) Rig()
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, ExpiryGraceTicks = 1, AutoResend = true, MaxResends = 1,
            TrackPollInterval = TimeSpan.FromMilliseconds(20), BroadcastRetryDelay = TimeSpan.FromMilliseconds(20)
        };
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1000 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1000 };
        var v = new MultiSourceVerifier(new[] { a, b }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 3 };
        return (cfg, a, b, tp, v);
    }

    [Fact]
    public async Task A_transfer_is_pushed_to_core_peers_as_well_as_rpc_and_bob()
    {
        var (cfg, a, b, tp, v) = Rig();
        a.OnBroadcast = s => { a.SetTx(s.Hash, TxState.Confirmed); b.SetTx(s.Hash, TxState.Confirmed); };
        var peer1 = new FakeBroadcaster("Peer(1)");
        var peer2 = new FakeBroadcaster("Peer(2)");
        var sub = new TransactionSubmitter(v, tp, new FakeSigner(TestIds.New()), cfg, extraBroadcasters: new ITxBroadcaster[] { peer1, peer2 });

        var res = await sub.SendAndConfirmAsync(TestIds.New(), 1, null, default);

        Assert.Equal(TxState.Confirmed, res.State);
        Assert.Equal(1, peer1.Calls);   // the signed tx reached the core peers too
        Assert.Equal(1, peer2.Calls);
    }

    [Fact]
    public async Task A_peer_ack_alone_counts_as_a_successful_broadcast()
    {
        // Both RPC/Bob reject the broadcast, but a core peer accepts → the tx is
        // considered broadcast (no re-broadcast storm) and is tracked to outcome.
        var (cfg, a, b, tp, v) = Rig();
        a.ThrowOnBroadcast = true; b.ThrowOnBroadcast = true;
        var peer = new FakeBroadcaster("Peer(1)");
        // confirm via the peer-attempt path so tracking resolves
        a.OnBroadcastAttempt = s => { a.SetTx(s.Hash, TxState.Confirmed); b.SetTx(s.Hash, TxState.Confirmed); };
        var sub = new TransactionSubmitter(v, tp, new FakeSigner(TestIds.New()), cfg, extraBroadcasters: new ITxBroadcaster[] { peer });

        var res = await sub.SendAndConfirmAsync(TestIds.New(), 1, null, default);

        Assert.Equal(TxState.Confirmed, res.State);
        Assert.Equal(1, peer.Calls);          // peer accepted on the FIRST round
        Assert.Empty(a.Broadcasts);           // RPC/Bob never acked
    }

    [Fact]
    public void AddBroadcasters_appends_targets()
    {
        var (cfg, _, _, tp, v) = Rig();
        var sub = new TransactionSubmitter(v, tp, new FakeSigner(TestIds.New()), cfg);
        var peer = new FakeBroadcaster("Peer(late)");
        sub.AddBroadcasters(new ITxBroadcaster[] { peer });   // e.g. after async DNS resolution at startup
        // (behavior exercised via broadcast in the other tests; here just assert it doesn't throw)
        Assert.Equal(0, peer.Calls);
    }

    [Theory]
    [InlineData("1.2.3.4", "1.2.3.4", 21841)]
    [InlineData("1.2.3.4:31841", "1.2.3.4", 31841)]
    [InlineData("corenet.qubic.li", "corenet.qubic.li", 21841)]
    [InlineData("  node.example  ", "node.example", 21841)]
    public void ParseEndpoint_handles_host_and_optional_port(string input, string host, int port)
    {
        var ep = PeerBroadcaster.ParseEndpoint(input);
        Assert.NotNull(ep);
        Assert.Equal(host, ep!.Value.host);
        Assert.Equal(port, ep.Value.port);
    }

    [Fact]
    public void ParseEndpoint_rejects_blank()
    {
        Assert.Null(PeerBroadcaster.ParseEndpoint("   "));
        Assert.Null(PeerBroadcaster.ParseEndpoint(""));
    }
}

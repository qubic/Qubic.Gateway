namespace Qubic.Gateway.Core;

/// <summary>
/// An additional place a signed transaction can be pushed to the network, beyond
/// the RPC/Bob verification sources — e.g. a direct connection to a core peer over
/// the native Qubic protocol. Broadcast-only: it does NOT participate in consensus
/// or tx-status verification (those stay on the query-capable RPC/Bob sources).
/// Throws on failure, like <see cref="IChainSource.BroadcastAsync"/>, so the
/// submitter counts acks and errors uniformly across every target.
/// </summary>
public interface ITxBroadcaster
{
    /// <summary>Human-readable identifier (e.g. "Peer(1.2.3.4:21841)") for logs.</summary>
    string Name { get; }

    /// <summary>Push the signed wire bytes to this target. Throws if the push did not succeed.</summary>
    Task BroadcastAsync(SignedTx signed, CancellationToken ct);
}

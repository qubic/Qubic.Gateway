using Qubic.Core.Entities;

namespace Qubic.Gateway.Core;

/// <summary>
/// A single independent view of the chain (one RPC, or one Bob node).
/// Every method returns a *reading tagged with its source* and never throws
/// for network/endpoint errors — a dead source returns Live=false so the
/// verifier can reason about agreement instead of crashing.
/// </summary>
public interface IChainSource
{
    SourceKind Kind { get; }

    /// <summary>Human-readable identifier (e.g. "Bob(bob.qubic.global)") for logs and readings.</summary>
    string Name { get; }

    Task<TickReading> GetTickAsync(CancellationToken ct);

    /// <summary>
    /// The highest tick this source has fully INDEXED (processed transactions for),
    /// which can lag its sync head. Used to gate "definitively missed" votes: a
    /// source may only vote that a tx is absent at a tick it has actually indexed —
    /// a sync head running ahead of the index is NOT evidence of absence. Returns
    /// null if the source is down or does not report it.
    /// </summary>
    Task<uint?> GetIndexedTickAsync(CancellationToken ct);

    Task<BalanceReading> GetBalanceAsync(QubicIdentity identity, CancellationToken ct);

    /// <summary>Resolve the outcome of a broadcast transaction by hash.</summary>
    Task<TxStatusReading> GetTxStatusAsync(string txHash, CancellationToken ct);

    /// <summary>Incoming transfers to <paramref name="identity"/> within [fromTick, toTick].</summary>
    Task<IReadOnlyList<IncomingTransfer>> GetIncomingTransfersAsync(QubicIdentity identity, uint fromTick, uint toTick, CancellationToken ct);

    /// <summary>Broadcast a signed transaction. Returns the tx hash the source accepted.</summary>
    Task<string> BroadcastAsync(SignedTx signed, CancellationToken ct);
}

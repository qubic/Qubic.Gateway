namespace Qubic.Gateway.Core;

/// <summary>Category of a data source. Multiple sources can share a kind (e.g. two Bob nodes).</summary>
public enum SourceKind { Rpc, Bob }

/// <summary>
/// Lifecycle of an on-chain transaction as the gateway sees it.
/// On Qubic a transaction targets a specific tick; once that tick is in the
/// past without inclusion, it can never be included later — so <see cref="Expired"/>
/// is a terminal "missed its tick" state that is SAFE to resend from.
///
/// <see cref="NotFound"/> is a per-source READING only (never a stored terminal
/// state): the source looked and the transaction is explicitly absent. It is
/// deliberately distinct from <see cref="Pending"/> ("seen but not yet final" or
/// "status unknown"), because only EXPLICIT absence — not mere not-yet-indexed
/// ambiguity — may be treated as a miss that justifies signing a replacement.
/// Appended last so persisted numeric enum values stay stable.
/// </summary>
public enum TxState { Pending, Confirmed, Failed, Expired, NotFound }

/// <summary>One source's view of the current network tick.</summary>
public readonly record struct TickReading(SourceKind Source, string Name, uint Tick, ushort Epoch, bool Live, string? Error = null);

/// <summary>One source's view of an identity's balance.</summary>
public readonly record struct BalanceReading(SourceKind Source, string Name, long Amount, uint IncomingCount, uint OutgoingCount, bool Live, string? Error = null);

/// <summary>One source's view of a transaction's outcome.</summary>
public readonly record struct TxStatusReading(SourceKind Source, string Name, TxState State, bool? MoneyFlew, uint? Tick, bool Live, string? Error = null);

/// <summary>A normalized incoming transfer to a watched identity.</summary>
public readonly record struct IncomingTransfer(string TxHash, string FromIdentity, string ToIdentity, long Amount, uint Tick);

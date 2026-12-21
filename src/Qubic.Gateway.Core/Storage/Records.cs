namespace Qubic.Gateway.Core;

public enum DepositState { Seen, Credited, Swept }

/// <summary>A deposit the gateway has observed. Keyed by on-chain tx hash (naturally idempotent).</summary>
public sealed class DepositRecord
{
    public required string TxHash { get; set; }
    public required string UserId { get; set; }
    public required string Identity { get; set; }

    /// <summary>
    /// Storage key. Deposits are keyed by (tx hash, recipient), NOT tx hash alone, so one
    /// transaction that pays several watched addresses credits each of them (issue #7) — and the
    /// matching outbox id keeps the credit events distinct. Falls back to the bare hash when no
    /// identity is set.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Key => string.IsNullOrEmpty(Identity) ? TxHash : $"{TxHash}:{Identity}";
    public long Amount { get; set; }
    public uint Tick { get; set; }
    public DepositState State { get; set; } = DepositState.Seen;
    public DateTime SeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CreditedUtc { get; set; }
    public string? SweepTxHash { get; set; }

    /// <summary>A detached deep copy — so a store can hand out / retain records that
    /// callers may mutate without that mutation leaking across the store boundary.</summary>
    public DepositRecord Clone() => new()
    {
        TxHash = TxHash, UserId = UserId, Identity = Identity, Amount = Amount, Tick = Tick,
        State = State, SeenUtc = SeenUtc, CreditedUtc = CreditedUtc, SweepTxHash = SweepTxHash
    };
}

/// <summary>One signed broadcast attempt of a withdrawal: the tx hash and the
/// tick it targeted. Persisted BEFORE broadcast so a crash can never leave an
/// on-chain transaction the gateway has no record of, and so restart can
/// reconcile each attempt against chain truth before signing any replacement.</summary>
public sealed record WithdrawalAttempt(string Hash, uint Tick);

/// <summary>A withdrawal request. Keyed by the caller's idempotency key (prevents double-pay).</summary>
public sealed class WithdrawalRecord
{
    /// <summary>
    /// Schema of the engine that CREATED this record. Current-engine records persist
    /// every attempt's hash BEFORE broadcasting, so a Pending record with no attempts
    /// provably never reached broadcast (safe to send). A record from before this
    /// guarantee (schema 0, e.g. deserialized legacy JSON) could have an untracked
    /// on-chain tx, so it must be held for reconciliation rather than auto-resent.
    /// </summary>
    public const int CurrentSchema = 1;

    public required string IdempotencyKey { get; set; }
    public required string ToIdentity { get; set; }
    public long Amount { get; set; }
    public TxState State { get; set; } = TxState.Pending;
    public string? FinalHash { get; set; }
    public uint TargetTick { get; set; }
    public int Resends { get; set; }
    public List<string> AllHashes { get; set; } = new();
    /// <summary>Every signed attempt (hash + target tick), persisted before its broadcast — the reconciliation record used on restart.</summary>
    public List<WithdrawalAttempt> Attempts { get; set; } = new();
    /// <summary>Engine schema that created the record; 0 for pre-upgrade records (deserialized legacy JSON has no value).</summary>
    public int Schema { get; set; }
    /// <summary>Set when a legacy record can't be safely auto-resumed; the gateway holds it and never re-broadcasts until an operator reconciles it.</summary>
    public bool HeldForReconciliation { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ResolvedUtc { get; set; }
    public string? Error { get; set; }

    /// <summary>A detached deep copy (lists copied too) — so a store can hand out /
    /// retain records that callers may mutate without that mutation leaking across the
    /// store boundary. WithdrawalAttempt is an immutable record, so copying the list suffices.</summary>
    public WithdrawalRecord Clone() => new()
    {
        IdempotencyKey = IdempotencyKey, ToIdentity = ToIdentity, Amount = Amount, State = State,
        FinalHash = FinalHash, TargetTick = TargetTick, Resends = Resends,
        AllHashes = new List<string>(AllHashes), Attempts = new List<WithdrawalAttempt>(Attempts),
        Schema = Schema, HeldForReconciliation = HeldForReconciliation,
        CreatedUtc = CreatedUtc, ResolvedUtc = ResolvedUtc, Error = Error
    };
}

public sealed record WatchRecord(string UserId, string Identity);

/// <summary>Lifecycle of a sweep job (deposit address → hot wallet).</summary>
// Terminal states: Completed (swept), Failed (broadcast/execution failed), Interrupted
// (lost to a restart), NothingToSweep (VERIFIED zero balance — nothing to move), and
// BalanceUnavailable (the balance could not be quorum-verified; distinct from a verified
// zero so a caller knows the sweep is safe to RETRY, not that the address was empty).
public enum SweepState { Queued, Running, Completed, Failed, Interrupted, NothingToSweep, BalanceUnavailable }

/// <summary>Outcome of the pre-sweep balance check, kept separate from the chain-moving
/// logic so it is pure and unit-testable.</summary>
public enum SweepPreflight { Proceed, NothingToSweep, BalanceUnavailable }

/// <summary>Classifies a verified-balance reading into the sweep's pre-flight decision.
/// The key distinction: an UNVERIFIABLE balance (sources down / in disagreement) is
/// retryable and must never be reported as <see cref="SweepPreflight.NothingToSweep"/>,
/// or a caller will never retry a sweep that failed only because the chain was briefly
/// unreachable.</summary>
public static class SweepPreflightClassifier
{
    public static SweepPreflight Classify(bool balanceAccepted, long amount)
        => !balanceAccepted ? SweepPreflight.BalanceUnavailable
         : amount <= 0 ? SweepPreflight.NothingToSweep
         : SweepPreflight.Proceed;
}

/// <summary>
/// A durable record of a sweep request and its outcome. POST /v1/sweeps starts one
/// asynchronously; persisting it lets a caller poll GET /v1/sweeps/{id} to tell
/// queued/running from completed/failed, and lets a restart mark an in-flight sweep
/// (whose background task was lost) as <see cref="SweepState.Interrupted"/> rather
/// than leaving it a silent no-op. Keyed by a generated job id.
/// </summary>
public sealed class SweepRecord
{
    public required string Id { get; set; }
    public required string UserId { get; set; }
    public required string FromIdentity { get; set; }
    public required string ToIdentity { get; set; }   // the hot wallet
    public SweepState State { get; set; } = SweepState.Queued;
    public long? Amount { get; set; }                 // set once the verified balance is known
    public string? FinalHash { get; set; }
    public uint FinalTargetTick { get; set; }
    public int Resends { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ResolvedUtc { get; set; }

    public SweepRecord Clone() => new()
    {
        Id = Id, UserId = UserId, FromIdentity = FromIdentity, ToIdentity = ToIdentity,
        State = State, Amount = Amount, FinalHash = FinalHash, FinalTargetTick = FinalTargetTick,
        Resends = Resends, Error = Error, CreatedUtc = CreatedUtc, ResolvedUtc = ResolvedUtc
    };
}

/// <summary>
/// A durable outbound-event row (the transactional outbox). Written in the same
/// store as the state change that produced it, with a STABLE <see cref="Id"/>
/// derived from the event's natural key, then delivered by a background pump and
/// marked <see cref="Delivered"/>. Survives crashes, restarts and exhausted
/// retries, and lets webhook consumers dedup on the id.
/// </summary>
public sealed class OutboxEvent
{
    public required string Id { get; set; }
    public required string Type { get; set; }
    /// <summary>The exact JSON body to POST (and HMAC-sign). Built once so the signature is stable across redeliveries.</summary>
    public required string PayloadJson { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public bool Delivered { get; set; }
    public DateTime? DeliveredUtc { get; set; }
    public int Attempts { get; set; }

    /// <summary>A detached copy — so a store can hand out / retain events that callers
    /// may mutate without that mutation leaking across the store boundary.</summary>
    public OutboxEvent Clone() => new()
    {
        Id = Id, Type = Type, PayloadJson = PayloadJson, CreatedUtc = CreatedUtc,
        Delivered = Delivered, DeliveredUtc = DeliveredUtc, Attempts = Attempts
    };

    /// <summary>Build an event with the standard envelope <c>{ id, type, createdUtc, data }</c> as the signed body.</summary>
    public static OutboxEvent For(string type, string id, object data)
    {
        var createdUtc = DateTime.UtcNow;
        var body = System.Text.Json.JsonSerializer.Serialize(new { id, type, createdUtc, data });
        return new OutboxEvent { Id = id, Type = type, PayloadJson = body, CreatedUtc = createdUtc };
    }
}

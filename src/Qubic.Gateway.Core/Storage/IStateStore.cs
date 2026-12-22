namespace Qubic.Gateway.Core;

/// <summary>
/// The gateway's small durable state — NOT a ledger. It persists only what is
/// needed for crash-safety and idempotency: withdrawal idempotency keys and
/// in-flight state, observed deposits (keyed by tx hash), and per-identity scan
/// cursors. The demo uses a JSON file; the hosted gateway uses SQLite on a
/// volume. Any backing that implements this interface works.
/// </summary>
public interface IStateStore
{
    // Watches (which identities the deposit monitor scans)
    Task AddWatchAsync(WatchRecord watch, CancellationToken ct);
    Task<IReadOnlyList<WatchRecord>> GetWatchesAsync(CancellationToken ct);

    // Deposit scan cursor (last tick scanned for an identity)
    Task<uint?> GetCursorAsync(string identity, CancellationToken ct);
    Task SetCursorAsync(string identity, uint tick, CancellationToken ct);

    // Deposits (keyed by (tx hash, recipient) — see DepositRecord.Key)
    /// <summary>
    /// Look up a deposit by tx hash. CAVEAT: deposits are keyed by (tx hash, recipient), so one
    /// transaction that paid several watched addresses has multiple records under the same hash;
    /// this returns an arbitrary one of them. Fine for the single-recipient lookups in tests, but a
    /// caller that must be correct for multi-recipient payments should enumerate
    /// <see cref="GetDepositsAsync"/> and match on identity instead. (Not used on any production path.)
    /// </summary>
    Task<DepositRecord?> GetDepositAsync(string txHash, CancellationToken ct);
    Task UpsertDepositAsync(DepositRecord record, CancellationToken ct);
    /// <summary>Atomic insert-if-not-exists. Returns true if newly inserted, false if the tx hash already existed. Dedups concurrent notifications from multiple Bobs.</summary>
    Task<bool> TryInsertDepositAsync(DepositRecord record, CancellationToken ct);
    Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(CancellationToken ct);

    // Subscription resume cursor: highest Bob transfer LogId durably processed,
    // PER NODE — each Bob node has its own independent LogId sequence, so a single
    // shared cursor would resume one node from another's position and skip events.
    Task<long?> GetDepositLogCursorAsync(string node, CancellationToken ct);
    Task SetDepositLogCursorAsync(string node, long logId, CancellationToken ct);

    // Withdrawals (keyed by idempotency key)
    Task<WithdrawalRecord?> GetWithdrawalAsync(string idempotencyKey, CancellationToken ct);
    /// <summary>Atomic insert-if-not-exists. Returns true if this caller acquired the key, false if it already existed. Closes the check-then-act race on the idempotency key.</summary>
    Task<bool> TryInsertWithdrawalAsync(WithdrawalRecord record, CancellationToken ct);
    Task UpsertWithdrawalAsync(WithdrawalRecord record, CancellationToken ct);
    Task<IReadOnlyList<WithdrawalRecord>> GetWithdrawalsAsync(CancellationToken ct);

    // Sweep jobs (deposit address → hot wallet), keyed by a generated job id.
    Task<SweepRecord?> GetSweepAsync(string id, CancellationToken ct);
    Task UpsertSweepAsync(SweepRecord record, CancellationToken ct);
    Task<IReadOnlyList<SweepRecord>> GetSweepsAsync(CancellationToken ct);

    // Outbox (durable outbound events; keyed by a stable event id)
    /// <summary>Insert an event if its id is new (idempotent). Written with the state change it reports.</summary>
    Task EnqueueOutboxAsync(OutboxEvent e, CancellationToken ct);

    /// <summary>
    /// Atomically transition a deposit Seen→Credited AND persist its settlement event
    /// in ONE transaction, ONLY if the stored record is still <see cref="DepositState.Seen"/>.
    /// Returns true if THIS caller made the transition (and so should fire the credit
    /// callback), false if it was already credited — so two promote passes racing the
    /// same deposit credit it (and fire the in-process event) exactly once. The store
    /// sets <see cref="DepositState.Credited"/>; the caller passes the corrected
    /// amount/tick/CreditedUtc but must NOT pre-set the state. Either both writes land
    /// or neither, so a crash can't leave a credited deposit with no durable event.
    /// </summary>
    Task<bool> CommitDepositCreditAsync(DepositRecord deposit, OutboxEvent e, CancellationToken ct);

    /// <summary>
    /// Atomically persist a resolved withdrawal AND its settlement event in ONE
    /// transaction (same crash-safety guarantee as <see cref="CommitDepositCreditAsync"/>).
    /// </summary>
    Task CommitWithdrawalResolutionAsync(WithdrawalRecord withdrawal, OutboxEvent e, CancellationToken ct);
    /// <summary>All events not yet delivered, oldest first.</summary>
    Task<IReadOnlyList<OutboxEvent>> GetUndeliveredOutboxAsync(CancellationToken ct);
    /// <summary>Mark an event delivered so the pump stops retrying it.</summary>
    Task MarkOutboxDeliveredAsync(string id, CancellationToken ct);

    /// <summary>
    /// Record one FAILED delivery attempt for an event (increments
    /// <see cref="OutboxEvent.Attempts"/>). Called by the delivery pump each time a webhook
    /// POST fails and the event is left for retry, so operators can see how many times an
    /// event has struggled during an outage. A no-op if the id is unknown or already delivered.
    /// </summary>
    Task IncrementOutboxAttemptsAsync(string id, CancellationToken ct);
}

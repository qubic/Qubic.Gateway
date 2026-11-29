namespace Qubic.Gateway.Core;

/// <summary>
/// Raised when a transaction can be driven NEITHER to a terminal outcome (confirmed / included-
/// but-failed) NOR to a verified miss within the tracking window — e.g. a source stuck serving
/// ambiguous or null status while the target tick never provably passes under a covering quorum.
///
/// The submitter must not GUESS in this case: declaring a miss could resend and double-pay;
/// declaring failure could strand funds. Instead it stops the otherwise-unbounded poll loop and
/// surfaces this, which the withdrawal service treats like a shutdown — the record stays Pending
/// (with its pre-broadcast attempt evidence) and is reconciled against chain truth on the next
/// start. See SEC-016 (companion to the shutdown-cancellation fix).
/// </summary>
public sealed class TrackingIndeterminateException : Exception
{
    public string Hash { get; }
    public uint TargetTick { get; }

    public TrackingIndeterminateException(string hash, uint targetTick)
        : base($"Transaction {hash} (target tick {targetTick}) could not be resolved to a definitive outcome " +
               "within the tracking window; left Pending for reconciliation.")
    {
        Hash = hash;
        TargetTick = targetTick;
    }
}

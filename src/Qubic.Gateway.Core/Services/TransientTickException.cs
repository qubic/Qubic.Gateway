namespace Qubic.Gateway.Core;

/// <summary>
/// Thrown by <see cref="TickProvider.NextTargetTickAsync"/> when the current tick cannot be
/// resolved RIGHT NOW because the sources are not in agreement (or none are live). This is a
/// transient, retryable condition — the chain will agree again (e.g. after an epoch halt) — not
/// an outcome. It subclasses <see cref="InvalidOperationException"/> so existing callers that
/// catch that still work; the submitter's waiting path catches this specific type and waits
/// instead of finalizing a not-yet-signed withdrawal as Failed (issue #5).
/// </summary>
public sealed class TransientTickException : InvalidOperationException
{
    public TransientTickException(string message) : base(message) { }
}

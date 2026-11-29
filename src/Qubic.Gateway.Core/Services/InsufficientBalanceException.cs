namespace Qubic.Gateway.Core;

/// <summary>
/// Thrown by the optional pre-send balance guard (QG_REJECT_UNDERFUNDED) when a NEW withdrawal
/// asks for more than the hot wallet's quorum-verified balance. It is a fail-fast nicety, not a
/// safety mechanism: it fires only when the balance could be verified AND is definitively short,
/// so an unverifiable balance never blocks a withdrawal, and the on-chain <c>moneyFlew=false</c>
/// outcome remains the authoritative backstop (including for the TOCTOU case where concurrent
/// withdrawals/sweeps drain the balance after the check). Surfaced to the API as HTTP 422.
/// </summary>
public sealed class InsufficientBalanceException : Exception
{
    public long Available { get; }
    public long Requested { get; }

    public InsufficientBalanceException(long available, long requested)
        : base($"Insufficient hot-wallet balance: {available} available, {requested} requested.")
    {
        Available = available;
        Requested = requested;
    }
}

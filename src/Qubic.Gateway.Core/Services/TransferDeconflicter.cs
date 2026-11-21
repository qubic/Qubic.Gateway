using Qubic.Core.Entities;

namespace Qubic.Gateway.Core;

/// <summary>
/// Guarantees that no two concurrently in-flight transfers from the gateway's hot
/// wallet share the same <c>(destination, amount, tick)</c>.
///
/// On Qubic a transfer is <c>(source, destination, amount, tick)</c> with NO
/// nonce, so two identical transfers that target the same tick are byte-identical,
/// hash-identical, and the network DEDUPS them to a single on-chain transaction.
/// For a gateway that means two distinct withdrawals (e.g. two users each
/// withdrawing the same amount to the same exchange/custodian address) can collapse
/// into one payment while BOTH look confirmed under the shared hash — an
/// under-delivery the gateway must never allow.
///
/// The gateway controls the target tick, so it de-conflicts: when a transfer is
/// about to be signed, it reserves its <c>(dest, amount, tick)</c> tuple; if that
/// tuple is already reserved by another in-flight attempt, it bumps the tick to the
/// next free one. Every withdrawal therefore lands as its own transaction. A
/// reservation is held for the lifetime of one broadcast attempt and released when
/// it reaches a terminal outcome (or is superseded by a resend), so a later
/// withdrawal that reuses the same tuple in a FUTURE tick is unaffected.
/// Reservations are process-local, which is exactly the scope of the hazard: the
/// collision only arises among concurrent sends from the one hot wallet.
/// </summary>
public sealed class TransferDeconflicter
{
    private readonly HashSet<(string dest, long amount, uint tick)> _active = new();
    private readonly object _lock = new();

    /// <summary>
    /// Reserve a unique <c>(dest, amount, tick)</c> at or after <paramref name="desiredTick"/>.
    /// Returns a disposable reservation whose <see cref="Reservation.Tick"/> is the
    /// (possibly bumped) tick to sign for. Dispose it when the attempt is terminal.
    /// </summary>
    public Reservation Reserve(QubicIdentity destination, long amount, uint desiredTick)
    {
        lock (_lock)
        {
            uint t = desiredTick;
            // Bump past any tick already reserved for an identical (dest, amount).
            while (!_active.Add((destination.Identity, amount, t))) t++;
            return new Reservation(this, destination.Identity, amount, t, owns: true);
        }
    }

    /// <summary>
    /// Reserve a SPECIFIC tick (no bumping) — used on restart to restore the
    /// reservations of attempts that are still in flight, so a new withdrawal for
    /// the same (dest, amount) can't reuse a live attempt's tick. If the tick is
    /// already reserved, the returned handle is a no-op (it won't release someone
    /// else's reservation).
    /// </summary>
    public Reservation ReserveExact(QubicIdentity destination, long amount, uint tick)
    {
        lock (_lock)
        {
            bool owns = _active.Add((destination.Identity, amount, tick));
            return new Reservation(this, destination.Identity, amount, tick, owns);
        }
    }

    private void Release(string dest, long amount, uint tick)
    {
        lock (_lock) _active.Remove((dest, amount, tick));
    }

    /// <summary>A held tick reservation. Dispose to release it.</summary>
    public sealed class Reservation : IDisposable
    {
        private readonly TransferDeconflicter _owner;
        private readonly string _dest;
        private readonly long _amount;
        private readonly bool _owns;
        private bool _released;

        /// <summary>The de-conflicted tick to target (>= the requested tick).</summary>
        public uint Tick { get; }

        internal Reservation(TransferDeconflicter owner, string dest, long amount, uint tick, bool owns)
        {
            _owner = owner;
            _dest = dest;
            _amount = amount;
            _owns = owns;
            Tick = tick;
        }

        public void Dispose()
        {
            if (_released) return;
            _released = true;
            if (_owns) _owner.Release(_dest, _amount, Tick);
        }
    }
}

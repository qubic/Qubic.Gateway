using Qubic.Core.Entities;

namespace Qubic.Gateway.Core;

/// <summary>
/// Wraps a chain source with a rate-limit cooldown (b2). When the underlying
/// endpoint signals HTTP 429 / "Too Many Requests" — via a non-live reading or a
/// throwing broadcast — the source is parked for <c>cooldown</c>. During that
/// window every call returns a non-live reading IMMEDIATELY without touching the
/// endpoint, so the gateway stops hammering a throttled node (and stops the
/// eject/rejoin churn that followed every single 429). After the window it is
/// tried again.
///
/// Cooldown never fabricates a positive reading: a parked source is simply absent
/// from the quorum — exactly the state a 429'd source was already in — minus the
/// wasted request. So it can only ever reduce load, never cause a false credit.
/// </summary>
public sealed class CooldownChainSource : IChainSource
{
    private readonly IChainSource _inner;
    private readonly TimeSpan _cooldown;
    private readonly Func<DateTime> _now;
    private long _parkedUntilTicks;  // UTC DateTime.Ticks; 0 = not parked

    public CooldownChainSource(IChainSource inner, TimeSpan cooldown, Func<DateTime>? now = null)
    {
        _inner = inner;
        _cooldown = cooldown;
        _now = now ?? (() => DateTime.UtcNow);
    }

    public SourceKind Kind => _inner.Kind;
    public string Name => _inner.Name;

    /// <summary>True while the source is parked after a recent rate-limit signal.</summary>
    public bool InCooldown => _now().Ticks < Interlocked.Read(ref _parkedUntilTicks);

    private void Park() => Interlocked.Exchange(ref _parkedUntilTicks, _now().Add(_cooldown).Ticks);

    /// <summary>Recognise a rate-limit signal in an endpoint error string.</summary>
    internal static bool IsRateLimited(string? error) =>
        error is not null &&
        (error.Contains("429", StringComparison.Ordinal) ||
         error.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase));

    public async Task<TickReading> GetTickAsync(CancellationToken ct)
    {
        if (InCooldown) return new TickReading(Kind, Name, 0, 0, Live: false, "rate-limited (cooldown)");
        var r = await _inner.GetTickAsync(ct).ConfigureAwait(false);
        if (!r.Live && IsRateLimited(r.Error)) Park();
        return r;
    }

    public async Task<uint?> GetIndexedTickAsync(CancellationToken ct)
    {
        if (InCooldown) return null;
        return await _inner.GetIndexedTickAsync(ct).ConfigureAwait(false);
    }

    public async Task<BalanceReading> GetBalanceAsync(QubicIdentity identity, CancellationToken ct)
    {
        if (InCooldown) return new BalanceReading(Kind, Name, 0, 0, 0, Live: false, "rate-limited (cooldown)");
        var r = await _inner.GetBalanceAsync(identity, ct).ConfigureAwait(false);
        if (!r.Live && IsRateLimited(r.Error)) Park();
        return r;
    }

    public async Task<TxStatusReading> GetTxStatusAsync(string txHash, CancellationToken ct)
    {
        if (InCooldown) return new TxStatusReading(Kind, Name, TxState.Pending, null, null, Live: false, "rate-limited (cooldown)");
        var r = await _inner.GetTxStatusAsync(txHash, ct).ConfigureAwait(false);
        if (!r.Live && IsRateLimited(r.Error)) Park();
        return r;
    }

    public Task<IReadOnlyList<IncomingTransfer>> GetIncomingTransfersAsync(QubicIdentity identity, uint fromTick, uint toTick, CancellationToken ct)
        // Transfer lookups THROW on failure (they can't express "not live"), and a dropped
        // deposit scan is worse than a stray request — so we always let this through and let
        // the cooldown be driven by the tick/status/balance paths instead.
        => _inner.GetIncomingTransfersAsync(identity, fromTick, toTick, ct);

    public async Task<string> BroadcastAsync(SignedTx signed, CancellationToken ct)
    {
        // Broadcasting to a parked endpoint just earns another 429. Skip it: the broadcaster
        // treats a throw as one failed route and tracks the persisted tx to chain truth anyway,
        // while RPC/Bob/peer routes that are NOT parked still carry the transaction.
        if (InCooldown) throw new InvalidOperationException("rate-limited (cooldown)");
        try { return await _inner.BroadcastAsync(signed, ct).ConfigureAwait(false); }
        catch (Exception ex) { if (IsRateLimited(ex.Message)) Park(); throw; }
    }
}

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Qubic.Gateway.Core;

/// <summary>
/// Supplies the agreed current tick and computes the target tick for new
/// transactions. The offset is either a fixed number of ticks, or — by default
/// — auto-derived from the measured network speed so every tx gets roughly the
/// same wall-clock lead no matter how fast the chain is ticking.
/// </summary>
public sealed class TickProvider
{
    private readonly MultiSourceVerifier _verifier;
    private readonly GatewayConfig _cfg;
    private readonly ILogger _log;

    // Rolling (tick, time) samples for the tick-rate estimate.
    private readonly object _lock = new();
    private readonly Queue<(uint tick, DateTime t)> _samples = new();
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(90);

    public TickProvider(MultiSourceVerifier verifier, GatewayConfig cfg, ILogger<TickProvider>? log = null)
    {
        _verifier = verifier;
        _cfg = cfg;
        _log = log ?? NullLogger<TickProvider>.Instance;
        AutoOffset = cfg.AutoTickOffset;
        ManualOffset = cfg.TickOffset;
    }

    // --- runtime-adjustable settings (a host or the web sim can flip these) ---
    /// <summary>Use the speed-based auto offset (true) or the fixed <see cref="ManualOffset"/> (false).</summary>
    public bool AutoOffset { get; set; }
    /// <summary>Fixed offset used when <see cref="AutoOffset"/> is off. Never applied below the hard floor of 3.</summary>
    public uint ManualOffset { get; set; }

    /// <summary>Last consensus observed (by any caller, e.g. the deposit loop). Null until the first read.</summary>
    public TickConsensus? Last { get; private set; }
    /// <summary>When <see cref="Last"/> was set (UTC). Used to reject a stale cached consensus in readiness checks.</summary>
    public DateTime LastUpdatedUtc { get; private set; }
    /// <summary><see cref="Last"/> exists and was refreshed within <paramref name="maxAge"/>.</summary>
    public bool IsLastFresh(TimeSpan maxAge) => Last is not null && DateTime.UtcNow - LastUpdatedUtc <= maxAge;
    /// <summary>Estimated milliseconds per tick from recent samples, or null until enough data.</summary>
    public double? EstimatedTickMs { get; private set; }
    /// <summary>The offset (ticks) chosen for the most recent target-tick resolution (exposed for operator observability / dashboards).</summary>
    public uint LastEffectiveOffset { get; private set; }

    public async Task<TickConsensus> GetConsensusAsync(CancellationToken ct)
    {
        var c = await _verifier.GetTickAsync(ct).ConfigureAwait(false);
        Last = c;
        LastUpdatedUtc = DateTime.UtcNow;
        if (c.InAgreement && c.AgreedTick > 0) Sample(c.AgreedTick);
        return c;
    }

    private void Sample(uint tick)
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            if (_samples.Count > 0 && tick <= _samples.Last().tick) return; // only record advancing head
            _samples.Enqueue((tick, now));
            while (_samples.Count > 0 && now - _samples.Peek().t > Window) _samples.Dequeue();
            if (_samples.Count >= 2)
            {
                var first = _samples.Peek();
                var span = (now - first.t).TotalMilliseconds;
                var dticks = tick - first.tick;
                // Require a few seconds of span for a stable estimate.
                EstimatedTickMs = (span >= 3000 && dticks > 0) ? span / dticks : EstimatedTickMs;
            }
        }
    }

    /// <summary>Offset the gateway would use right now, and why (for display).</summary>
    public (uint offset, string mode) PreviewOffset()
    {
        if (AutoOffset && EstimatedTickMs is double ms && ms > 0)
        {
            var raw = (uint)Math.Ceiling(_cfg.AutoTargetLeadSeconds * 1000.0 / ms);
            var off = Math.Clamp(raw, Math.Max(GatewayConfig.MinSafeOffset, _cfg.AutoMinOffset), _cfg.AutoMaxOffset);
            return (off, $"auto ~{_cfg.AutoTargetLeadSeconds:0.#}s lead @ {ms:0}ms/tick");
        }
        if (AutoOffset) return (Math.Max(GatewayConfig.MinSafeOffset, ManualOffset), "auto (measuring… using manual fallback)");
        return (Math.Max(GatewayConfig.MinSafeOffset, ManualOffset), "manual");
    }

    /// <summary>
    /// Resolve the target tick for a new transaction. Requires sources to be in
    /// agreement so we never target a tick off a single lagging/forked endpoint.
    /// </summary>
    public async Task<uint> NextTargetTickAsync(CancellationToken ct)
    {
        var c = await GetConsensusAsync(ct).ConfigureAwait(false);
        if (c.LiveSources == 0)
        {
            _log.LogError("Tick resolution failed: no live chain source. readings={Readings}",
                string.Join(",", c.Readings.Select(r => $"{r.Name}:{(r.Live ? r.Tick.ToString() : "down")}")));
            throw new TransientTickException("No live chain source to determine current tick.");
        }
        if (!c.InAgreement)
        {
            var detail = string.Join(", ", c.Readings.Where(r => r.Live).Select(r => $"{r.Name}={r.Tick}"));
            _log.LogWarning("Target-tick refused: sources not in agreement (tolerance {Tolerance}). sources={Sources}",
                _cfg.TickAgreementTolerance, detail);
            throw new TransientTickException($"Chain sources not in agreement on current tick (spread exceeds tolerance): {detail}");
        }

        var (offset, mode) = PreviewOffset();
        offset = Math.Min(offset, _cfg.MaxPendingWindowTicks);
        LastEffectiveOffset = offset;
        var target = c.AgreedTick + offset;
        _log.LogInformation("Target tick {Target} chosen (head {Head} + offset {Offset}, {Mode}); live {Live}/{Total} sources agree",
            target, c.AgreedTick, offset, mode, c.LiveSources, _verifier.Sources.Count);
        return target;
    }

    /// <summary>
    /// Resolve the next target tick, WAITING through a transient "sources not in agreement" (or
    /// "no live source") instead of throwing it as an outcome (issue #5). A momentary disagreement
    /// — common under load and across an epoch halt — must not finalize a not-yet-signed
    /// withdrawal as Failed; the gateway waits for the chain to agree, the same way tracking waits
    /// through a halt. Cancellation still stops it. Non-transient errors propagate unchanged.
    /// </summary>
    public async Task<uint> NextTargetTickWaitingAsync(CancellationToken ct, TimeSpan retryDelay)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return await NextTargetTickAsync(ct).ConfigureAwait(false); }
            catch (TransientTickException ex)
            {
                _log.LogInformation("Target-tick selection waiting for sources to agree ({Reason}); retrying in {Delay}", ex.Message, retryDelay);
            }
            await Task.Delay(retryDelay, ct).ConfigureAwait(false);
        }
    }
}

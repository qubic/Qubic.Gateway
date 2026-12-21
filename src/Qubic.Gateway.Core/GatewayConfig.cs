namespace Qubic.Gateway.Core;

/// <summary>Deposit discovery strategy.</summary>
public enum DepositDetectionMode { Auto, Subscription, Polling }

/// <summary>What the gateway does when the authoritative source is down / out of sync.</summary>
public enum AuthoritativeFallbackMode
{
    /// <summary>Wait for the authoritative source to recover; never let public sources decide.</summary>
    Wait,
    /// <summary>Fall back to the normal multi-source quorum over the remaining sources.</summary>
    Quorum,
}

/// <summary>
/// All tunables for the gateway engine. Everything here maps 1:1 to an
/// environment variable in the hosted gateway, so operators configure the
/// container without touching code.
/// </summary>
public sealed class GatewayConfig
{
    // --- Endpoints (the two independent verification sources) ------------
    /// <summary>The two public Bob DNS providers, used as the default second/third sources.</summary>
    public static readonly IReadOnlyList<string> DefaultBobUrls = new[]
    {
        "https://bobnet.qubic.li",
        "https://bob.qubic.global",
    };

    /// <summary>Public RPC base URL, e.g. https://rpc.qubic.org</summary>
    public required string RpcUrl { get; init; }
    /// <summary>Bob node base URLs — each an independent verification source. Defaults to the two public Bobs.</summary>
    public IReadOnlyList<string> BobUrls { get; init; } = DefaultBobUrls;
    public string BobRpcPath { get; init; } = "/qubic";

    // --- Direct core-peer broadcast (native protocol) --------------------
    /// <summary>
    /// Explicit core-peer broadcast endpoints ("host" or "host:port"). When set,
    /// these are used verbatim and DNS bootstrap is skipped. Broadcast-only: peers
    /// do NOT participate in consensus/verification.
    /// </summary>
    public IReadOnlyList<string> PeerEndpoints { get; init; } = Array.Empty<string>();
    /// <summary>DNS name whose A records bootstrap core peers when no explicit endpoints are set. "none"/empty disables peer broadcast.</summary>
    public string? PeerBootstrapDns { get; init; } = "corenet.qubic.li";
    /// <summary>How many resolved/explicit peers to broadcast to. 0 disables the peer path.</summary>
    public int PeerBroadcastCount { get; init; } = 3;
    /// <summary>Default core-peer TCP port.</summary>
    public int PeerPort { get; init; } = 21841;

    /// <summary>High-entropy secret from which all per-user deposit seeds are derived. Keep in a vault/KMS.</summary>
    public string? MasterDepositSecret { get; init; }

    // --- Tick targeting --------------------------------------------------
    /// <summary>
    /// When true (default), the target-tick offset is derived from the measured
    /// network speed so the tx always gets ~<see cref="AutoTargetLeadSeconds"/>
    /// of wall-clock lead regardless of how fast the chain is ticking. When
    /// false, the fixed <see cref="TickOffset"/> is used.
    /// </summary>
    public bool AutoTickOffset { get; init; } = true;
    /// <summary>
    /// Desired wall-clock lead (seconds) for a new tx when auto offset is on. At
    /// ~1s/tick a tighter lead leaves little room for propagation + inclusion under
    /// load, so transfers churn through resends; 9s was chosen from load testing as
    /// a good reliability/latency balance. Operators can tune via QG_AUTO_LEAD_SECONDS.
    /// </summary>
    public double AutoTargetLeadSeconds { get; init; } = 10;
    /// <summary>Hard minimum offset — a target tick any closer than this is never scheduled in time.</summary>
    public const uint MinSafeOffset = 3;

    /// <summary>Clamp for the auto-computed offset (ticks). Floor is never below <see cref="MinSafeOffset"/>.</summary>
    public uint AutoMinOffset { get; init; } = MinSafeOffset;
    public uint AutoMaxOffset { get; init; } = 60;

    /// <summary>Fixed offset (ticks) used when <see cref="AutoTickOffset"/> is false. Must be >= 3.</summary>
    public uint TickOffset { get; init; } = 8;
    /// <summary>
    /// After this many ticks past the target without inclusion, the tx is
    /// declared Expired. A few ticks of grace lets slow sources catch up to
    /// data availability before we conclude the tx missed.
    /// </summary>
    public uint ExpiryGraceTicks { get; init; } = 3;
    /// <summary>Safety cap so a target tick is never absurdly far ahead.</summary>
    public uint MaxPendingWindowTicks { get; init; } = 800;

    // --- Verification policy --------------------------------------------
    /// <summary>Minimum number of independent sources that must agree before a credit/settlement is accepted.</summary>
    public int MinAgreeingSources { get; init; } = 2;
    /// <summary>Max tick spread allowed between sources for them to count as "agreeing" on head.</summary>
    public uint TickAgreementTolerance { get; init; } = 3;

    /// <summary>
    /// Optional fail-fast guard: when true, a NEW withdrawal whose amount exceeds the hot wallet's
    /// quorum-verified balance is rejected up front (HTTP 422) instead of being broadcast as a tx
    /// that the chain would include with <c>moneyFlew=false</c> and report as failed. Advisory only
    /// — an unverifiable balance never blocks, and concurrent drains can still make a passing check
    /// fail on-chain, so chain truth stays authoritative. Default OFF (saves a balance read per
    /// withdrawal); enable with QG_REJECT_UNDERFUNDED=true.
    /// </summary>
    public bool RejectUnderfundedWithdrawals { get; init; } = false;

    // --- Resend ----------------------------------------------------------
    public bool AutoResend { get; init; } = true;
    /// <summary>Max resends on a missed tick before giving up. Higher = more fault-tolerant under load (each resend targets a fresh tick; resending is safe because ticks are final).</summary>
    public int MaxResends { get; init; } = 10;

    /// <summary>
    /// If a broadcast is acked by NO source (all routes threw/timed out), re-send the
    /// SAME signed bytes this many more times before falling back to tracking. Re-sending
    /// identical bytes to the same target tick is idempotent (the network dedups it), so
    /// this is a pure reliability win for transient all-routes blips — it lets the tx still
    /// land in its ORIGINAL tick instead of waiting out a miss and resending at a new tick.
    /// </summary>
    public int BroadcastRetries { get; init; } = 3;
    /// <summary>
    /// Delay between same-bytes broadcast retries. A real pause (not sub-second) so we
    /// don't hammer the nodes on a blip, while total retry time (retries × delay) stays
    /// comfortably inside the target-tick lead window (QG_AUTO_LEAD_SECONDS) so the same
    /// tx can still land in its original tick.
    /// </summary>
    public TimeSpan BroadcastRetryDelay { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>
    /// Per-route broadcast timeout. Each route (RPC / Bob / peer) is capped at this,
    /// so one slow or hung route can't consume the target-tick lead while the others
    /// have already acked (routes run concurrently; the slow one is abandoned and the
    /// tx is still tracked to chain truth).
    /// </summary>
    public TimeSpan BroadcastTimeout { get; init; } = TimeSpan.FromSeconds(4);

    // --- Deposits --------------------------------------------------------
    /// <summary>
    /// How deposits are discovered. <c>Subscription</c> uses Bob WebSocket
    /// transfer subscriptions (scales to many addresses, push, low latency);
    /// <c>Polling</c> scans watched identities per interval (simple, small sets);
    /// <c>Auto</c> picks Subscription when Bob nodes are configured.
    /// </summary>
    public DepositDetectionMode DepositMode { get; init; } = DepositDetectionMode.Auto;

    /// <summary>Extra ticks to wait after a deposit's tick before crediting (data-availability buffer).</summary>
    public uint DepositConfirmTicks { get; init; } = 3;
    /// <summary>How far back to scan for transfers when an identity has no stored cursor yet.</summary>
    public uint DepositScanLookbackTicks { get; init; } = 200;
    /// <summary>Tick window (±) used to re-fetch a discovered deposit's transfer when cross-verifying its amount/recipient/tick before crediting.</summary>
    public uint DepositVerifyWindowTicks { get; init; } = 5;

    // --- Polling ---------------------------------------------------------
    public TimeSpan TickPollInterval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan DepositPollInterval { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan TrackPollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a multi-source tick consensus may be reused across concurrent in-flight
    /// trackers before a fresh read (b1 — coalesced tick reads). Without it, N concurrent
    /// transactions each fan a full multi-source tick read every <see cref="TrackPollInterval"/>,
    /// multiplying load on every endpoint and tripping RPC rate limits; with it, concurrent
    /// reads inside the window collapse into ONE underlying read. Keep it below the poll
    /// interval so each cycle still refreshes. 0 disables the cache (every caller reads live).
    /// Defaults to 0 here (deterministic for library/test callers); the host sets the deployed
    /// default (900 ms via <c>QG_TICK_CACHE_MS</c>).
    /// </summary>
    public TimeSpan TickCacheTtl { get; init; } = TimeSpan.Zero;

    /// <summary>
    /// After a source returns HTTP 429 / "Too Many Requests", park it for this long (b2 —
    /// per-source rate-limit cooldown): during the window it is skipped — absent from the
    /// quorum, exactly as a 429'd source already was — instead of being hammered on every
    /// poll (which also caused the eject/rejoin churn behind every single 429). Keep it short;
    /// a parked source simply abstains until it clears. 0 disables the cooldown. Defaults to 0
    /// here (deterministic for library/test callers); the host sets the deployed default (5 s
    /// via <c>QG_SOURCE_COOLDOWN_SECONDS</c>).
    /// </summary>
    public TimeSpan SourceCooldown { get; init; } = TimeSpan.Zero;
    /// <summary>
    /// Upper bound on the time a single transaction is polled for a definitive outcome — measured
    /// ONLY over wall-clock during which the agreed head ADVANCED in ticks. A halt or an epoch
    /// transition (chain stopped, or sources disagreeing) does not count toward it, so the gateway
    /// waits out a pause instead of giving up. It trips only when the chain keeps ticking yet a
    /// source stays ambiguous so no verdict can ever form, in which case tracking stops and the
    /// withdrawal is left Pending to reconcile on restart rather than polling forever. Generous by
    /// default; 0 disables the cap. See SEC-016.
    /// </summary>
    public TimeSpan TrackMaxDuration { get; init; } = TimeSpan.FromMinutes(10);

    // --- Authoritative mode (own Bob as the sole source of truth) --------
    /// <summary>
    /// When set, enables AUTHORITATIVE MODE: this URL (an own, trusted Bob node) becomes the
    /// SOLE source of truth for ALL verification — tick targeting, withdrawal confirm/fail,
    /// miss/resend, balance AND deposit credits. Public RPC/Bob sources are then used for
    /// broadcast/redundancy only and are NOT cross-checked. A deliberate single-node trust
    /// model: the multi-source Byzantine protection is disabled while the authoritative source
    /// is healthy. Null/empty = off (normal multi-source quorum).
    /// </summary>
    public string? AuthoritativeUrl { get; init; }

    /// <summary>What to do when the authoritative source is down or out of sync. Default Wait.</summary>
    public AuthoritativeFallbackMode AuthoritativeFallback { get; init; } = AuthoritativeFallbackMode.Wait;

    /// <summary>
    /// How long the authoritative source's tick may fail to advance before it is deemed
    /// out-of-sync (unhealthy) and the fallback applies. Also covers unreachability.
    /// </summary>
    public TimeSpan AuthoritativeMaxStaleness { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>True when authoritative mode is configured.</summary>
    public bool AuthoritativeEnabled => !string.IsNullOrWhiteSpace(AuthoritativeUrl);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(RpcUrl)) throw new ArgumentException("RpcUrl is required.");
        if (MinAgreeingSources < 1) throw new ArgumentException("MinAgreeingSources must be >= 1.");
        if (TickOffset < MinSafeOffset) throw new ArgumentException($"TickOffset must be >= {MinSafeOffset} (closer ticks never land in time).");
        if (AutoMinOffset < MinSafeOffset) throw new ArgumentException($"AutoMinOffset must be >= {MinSafeOffset}.");
        if (AutoMaxOffset < AutoMinOffset) throw new ArgumentException("AutoMaxOffset must be >= AutoMinOffset.");
        if (AuthoritativeEnabled && !Uri.TryCreate(AuthoritativeUrl, UriKind.Absolute, out _))
            throw new ArgumentException($"AuthoritativeUrl must be an absolute URL (got '{AuthoritativeUrl}').");
        // Count DISTINCT sources the way the engine actually builds them: blanks dropped and
        // endpoints de-duplicated (Bobs against each other AND against the RPC URL, plus the
        // authoritative URL). Counting raw entries (1 + BobUrls.Count) would let a config like
        // QG_BOB_URL=<the RPC URL> pass validation with a quorum it can never meet — the engine
        // collapses it to one real source, so tick agreement never holds and the gateway bricks
        // silently (fail-safe, but bricked). Validate against the post-dedup count instead.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { GatewayEngine.NormalizeEndpoint(RpcUrl) };
        foreach (var bob in BobUrls.Where(u => !string.IsNullOrWhiteSpace(u))) seen.Add(GatewayEngine.NormalizeEndpoint(bob));
        if (AuthoritativeEnabled) seen.Add(GatewayEngine.NormalizeEndpoint(AuthoritativeUrl!));
        var sources = seen.Count;
        if (MinAgreeingSources > sources)
            throw new ArgumentException($"MinAgreeingSources ({MinAgreeingSources}) exceeds distinct verification sources ({sources}) after de-duplication. Add a DISTINCT Bob URL or lower the policy.");
    }

    /// <summary>
    /// Non-fatal configuration smells that weaken fund-safety or reliability without being invalid.
    /// These pass <see cref="Validate"/> (they are legal) but deserve a loud operator warning at
    /// startup — e.g. a single-source quorum silently reverts to single-RPC trust, the exact failure
    /// mode multi-source verification exists to prevent. Returned as human-readable lines to log.
    /// </summary>
    public IReadOnlyList<string> SafetyWarnings()
    {
        var warnings = new List<string>();
        if (AuthoritativeEnabled)
            warnings.Add($"AUTHORITATIVE MODE: all verification (including deposit CREDITS) trusts the SINGLE node " +
                         $"{AuthoritativeUrl}; the multi-source Byzantine protection is DISABLED while it is healthy. " +
                         $"On it going down/out-of-sync the gateway will {(AuthoritativeFallback == AuthoritativeFallbackMode.Quorum ? "fall back to the public quorum" : "WAIT for it to recover")}.");
        if (MinAgreeingSources == 1 && !AuthoritativeEnabled)
            warnings.Add("MinAgreeingSources=1: credits and settlements will trust a SINGLE source — the multi-source " +
                         "verification that guards against a lying or faulty node is effectively DISABLED. Use >= 2 in production.");
        if (!AutoTickOffset && TickOffset <= MinSafeOffset)
            warnings.Add($"TickOffset={TickOffset} is at the hard floor ({MinSafeOffset}): a new tx gets minimal lead, so under " +
                         "load transfers may churn through resends (safe, but slow). Consider a larger fixed offset or auto offset.");
        if (AutoTickOffset && AutoTargetLeadSeconds < 5)
            warnings.Add($"AutoTargetLeadSeconds={AutoTargetLeadSeconds} is low: transfers may miss their target tick and resend " +
                         "under load. Consider >= 5s.");
        return warnings;
    }
}

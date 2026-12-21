using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qubic.Core.Entities;

namespace Qubic.Gateway.Core;

/// <summary>
/// Composition root. Wires the two chain sources, the verifier, tick provider,
/// submitter, deposit monitor and withdrawal service into one object the host
/// (console, web sim, or gateway API) drives. This is the whole engine — the
/// hosts are thin shells over it.
/// </summary>
public sealed class GatewayEngine : IAsyncDisposable
{
    public GatewayConfig Config { get; }
    public IReadOnlyList<IChainSource> Sources { get; }
    public MultiSourceVerifier Verifier { get; }
    public TickProvider Tick { get; }
    public TransactionSubmitter Submitter { get; }
    public WithdrawalService Withdrawals { get; }
    public DepositMonitor Deposits { get; }
    public IDepositAddressProvider? Addresses { get; }
    /// <summary>The hot-wallet identity (sweep destination / withdrawal source).</summary>
    public QubicIdentity HotWallet { get; }
    /// <summary>Sweeps deposit addresses to the hot wallet. Null unless a master secret is configured.</summary>
    public SweepService? Sweeps { get; }

    private readonly ILoggerFactory _lf;
    private readonly IStateStore _store;
    private readonly List<PeerBroadcaster> _peerBroadcasters = new();
    private readonly ILogger<GatewayEngine> _log;

    // Per-address sweep mutual exclusion (M2). A sweep sends the FULL verified balance of an
    // address, so two concurrent sweeps of the SAME address would both verify the still-full
    // balance and both broadcast a drain — duplicate sends (money stays safe: identical transfers
    // dedupe and a second drain fails on the emptied balance, but job states over-report). Each
    // sweep submitter has its own deconflicter, so the withdrawal-style collision guard never sees
    // the pair. TryBeginSweep atomically claims an address; EndSweep releases it in the job's
    // finally. The set is in-process only — safe across restarts because RecoverInterruptedSweeps
    // marks any job that outlived its task as Interrupted, so no stale claim can persist.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _activeSweeps = new();

    /// <summary>Atomically claim an address for sweeping. Returns false if a sweep of that address is already in flight.</summary>
    public bool TryBeginSweep(string fromIdentity) => _activeSweeps.TryAdd(fromIdentity, 0);

    /// <summary>Release an address claimed by <see cref="TryBeginSweep"/> (call in the job's finally).</summary>
    public void EndSweep(string fromIdentity) => _activeSweeps.TryRemove(fromIdentity, out _);

    /// <summary>Canonical form of an endpoint URL for duplicate detection: scheme+host+port+path,
    /// lower-cased, without a trailing slash. Falls back to the trimmed/lowered raw string if unparseable.</summary>
    internal static string NormalizeEndpoint(string url)
    {
        var s = (url ?? "").Trim();
        if (Uri.TryCreate(s, UriKind.Absolute, out var u))
            return $"{u.Scheme}://{u.Host}:{(u.IsDefaultPort ? -1 : u.Port)}{u.AbsolutePath.TrimEnd('/')}".ToLowerInvariant();
        return s.TrimEnd('/').ToLowerInvariant();
    }

    public GatewayEngine(GatewayConfig config, ISigner signer, IStateStore store, ILoggerFactory? loggerFactory = null,
        IEnumerable<IChainSource>? sources = null,
        IDepositAddressProvider? addressProvider = null,
        Func<DepositAddress, ISigner>? sweepSignerFactory = null)
    {
        config.Validate();
        Config = config;
        _store = store;
        var lf = loggerFactory ?? NullLoggerFactory.Instance;
        _lf = lf;
        _log = lf.CreateLogger<GatewayEngine>();

        List<IChainSource> src;
        IChainSource? authoritative = null;
        if (sources is not null)
        {
            src = sources.ToList(); // caller-supplied (e.g. the web sim's controllable sources)
        }
        else
        {
            // b2: wrap each real network source in a rate-limit cooldown so a 429'd endpoint
            // is parked (and skipped) briefly instead of being hammered every poll.
            IChainSource Guard(IChainSource s) =>
                config.SourceCooldown > TimeSpan.Zero ? new CooldownChainSource(s, config.SourceCooldown) : s;

            src = new List<IChainSource> { Guard(new RpcChainSource(config.RpcUrl)) };
            // De-duplicate Bob endpoints. The verifier counts SOURCE ENTRIES toward the
            // agreement quorum, so the same endpoint listed twice would otherwise cast two
            // correlated "independent" votes and could satisfy a multi-source threshold by
            // itself. Normalize (scheme+host+port+path, case-insensitive, trailing '/') and
            // keep first occurrence; also drop any Bob that is the RPC endpoint.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { NormalizeEndpoint(config.RpcUrl) };
            foreach (var bob in config.BobUrls.Where(u => !string.IsNullOrWhiteSpace(u)))
            {
                if (!seen.Add(NormalizeEndpoint(bob)))
                {
                    _log.LogWarning("Ignoring duplicate verification source {Bob} (already counted) — it must not inflate the quorum", bob);
                    continue;
                }
                src.Add(Guard(new BobChainSource(bob, config.BobRpcPath)));
            }

            // Authoritative mode: a dedicated, UNWRAPPED (no cooldown — trusted own infra)
            // Bob used as the sole verification source while healthy. Add it to the source
            // list for broadcast too, unless its endpoint is already configured.
            if (config.AuthoritativeEnabled)
            {
                authoritative = new BobChainSource(config.AuthoritativeUrl!, config.BobRpcPath, name: $"Authoritative({NormalizeEndpoint(config.AuthoritativeUrl!)})");
                if (seen.Add(NormalizeEndpoint(config.AuthoritativeUrl!))) src.Add(authoritative);
                _log.LogWarning("AUTHORITATIVE MODE: {Url} is the SOLE verification source while healthy; public sources are broadcast-only. Fallback on failure: {Fallback}.",
                    config.AuthoritativeUrl, config.AuthoritativeFallback);
            }
        }
        Sources = src;

        Verifier = new MultiSourceVerifier(src, config, authoritative, lf.CreateLogger<MultiSourceVerifier>());
        Tick = new TickProvider(Verifier, config, lf.CreateLogger<TickProvider>());
        Submitter = new TransactionSubmitter(Verifier, Tick, signer, config, lf.CreateLogger<TransactionSubmitter>());
        Withdrawals = new WithdrawalService(Submitter, store, config, lf.CreateLogger<WithdrawalService>());
        Deposits = new DepositMonitor(Verifier, Tick, store, config, lf.CreateLogger<DepositMonitor>(),
            bobNodes: config.BobUrls.Where(u => !string.IsNullOrWhiteSpace(u)).ToList());
        Addresses = addressProvider
            ?? (!string.IsNullOrWhiteSpace(config.MasterDepositSecret) ? new DepositAddressManager(config.MasterDepositSecret!) : null);

        HotWallet = signer.SourceIdentity;
        if (Addresses is not null && !string.IsNullOrEmpty(HotWallet.Identity))
        {
            // Local addresses sign sweeps with their own seed; a remote provider supplies a remote signer factory.
            var sweepFactory = sweepSignerFactory ?? (addr => (ISigner)new SeedSigner(addr.Seed));
            Sweeps = new SweepService(Verifier, Tick, config, HotWallet, sweepFactory, lf.CreateLogger<SweepService>());
        }
    }

    /// <summary>Resume crash-interrupted withdrawals and start the deposit scan loop.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        Withdrawals.UseBackgroundToken(ct); // decouple background execution from request tokens

        // Resolve direct core peers (explicit or via DNS bootstrap) and add them as
        // broadcast-only targets BEFORE any (resumed) withdrawal broadcasts, so the
        // native-protocol path is in play from the first send. Best-effort.
        var peers = await PeerBroadcaster.ResolveAsync(Config, _lf, ct).ConfigureAwait(false);
        if (peers.Count > 0)
        {
            _peerBroadcasters.AddRange(peers);
            Submitter.AddBroadcasters(peers);
            foreach (var p in peers) _ = p.WarmUpAsync(ct); // pre-connect off the hot path
            _log.LogInformation("Core-peer broadcast enabled: {Peers}", string.Join(", ", peers.Select(p => p.Name)));
        }

        await RecoverInterruptedSweepsAsync(ct).ConfigureAwait(false);
        await Withdrawals.ResumePendingAsync(ct).ConfigureAwait(false);
        _ = Deposits.RunAsync(ct);
    }

    /// <summary>
    /// A sweep runs as a fire-and-forget background task, so a crash or restart loses it.
    /// Any job still marked Queued/Running on startup can never complete on its own; mark
    /// it <see cref="SweepState.Interrupted"/> so a caller polling it sees a definitive
    /// terminal status (resweeping is safe — just POST again). Unlike a withdrawal, a sweep
    /// moves the gateway's OWN funds between its OWN addresses, so there is no double-pay
    /// risk and nothing to hold for manual reconciliation.
    /// </summary>
    internal async Task RecoverInterruptedSweepsAsync(CancellationToken ct)
    {
        foreach (var s in await _store.GetSweepsAsync(ct).ConfigureAwait(false))
        {
            if (s.State is not (SweepState.Queued or SweepState.Running)) continue;
            s.State = SweepState.Interrupted;
            s.Error = "Interrupted by a gateway restart before completion; the on-chain outcome is unknown. Re-request the sweep (it is idempotent against the address balance).";
            s.ResolvedUtc = DateTime.UtcNow;
            await _store.UpsertSweepAsync(s, ct).ConfigureAwait(false);
            _log.LogWarning("Sweep job {Id} for {User} marked Interrupted after restart", s.Id, s.UserId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _peerBroadcasters) await p.DisposeAsync().ConfigureAwait(false);
        foreach (var s in Sources) (s as IDisposable)?.Dispose();
    }
}

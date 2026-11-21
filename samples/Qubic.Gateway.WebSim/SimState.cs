using Qubic.Core.Entities;
using Qubic.Gateway.Core;

namespace Qubic.Gateway.WebSim;

/// <summary>
/// Singleton that owns the engine for the simulator, wires its events into a
/// live view model, and exposes operations the UI calls. Uses the SAME Core as
/// the gateway, with sources wrapped in <see cref="ControllableSource"/> for
/// fault injection.
/// </summary>
public sealed class SimState : IAsyncDisposable
{
    public GatewayConfig Config { get; }
    public GatewayEngine Engine { get; }
    public IReadOnlyList<ControllableSource> Sources { get; }
    public bool SignerEnabled { get; }
    public bool AddressesEnabled => Engine.Addresses is not null;

    public TickConsensus? Consensus { get; private set; }
    public List<(string UserId, string Identity)> Users { get; } = new();
    public List<string> Log { get; } = new();

    public event Action? OnChange;

    private readonly IStateStore _store;
    private readonly CancellationTokenSource _cts = new();

    public SimState()
    {
        string? E(string k) => Environment.GetEnvironmentVariable(k) is { Length: > 0 } v ? v : null;
        var rpcUrl = E("QG_RPC_URL") ?? "https://rpc.qubic.org";
        var bobEnv = E("QG_BOB_URL");
        IReadOnlyList<string> bobUrls = bobEnv is null ? GatewayConfig.DefaultBobUrls
            : bobEnv.Equals("none", StringComparison.OrdinalIgnoreCase) ? Array.Empty<string>()
            : bobEnv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hotSeed = E("QG_HOT_SEED");

        Config = new GatewayConfig
        {
            RpcUrl = rpcUrl,
            BobUrls = bobUrls,
            MasterDepositSecret = E("QG_MASTER_SECRET") ?? "qubic-gateway-websim-master-2026",
            MinAgreeingSources = Math.Min(2, 1 + bobUrls.Count),
            DepositPollInterval = TimeSpan.FromSeconds(2),
            DepositMode = DepositDetectionMode.Polling, // sim uses polling so source fault-injection applies

        };

        // Build real sources, each wrapped so the UI can fault-inject.
        var real = new List<IChainSource> { new RpcChainSource(rpcUrl) };
        foreach (var b in bobUrls) real.Add(new BobChainSource(b));
        var controllable = real.Select(s => new ControllableSource(s)).ToList();
        Sources = controllable;

        _store = new JsonFileStateStore(Path.Combine(Path.GetTempPath(), "qubic-gw-websim.json"));
        ISigner signer = hotSeed is null ? new DisabledSigner() : new SeedSigner(hotSeed);
        SignerEnabled = hotSeed is not null;

        Engine = new GatewayEngine(Config, signer, _store, loggerFactory: null, sources: controllable);

        Engine.Deposits.OnDepositSeen += d => Append($"deposit SEEN  {d.Amount} QU → {d.UserId}  (tick {d.Tick})");
        Engine.Deposits.OnDepositCredited += d =>
        {
            Append($"deposit CREDITED  {d.Amount} QU → {d.UserId}");
            if (AutoSweep) _ = SweepUser(d.UserId); // consolidate to hot wallet, like a real exchange
        };
        Engine.Withdrawals.OnStatusChanged += w =>
        {
            if (w.ResolvedUtc is not null) Append($"withdrawal {w.State}  {w.Amount} QU → {Short(w.ToIdentity)}  (resends {w.Resends})");
        };
        Engine.Submitter.OnProgress += p => Append($"tx [{p.Phase}] attempt {p.Attempt} target {p.TargetTick} — {p.Detail}");
    }

    public void Start()
    {
        _ = Engine.StartAsync(_cts.Token);
        _ = Task.Run(RefreshLoop);
        _ = Task.Run(BalanceLoop);
    }

    private async Task RefreshLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { Consensus = await Engine.Tick.GetConsensusAsync(_cts.Token); } catch { }
            Raise();
            try { await Task.Delay(1000, _cts.Token); } catch { break; }
        }
    }

    // --- operations the UI calls --------------------------------------------
    public async Task CreateUser(string userId)
    {
        if (Engine.Addresses is null || string.IsNullOrWhiteSpace(userId)) return;
        var a = await Engine.Addresses.DeriveAsync(userId.Trim(), _cts.Token);
        await Engine.Deposits.WatchAsync(a, _cts.Token);
        if (!Users.Any(u => u.UserId == a.UserId)) Users.Add((a.UserId, a.Identity.Identity));
        Append($"created deposit address for {a.UserId}");
        Raise();
    }

    public async Task Withdraw(string toIdentity, long amount)
    {
        if (!SignerEnabled) { Append("withdraw ignored: no hot-wallet seed configured"); Raise(); return; }
        try { await Engine.Withdrawals.WithdrawAsync(Guid.NewGuid().ToString("N"), toIdentity, amount, _cts.Token); }
        catch (Exception ex) { Append($"withdraw rejected: {ex.Message}"); Raise(); }
    }

    /// <summary>Real on-chain deposit: send QU from the hot wallet to a user's deposit identity.</summary>
    public async Task FundDeposit(string identity, long amount)
    {
        if (!SignerEnabled) { Append("fund ignored: no hot-wallet seed configured"); Raise(); return; }
        try { await Engine.Withdrawals.WithdrawAsync(Guid.NewGuid().ToString("N"), identity, amount, _cts.Token); Append($"funding {amount} QU → {Short(identity)}"); }
        catch (Exception ex) { Append($"fund rejected: {ex.Message}"); Raise(); }
    }

    public async Task<IReadOnlyList<WithdrawalRecord>> GetWithdrawals() => await _store.GetWithdrawalsAsync(_cts.Token);
    public async Task<IReadOnlyList<DepositRecord>> GetDeposits() => await _store.GetDepositsAsync(_cts.Token);

    public void ToggleOffline(ControllableSource s) { s.Offline = !s.Offline; Append($"{s.Name} {(s.Offline ? "TAKEN OFFLINE" : "brought online")}"); Raise(); }
    public void SetLag(ControllableSource s, int ticks) { s.TickLag = Math.Max(0, ticks); Append($"{s.Name} lag set to {s.TickLag} ticks"); Raise(); }

    // --- tick-offset settings -----------------------------------------------
    public bool AutoOffset => Engine.Tick.AutoOffset;
    public uint ManualOffset => Engine.Tick.ManualOffset;
    public double? EstimatedTickMs => Engine.Tick.EstimatedTickMs;
    public (uint offset, string mode) OffsetPreview => Engine.Tick.PreviewOffset();

    public void SetAutoOffset(bool on) { Engine.Tick.AutoOffset = on; Append($"auto target-tick offset {(on ? "ENABLED" : "disabled")}"); Raise(); }
    public void SetManualOffset(int ticks) { Engine.Tick.ManualOffset = (uint)Math.Max(GatewayConfig.MinSafeOffset, ticks); Append($"manual offset set to {Engine.Tick.ManualOffset} ticks"); Raise(); }

    // --- balances & sweep (the deposit → hot wallet leg) --------------------
    private readonly Dictionary<string, long> _balances = new();
    public bool AutoSweep { get; private set; }
    public QubicIdentity HotWallet => Engine.HotWallet;
    public string HotWalletId => Engine.HotWallet.Identity ?? "(no seed)";
    public long? HotBalance => _balances.TryGetValue(HotWalletId, out var v) ? v : null;
    public long? BalanceOf(string identity) => _balances.TryGetValue(identity, out var v) ? v : null;

    public void SetAutoSweep(bool on) { AutoSweep = on; Append($"auto-sweep {(on ? "ENABLED (credited deposits move to hot wallet)" : "disabled")}"); Raise(); }

    public async Task SweepUser(string userId)
    {
        if (Engine.Sweeps is null || Engine.Addresses is null) { Append("sweep ignored: need master secret + hot seed"); Raise(); return; }
        var addr = await Engine.Addresses.DeriveAsync(userId, _cts.Token);
        Append($"sweeping {userId} → hot wallet…");
        try
        {
            var r = await Engine.Sweeps.SweepAllAsync(addr, p => Append($"sweep [{p.Phase}] attempt {p.Attempt} — {p.Detail}"), _cts.Token);
            Append(r is null ? $"sweep {userId}: nothing to sweep" : $"sweep {userId}: {r.State}");
        }
        catch (Exception ex) { Append($"sweep {userId} failed: {ex.Message}"); }
        Raise();
    }

    private async Task BalanceLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var ids = new List<QubicIdentity>();
                if (!string.IsNullOrEmpty(HotWallet.Identity)) ids.Add(HotWallet);
                foreach (var u in Users.ToList())
                    if (QubicIdentity.TryParse(u.Identity, out var id)) ids.Add(id);
                foreach (var id in ids)
                {
                    var b = await Engine.Verifier.VerifyBalanceAsync(id, _cts.Token);
                    if (b.Accepted) _balances[id.Identity] = b.Amount;
                }
                Raise();
            }
            catch { }
            try { await Task.Delay(5000, _cts.Token); } catch { break; }
        }
    }

    private void Append(string line)
    {
        lock (Log)
        {
            Log.Insert(0, $"{DateTime.UtcNow:HH:mm:ss} {line}");
            if (Log.Count > 200) Log.RemoveRange(200, Log.Count - 200);
        }
        Raise();
    }

    private void Raise() => OnChange?.Invoke();
    private static string Short(string? h) => string.IsNullOrEmpty(h) ? "—" : h.Length <= 12 ? h : $"{h[..6]}…{h[^4..]}";

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await Engine.DisposeAsync();
    }
}

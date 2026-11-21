using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qubic.Core.Entities;

namespace Qubic.Gateway.Core;

/// <summary>
/// Moves funds OUT of a per-user deposit address INTO the hot wallet (the
/// "sweep" leg of the exchange flow). Unlike withdrawals, the transfer is
/// signed with the deposit address's own derived seed, so this needs the
/// <see cref="DepositAddress"/> (which carries that seed). Reuses the same
/// broadcast + auto-resend + multi-source confirmation path.
/// </summary>
public sealed class SweepService
{
    private readonly MultiSourceVerifier _verifier;
    private readonly TickProvider _tick;
    private readonly GatewayConfig _cfg;
    private readonly Func<DepositAddress, ISigner> _signerFactory;
    private readonly ILogger _log;

    /// <summary>Destination of every sweep.</summary>
    public QubicIdentity HotWallet { get; }

    /// <param name="signerFactory">Produces the signer for a deposit address — a local seed signer, or a remote signer in seedless mode.</param>
    public SweepService(MultiSourceVerifier verifier, TickProvider tick, GatewayConfig cfg, QubicIdentity hotWallet,
        Func<DepositAddress, ISigner> signerFactory, ILogger<SweepService>? log = null)
    {
        _verifier = verifier;
        _tick = tick;
        _cfg = cfg;
        HotWallet = hotWallet;
        _signerFactory = signerFactory;
        _log = log ?? NullLogger<SweepService>.Instance;
    }

    /// <summary>Sweep the full verified balance of a deposit address to the hot wallet. Returns null if nothing to sweep.</summary>
    public async Task<SubmitResult?> SweepAllAsync(DepositAddress addr, Action<SubmitProgress>? onProgress, CancellationToken ct)
    {
        var bal = await _verifier.VerifyBalanceAsync(addr.Identity, ct).ConfigureAwait(false);
        if (!bal.Accepted || bal.Amount <= 0)
        {
            _log.LogInformation("Sweep skipped for {User}: balance {Amount} not verified or zero", addr.UserId, bal.Amount);
            return null;
        }
        return await SweepAsync(addr, bal.Amount, onProgress, ct).ConfigureAwait(false);
    }

    /// <param name="onAttemptPrepared">Awaited with (hash, targetTick, attempt) BEFORE each
    /// broadcast, so the caller can durably record the in-flight attempt first — the same
    /// crash-safety guarantee withdrawals have: a restart after broadcast finds the hash+tick
    /// to reconcile instead of an Interrupted job with no on-chain handle.</param>
    public async Task<SubmitResult> SweepAsync(DepositAddress addr, long amount, Action<SubmitProgress>? onProgress, CancellationToken ct,
        Func<string, uint, int, Task>? onAttemptPrepared = null)
    {
        if (string.IsNullOrEmpty(HotWallet.Identity))
            throw new InvalidOperationException("No hot wallet configured as sweep destination.");
        // Sign for the DEPOSIT address (local seed, or remote signer in seedless mode).
        var signer = _signerFactory(addr);
        var submitter = new TransactionSubmitter(_verifier, _tick, signer, _cfg);
        _log.LogInformation("Sweeping {Amount} QU from {User} ({From}) -> hot wallet {Hot}",
            amount, addr.UserId, addr.Identity.Identity, HotWallet.Identity);
        return await submitter.SendAndConfirmAsync(HotWallet, amount, onProgress, ct, onAttemptPrepared).ConfigureAwait(false);
    }
}

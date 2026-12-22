using Qubic.Gateway.Core;

namespace Qubic.Gateway.Host;

/// <summary>
/// Hosted service that starts the engine: resume (and reconcile) interrupted
/// withdrawals and run the deposit monitor. Outbound webhooks are NOT wired here
/// — the engine persists settlement events to the durable outbox as part of the
/// state change, and <see cref="WebhookOutboxPump"/> delivers them, so an event
/// can't be lost between persistence and delivery.
/// </summary>
public sealed class EngineRunner : IHostedService
{
    private readonly GatewayEngine _engine;
    private readonly ILogger<EngineRunner> _log;
    private readonly CancellationTokenSource _cts = new();

    public EngineRunner(GatewayEngine engine, ILogger<EngineRunner> log)
    {
        _engine = engine;
        _log = log;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // The engine's startup (interrupted-withdrawal resume/reconcile) can block for up to
        // TrackMaxDuration per indeterminate attempt. Bridge the host's startup-cancellation token
        // to the engine's own CTS so a host that aborts startup actually stops the engine, instead
        // of the abort being ignored until StopAsync. The registration is disposed once startup
        // returns; the long-lived loops keep running on _cts.Token, which StopAsync cancels.
        using var reg = cancellationToken.Register(static s => ((CancellationTokenSource)s!).Cancel(), _cts);
        await _engine.StartAsync(_cts.Token);
        _log.LogInformation("Engine started; settlement events persisted to the durable outbox for webhook delivery");
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Cancelling the engine token leaves any in-flight withdrawal Pending (it is reconciled on
        // the next start) — never finalized as Failed (SEC-016). But a withdrawal that reached a
        // real terminal outcome at the moment of shutdown still has to COMMIT that resolution (on
        // CancellationToken.None). Give those finalizers a brief, bounded window to land before the
        // process exits, so a just-settled withdrawal isn't left looking unresolved until restart.
        _cts.Cancel();
        try { await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* host hit its own stop deadline — nothing more to do */ }
    }
}

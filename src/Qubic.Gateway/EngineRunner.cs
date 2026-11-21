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
        await _engine.StartAsync(_cts.Token);
        _log.LogInformation("Engine started; settlement events persisted to the durable outbox for webhook delivery");
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _cts.Cancel();
        return Task.CompletedTask;
    }
}

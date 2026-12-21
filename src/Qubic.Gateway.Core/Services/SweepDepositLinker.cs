namespace Qubic.Gateway.Core;

/// <summary>
/// Links a completed sweep back to the deposits it settled (issue #9).
///
/// A sweep drains the full verified balance of a per-user deposit address into the hot
/// wallet, but the sweep's outcome was only ever recorded on the <see cref="SweepRecord"/>.
/// The <see cref="DepositRecord"/>s that funded that balance kept <c>State = Credited</c>
/// and <c>SweepTxHash = null</c>, so <c>GET /v1/deposits</c> gave no way to tell a
/// still-sitting credit from one already moved to the hot wallet. This stamps the sweep's
/// final tx hash onto every deposit the swept address still shows as <see cref="DepositState.Credited"/>
/// and advances them to <see cref="DepositState.Swept"/>.
/// </summary>
public static class SweepDepositLinker
{
    /// <summary>
    /// After a sweep of <paramref name="identity"/> confirms, stamp <paramref name="sweepTxHash"/>
    /// onto every deposit that address still shows as Credited and mark each Swept. No-op when the
    /// hash or identity is missing (e.g. a sweep that confirmed with no recorded hash). Returns the
    /// number of deposits updated.
    /// </summary>
    public static async Task<int> LinkCompletedSweepAsync(IStateStore store, string identity, string? sweepTxHash, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(sweepTxHash) || string.IsNullOrEmpty(identity)) return 0;

        var updated = 0;
        foreach (var dep in await store.GetDepositsAsync(ct).ConfigureAwait(false))
        {
            if (dep.State != DepositState.Credited) continue;
            if (!string.Equals(dep.Identity, identity, StringComparison.OrdinalIgnoreCase)) continue;

            dep.SweepTxHash = sweepTxHash;
            dep.State = DepositState.Swept;
            await store.UpsertDepositAsync(dep, ct).ConfigureAwait(false);
            updated++;
        }
        return updated;
    }
}

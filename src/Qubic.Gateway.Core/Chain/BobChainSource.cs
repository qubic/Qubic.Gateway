using Qubic.Bob;
using Qubic.Bob.Models;
using Qubic.Core.Entities;

namespace Qubic.Gateway.Core;

/// <summary>Chain source backed by a direct Bob node (Qubic.Bob).</summary>
public sealed class BobChainSource : IChainSource, IDisposable
{
    private readonly BobClient _bob;
    public SourceKind Kind => SourceKind.Bob;
    public string Name { get; }

    public BobChainSource(string baseUrl, string rpcPath = "/qubic", string? name = null)
    {
        _bob = new BobClient(baseUrl, rpcPath);
        Name = name ?? $"Bob({Host(baseUrl)})";
    }

    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

    public async Task<TickReading> GetTickAsync(CancellationToken ct)
    {
        try
        {
            var tick = await _bob.GetTickNumberAsync(ct).ConfigureAwait(false);
            // Bob exposes epoch via sync status; cheap enough and useful for epoch-rollover awareness.
            ushort epoch = 0;
            try { var s = await _bob.GetSyncingAsync(ct).ConfigureAwait(false); epoch = (ushort)s.Epoch; } catch { /* epoch optional */ }
            return new TickReading(Kind, Name, tick, epoch, Live: true);
        }
        catch (Exception ex) { return new TickReading(Kind, Name, 0, 0, Live: false, ex.Message); }
    }

    public async Task<uint?> GetIndexedTickAsync(CancellationToken ct)
    {
        try
        {
            // CurrentIndexingTick is how far Bob has INDEXED transfers/receipts —
            // distinct from (and behind) LastSeenNetworkTick, its sync head.
            var s = await _bob.GetSyncingAsync(ct).ConfigureAwait(false);
            return s.CurrentIndexingTick == 0 ? null : s.CurrentIndexingTick;
        }
        catch { return null; }
    }

    public async Task<BalanceReading> GetBalanceAsync(QubicIdentity identity, CancellationToken ct)
    {
        try
        {
            var b = await _bob.GetBalanceAsync(identity, ct).ConfigureAwait(false);
            return new BalanceReading(Kind, Name, b.Amount, b.IncomingCount, b.OutgoingCount, Live: true);
        }
        catch (Exception ex) { return new BalanceReading(Kind, Name, 0, 0, 0, Live: false, ex.Message); }
    }

    public async Task<TxStatusReading> GetTxStatusAsync(string txHash, CancellationToken ct)
    {
        try
        {
            // The receipt is Bob's reliable confirmation primitive: it returns
            // Status/Executed/IsPending even when its echoed TxHash field is
            // empty. Non-null => Bob has the transaction, so trust it directly.
            var receipt = await _bob.GetTransactionReceiptAsync(txHash, ct).ConfigureAwait(false);
            if (receipt is not null)
            {
                if (receipt.IsPending) return new TxStatusReading(Kind, Name, TxState.Pending, null, receipt.Tick == 0 ? null : receipt.Tick, Live: true);
                var ok = receipt.Executed ?? receipt.Status;
                return new TxStatusReading(Kind, Name, ok ? TxState.Confirmed : TxState.Failed, ok, receipt.Tick == 0 ? null : receipt.Tick, Live: true);
            }
            // No receipt yet: try the transfer record as a secondary signal. Bob's
            // transfer lookup can THROW even on txs that DO exist (a client-side
            // parse quirk) — which means a throw is NOT evidence of absence. We must
            // distinguish "looked and it's genuinely not there" (NotFound) from
            // "couldn't determine" (ambiguous Pending), because only the former may
            // ever count toward a verified miss that justifies a replacement.
            bool lookupThrew = false, found = false;
            bool? success = null;
            uint txTick = 0;
            try
            {
                var tr = await _bob.GetTransactionByHashAsync(txHash, ct).ConfigureAwait(false);
                if (tr is not null && !string.IsNullOrEmpty(tr.TransactionHash)) { found = true; success = tr.Success; txTick = tr.Tick; }
            }
            catch { lookupThrew = true; }

            return ClassifyNoReceipt(Kind, Name, lookupThrew, found, success, txTick);
        }
        catch (Exception ex) { return new TxStatusReading(Kind, Name, TxState.Pending, null, null, Live: false, ex.Message); }
    }

    /// <summary>
    /// Classify a transaction's status when Bob has NO receipt for it. Pure and
    /// unit-tested. The crucial distinction: a transfer lookup that THREW is
    /// "couldn't determine" (ambiguous → Pending), NOT evidence of absence; only a
    /// lookup that succeeded-and-empty is explicit absence (NotFound). Only NotFound
    /// may ever count toward a verified miss that justifies signing a replacement.
    /// </summary>
    public static TxStatusReading ClassifyNoReceipt(SourceKind kind, string name, bool lookupThrew, bool found, bool? success, uint tick)
    {
        if (found)
        {
            var state = success switch { true => TxState.Confirmed, false => TxState.Failed, _ => TxState.Pending };
            return new TxStatusReading(kind, name, state, success, tick == 0 ? null : tick, Live: true);
        }
        if (lookupThrew)
            // Could not look (Bob can throw even on txs that exist) → ambiguous, not absence.
            return new TxStatusReading(kind, name, TxState.Pending, null, null, Live: true);
        // Receipt absent AND the lookup succeeded-empty → explicit absence.
        return new TxStatusReading(kind, name, TxState.NotFound, null, null, Live: true);
    }

    /// <summary>
    /// Incoming QU to <paramref name="identity"/> in [fromTick, toTick], read the way Bob 1.5.x+
    /// actually answers (issue #4): <see cref="BobClient.GetQuTransfersAsync"/> returns the incoming
    /// tx hashes for the identity, then <see cref="BobClient.GetTransactionReceiptAsync"/> gives each
    /// tx's decoded QU_TRANSFER logs. We sum the legs whose <c>destination</c> is this identity — so a
    /// smart-contract payout (e.g. a QUTIL SendMany leg, whose tx destination is the contract, not the
    /// user) is counted (issue #6), and several legs into the same identity in one tx are summed, not
    /// just the first (issue #7). The old <see cref="BobClient.GetTransfersAsync"/> sent params the
    /// public Bobs reject, so no Bob ever returned transfer details and deposits were never credited.
    /// </summary>
    public async Task<IReadOnlyList<IncomingTransfer>> GetIncomingTransfersAsync(QubicIdentity identity, uint fromTick, uint toTick, CancellationToken ct)
    {
        // The library windows the range by the node's tick-span cap and merges the hashes.
        var page = await _bob.GetQuTransfersAsync(identity, fromTick, toTick, ct).ConfigureAwait(false);

        var list = new List<IncomingTransfer>();
        foreach (var hash in page.In)
        {
            var receipt = await _bob.GetTransactionReceiptAsync(hash, ct).ConfigureAwait(false);
            if (receipt is null || receipt.Executed != true) continue;
            var (amount, from) = SumQuTransfersTo(receipt, identity.Identity);
            if (amount > 0) list.Add(new IncomingTransfer(hash, from, identity.Identity, amount, receipt.Tick));
        }
        return list;
    }

    /// <summary>
    /// Pure: sum the QU_TRANSFER legs of a receipt whose destination is <paramref name="identity"/>.
    /// Falls back to the top-level (to, amount) only when NO such leg is present, so a plain transfer
    /// (which also carries a QU_TRANSFER log) is never double-counted. Unit-tested.
    /// </summary>
    internal static (long amount, string from) SumQuTransfersTo(TransactionReceiptResponse r, string identity)
    {
        long sum = 0; string from = "";
        foreach (var lg in r.Logs)
            if (string.Equals(lg.LogTypeName, "QU_TRANSFER", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(lg.Destination, identity, StringComparison.Ordinal) && lg.AmountValue > 0)
            {
                sum += lg.AmountValue;
                if (from.Length == 0 && !string.IsNullOrEmpty(lg.Source)) from = lg.Source!;
            }
        if (sum == 0 && string.Equals(r.To, identity, StringComparison.Ordinal) && r.AmountValue > 0)
        {
            sum = r.AmountValue;
            from = r.From ?? "";
        }
        return (sum, from);
    }

    public async Task<string> BroadcastAsync(SignedTx signed, CancellationToken ct)
        // Bob accepts the signed wire bytes directly — works for both local and remote signing.
        => await _bob.BroadcastTransactionAsync(signed.Raw, ct).ConfigureAwait(false);

    public void Dispose() => _bob.Dispose();
}

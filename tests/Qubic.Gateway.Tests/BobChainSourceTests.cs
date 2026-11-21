using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>
/// Second-round fix #2 (P1): a Bob transfer lookup can THROW even on txs that
/// exist, so a throw is NOT evidence of absence. The gateway must distinguish
/// "looked and it's genuinely not there" (NotFound) from "couldn't determine"
/// (ambiguous Pending) — because only NotFound may count toward a verified miss
/// that justifies signing a replacement (and a false miss would double-pay).
/// </summary>
public class BobChainSourceTests
{
    [Fact]
    public void No_receipt_and_a_successful_empty_lookup_is_explicit_absence()
    {
        var r = BobChainSource.ClassifyNoReceipt(SourceKind.Bob, "bob", lookupThrew: false, found: false, success: null, tick: 0);
        Assert.Equal(TxState.NotFound, r.State);   // looked, genuinely not there
        Assert.True(r.Live);
    }

    [Fact]
    public void No_receipt_and_a_thrown_lookup_is_ambiguous_not_absence()
    {
        var r = BobChainSource.ClassifyNoReceipt(SourceKind.Bob, "bob", lookupThrew: true, found: false, success: null, tick: 0);
        Assert.Equal(TxState.Pending, r.State);    // ← NOT NotFound: a throw can't prove absence
        Assert.True(r.Live);
    }

    [Theory]
    [InlineData(true, TxState.Confirmed)]
    [InlineData(false, TxState.Failed)]
    public void A_found_transfer_maps_success_to_a_terminal_state(bool success, TxState expected)
    {
        var r = BobChainSource.ClassifyNoReceipt(SourceKind.Bob, "bob", lookupThrew: false, found: true, success: success, tick: 777);
        Assert.Equal(expected, r.State);
        Assert.Equal(777u, r.Tick);
    }
}

using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>SEC-001 Tier 1: the seedless signer's authority is bound by WHAT it may sign,
/// not only by WHO may call. These lock the invariants that shrink a leaked-key blast radius.</summary>
public class SignerPolicyTests
{
    private static readonly string Hot = TestIds.New().Identity;
    private static readonly string Other = TestIds.New().Identity;

    [Fact]
    public void Deposit_role_may_only_sign_to_the_hot_wallet()
    {
        // The only legitimate sweep is deposit-address -> hot wallet.
        Assert.True(SignAuthorizationPolicy.Authorize(SignRole.Deposit, Hot, Hot, 100, 0).Allowed);

        // A sweep to anywhere else (what a stolen key would attempt) is refused.
        var denied = SignAuthorizationPolicy.Authorize(SignRole.Deposit, Hot, Other, 100, 0);
        Assert.False(denied.Allowed);
        Assert.Contains("hot-wallet", denied.Denial);
    }

    [Fact]
    public void Hot_role_may_sign_to_any_destination()
        => Assert.True(SignAuthorizationPolicy.Authorize(SignRole.Hot, Hot, Other, 100, 0).Allowed); // withdrawals pay arbitrary users

    [Theory]
    [InlineData(100, 100, true)]   // at the ceiling → allowed
    [InlineData(101, 100, false)]  // over the ceiling → denied
    [InlineData(5000, 0, true)]    // ceiling disabled (0) → no cap
    public void Per_signature_ceiling_caps_amount(long amount, long ceiling, bool allowed)
        => Assert.Equal(allowed, SignAuthorizationPolicy.Authorize(SignRole.Hot, Hot, Other, amount, ceiling).Allowed);

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Non_positive_amount_is_refused(long amount)
        => Assert.False(SignAuthorizationPolicy.Authorize(SignRole.Hot, Hot, Other, amount, 0).Allowed);
}

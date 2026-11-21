using Qubic.Core;
using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

public class DerivationAndSignerTests
{
    private const string Master = "test-master-secret-high-entropy-xyz";

    [Fact]
    public async Task Deposit_address_is_deterministic_per_user()
    {
        var m = new DepositAddressManager(Master);
        var a1 = await m.DeriveAsync("alice", default);
        var a2 = await m.DeriveAsync("alice", default);
        Assert.Equal(a1.Identity.Identity, a2.Identity.Identity);
        Assert.Equal(a1.Seed, a2.Seed);
    }

    [Fact]
    public async Task Different_users_get_different_addresses()
    {
        var m = new DepositAddressManager(Master);
        var alice = await m.DeriveAsync("alice", default);
        var bob = await m.DeriveAsync("bob", default);
        Assert.NotEqual(alice.Identity.Identity, bob.Identity.Identity);
    }

    [Fact]
    public async Task Derived_seed_is_a_valid_qubic_seed()
    {
        var m = new DepositAddressManager(Master);
        var a = await m.DeriveAsync("carol", default);
        Assert.True(QubicSeed.IsValid(a.Seed));
        Assert.Equal(QubicIdentity.FromSeed(a.Seed).Identity, a.Identity.Identity);
    }

    [Fact]
    public void Weak_master_secret_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => new DepositAddressManager("short"));
    }

    [Fact]
    public async Task SeedSigner_produces_a_valid_signed_transfer()
    {
        var seed = QubicSeed.Generate();
        var signer = new Qubic.Gateway.Core.SeedSigner(seed);
        Assert.Equal(QubicIdentity.FromSeed(seed).Identity, signer.SourceIdentity.Identity);

        var dest = TestIds.New();
        var signed = await signer.SignTransferAsync(dest, 123, 1000, default);

        Assert.False(string.IsNullOrEmpty(signed.Hash));
        Assert.NotNull(signed.Tx);
        Assert.True(signed.Tx!.IsSigned);
        Assert.Equal(signed.Tx.GetRawBytes(), signed.Raw);          // raw == wire bytes
        Assert.Equal(32 + 32 + 8 + 4 + 2 + 2 + 64, signed.Raw.Length); // empty-payload transfer size
    }

    [Fact]
    public void SeedSigner_rejects_invalid_seed()
    {
        Assert.Throws<ArgumentException>(() => new Qubic.Gateway.Core.SeedSigner("not-a-valid-seed"));
    }
}

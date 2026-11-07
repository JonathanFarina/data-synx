using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;

namespace DataSynx.Core.Tests.Accounts;

public sealed class EmailAddressesTests
{
    [Theory]
    [InlineData("Jon@Example.com", "jon@example.com")]
    [InlineData("  a@b.co  ", "a@b.co")]
    [InlineData("É@EXÄMPLE.com", "é@exämple.com")]
    [InlineData("é@example.com", "é@example.com")] // NFC: decomposed and composed forms are one address
    public void Emails_normalise(string input, string expected) => Assert.Equal(expected, EmailAddresses.Normalize(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-at-sign")]
    [InlineData("@example.com")]
    [InlineData("a@")]
    [InlineData("a@b")]
    [InlineData("a@@b.com")]
    [InlineData("a b@c.com")]
    [InlineData("a@b..com")]
    [InlineData("a@.b.com")]
    [InlineData("<a@b.com>")]
    [InlineData("a\n@b.com")]
    public void Invalid_emails_are_refused(string? input) => Assert.Null(EmailAddresses.Normalize(input));

    [Fact]
    public void Overlong_addresses_are_refused()
    {
        Assert.NotNull(EmailAddresses.Normalize(new string('a', 64) + "@" + new string('b', 185) + ".com"));
        Assert.Null(EmailAddresses.Normalize(new string('a', 64) + "@" + new string('b', 186) + ".com"));
    }
}

public sealed class RegistrationProofTests
{
    private static readonly Guid Account = Guid.Parse("0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b");
    private static readonly Guid Root = Guid.Parse("0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5c");

    [Fact]
    public void A_signature_binds_every_field()
    {
        using var key = Ed25519KeyPair.Generate();
        var x = new byte[32];
        x[0] = 7;
        var sig = RegistrationProof.Sign(key, Account, "a@b.com", x, Root);
        var ed = key.PublicKey;
        Assert.True(RegistrationProof.Verify(sig, Account, "a@b.com", x, ed, Root));

        var otherX = (byte[])x.Clone();
        otherX[31] ^= 1;
        using var other = Ed25519KeyPair.Generate();
        Assert.False(RegistrationProof.Verify(sig, Root, "a@b.com", x, ed, Root));
        Assert.False(RegistrationProof.Verify(sig, Account, "c@b.com", x, ed, Root));
        Assert.False(RegistrationProof.Verify(sig, Account, "a@b.com", otherX, ed, Root));
        Assert.False(RegistrationProof.Verify(sig, Account, "a@b.com", x, other.PublicKey, Root));
        Assert.False(RegistrationProof.Verify(sig, Account, "a@b.com", x, ed, Account));
    }

    [Fact]
    public void The_message_is_domain_separated_and_unambiguous()
    {
        var x = new byte[32];
        var ed = new byte[32];
        var m = RegistrationProof.Message(Account, "a@b.com", x, ed, Root);
        Assert.StartsWith("dsx/register/v1\0", System.Text.Encoding.ASCII.GetString(m, 0, 16), StringComparison.Ordinal);
        Assert.Equal(16 + 16 + 7 + 1 + 32 + 32 + 16, m.Length);
    }
}

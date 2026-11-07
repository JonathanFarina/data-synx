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

public sealed class DeviceProofTests
{
    private static readonly Guid Device = Guid.Parse("0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5d");

    [Fact]
    public void A_login_proof_binds_email_device_keys_and_time()
    {
        using var key = Ed25519KeyPair.Generate();
        using var other = Ed25519KeyPair.Generate();
        var x = new byte[32];
        x[3] = 9;
        var sig = DeviceProof.SignLogin(key, "a@b.com", Device, x, 1_800_000_000);
        Assert.True(DeviceProof.VerifyLogin(sig, "a@b.com", Device, x, key.PublicKey, 1_800_000_000));

        var otherX = (byte[])x.Clone();
        otherX[0] ^= 1;
        Assert.False(DeviceProof.VerifyLogin(sig, "c@b.com", Device, x, key.PublicKey, 1_800_000_000));
        Assert.False(DeviceProof.VerifyLogin(sig, "a@b.com", Guid.NewGuid(), x, key.PublicKey, 1_800_000_000));
        Assert.False(DeviceProof.VerifyLogin(sig, "a@b.com", Device, otherX, key.PublicKey, 1_800_000_000));
        Assert.False(DeviceProof.VerifyLogin(sig, "a@b.com", Device, x, other.PublicKey, 1_800_000_000));
        Assert.False(DeviceProof.VerifyLogin(sig, "a@b.com", Device, x, key.PublicKey, 1_800_000_001));
        Assert.False(DeviceProof.VerifyLogin(sig, "a@b.com", Device, x, new byte[31], 1_800_000_000));
    }

    [Fact]
    public void A_refresh_proof_binds_the_token_device_and_time()
    {
        using var key = Ed25519KeyPair.Generate();
        var sig = DeviceProof.SignRefresh(key, "dsx_rt_token", Device, 1_800_000_000);
        Assert.True(DeviceProof.VerifyRefresh(sig, "dsx_rt_token", Device, key.PublicKey, 1_800_000_000));
        Assert.False(DeviceProof.VerifyRefresh(sig, "dsx_rt_tokeN", Device, key.PublicKey, 1_800_000_000));
        Assert.False(DeviceProof.VerifyRefresh(sig, "dsx_rt_token", Guid.NewGuid(), key.PublicKey, 1_800_000_000));
        Assert.False(DeviceProof.VerifyRefresh(sig, "dsx_rt_token", Device, key.PublicKey, 1_799_999_999));
    }

    [Fact]
    public void Proof_messages_are_domain_separated_and_never_contain_the_token()
    {
        var refresh = DeviceProof.RefreshMessage("dsx_rt_secret", Device, 1);
        Assert.StartsWith("dsx/refresh/v1\0", System.Text.Encoding.ASCII.GetString(refresh, 0, 15), StringComparison.Ordinal);
        Assert.Equal(15 + 32 + 16 + 8, refresh.Length);
        Assert.DoesNotContain("secret", System.Text.Encoding.Latin1.GetString(refresh), StringComparison.Ordinal);
        var login = DeviceProof.LoginMessage("a@b.com", Device, new byte[32], new byte[32], 1);
        Assert.StartsWith("dsx/login/v1\0", System.Text.Encoding.ASCII.GetString(login, 0, 13), StringComparison.Ordinal);
        Assert.Equal(13 + 7 + 1 + 16 + 32 + 32 + 8, login.Length);
    }
}

public sealed class RecoveryProofTests
{
    private static readonly Guid Account = Guid.Parse("0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5e");

    [Fact]
    public void A_recovery_proof_binds_the_challenge_and_every_new_value()
    {
        using var identity = Ed25519KeyPair.Generate();
        byte[] salt = [.. Enumerable.Repeat((byte)1, 16)], auth = [.. Enumerable.Repeat((byte)2, 32)], pw = [.. Enumerable.Repeat((byte)3, 61)], rec = [.. Enumerable.Repeat((byte)4, 61)];
        var sig = RecoveryProof.Sign(identity, Account, "dsx_rec_x", 65536, 2, salt, auth, pw, rec);
        bool V(Guid a, string c, int m, int i, byte[] s, byte[] k, byte[] p, byte[] r) => RecoveryProof.Verify(sig, identity.PublicKey, a, c, m, i, s, k, p, r);

        Assert.True(V(Account, "dsx_rec_x", 65536, 2, salt, auth, pw, rec));
        byte[] Flip(byte[] b)
        {
            var c = (byte[])b.Clone();
            c[^1] ^= 1;
            return c;
        }

        Assert.False(V(Guid.NewGuid(), "dsx_rec_x", 65536, 2, salt, auth, pw, rec));
        Assert.False(V(Account, "dsx_rec_y", 65536, 2, salt, auth, pw, rec));
        Assert.False(V(Account, "dsx_rec_x", 65537, 2, salt, auth, pw, rec));
        Assert.False(V(Account, "dsx_rec_x", 65536, 3, salt, auth, pw, rec));
        Assert.False(V(Account, "dsx_rec_x", 65536, 2, Flip(salt), auth, pw, rec));
        Assert.False(V(Account, "dsx_rec_x", 65536, 2, salt, Flip(auth), pw, rec));
        Assert.False(V(Account, "dsx_rec_x", 65536, 2, salt, auth, Flip(pw), rec));
        Assert.False(V(Account, "dsx_rec_x", 65536, 2, salt, auth, pw, Flip(rec)));
        using var other = Ed25519KeyPair.Generate();
        Assert.False(RecoveryProof.Verify(sig, other.PublicKey, Account, "dsx_rec_x", 65536, 2, salt, auth, pw, rec));
    }

    [Fact]
    public void The_message_never_contains_the_new_auth_key()
    {
        byte[] auth = [.. Enumerable.Repeat((byte)0xAB, 32)];
        var m = RecoveryProof.Message(Account, "c", 65536, 2, new byte[16], auth, new byte[61], new byte[61]);
        Assert.StartsWith("dsx/recover/v1\0", System.Text.Encoding.ASCII.GetString(m, 0, 15), StringComparison.Ordinal);
        Assert.Equal(-1, m.AsSpan().IndexOf(auth));
        Assert.Equal(15 + 16 + 32 + 8 + 16 + (32 * 3), m.Length);
    }
}

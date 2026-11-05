using System.Security.Cryptography;
using DataSynx.Core.Crypto;

namespace DataSynx.Core.Tests.Crypto;

public sealed class X25519Tests
{
    private static readonly byte[] Salt = [7, 7, 7];

    /// <summary>The raw shared secret is never exposed, so compare HKDF(shared) computed both ways.</summary>
    private static byte[] ExpectedDerived(byte[] sharedSecret)
    {
        var expected = new byte[32];
        Hkdf.DeriveRaw(sharedSecret, Salt, KdfLabels.ShareSeal.ToInfo(), expected);
        return expected;
    }

    [Fact]
    public void Rfc7748_scalar_multiplication_vectors_match()
    {
        var v = Vectors.Load("rfc7748-x25519.json");
        foreach (var c in v.GetProperty("scalarMult").EnumerateArray())
        {
            using var scalar = SecretBytes.CopyOf(c.Hex("scalar"));
            using var pair = X25519KeyPair.FromPrivateKey(scalar);
            using var derived = pair.DeriveSharedKey(c.Hex("u"), Salt, KdfLabels.ShareSeal);
            Assert.True(derived.FixedTimeEquals(ExpectedDerived(c.Hex("output"))));
        }
    }

    [Fact]
    public void Rfc7748_diffie_hellman_vector_matches()
    {
        var dh = Vectors.Load("rfc7748-x25519.json").GetProperty("dh");
        using var aliceKey = SecretBytes.CopyOf(dh.Hex("alicePrivate"));
        using var bobKey = SecretBytes.CopyOf(dh.Hex("bobPrivate"));
        using var alice = X25519KeyPair.FromPrivateKey(aliceKey);
        using var bob = X25519KeyPair.FromPrivateKey(bobKey);
        Assert.Equal(dh.Hex("alicePublic"), alice.PublicKey);
        Assert.Equal(dh.Hex("bobPublic"), bob.PublicKey);
        using var k1 = alice.DeriveSharedKey(bob.PublicKey, Salt, KdfLabels.ShareSeal);
        using var k2 = bob.DeriveSharedKey(alice.PublicKey, Salt, KdfLabels.ShareSeal);
        Assert.True(k1.FixedTimeEquals(k2.Span));
        Assert.True(k1.FixedTimeEquals(ExpectedDerived(dh.Hex("shared"))));
    }

    [Fact]
    public void Wycheproof_vectors_behave_safely()
    {
        int valid = 0, rejected = 0;
        foreach (var v in Vectors.Load("wycheproof-x25519.json").EnumerateArray())
        {
            var id = v.GetProperty("tcId").GetInt32();
            var result = v.Str("result");
            using var priv = SecretBytes.CopyOf(v.Hex("private"));
            using var pair = X25519KeyPair.FromPrivateKey(priv);
            var shared = v.Hex("shared");
            SecretBytes? derived = null;
            try
            {
                derived = pair.DeriveSharedKey(v.Hex("public"), Salt, KdfLabels.ShareSeal);
            }
            catch (CryptographicException)
            {
                rejected++;
            }

            using (derived)
            {
                if (result == "valid")
                {
                    Assert.True(derived is not null, $"tcId {id} valid but rejected");
                    Assert.True(derived.FixedTimeEquals(ExpectedDerived(shared)), $"tcId {id}");
                    valid++;
                }
                else if (result == "invalid")
                {
                    Assert.True(derived is null, $"tcId {id} invalid but accepted");
                }
                else if (derived is not null)
                {
                    // "acceptable": if accepted, the result must still be correct and never all-zero.
                    Assert.False(shared.All(b => b == 0), $"tcId {id} accepted an all-zero shared secret");
                    Assert.True(derived.FixedTimeEquals(ExpectedDerived(shared)), $"tcId {id}");
                }
            }
        }

        Assert.True(valid > 100, $"valid={valid}");
        Assert.True(rejected > 0, "no low-order/invalid keys were rejected");
    }

    [Fact]
    public void Generated_keys_agree_and_round_trip()
    {
        using var a = X25519KeyPair.Generate();
        using var b = X25519KeyPair.Generate();
        using var exported = a.ExportPrivateKey();
        using var a2 = X25519KeyPair.FromPrivateKey(exported);
        Assert.Equal(a.PublicKey, a2.PublicKey);
        using var k1 = a2.DeriveSharedKey(b.PublicKey, [], KdfLabels.DeviceApproval, context: [1]);
        using var k2 = b.DeriveSharedKey(a.PublicKey, [], KdfLabels.DeviceApproval, context: [1]);
        Assert.True(k1.FixedTimeEquals(k2.Span));
        using var k3 = b.DeriveSharedKey(a.PublicKey, [], KdfLabels.ShareSeal, context: [1]);
        Assert.False(k1.FixedTimeEquals(k3.Span)); // label separation
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(33)]
    public void Malformed_public_keys_are_rejected(int length)
    {
        using var a = X25519KeyPair.Generate();
        Assert.Throws<CryptographicException>(() => a.DeriveSharedKey(new byte[length], [], KdfLabels.ShareSeal));
    }

    [Fact]
    public void All_zero_public_key_is_rejected()
    {
        using var a = X25519KeyPair.Generate();
        Assert.Throws<CryptographicException>(() => a.DeriveSharedKey(new byte[32], [], KdfLabels.ShareSeal));
    }
}

using DataSynx.Core.Crypto;

namespace DataSynx.Core.Tests.Crypto;

public sealed class Ed25519Tests
{
    [Fact]
    public void Rfc8032_vectors_match()
    {
        foreach (var v in Vectors.Load("rfc8032-ed25519.json").EnumerateArray())
        {
            using var sk = SecretBytes.CopyOf(v.Hex("secretKey"));
            using var pair = Ed25519KeyPair.FromPrivateKey(sk);
            Assert.Equal(v.Hex("publicKey"), pair.PublicKey);
            Assert.Equal(v.Hex("signature"), pair.Sign(v.Hex("message")));
            Assert.True(Ed25519KeyPair.Verify(v.Hex("publicKey"), v.Hex("message"), v.Hex("signature")), v.Str("name"));
        }
    }

    [Fact]
    public void Wycheproof_verification_vectors_behave_as_specified()
    {
        int valid = 0, invalid = 0;
        foreach (var v in Vectors.Load("wycheproof-ed25519.json").EnumerateArray())
        {
            var ok = Ed25519KeyPair.Verify(v.Hex("publicKey"), v.Hex("msg"), v.Hex("sig"));
            var id = v.GetProperty("tcId").GetInt32();
            if (v.Str("result") == "valid")
            {
                Assert.True(ok, $"tcId {id} should verify");
                valid++;
            }
            else if (v.Str("result") == "invalid")
            {
                Assert.False(ok, $"tcId {id} should not verify");
                invalid++;
            }
        }

        Assert.True(valid > 0 && invalid > 50, $"valid={valid} invalid={invalid}");
    }

    [Fact]
    public void Sign_verify_round_trip_and_tamper_detection()
    {
        using var pair = Ed25519KeyPair.Generate();
        var msg = TestData.Bytes(3, 1000);
        var sig = pair.Sign(msg);
        Assert.True(Ed25519KeyPair.Verify(pair.PublicKey, msg, sig));
        msg[10] ^= 1;
        Assert.False(Ed25519KeyPair.Verify(pair.PublicKey, msg, sig));
        msg[10] ^= 1;
        sig[0] ^= 1;
        Assert.False(Ed25519KeyPair.Verify(pair.PublicKey, msg, sig));

        using var exported = pair.ExportPrivateKey();
        using var again = Ed25519KeyPair.FromPrivateKey(exported);
        Assert.Equal(pair.PublicKey, again.PublicKey);
    }

    [Fact]
    public void Malformed_inputs_return_false_not_throw()
    {
        Assert.False(Ed25519KeyPair.Verify(new byte[31], [1], new byte[64]));
        Assert.False(Ed25519KeyPair.Verify(new byte[32], [1], new byte[63]));
        Assert.False(Ed25519KeyPair.Verify(new byte[32], [1], new byte[64]));
    }
}

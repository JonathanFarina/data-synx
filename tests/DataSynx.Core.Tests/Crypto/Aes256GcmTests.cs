using System.Text.Json;
using DataSynx.Core.Crypto;

namespace DataSynx.Core.Tests.Crypto;

public sealed class Aes256GcmTests
{
    private static readonly JsonElement Nist = Vectors.Load("nist-aes256gcm.json");
    private static readonly JsonElement Wycheproof = Vectors.Load("wycheproof-aesGcm.json");

    [Fact]
    public void Nist_encrypt_vectors_match()
    {
        var count = 0;
        foreach (var v in Nist.GetProperty("encrypt").EnumerateArray())
        {
            using var key = SecretBytes.CopyOf(v.Hex("key"));
            var pt = v.Hex("pt");
            var ct = new byte[pt.Length];
            var tag = new byte[16];
            Aes256Gcm.SealWithNonce(key, v.Hex("iv"), pt, v.Hex("aad"), ct, tag);
            Assert.Equal(v.Hex("ct"), ct);
            Assert.Equal(v.Hex("tag"), tag);
            count++;
        }

        Assert.True(count >= 300, $"only {count} NIST encrypt vectors");
    }

    [Fact]
    public void Nist_decrypt_vectors_accept_valid_and_reject_forged()
    {
        int ok = 0, rejected = 0;
        foreach (var v in Nist.GetProperty("decrypt").EnumerateArray())
        {
            using var key = SecretBytes.CopyOf(v.Hex("key"));
            var ct = v.Hex("ct");
            var pt = new byte[ct.Length];
            var opened = Aes256Gcm.TryOpenWithNonce(key, v.Hex("iv"), ct, v.Hex("tag"), v.Hex("aad"), pt);
            if (v.GetProperty("fail").GetBoolean())
            {
                Assert.False(opened);
                Assert.All(pt, b => Assert.Equal(0, b)); // no unauthenticated plaintext leaks
                rejected++;
            }
            else
            {
                Assert.True(opened);
                Assert.Equal(v.Hex("pt"), pt);
                ok++;
            }
        }

        Assert.True(ok > 100 && rejected > 100, $"ok={ok} rejected={rejected}");
    }

    [Fact]
    public void Wycheproof_vectors_behave_as_specified()
    {
        foreach (var v in Wycheproof.EnumerateArray())
        {
            using var key = SecretBytes.CopyOf(v.Hex("key"));
            var ct = v.Hex("ct");
            var pt = new byte[ct.Length];
            var opened = Aes256Gcm.TryOpenWithNonce(key, v.Hex("iv"), ct, v.Hex("tag"), v.Hex("aad"), pt);
            var result = v.Str("result");
            var id = v.GetProperty("tcId").GetInt32();
            if (result == "valid")
            {
                Assert.True(opened, $"tcId {id} should open");
                Assert.Equal(v.Hex("msg"), pt);
            }
            else if (result == "invalid")
            {
                Assert.False(opened, $"tcId {id} should be rejected");
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4096)]
    [InlineData(2 << 20)]
    public void Seal_then_open_round_trips(int length)
    {
        using var key = SecretBytes.Random(32);
        var pt = TestData.Bytes(5, length);
        byte[] aad = [1, 2, 3];
        var sealedData = new byte[length + Aes256Gcm.Overhead];
        Assert.Equal(sealedData.Length, Aes256Gcm.Seal(key, pt, aad, sealedData));
        var output = new byte[length];
        Assert.True(Aes256Gcm.TryOpen(key, sealedData, aad, output, out var written));
        Assert.Equal(length, written);
        Assert.Equal(pt, output);
    }

    [Fact]
    public void Any_tampering_is_detected()
    {
        using var key = SecretBytes.Random(32);
        var pt = TestData.Bytes(6, 300);
        byte[] aad = [9, 9];
        var sealedData = new byte[pt.Length + Aes256Gcm.Overhead];
        Aes256Gcm.Seal(key, pt, aad, sealedData);
        var output = new byte[pt.Length];
        for (var i = 0; i < sealedData.Length; i++)
        {
            var bad = (byte[])sealedData.Clone();
            bad[i] ^= 0x01;
            Assert.False(Aes256Gcm.TryOpen(key, bad, aad, output, out _), $"flip at byte {i} not detected");
        }

        Assert.False(Aes256Gcm.TryOpen(key, sealedData, [9, 8], output, out _));         // wrong AAD
        using var other = SecretBytes.Random(32);
        Assert.False(Aes256Gcm.TryOpen(other, sealedData, aad, output, out _));          // wrong key
        Assert.False(Aes256Gcm.TryOpen(key, sealedData.AsSpan(0, 27), aad, output, out _)); // truncated
    }

    [Fact]
    public void Nonces_are_random_and_unique()
    {
        using var key = SecretBytes.Random(32);
        var nonces = new HashSet<string>(StringComparer.Ordinal);
        var buffer = new byte[Aes256Gcm.Overhead + 1];
        for (var i = 0; i < 20_000; i++)
        {
            Aes256Gcm.Seal(key, [0x42], [], buffer);
            Assert.True(nonces.Add(Convert.ToHexString(buffer.AsSpan(0, Aes256Gcm.NonceSize))));
        }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(31)]
    public void Only_256_bit_keys_are_accepted(int keyLength)
    {
        using var key = SecretBytes.Random(keyLength);
        Assert.Throws<ArgumentException>(() => Aes256Gcm.Seal(key, [1], [], new byte[64]));
    }
}

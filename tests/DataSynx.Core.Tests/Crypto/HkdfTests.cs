using System.Reflection;
using System.Text.Json;
using DataSynx.Core.Crypto;

namespace DataSynx.Core.Tests.Crypto;

public sealed class HkdfTests
{
    [Fact]
    public void Rfc5869_vectors_match()
    {
        foreach (var v in Vectors.Load("rfc5869-hkdf-sha256.json").EnumerateArray())
        {
            var prk = new byte[32];
            Hkdf.ExtractRaw(v.Hex("ikm"), v.Hex("salt"), prk);
            Assert.Equal(v.Hex("prk"), prk);
            var okm = new byte[v.GetProperty("length").GetInt32()];
            Hkdf.DeriveRaw(v.Hex("ikm"), v.Hex("salt"), v.Hex("info"), okm);
            Assert.Equal(v.Hex("okm"), okm);
        }
    }

    [Fact]
    public void Wycheproof_vectors_behave_as_specified()
    {
        foreach (var v in Vectors.Load("wycheproof-hkdfSha256.json").EnumerateArray())
        {
            var size = v.GetProperty("size").GetInt32();
            var id = v.GetProperty("tcId").GetInt32();
            if (v.Str("result") == "valid")
            {
                var okm = new byte[size];
                Hkdf.DeriveRaw(v.Hex("ikm"), v.Hex("salt"), v.Hex("info"), okm);
                Assert.True(v.Hex("okm").AsSpan().SequenceEqual(okm), $"tcId {id}");
            }
            else
            {
                Assert.ThrowsAny<ArgumentException>(() => Hkdf.DeriveRaw(v.Hex("ikm"), v.Hex("salt"), v.Hex("info"), new byte[size]));
            }
        }
    }

    [Fact]
    public void Every_label_is_registered_and_unique()
    {
        var declared = typeof(KdfLabels).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(KdfLabel))
            .Select(f => (KdfLabel)f.GetValue(null)!)
            .ToList();
        Assert.Equal(declared.Count, KdfLabels.All.Count);
        Assert.Equal(declared.Select(l => l.Value).Order(StringComparer.Ordinal), KdfLabels.All.Select(l => l.Value).Order(StringComparer.Ordinal));
        Assert.Equal(KdfLabels.All.Count, KdfLabels.All.Select(l => l.Value).Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData("kek/v1")]
    [InlineData("dsx/kek")]
    [InlineData("dsx/Kek/v1")]
    [InlineData("dsx//v1")]
    [InlineData("dsx/kek/v0")]
    [InlineData("dsx/kek/v1 ")]
    public void Malformed_labels_are_rejected(string label) => Assert.Throws<ArgumentException>(() => new KdfLabel(label));

    [Fact]
    public void Different_labels_salts_and_contexts_give_unrelated_keys()
    {
        using var ikm = SecretBytes.Random(32);
        using var a = Hkdf.DeriveKey(ikm, [], KdfLabels.PasswordKek);
        using var b = Hkdf.DeriveKey(ikm, [], KdfLabels.Auth);
        using var c = Hkdf.DeriveKey(ikm, [1], KdfLabels.PasswordKek);
        using var d = Hkdf.DeriveKey(ikm, [], KdfLabels.Chunk, context: [1, 2, 3]);
        using var e = Hkdf.DeriveKey(ikm, [], KdfLabels.Chunk, context: [1, 2, 4]);
        using var again = Hkdf.DeriveKey(ikm, [], KdfLabels.PasswordKek);
        var all = new[] { a, b, c, d, e }.Select(k => Convert.ToHexString(k.Span)).ToList();
        Assert.Equal(all.Count, all.Distinct(StringComparer.Ordinal).Count());
        Assert.True(a.FixedTimeEquals(again.Span));
    }

    [Fact]
    public void Context_encoding_is_unambiguous()
    {
        Assert.Equal("dsx/chunk/v1"u8.ToArray(), KdfLabels.Chunk.ToInfo());
        Assert.Equal([.. "dsx/chunk/v1"u8, 0x00, 0xAB], KdfLabels.Chunk.ToInfo([0xAB]));
    }
}

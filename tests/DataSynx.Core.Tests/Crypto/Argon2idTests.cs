using System.Diagnostics;
using DataSynx.Core.Crypto;

namespace DataSynx.Core.Tests.Crypto;

public sealed class Argon2idTests
{
    [Fact]
    public void Reference_implementation_vectors_match()
    {
        foreach (var v in Vectors.Load("argon2id-reference.json").EnumerateArray())
        {
            Assert.Equal(1, v.GetProperty("parallelism").GetInt32());
            var p = Argon2idParameters.ForTesting(v.GetProperty("memoryKiB").GetInt32(), v.GetProperty("iterations").GetInt32());
            using var key = Argon2id.DeriveKey(v.Hex("password"), v.Hex("salt"), p, v.GetProperty("length").GetInt32());
            Assert.True(key.FixedTimeEquals(v.Hex("output")), $"vector {v.Str("name")}");
        }
    }

    [Theory]
    [InlineData(32 * 1024, 3)]      // memory below 64 MiB
    [InlineData(64 * 1024, 1)]      // one pass
    [InlineData(2 * 1024 * 1024, 3)] // memory above 1 GiB (DoS guard)
    [InlineData(128 * 1024, 11)]    // too many passes
    public void Weak_or_excessive_parameters_are_refused(int memoryKiB, int iterations) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new Argon2idParameters(memoryKiB, iterations));

    [Fact]
    public void Salt_must_be_16_bytes() =>
        Assert.Throws<ArgumentException>(() => Argon2id.DeriveKey("pw", new byte[8], Argon2idParameters.Minimum));

    [Fact]
    public void Password_is_unicode_normalised()
    {
        var salt = TestData.Bytes(1, 16);
        // "é" precomposed (U+00E9) vs "e" + combining acute (U+0065 U+0301): typed differently on different OSes.
        using var composed = Argon2id.DeriveKey("café", salt, Argon2idParameters.Minimum, 32);
        using var decomposed = Argon2id.DeriveKey("café", salt, Argon2idParameters.Minimum, 32);
        Assert.True(composed.FixedTimeEquals(decomposed.Span));
        using var other = Argon2id.DeriveKey("cafe", salt, Argon2idParameters.Minimum, 32);
        Assert.False(composed.FixedTimeEquals(other.Span));
    }

    [Fact]
    public void Default_parameters_cost_a_noticeable_but_bounded_time()
    {
        var sw = Stopwatch.StartNew();
        using var key = Argon2id.DeriveKey("correct horse battery staple", TestData.Bytes(2, 16), Argon2idParameters.Default);
        sw.Stop();
        Assert.Equal(64, key.Length);
        Assert.InRange(sw.ElapsedMilliseconds, 20, 15_000);
    }
}

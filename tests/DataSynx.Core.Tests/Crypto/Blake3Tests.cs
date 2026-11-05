using System.Text;
using System.Text.Json;
using DataSynx.Core.Crypto;

namespace DataSynx.Core.Tests.Crypto;

/// <summary>BLAKE3 against the official test vectors (vectors/blake3), plus incremental-use properties.</summary>
public sealed class Blake3Tests
{
    private static readonly JsonDocument Vectors =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "vectors", "blake3", "test_vectors.json")));

    private static readonly byte[] VectorKey = Encoding.ASCII.GetBytes(Vectors.RootElement.GetProperty("key").GetString()!);

    public static TheoryData<int> InputLengths()
    {
        var data = new TheoryData<int>();
        foreach (var c in Vectors.RootElement.GetProperty("cases").EnumerateArray())
        {
            data.Add(c.GetProperty("input_len").GetInt32());
        }

        return data;
    }

    private static (byte[] Input, byte[] Hash, byte[] Keyed) Case(int inputLength)
    {
        var c = Vectors.RootElement.GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("input_len").GetInt32() == inputLength);
        var input = Enumerable.Range(0, inputLength).Select(i => (byte)(i % 251)).ToArray();
        return (input, Convert.FromHexString(c.GetProperty("hash").GetString()!), Convert.FromHexString(c.GetProperty("keyed_hash").GetString()!));
    }

    [Fact]
    public void Vector_file_has_all_cases() => Assert.Equal(35, InputLengths().Count);

    [Theory]
    [MemberData(nameof(InputLengths))]
    public void Hash_matches_official_vector(int inputLength)
    {
        var (input, expected, _) = Case(inputLength);
        Assert.Equal(expected[..32], Blake3Hashing.Hash(input).AsSpan().ToArray());

        using var hasher = Blake3Hasher.Create();
        hasher.Append(input);
        var xof = new byte[expected.Length];
        hasher.GetOutput(xof);
        Assert.Equal(expected, xof);
    }

    [Theory]
    [MemberData(nameof(InputLengths))]
    public void Keyed_hash_matches_official_vector(int inputLength)
    {
        var (input, _, expected) = Case(inputLength);
        Assert.Equal(expected[..32], Blake3Hashing.KeyedHash(VectorKey, input).AsSpan().ToArray());

        using var hasher = Blake3Hasher.CreateKeyed(VectorKey);
        hasher.Append(input);
        var xof = new byte[expected.Length];
        hasher.GetOutput(xof);
        Assert.Equal(expected, xof);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1023)]
    [InlineData(1025)]
    [InlineData(200_000)]      // crosses the multi-threaded path threshold
    [InlineData(9_000_123)]
    public void Incremental_hashing_with_random_splits_equals_one_shot(int length)
    {
        var data = TestData.Bytes(31, length);
        var expected = Blake3Hashing.Hash(data);
        var rng = new Random(length);
        using var hasher = Blake3Hasher.Create();
        for (var pos = 0; pos < data.Length;)
        {
            var take = Math.Min(data.Length - pos, rng.Next(1, 300_000));
            hasher.Append(data.AsSpan(pos, take));
            pos += take;
        }

        Assert.Equal(expected, hasher.GetHash());
        hasher.Reset();
        hasher.Append(data);
        Assert.Equal(expected, hasher.GetHash());
    }

    [Fact]
    public void Different_keys_give_unrelated_ids_for_the_same_content()
    {
        var data = TestData.Bytes(1, 4096);
        var k1 = TestData.Bytes(2, 32);
        var k2 = TestData.Bytes(3, 32);
        Assert.NotEqual(Blake3Hashing.KeyedHash(k1, data), Blake3Hashing.KeyedHash(k2, data));
        Assert.NotEqual(Blake3Hashing.Hash(data), Blake3Hashing.KeyedHash(k1, data));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(33)]
    public void Keys_must_be_32_bytes(int keyLength) =>
        Assert.Throws<ArgumentException>(() => Blake3Hasher.CreateKeyed(new byte[keyLength]));

    [Fact]
    public void Disposed_hasher_cannot_be_used()
    {
        var hasher = Blake3Hasher.Create();
        hasher.Dispose();
        Assert.Throws<ObjectDisposedException>(() => hasher.Append([1, 2, 3]));
        Assert.Throws<ObjectDisposedException>(() => hasher.GetHash());
    }

    [Fact]
    public void Hash256_round_trips_and_compares()
    {
        var h = Blake3Hashing.Hash("abc"u8);
        Assert.Equal(h, Hash256.Parse(h.ToString()));
        Assert.Equal(64, h.ToString().Length);
        Assert.NotEqual(h, Blake3Hashing.Hash("abd"u8));
        Assert.Throws<ArgumentException>(() => new Hash256(new byte[31]));
    }
}

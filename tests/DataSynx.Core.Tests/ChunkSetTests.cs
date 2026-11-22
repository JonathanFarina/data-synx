using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;

namespace DataSynx.Core.Tests;

/// <summary>The chunk-set digest a commit declares (shared by client and server).</summary>
public sealed class ChunkSetTests
{
    private static Hash256 Id(byte first) => new([first, .. new byte[31]]);

    [Fact]
    public void The_digest_is_BLAKE3_of_the_distinct_IDs_sorted_bytewise()
    {
        Hash256[] ids = [Id(9), Id(1), Id(200), Id(1)];
        byte[] expected = [.. Id(1).AsSpan().ToArray(), .. Id(9).AsSpan().ToArray(), .. Id(200).AsSpan().ToArray()];
        Assert.Equal(Blake3Hashing.Hash(expected).AsSpan().ToArray(), ChunkSet.Digest(ids));
    }

    [Fact]
    public void Order_and_duplicates_dont_matter_and_byte_arrays_give_the_same_digest()
    {
        var a = ChunkSet.Digest([Id(3), Id(2), Id(1)]);
        Assert.Equal(a, ChunkSet.Digest([Id(1), Id(1), Id(2), Id(3), Id(3)]));
        Assert.Equal(a, ChunkSet.Digest(new[] { Id(2), Id(3), Id(1) }.Select(i => i.AsSpan().ToArray())));
        Assert.NotEqual(a, ChunkSet.Digest([Id(1), Id(2)]));
        Assert.Equal(Blake3Hashing.Hash([]).AsSpan().ToArray(), ChunkSet.Digest(Array.Empty<Hash256>()));
    }
}

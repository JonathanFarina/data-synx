using DataSynx.Core.Crypto;

namespace DataSynx.Core.Formats;

/// <summary>
/// A version's chunk set as it's declared in a commit (<c>NewVersion.chunk_set_digest</c>): BLAKE3 of its distinct chunk
/// IDs, sorted bytewise and concatenated. The client computes it from what it uploaded; the server from the upload
/// session, and they must match.
/// </summary>
public static class ChunkSet
{
    /// <summary>The digest of a set of chunk IDs (duplicates and order don't matter).</summary>
    public static byte[] Digest(IEnumerable<Hash256> chunkIds)
    {
        ArgumentNullException.ThrowIfNull(chunkIds);
        var sorted = chunkIds.Distinct().Select(id => id.AsSpan().ToArray()).ToList();
        sorted.Sort((a, b) => a.AsSpan().SequenceCompareTo(b));
        using var hasher = Blake3Hasher.Create();
        foreach (var id in sorted)
        {
            hasher.Append(id);
        }

        return hasher.GetHash().AsSpan().ToArray();
    }

    /// <summary>The digest of a set of chunk IDs given as 32-byte arrays.</summary>
    public static byte[] Digest(IEnumerable<byte[]> chunkIds)
    {
        ArgumentNullException.ThrowIfNull(chunkIds);
        return Digest(chunkIds.Select(id => new Hash256(id)));
    }
}

using System.Security.Cryptography;

namespace DataSynx.Core.Crypto;

/// <summary>SHA-256 (for formats that specify it, e.g. BIP39 checksums; content hashing uses BLAKE3).</summary>
public static class Sha256
{
    /// <summary>Hashes <paramref name="data"/>.</summary>
    public static Hash256 Hash(ReadOnlySpan<byte> data)
    {
        Span<byte> digest = stackalloc byte[Hash256.Size];
        SHA256.HashData(data, digest);
        return new Hash256(digest);
    }
}

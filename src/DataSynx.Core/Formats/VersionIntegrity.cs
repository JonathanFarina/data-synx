using DataSynx.Core.Crypto;

namespace DataSynx.Core.Formats;

/// <summary>The fields a committed file version is bound to (encryption.md §4.5).</summary>
/// <param name="NodeId">File node.</param>
/// <param name="VersionId">This version.</param>
/// <param name="ManifestHash">BLAKE3 of the sealed root manifest (see <see cref="VersionIntegrity.ManifestHash"/>).</param>
/// <param name="BaseVersionId">The version this one was edited from, or null for the first version.</param>
/// <param name="AuthorAccountId">The account that committed it.</param>
public sealed record VersionFields(Guid NodeId, Guid VersionId, Hash256 ManifestHash, Guid? BaseVersionId, Guid AuthorAccountId);

/// <summary>A version's MAC and its author's signature.</summary>
/// <param name="Mac">HMAC-SHA256 under the file's VersionMacKey (only key holders can check it).</param>
/// <param name="Signature">Ed25519 signature by the author's identity key (anyone with the public key can check it).</param>
public sealed record VersionSeal(byte[] Mac, byte[] Signature);

/// <summary>
/// Version MAC and author signature v1. The MAC stops the server forging or splicing versions (it
/// doesn't have the key); the signature says who made each change. Both cover the same fields, each
/// with its own domain-separation prefix. The server can still withhold or roll back versions (a
/// documented limitation).
/// </summary>
public static class VersionIntegrity
{
    private static ReadOnlySpan<byte> MacPrefix => "dsx/version-mac/v1\0"u8;

    private static ReadOnlySpan<byte> SigPrefix => "dsx/version-sig/v1\0"u8;

    /// <summary>The manifest hash a version commits to: BLAKE3 of the sealed root manifest.</summary>
    public static Hash256 ManifestHash(ReadOnlySpan<byte> sealedRoot) => Blake3Hashing.Hash(sealedRoot);

    /// <summary>Computes the MAC and signs as the author.</summary>
    public static VersionSeal Create(SecretBytes versionMacKey, Ed25519KeyPair author, VersionFields fields)
    {
        ArgumentNullException.ThrowIfNull(author);
        return new VersionSeal(HmacSha256.Compute(versionMacKey, Message(MacPrefix, fields)), author.Sign(Message(SigPrefix, fields)));
    }

    /// <summary>Checks both the MAC and the author's signature (client side).</summary>
    /// <exception cref="InvalidDataException">The MAC or signature doesn't match.</exception>
    public static void Verify(SecretBytes versionMacKey, ReadOnlySpan<byte> authorPublicKey, VersionFields fields, VersionSeal seal)
    {
        ArgumentNullException.ThrowIfNull(seal);
        if (!HmacSha256.Verify(versionMacKey, Message(MacPrefix, fields), seal.Mac))
        {
            throw new InvalidDataException("Version MAC doesn't match (forged or spliced version).");
        }

        VerifySignature(authorPublicKey, fields, seal.Signature);
    }

    /// <summary>Checks only the author's signature (possible without file keys, e.g. on the server).</summary>
    /// <exception cref="InvalidDataException">The signature doesn't match.</exception>
    public static void VerifySignature(ReadOnlySpan<byte> authorPublicKey, VersionFields fields, ReadOnlySpan<byte> signature)
    {
        if (!Ed25519KeyPair.Verify(authorPublicKey, Message(SigPrefix, fields), signature))
        {
            throw new InvalidDataException("Version author signature doesn't match.");
        }
    }

    internal static byte[] Message(ReadOnlySpan<byte> prefix, VersionFields f)
    {
        ArgumentNullException.ThrowIfNull(f);
        return
        [
            .. prefix,
            .. ManifestFormat.Id(f.NodeId),
            .. ManifestFormat.Id(f.VersionId),
            .. f.ManifestHash.AsSpan(),
            .. ManifestFormat.Id(f.BaseVersionId ?? Guid.Empty),
            .. ManifestFormat.Id(f.AuthorAccountId),
        ];
    }
}

using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Data.Nodes;

namespace DataSynx.Testing;

/// <summary>
/// Builds well-formed commit operations for one author: names and keys of the right shapes, and versions whose manifest
/// hash and author signature really verify (encryption.md §4.5). The bytes inside names and keys are random: the server
/// can't open them anyway.
/// </summary>
public sealed class CommitBuilder(Guid accountId, Ed25519KeyPair author)
{
    /// <summary>The empty chunk set's digest (what versions without uploaded chunks declare).</summary>
    public static readonly byte[] EmptySetDigest = NamespaceCommitter.ChunkSetDigest([]);

    /// <summary>An EncryptedName v1-shaped value (version 1, 61 bytes).</summary>
    public static byte[] Name() => [1, .. SecureRandom.GetBytes(60)];

    /// <summary>A key-wrap v1-shaped value (version 1, 61 bytes).</summary>
    public static byte[] Key() => [1, .. SecureRandom.GetBytes(60)];

    /// <summary>A random name index.</summary>
    public static byte[] Index() => SecureRandom.GetBytes(32);

    /// <summary>A place under <paramref name="parent"/>, with the given (or a random) name index.</summary>
    public static Placement Place(Guid parent, byte[]? index = null) => new(parent, Name(), index ?? Index(), Key());

    /// <summary>A signed version of <paramref name="nodeId"/> whose chunks come from <paramref name="fromVersion"/>.</summary>
    /// <param name="signedHash">Sign this manifest hash instead of the root's real one (a consistently lying client).</param>
    public NewVersionSpec Version(Guid nodeId, Guid fromVersion, Guid? baseVersion = null, short keyGeneration = 0, long size = 100, Guid? versionId = null, long chunkCount = 0, byte[]? digest = null, byte[]? signedHash = null)
    {
        var id = versionId ?? Guid.CreateVersion7();
        var root = SecureRandom.GetBytes(80);
        var hash = signedHash is null ? VersionIntegrity.ManifestHash(root) : new Hash256(signedHash);
        using var macKey = SecretBytes.Random(32);
        var seal = VersionIntegrity.Create(macKey, author, new VersionFields(nodeId, id, hash, baseVersion, accountId));
        return new NewVersionSpec(id, baseVersion, size, hash.AsSpan().ToArray(), root, 0, seal.Mac, seal.Signature, keyGeneration, null, fromVersion, chunkCount, digest ?? EmptySetDigest);
    }
}

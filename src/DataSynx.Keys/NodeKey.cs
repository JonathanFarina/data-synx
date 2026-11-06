using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;

namespace DataSynx.Keys;

/// <summary>Kind of node in the namespace.</summary>
public enum NodeKind : byte
{
    /// <summary>A folder.</summary>
    Folder = 1,

    /// <summary>A file.</summary>
    File = 2,
}

/// <summary>
/// A file or folder's own random key (per-node key tree, D-26). A folder key wraps its children's
/// keys and derives the keys for their names; a file key derives the keys for its content. Handing
/// over one node key gives access to that node and everything below it, and nothing else.
/// </summary>
public sealed class NodeKey : IDisposable
{
    private NodeKey(Guid nodeId, NodeKind kind, byte generation, SecretBytes key)
    {
        NodeId = nodeId;
        Kind = kind;
        Generation = generation;
        Key = key;
    }

    /// <summary>The node this key belongs to.</summary>
    public Guid NodeId { get; }

    /// <summary>File or folder.</summary>
    public NodeKind Kind { get; }

    /// <summary>Key generation: incremented by <see cref="Rekey"/> (e.g. after a share is revoked).</summary>
    public byte Generation { get; }

    /// <summary>The key material.</summary>
    internal SecretBytes Key { get; }

    /// <summary>Creates a fresh random key for a node.</summary>
    public static NodeKey Create(Guid nodeId, NodeKind kind) => new(nodeId, kind, 0, SecretBytes.Random(32));

    /// <summary>Builds a node key from known material (unwrapping and tests).</summary>
    internal static NodeKey FromMaterial(Guid nodeId, NodeKind kind, byte generation, SecretBytes key) => new(nodeId, kind, generation, key);

    /// <summary>Creates a child file or folder and wraps its new key under this folder's key.</summary>
    public (NodeKey Child, byte[] WrappedKey) CreateChild(Guid childId, NodeKind kind)
    {
        RequireFolder();
        var child = Create(childId, kind);
        return (child, WrapChild(child));
    }

    /// <summary>
    /// Wraps <paramref name="child"/> under this folder (used on create, move, copy and re-key).
    /// A move is just this: re-wrap under the new parent. Nothing below the moved node changes.
    /// </summary>
    public byte[] WrapChild(NodeKey child)
    {
        ArgumentNullException.ThrowIfNull(child);
        RequireFolder();
        return KeyWrap.Wrap(Key, child.Key, PurposeFor(child.Kind), child.NodeId, child.Generation, NodeId);
    }

    /// <summary>Unwraps a child's key that was wrapped under this folder.</summary>
    /// <exception cref="KeyUnwrapException">Wrong parent, wrong child ID/kind/generation, or tampered data.</exception>
    public NodeKey UnwrapChild(Guid childId, NodeKind kind, byte generation, ReadOnlySpan<byte> wrappedKey)
    {
        RequireFolder();
        var key = KeyWrap.Unwrap(Key, wrappedKey, PurposeFor(kind), childId, generation, NodeId);
        return new NodeKey(childId, kind, generation, key);
    }

    /// <summary>
    /// A new random key for the same node, one generation later. The caller re-wraps it under its
    /// parent and re-wraps this node's direct children under it (encryption.md §6.3).
    /// </summary>
    public NodeKey Rekey()
    {
        if (Generation == byte.MaxValue)
        {
            throw new InvalidOperationException("Key generation exhausted.");
        }

        return new NodeKey(NodeId, Kind, (byte)(Generation + 1), SecretBytes.Random(32));
    }

    /// <summary>
    /// A copy of a file made inside DataSynx: a new node that shares this file's key material, so the
    /// copy de-duplicates against the original (encryption.md §3).
    /// </summary>
    public NodeKey CopyAs(Guid newNodeId)
    {
        if (Kind != NodeKind.File)
        {
            throw new InvalidOperationException("Only files are copied by sharing their key; folders get new keys.");
        }

        return new NodeKey(newNodeId, Kind, Generation, SecretBytes.CopyOf(Key.Span));
    }

    /// <summary>Keys for this folder's children's names.</summary>
    public FolderKeys DeriveFolderKeys()
    {
        RequireFolder();
        return new FolderKeys(Hkdf.DeriveKey(Key, [], KdfLabels.FolderName), Hkdf.DeriveKey(Key, [], KdfLabels.FolderNameIndex));
    }

    /// <summary>Keys for this file's content, chunk IDs, manifest and version MACs.</summary>
    public FileKeys DeriveFileKeys()
    {
        if (Kind != NodeKind.File)
        {
            throw new InvalidOperationException("Not a file key.");
        }

        return new FileKeys(
            Hkdf.DeriveKey(Key, [], KdfLabels.FileContent),
            Hkdf.DeriveKey(Key, [], KdfLabels.FileChunkId),
            Hkdf.DeriveKey(Key, [], KdfLabels.FileManifest),
            Hkdf.DeriveKey(Key, [], KdfLabels.FileVersionMac));
    }

    /// <inheritdoc />
    public void Dispose() => Key.Dispose();

    /// <summary>Never reveals key material.</summary>
    public override string ToString() => $"NodeKey({Kind} {NodeId}, gen {Generation})";

    private static WrapPurpose PurposeFor(NodeKind kind) => kind switch
    {
        NodeKind.Folder => WrapPurpose.FolderByParent,
        NodeKind.File => WrapPurpose.FileByParent,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private void RequireFolder()
    {
        if (Kind != NodeKind.Folder)
        {
            throw new InvalidOperationException("Only folders wrap child keys.");
        }
    }
}

/// <summary>Keys derived from a folder key, used for its children's names.</summary>
public sealed class FolderKeys(SecretBytes nameKey, SecretBytes nameIndexKey) : IDisposable
{
    /// <summary>Encrypts children's names (AES-256-GCM).</summary>
    public SecretBytes NameKey { get; } = nameKey;

    /// <summary>HMAC key for children's case-insensitive name index.</summary>
    public SecretBytes NameIndexKey { get; } = nameIndexKey;

    /// <summary>Encrypts a child's name (encryption.md §4.4). <paramref name="parentId"/> is this folder.</summary>
    public byte[] SealName(Guid childId, Guid parentId, string name) => EncryptedName.Seal(NameKey, childId, parentId, name);

    /// <summary>Decrypts a child's name.</summary>
    /// <exception cref="InvalidDataException">Wrong folder or child, or tampered.</exception>
    public string OpenName(Guid childId, Guid parentId, ReadOnlySpan<byte> sealedName) => EncryptedName.Open(NameKey, childId, parentId, sealedName);

    /// <summary>The case-insensitive name-index value for a child's name.</summary>
    public byte[] NameIndex(string name) => EncryptedName.Index(NameIndexKey, name);

    /// <inheritdoc />
    public void Dispose()
    {
        NameKey.Dispose();
        NameIndexKey.Dispose();
    }
}

/// <summary>Keys derived from a file key.</summary>
public sealed class FileKeys(SecretBytes contentKey, SecretBytes chunkIdKey, SecretBytes manifestKey, SecretBytes versionMacKey) : IDisposable
{
    /// <summary>Root for per-chunk keys.</summary>
    public SecretBytes ContentKey { get; } = contentKey;

    /// <summary>Keyed-BLAKE3 key for chunk IDs.</summary>
    public SecretBytes ChunkIdKey { get; } = chunkIdKey;

    /// <summary>Encrypts the file's manifest.</summary>
    public SecretBytes ManifestKey { get; } = manifestKey;

    /// <summary>MAC key for version integrity.</summary>
    public SecretBytes VersionMacKey { get; } = versionMacKey;

    /// <summary>Chunk ID = keyed BLAKE3 of the plaintext chunk (encryption.md §3).</summary>
    public Hash256 ComputeChunkId(ReadOnlySpan<byte> chunk) => Blake3Hashing.KeyedHash(ChunkIdKey.Span, chunk);

    /// <summary>Per-chunk key = HKDF(ContentKey, "dsx/chunk/v1" ‖ 0x00 ‖ chunkId).</summary>
    public SecretBytes DeriveChunkKey(Hash256 chunkId) => Hkdf.DeriveKey(ContentKey, [], KdfLabels.Chunk, chunkId.AsSpan());

    /// <summary>MACs and signs a new version of this file as <paramref name="author"/> (encryption.md §4.5).</summary>
    public VersionSeal SealVersion(Ed25519KeyPair author, VersionFields fields) => VersionIntegrity.Create(VersionMacKey, author, fields);

    /// <summary>Checks a version's MAC and author signature.</summary>
    /// <exception cref="InvalidDataException">Forged, spliced or wrongly attributed version.</exception>
    public void VerifyVersion(ReadOnlySpan<byte> authorPublicKey, VersionFields fields, VersionSeal seal) => VersionIntegrity.Verify(VersionMacKey, authorPublicKey, fields, seal);

    /// <inheritdoc />
    public void Dispose()
    {
        ContentKey.Dispose();
        ChunkIdKey.Dispose();
        ManifestKey.Dispose();
        VersionMacKey.Dispose();
    }
}

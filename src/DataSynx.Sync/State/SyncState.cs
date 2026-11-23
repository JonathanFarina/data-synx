namespace DataSynx.Sync.State;

/// <summary>What a node is.</summary>
public enum NodeKind
{
    /// <summary>A folder.</summary>
    Folder = 1,

    /// <summary>A file.</summary>
    File = 2,

    /// <summary>A shared folder mounted here (F-6.3).</summary>
    Mount = 3,
}

/// <summary>What's at a local path.</summary>
public enum LocalKind
{
    /// <summary>A folder.</summary>
    Folder = 1,

    /// <summary>A regular file.</summary>
    File = 2,

    /// <summary>Something sync leaves alone: a symlink, device or other special file (D-15).</summary>
    Unsupported = 4,
}

/// <summary>
/// A node as the server has it, as of the cursor (the Remote tree). Names are decrypted and NFC; the opaque fields a
/// commit needs (the wrapped key, encrypted name and name index) are kept as the server sent them.
/// </summary>
/// <param name="NodeId">The node.</param>
/// <param name="ParentId">Its parent (null for the root).</param>
/// <param name="Kind">Folder, file or mount.</param>
/// <param name="Name">The decrypted name (null for the root).</param>
/// <param name="Seq">The journal position of its latest change: the base for the next operation on it.</param>
/// <param name="KeyGeneration">Its key generation.</param>
/// <param name="Deleted">It's in trash.</param>
/// <param name="VersionId">Files: the current version.</param>
/// <param name="Size">Files: the current version's plaintext size.</param>
/// <param name="ContentHash">Files: the whole-file hash from the current version's manifest.</param>
/// <param name="ModifiedAt">Files: the modification time recorded with the current version (Unix ms).</param>
/// <param name="WrappedKey">The node key wrapped under its parent's key, as the server has it.</param>
/// <param name="EncName">The encrypted name, as the server has it.</param>
/// <param name="NameIndex">The name index, as the server has it.</param>
public sealed record RemoteNode(
    Guid NodeId,
    Guid? ParentId,
    NodeKind Kind,
    string? Name,
    long Seq,
    int KeyGeneration,
    bool Deleted,
    Guid? VersionId,
    long? Size,
    byte[]? ContentHash,
    long? ModifiedAt,
    byte[]? WrappedKey,
    byte[]? EncName,
    byte[]? NameIndex)
{
    /// <summary>Mounts: the share the mount shows (F-6.5).</summary>
    public Guid? MountShareId { get; init; }
}

/// <summary>A node as Local and Remote last agreed on it (the Synced tree: the merge base).</summary>
/// <param name="NodeId">The node.</param>
/// <param name="ParentId">Its parent.</param>
/// <param name="Kind">Folder, file or mount.</param>
/// <param name="Name">Its name then.</param>
/// <param name="VersionId">Files: the version both sides had.</param>
/// <param name="Size">Files: its size.</param>
/// <param name="ContentHash">Files: its whole-file hash.</param>
/// <param name="ModifiedAt">Files: the local modification time it had on disk (Unix ms).</param>
/// <param name="FileId">The local file identity it had (inode / NTFS file ID).</param>
public sealed record SyncedNode(Guid NodeId, Guid? ParentId, NodeKind Kind, string? Name, Guid? VersionId, long? Size, byte[]? ContentHash, long? ModifiedAt, byte[]? FileId);

/// <summary>What was last observed at a path under the sync root (the Local tree).</summary>
/// <param name="Path">Relative to the sync root, '/'-separated, NFC (the root itself is "").</param>
/// <param name="Kind">Folder, file or unsupported.</param>
/// <param name="FileId">Its file identity (inode / NTFS file ID), for move detection.</param>
/// <param name="Size">Files: size in bytes.</param>
/// <param name="ModifiedAt">Modification time (Unix ms).</param>
/// <param name="ContentHash">Files: the whole-file hash, once computed for this (size, mtime, file ID).</param>
/// <param name="NodeId">The remote node this is known to be, if any.</param>
/// <param name="Dirty">A watcher reported a change here that a scan hasn't confirmed yet.</param>
public sealed record LocalEntry(string Path, LocalKind Kind, byte[]? FileId, long? Size, long? ModifiedAt, byte[]? ContentHash, Guid? NodeId, bool Dirty = false)
{
    /// <summary>The parent's path ("" for top-level entries, null for the root).</summary>
    public string? ParentPath => Path.Length == 0 ? null : (Path.LastIndexOf('/') is var i and >= 0 ? Path[..i] : string.Empty);
}

/// <summary>The state database is damaged and must be rebuilt (by a full scan and a fresh snapshot).</summary>
public sealed class SyncStateCorruptException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Another agent is already using this state database.</summary>
public sealed class SyncStateLockedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A conflict sync resolved, as recorded for the UI.</summary>
/// <param name="Id">Its row.</param>
/// <param name="Kind">What clashed.</param>
/// <param name="Path">The local path it was at.</param>
/// <param name="CopyPath">Where the local version went.</param>
/// <param name="CopyNode">The node the local version is now.</param>
/// <param name="DetectedAt">When it was resolved.</param>
/// <param name="Seen">The user has seen it.</param>
public sealed record SyncConflict(long Id, Planning.ConflictKind Kind, string Path, string CopyPath, Guid CopyNode, DateTimeOffset DetectedAt, bool Seen);

/// <summary>Someone's identity keys as this device first saw them (pinned on first use, F-6.1).</summary>
/// <param name="AccountId">Their account.</param>
/// <param name="AgreementPublicKey">X25519 public key (node keys are sealed to it).</param>
/// <param name="SigningPublicKey">Ed25519 public key (their grants and versions are signed with it).</param>
/// <param name="Email">Their address when pinned.</param>
/// <param name="PinnedAt">When.</param>
/// <param name="Verified">The user compared safety numbers with them.</param>
public sealed record IdentityPin(Guid AccountId, byte[] AgreementPublicKey, byte[] SigningPublicKey, string Email, DateTimeOffset PinnedAt, bool Verified)
{
    /// <summary>The fingerprint of the pinned keys.</summary>
    public byte[] Fingerprint => Core.Formats.ShareGrant.IdentityFingerprint(AgreementPublicKey, SigningPublicKey);
}

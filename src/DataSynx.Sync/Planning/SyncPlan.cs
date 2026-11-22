using DataSynx.Sync.State;

namespace DataSynx.Sync.Planning;

/// <summary>An operation on the server's namespace (one <c>Commit</c> operation). At most one per node per plan.</summary>
/// <param name="Node">The node it acts on.</param>
public abstract record RemoteOp(Guid Node);

/// <summary>Creates a folder.</summary>
public sealed record CreateRemoteFolder(Guid Node, Guid Parent, string Name) : RemoteOp(Node);

/// <summary>
/// Creates a file whose first version is uploaded from <c>LocalPath</c>, which must still hold <c>ContentHash</c> (else
/// the upload is abandoned and the plan made again).
/// </summary>
public sealed record CreateRemoteFile(Guid Node, Guid Parent, string Name, string LocalPath, byte[] ContentHash) : RemoteOp(Node);

/// <summary>Uploads a new version of a file from <paramref name="LocalPath"/>.</summary>
public sealed record UpdateRemoteFile(Guid Node, long BaseSeq, string LocalPath, byte[] ContentHash) : RemoteOp(Node);

/// <summary>Moves and/or renames a node.</summary>
public sealed record MoveRemote(Guid Node, long BaseSeq, Guid Parent, string Name) : RemoteOp(Node);

/// <summary>Moves a node (and its subtree) to the server's trash.</summary>
public sealed record DeleteRemote(Guid Node, long BaseSeq) : RemoteOp(Node);

/// <summary>An operation on the sync root, in the order given. Each names what it expects to find, so a change the user
/// made since the plan was made is never overwritten: the operation is skipped and the next plan takes it into account.</summary>
public abstract record LocalOp;

/// <summary>
/// Moves or renames what's at <c>From</c> (expected to be <c>Expected</c>) to <c>To</c>; afterwards it's <c>Node</c> (a
/// conflicted copy gets a new one).
/// </summary>
public sealed record MoveLocal(string From, string To, LocalEntry Expected, Guid Node) : LocalOp;

/// <summary>Creates a folder for a node.</summary>
public sealed record MakeLocalFolder(string Path, Guid Node) : LocalOp;

/// <summary>
/// Downloads a file's current version to <paramref name="Path"/>, replacing <paramref name="Replaces"/> (the unchanged
/// local copy of an older version) if given; otherwise nothing may be there.
/// </summary>
public sealed record DownloadFile(string Path, Guid Node, Guid VersionId, byte[] ContentHash, LocalEntry? Replaces) : LocalOp;

/// <summary>Moves what's at <paramref name="Path"/> (expected to be <paramref name="Expected"/>) to the local trash.</summary>
public sealed record TrashLocal(string Path, LocalEntry Expected) : LocalOp;

/// <summary>What kind of conflict the planner resolved.</summary>
public enum ConflictKind
{
    /// <summary>Both sides changed a file's content differently: the local version became a conflicted copy.</summary>
    Content = 1,

    /// <summary>Two different nodes wanted the same name in a folder: the local one was renamed.</summary>
    Name = 2,
}

/// <summary>A conflict the plan resolves (sync-and-transfer.md §1.4), for the UI once its operations are done.</summary>
/// <param name="Kind">What clashed.</param>
/// <param name="Path">The local path it was at.</param>
/// <param name="CopyPath">Where the local version goes (the conflicted copy, or the new name).</param>
/// <param name="CopyNode">The node the local version is (a new one for a conflicted copy).</param>
public sealed record PlannedConflict(ConflictKind Kind, string Path, string CopyPath, Guid CopyNode);

/// <summary>Links a Local entry to the node it is (a move found by file identity, or a new node's ID chosen ahead of its creation).</summary>
public sealed record LocalLink(string Path, Guid Node);

/// <summary>What to do to bring Local and Remote together.</summary>
/// <param name="Links">Local entries to link to nodes first (state only).</param>
/// <param name="Agreed">Nodes on which Local and Remote already agree: the new merge base.</param>
/// <param name="Forgotten">Nodes gone from both sides: dropped from the merge base.</param>
/// <param name="Local">Local operations, in order.</param>
/// <param name="Remote">One commit's operations, in order.</param>
/// <param name="Pending">Local paths left alone this time (content not hashed yet, unconfirmed watcher hints, unsupported files, or an
/// operation that has to wait for another round).</param>
public sealed record SyncPlan(
    IReadOnlyList<LocalLink> Links,
    IReadOnlyList<SyncedNode> Agreed,
    IReadOnlyList<Guid> Forgotten,
    IReadOnlyList<LocalOp> Local,
    IReadOnlyList<RemoteOp> Remote,
    IReadOnlyList<string> Pending)
{
    /// <summary>Paths (as the server has them) of nodes this device can't hold, with whatever is inside: "can't sync on this device".</summary>
    public IReadOnlyList<string> Unmaterializable { get; init; } = [];

    /// <summary>Conflicts the plan resolves: recorded for the UI when their local move is done.</summary>
    public IReadOnlyList<PlannedConflict> Conflicts { get; init; } = [];

    /// <summary>Whether there's nothing to transfer or change on either side.</summary>
    public bool IsQuiet => Local.Count == 0 && Remote.Count == 0;
}

/// <summary>A consistent read of the three trees, with <c>RootId</c> the namespace root (the sync root's node).</summary>
public sealed record SyncSnapshot(Guid RootId, IReadOnlyCollection<RemoteNode> Remote, IReadOnlyCollection<SyncedNode> Synced, IReadOnlyCollection<LocalEntry> Local)
{
    /// <summary>Folders excluded from this device (selective sync).</summary>
    public IReadOnlySet<Guid> Excluded { get; init; } = new HashSet<Guid>();
}

/// <summary>Planner settings.</summary>
/// <param name="DeviceName">This device's name, for conflicted copies.</param>
/// <param name="Today">The date in conflicted copies' names.</param>
/// <param name="NewId">Makes node IDs for new nodes (UUIDv7 in the agent).</param>
public sealed record PlannerOptions(string DeviceName, DateOnly Today, Func<Guid> NewId)
{
    /// <summary>
    /// Whether a name can exist on this device's file system (<see cref="Local.NameRules.CanMaterialize"/> in the agent).
    /// Nodes whose names can't are left alone on both sides and listed in <see cref="SyncPlan.Unmaterializable"/>.
    /// </summary>
    public Func<string, bool> CanMaterialize { get; init; } = _ => true;
}

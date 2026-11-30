using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Sync.State;
using Google.Protobuf;
using ProtoKind = DataSynx.Protocol.Namespace.V1.NodeKind;
using StateKind = DataSynx.Sync.State.NodeKind;

namespace DataSynx.Sync.Remote;

/// <summary>What a fetch did.</summary>
/// <param name="Changes">Nodes received.</param>
/// <param name="Reset">The Remote tree was rebuilt from a fresh snapshot.</param>
/// <param name="Rewound">
/// The server no longer had this device's position (its database was restored from a backup, F-9.6): the merge base
/// entries it doesn't confirm were forgotten (<paramref name="BaseForgotten"/>), so local changes are sent again or kept
/// as conflicted copies instead of being taken for deletes or older edits made there (G2.1).
/// </param>
/// <param name="BaseForgotten">How many merge base entries were forgotten.</param>
public sealed record FetchResult(int Changes, bool Reset, bool Rewound = false, int BaseForgotten = 0);

/// <summary>
/// Keeps the state database's Remote tree in step with the server (sync-and-transfer.md §1.3): a paged snapshot the first
/// time (or when the server says the cursor is too old), then the change feed from the cursor. Every node is decoded on the
/// way in: its key unwrapped under its parent's (a tampered key fails), its name opened under the parent's NameKey (NFC),
/// and for files the current version's sealed root manifest opened for the whole-file hash and modification time, with
/// the manifest hash, the version MAC and the author's signature checked (another account's versions through
/// <see cref="Authors"/>). Anything that
/// fails authentication stops the fetch with an exception rather than being skipped.
/// </summary>
/// <remarks>
/// <para>
/// A deleted node takes its subtree with it (the server journals only the node), so the subtree is kept as tombstones
/// (<see cref="RemoteNode.Deleted"/>). A node coming back from trash brings its subtree back in the feed, each node at its
/// own position, parents first. A change under a parent the tree doesn't know means the two disagree, and the tree is
/// rebuilt from a snapshot.
/// </para>
/// <para>
/// Mounts (shares placed in this tree) are kept with their name and share, but no key: their contents are synced through
/// the share by a separate engine (F-6.5).
/// The state database is one connection; every use of it here holds <c>stateGate</c>.
/// </para>
/// </remarks>
public sealed class RemoteFetcher
{
    private readonly SyncStateDb _state;
    private readonly Lock _stateGate;
    private readonly INamespaceApi _api;
    private readonly RemoteKeyring _keyring;
    private readonly Guid _accountId;
    private readonly byte[] _identitySigningPublicKey;

    /// <summary>A fetcher writing into <paramref name="state"/> (guarded by <paramref name="stateGate"/>).</summary>
    /// <param name="state">The state database.</param>
    /// <param name="stateGate">Held for every use of <paramref name="state"/>.</param>
    /// <param name="api">The server.</param>
    /// <param name="keyring">The account's node keys.</param>
    /// <param name="accountId">This account, for checking the versions it wrote.</param>
    /// <param name="identitySigningPublicKey">This account's identity signing key, which signs the versions it writes.</param>
    public RemoteFetcher(SyncStateDb state, Lock stateGate, INamespaceApi api, RemoteKeyring keyring, Guid accountId, byte[] identitySigningPublicKey)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _stateGate = stateGate ?? throw new ArgumentNullException(nameof(stateGate));
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _keyring = keyring ?? throw new ArgumentNullException(nameof(keyring));
        _accountId = accountId;
        _identitySigningPublicKey = identitySigningPublicKey ?? throw new ArgumentNullException(nameof(identitySigningPublicKey));
    }

    /// <summary>Snapshot and change-feed page size.</summary>
    public uint PageSize { get; init; } = 1000;

    /// <summary>
    /// Checks versions by other accounts (F-6.5): each must be signed by an author who may have written it. Null: versions by
    /// any other account are refused.
    /// </summary>
    public Sharing.IVersionAuthors? Authors { get; init; }

    /// <summary>Brings the Remote tree up to the server's current position.</summary>
    public async Task<FetchResult> FetchAsync(CancellationToken cancellationToken = default)
    {
        string? cursor;
        lock (_stateGate)
        {
            cursor = _state.Cursor;
        }

        if (cursor is null)
        {
            return await SnapshotAsync(cancellationToken).ConfigureAwait(false);
        }

        var total = 0;
        while (true)
        {
            var page = await _api.ListChangesAsync(new ListChangesRequest { Cursor = cursor, Limit = PageSize }, cancellationToken).ConfigureAwait(false);
            if (page.ResetRequired || !await ApplyAsync(page.Changes, replace: false, page.Cursor, cancellationToken).ConfigureAwait(false))
            {
                var snapshot = await SnapshotAsync(cancellationToken).ConfigureAwait(false);
                return snapshot with
                {
                    Changes = snapshot.Changes + total,
                    Rewound = page.Rewound,
                    BaseForgotten = page.Rewound ? ForgetUnconfirmedBase() : 0,
                };
            }

            total += page.Changes.Count;
            cursor = page.Cursor;
            if (!page.HasMore)
            {
                return new FetchResult(total, false);
            }
        }
    }

    /// <summary>
    /// Records the nodes a commit returned (their new state), so the next plan sees them before the change feed brings them
    /// again. Returns false if they can't be placed (the tree must be fetched again).
    /// </summary>
    public Task<bool> ApplyCommittedAsync(IEnumerable<Node> nodes, CancellationToken cancellationToken = default) =>
        ApplyAsync(nodes, replace: false, cursor: null, cancellationToken);

    private async Task<FetchResult> SnapshotAsync(CancellationToken cancellationToken)
    {
        var nodes = new List<Node>();
        var token = string.Empty;
        string cursor;
        do
        {
            var page = await _api.GetSnapshotAsync(new GetSnapshotRequest { PageSize = PageSize, PageToken = token }, cancellationToken).ConfigureAwait(false);
            nodes.AddRange(page.Nodes);
            token = page.NextPageToken;
            cursor = page.Cursor;
        }
        while (token.Length > 0);

        await ApplyAsync(nodes, replace: true, cursor, cancellationToken).ConfigureAwait(false);
        return new FetchResult(nodes.Count, true);
    }

    /// <summary>Decodes and writes a batch. False: it can't be applied on top of the current tree (rebuild from a snapshot).</summary>
    private async Task<bool> ApplyAsync(IEnumerable<Node> batch, bool replace, string? cursor, CancellationToken cancellationToken)
    {
        // The latest state of each node in the batch, in journal order.
        var latest = new Dictionary<Guid, Node>();
        var order = new List<Guid>();
        foreach (var n in batch)
        {
            var id = IdOf(n.NodeId);
            if (latest.TryAdd(id, n))
            {
                order.Add(id);
            }
            else
            {
                latest[id] = n;
            }
        }

        var decoder = new Decoder(this, latest, replace, cancellationToken);
        try
        {
            foreach (var id in order)
            {
                if (latest[id].DeletedUnixSeconds == 0)
                {
                    await decoder.DecodeAsync(id).ConfigureAwait(false);
                    if (decoder.Broken)
                    {
                        return false;
                    }
                }
            }
        }
        finally
        {
            decoder.Dispose();
        }

        lock (_stateGate)
        {
            using var tx = _state.Begin();
            if (replace)
            {
                tx.ClearRemote();
            }

            foreach (var id in order)
            {
                var node = latest[id];
                if (!replace && node.DeletedUnixSeconds != 0)
                {
                    Tombstone(tx, id);
                    continue;
                }

                if (!decoder.Decoded.TryGetValue(id, out var decoded))
                {
                    continue; // a mount, or below one, or below something deleted in this batch
                }

                if (!replace && _state.GetRemote(id) is { } stored && stored.Seq > decoded.Seq)
                {
                    continue; // already newer (a commit's result got here first)
                }

                tx.UpsertRemote(decoded);
            }

            if (cursor is not null)
            {
                tx.SetCursor(cursor);
            }

            tx.Commit();
        }

        return true;
    }

    /// <summary>
    /// After a rewound server (F-9.6): forgets every merge base entry the fresh Remote tree doesn't match exactly (gone,
    /// deleted, moved, renamed, or another version). The base claimed the server had those states; it may not any more,
    /// so the planner must treat the local side as unconfirmed: a file only here is uploaded, one that differs from the
    /// server's becomes a conflicted copy, and nothing local is deleted or overwritten for matching a base the server lost.
    /// </summary>
    private int ForgetUnconfirmedBase()
    {
        lock (_stateGate)
        {
            using var tx = _state.Begin();
            var forgotten = 0;
            foreach (var synced in _state.AllSynced())
            {
                if (synced.ParentId is null)
                {
                    continue; // the root
                }

                if (_state.GetRemote(synced.NodeId) is not { Deleted: false } remote || remote.ParentId != synced.ParentId || remote.Kind != synced.Kind
                    || !string.Equals(remote.Name, synced.Name, StringComparison.Ordinal) || remote.VersionId != synced.VersionId)
                {
                    tx.DeleteSynced(synced.NodeId);
                    forgotten++;
                }
            }

            tx.Commit();
            return forgotten;
        }
    }

    /// <summary>Marks a node and everything below it deleted (they went to trash with it).</summary>
    private void Tombstone(SyncStateTransaction tx, Guid id)
    {
        if (_state.GetRemote(id) is not { } node)
        {
            return;
        }

        _keyring.Forget(id);
        if (!node.Deleted)
        {
            tx.UpsertRemote(node with { Deleted = true });
        }

        foreach (var child in _state.RemoteChildren(id))
        {
            Tombstone(tx, child.NodeId);
        }
    }

    private static Guid IdOf(ByteString b) => b.Length == 16 ? new Guid(b.Span, bigEndian: true) : throw new InvalidDataException("A node ID must be 16 bytes.");

    private static Guid? OptionalId(ByteString b) => b.Length == 0 ? null : IdOf(b);

    private static StateKind? KindOf(ProtoKind kind) => kind switch
    {
        ProtoKind.Folder => StateKind.Folder,
        ProtoKind.File => StateKind.File,
        _ => null,
    };

    /// <summary>One batch's decoding: parents before children, with the batch's own nodes visible as parents.</summary>
    private sealed class Decoder(RemoteFetcher owner, Dictionary<Guid, Node> latest, bool replace, CancellationToken cancellationToken) : IDisposable
    {
        private readonly Dictionary<Guid, FolderKeys> _folderKeys = [];
        private readonly HashSet<Guid> _visiting = [];

        public Dictionary<Guid, RemoteNode> Decoded { get; } = [];

        /// <summary>The batch refers to a parent that's nowhere to be found.</summary>
        public bool Broken { get; private set; }

        public void Dispose()
        {
            foreach (var k in _folderKeys.Values)
            {
                k.Dispose();
            }
        }

        /// <summary>The node as decoded in this batch or, outside a snapshot, as stored.</summary>
        private RemoteNode? Lookup(Guid id)
        {
            if (Decoded.TryGetValue(id, out var d))
            {
                return d;
            }

            if (latest.ContainsKey(id) || replace)
            {
                return null; // in this batch but not decodable (deleted, a mount), or not in the snapshot
            }

            lock (owner._stateGate)
            {
                return owner._state.GetRemote(id) is { Deleted: false } stored ? stored : null;
            }
        }

        /// <summary>When a version was made, at the latest: the server gives whole seconds, so the end of that second.</summary>
        private static DateTimeOffset MadeBy(Protocol.Namespace.V1.Version v) => DateTimeOffset.FromUnixTimeSeconds(v.CreatedUnixSeconds).AddTicks(TimeSpan.TicksPerSecond - 1);

        /// <summary>A node, then its ancestors as far up as this tree knows them.</summary>
        private List<Guid> PathOf(RemoteNode node)
        {
            var path = new List<Guid> { node.NodeId };
            for (var p = node.ParentId; p is { } id && path.Count < 10_000; p = Lookup(id)?.ParentId)
            {
                path.Add(id);
            }

            return path;
        }

        private RemoteNode? Stored(Guid id)
        {
            lock (owner._stateGate)
            {
                return owner._state.GetRemote(id);
            }
        }

        public async Task DecodeAsync(Guid id)
        {
            if (Decoded.ContainsKey(id) || !latest.TryGetValue(id, out var n) || n.DeletedUnixSeconds != 0 || !_visiting.Add(id))
            {
                return;
            }

            try
            {
                var isMount = n.Kind == Protocol.Namespace.V1.NodeKind.Mount;
                if (!isMount && KindOf(n.Kind) is not { } _)
                {
                    return; // a kind this client doesn't know
                }

                var kind = isMount ? StateKind.Mount : KindOf(n.Kind)!.Value;

                var parentId = OptionalId(n.ParentId);
                if (parentId is null)
                {
                    if (id == owner._keyring.RootId)
                    {
                        Decoded[id] = new RemoteNode(id, null, StateKind.Folder, null, (long)n.Seq, (int)n.KeyGeneration, false, null, null, null, null,
                            n.WrappedKey.ToByteArray(), null, null);
                    }

                    return; // the top of a tree that isn't this account's root
                }

                var p = parentId.Value;
                await DecodeAsync(p).ConfigureAwait(false);
                if (Lookup(p) is not { } parent)
                {
                    // Parent deleted or a mount in this batch: this node went with it. Parent unknown anywhere: the feed and the
                    // tree disagree.
                    Broken |= !replace && !latest.ContainsKey(p) && Stored(p) is null;
                    return;
                }

                if (parent.Kind == StateKind.Mount)
                {
                    return; // inside a share: synced through the share, not this tree
                }

                if (parent.Kind != StateKind.Folder)
                {
                    throw new InvalidDataException($"Node {id} is under {p}, which isn't a folder.");
                }

                var parentKey = owner._keyring.KeyOf(p, Lookup) ?? throw new InvalidDataException($"No key for folder {p}.");
                if (!_folderKeys.TryGetValue(p, out var folderKeys))
                {
                    folderKeys = parentKey.DeriveFolderKeys();
                    _folderKeys[p] = folderKeys;
                }

                var name = folderKeys.OpenName(id, p, n.EncName.Span); // NFC: sealing normalises and opening refuses anything else
                var partial = new RemoteNode(id, p, kind, name, (long)n.Seq, (int)n.KeyGeneration, false, null, null, null, null,
                    n.WrappedKey.ToByteArray(), n.EncName.ToByteArray(), n.NameIndex.ToByteArray());
                if (isMount)
                {
                    // A share placed here (F-6.5): its name is ours, its contents and key come through the share.
                    Decoded[id] = partial with { WrappedKey = null, MountShareId = n.MountShareId.Length == 16 ? IdOf(n.MountShareId) : throw new InvalidDataException($"Mount {id} names no share.") };
                    return;
                }

                Decoded[id] = partial; // visible to the keyring's lookup below
                var key = owner._keyring.KeyOf(id, Lookup) ?? throw new InvalidDataException($"No key for node {id}.");
                if (kind == StateKind.File)
                {
                    Decoded[id] = await WithContentAsync(partial, key, n.CurrentVersion).ConfigureAwait(false);
                }
            }
            finally
            {
                _visiting.Remove(id);
            }
        }

        private async Task<RemoteNode> WithContentAsync(RemoteNode node, NodeKey key, Protocol.Namespace.V1.Version? v)
        {
            if (v is null || v.VersionId.Length == 0)
            {
                throw new InvalidDataException($"File {node.NodeId} has no current version.");
            }

            var versionId = IdOf(v.VersionId);
            if (Stored(node.NodeId) is { ContentHash: { } hash, ModifiedAt: var modified } stored && stored.VersionId == versionId)
            {
                return node with { VersionId = versionId, Size = stored.Size, ContentHash = hash, ModifiedAt = modified }; // checked when it arrived
            }

            var sealedRoot = v.ManifestRoot.Length > 0
                ? v.ManifestRoot.ToByteArray()
                : (await owner._api.GetManifestAsync(new GetManifestRequest { VersionId = v.VersionId }, cancellationToken).ConfigureAwait(false)).ManifestRoot.ToByteArray();
            var manifestHash = VersionIntegrity.ManifestHash(sealedRoot);
            if (!manifestHash.AsSpan().SequenceEqual(v.ManifestHash.Span))
            {
                throw new InvalidDataException($"Version {versionId}'s manifest doesn't match its hash.");
            }

            using var fileKeys = key.DeriveFileKeys();
            var author = OptionalId(v.AuthorAccountId) ?? throw new InvalidDataException($"Version {versionId} names no author.");
            var signingKey = author == owner._accountId ? owner._identitySigningPublicKey
                : owner.Authors is { } authors
                    ? await authors.SigningKeyAsync(author, PathOf(node), MadeBy(v), cancellationToken).ConfigureAwait(false)
                    : null;
            if (signingKey is null)
            {
                throw new Sharing.UnauthorizedVersionException($"Version {versionId} of {node.Name} was written by an account that wasn't allowed to edit it.");
            }

            VersionIntegrity.Verify(fileKeys.VersionMacKey, signingKey,
                new VersionFields(node.NodeId, versionId, manifestHash, OptionalId(v.BaseVersionId), author),
                new VersionSeal(v.VersionMac.ToByteArray(), v.AuthorSig.ToByteArray()));

            var root = ManifestReader.OpenRoot(fileKeys.ManifestKey, node.NodeId, versionId, sealedRoot);
            if (root.FileSize != (long)v.SizeBytes)
            {
                throw new InvalidDataException($"Version {versionId}'s stated size doesn't match its manifest.");
            }

            return node with
            {
                VersionId = versionId,
                Size = root.FileSize,
                ContentHash = root.FileHash.AsSpan().ToArray(),
                ModifiedAt = root.Metadata.Modified.ToUnixTimeMilliseconds(),
            };
        }
    }
}

using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Sync.Local;
using DataSynx.Sync.Planning;
using DataSynx.Sync.Remote;
using DataSynx.Sync.State;
using DataSynx.Transfer.Upload;
using Google.Protobuf;
using Grpc.Core;
using StateKind = DataSynx.Sync.State.NodeKind;

namespace DataSynx.Agent.Engine;

/// <summary>What a commit run did.</summary>
/// <param name="Committed">Operations the server applied.</param>
/// <param name="Skipped">Operations left out: the file changed while uploading, or a parent wasn't available.</param>
/// <param name="Conflict">Why the server refused a commit (the run stops there; the next round re-plans), if it did.</param>
/// <param name="BytesUploaded">Encrypted bytes sent.</param>
public sealed record CommitRun(int Committed, int Skipped, ConflictReason? Conflict, long BytesUploaded);

/// <summary>
/// Turns the planner's remote operations into commits (sync-and-transfer.md §1.6). New nodes get fresh keys wrapped under
/// their parent; names are sealed and indexed under the parent's folder keys; moves re-wrap the key and re-seal the name
/// under the new parent; file content goes through the upload pipeline and the version is sealed (MAC with the file's key,
/// signature with the account identity key). A file whose content no longer has the hash the plan saw is left out (the
/// next round sees the new content). Operations are sent in plan order, at most 1,000 per commit, each commit with its own
/// idempotency key reused on retries, so a lost reply never applies twice. The server's reply is recorded in the Remote
/// tree and the merge base moved forward at once.
/// </summary>
public sealed class RemoteCommitter(
    SyncStateDb state, Lock stateGate, INamespaceApi api, RemoteKeyring keyring, RemoteFetcher fetcher, UploadPipeline uploads, AccountKeys account, string root)
{
    /// <summary>Operations per commit (the server's limit).</summary>
    public const int MaxOperations = 1000;

    /// <summary>How often a commit is retried after a transient failure (with the same idempotency key).</summary>
    public int Retries { get; init; } = 4;

    /// <summary>The first retry delay; each next one doubles.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Reports progress after each upload: (bytes uploaded so far in this run, files done).</summary>
    public Action<long, int>? Progress { get; init; }

    /// <summary>Told after each commit the server applied, with the operations it held (for the activity list).</summary>
    public Action<IReadOnlyList<RemoteOp>>? Committed { get; init; }

    /// <summary>Uploads and commits <paramref name="ops"/>.</summary>
    public async Task<CommitRun> CommitAsync(IReadOnlyList<RemoteOp> ops, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ops);
        int committed = 0, skipped = 0;
        long bytes = 0;
        for (var start = 0; start < ops.Count; start += MaxOperations)
        {
            var batch = ops.Skip(start).Take(MaxOperations).ToList();
            var created = new List<NodeKey>();
            var operations = new List<Operation>();
            var sent = new List<RemoteOp>();
            var files = 0;
            try
            {
                foreach (var op in batch)
                {
                    var (operation, uploaded) = await EncodeAsync(op, created, cancellationToken).ConfigureAwait(false);
                    bytes += uploaded;
                    if (operation is null)
                    {
                        skipped++;
                        continue;
                    }

                    operations.Add(operation);
                    sent.Add(op);
                    if (op is CreateRemoteFile or UpdateRemoteFile)
                    {
                        Progress?.Invoke(bytes, ++files);
                    }
                }

                if (operations.Count == 0)
                {
                    continue;
                }

                var request = new CommitRequest { Scope = new NamespaceScope(), IdempotencyKey = ByteString.CopyFrom(Guid.NewGuid().ToByteArray()) };
                request.Operations.AddRange(operations);
                var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.OutcomeCase != CommitResponse.OutcomeOneofCase.Committed)
                {
                    var reason = response.Conflicted?.Conflicts.FirstOrDefault()?.Reason ?? ConflictReason.Unspecified;
                    foreach (var key in created)
                    {
                        keyring.Forget(key.NodeId);
                    }

                    return new CommitRun(committed, skipped, reason, bytes);
                }

                committed += operations.Count;
                created.Clear(); // the keyring keeps them now
                Committed?.Invoke(sent);
                if (!await fetcher.ApplyCommittedAsync(response.Committed.Nodes, cancellationToken).ConfigureAwait(false))
                {
                    lock (stateGate)
                    {
                        using var tx = state.Begin();
                        tx.ClearCursor(); // the reply doesn't fit the tree: rebuild it on the next fetch
                        tx.Commit();
                    }
                }

                lock (stateGate)
                {
                    foreach (var node in response.Committed.Nodes)
                    {
                        MergeBase.Reconcile(state, keyring.RootId, new Guid(node.NodeId.Span, bigEndian: true));
                    }
                }
            }
            finally
            {
                foreach (var key in created)
                {
                    keyring.Forget(key.NodeId);
                }
            }
        }

        return new CommitRun(committed, skipped, null, bytes);
    }

    private async Task<CommitResponse> SendAsync(CommitRequest request, CancellationToken cancellationToken)
    {
        var delay = RetryDelay;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await api.CommitAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (RpcException e) when (attempt < Retries && e.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded or StatusCode.Internal or StatusCode.Aborted
                && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay *= 2;
            }
        }
    }

    private RemoteNode? Lookup(Guid id)
    {
        lock (stateGate)
        {
            return state.GetRemote(id) is { Deleted: false } r ? r : null;
        }
    }

    /// <summary>A folder's key: one created earlier in this commit, or from the tree.</summary>
    private NodeKey? FolderKey(Guid id, List<NodeKey> created) =>
        created.Find(k => k.NodeId == id && k.Kind == Keys.NodeKind.Folder) ?? (keyring.KeyOf(id, Lookup) is { Kind: Keys.NodeKind.Folder } k ? k : null);

    private async Task<(Operation? Operation, long Uploaded)> EncodeAsync(RemoteOp op, List<NodeKey> created, CancellationToken cancellationToken)
    {
        switch (op)
        {
            case CreateRemoteFolder f:
            {
                if (FolderKey(f.Parent, created) is not { } parent)
                {
                    return (null, 0);
                }

                var (child, wrapped) = parent.CreateChild(f.Node, Keys.NodeKind.Folder);
                created.Add(child);
                keyring.Add(child);
                var (name, index) = Seal(parent, f.Node, f.Parent, f.Name);
                return (new Operation { CreateFolder = new CreateFolder { NodeId = Id(f.Node), ParentId = Id(f.Parent), EncName = name, NameIndex = index, WrappedKey = B(wrapped) } }, 0);
            }

            case CreateRemoteFile f:
            {
                if (FolderKey(f.Parent, created) is not { } parent)
                {
                    return (null, 0);
                }

                var (child, wrapped) = parent.CreateChild(f.Node, Keys.NodeKind.File);
                var (version, uploaded) = await UploadAsync(f.LocalPath, f.ContentHash, child, null, cancellationToken).ConfigureAwait(false);
                if (version is null)
                {
                    child.Dispose();
                    return (null, uploaded);
                }

                created.Add(child);
                keyring.Add(child);
                var (name, index) = Seal(parent, f.Node, f.Parent, f.Name);
                return (new Operation
                {
                    CreateFile = new CreateFile { NodeId = Id(f.Node), ParentId = Id(f.Parent), EncName = name, NameIndex = index, WrappedKey = B(wrapped), NewVersion = version },
                }, uploaded);
            }

            case UpdateRemoteFile u:
            {
                if (Lookup(u.Node) is not { Kind: StateKind.File, VersionId: { } current } || keyring.KeyOf(u.Node, Lookup) is not { } key)
                {
                    return (null, 0);
                }

                var (version, uploaded) = await UploadAsync(u.LocalPath, u.ContentHash, key, current, cancellationToken, key.Generation).ConfigureAwait(false);
                return version is null ? (null, uploaded) : (new Operation { UpdateFile = new UpdateFile { NodeId = Id(u.Node), BaseSeq = (ulong)u.BaseSeq, NewVersion = version } }, uploaded);
            }

            case MoveRemote m:
            {
                if (FolderKey(m.Parent, created) is not { } parent || keyring.KeyOf(m.Node, Lookup) is not { } key)
                {
                    return (null, 0);
                }

                var (name, index) = Seal(parent, m.Node, m.Parent, m.Name);
                return (new Operation
                {
                    Move = new MoveNode { NodeId = Id(m.Node), BaseSeq = (ulong)m.BaseSeq, NewParentId = Id(m.Parent), EncName = name, NameIndex = index, WrappedKey = B(parent.WrapChild(key)) },
                }, 0);
            }

            case DeleteRemote d:
                return (new Operation { Delete = new DeleteNode { NodeId = Id(d.Node), BaseSeq = (ulong)d.BaseSeq } }, 0);

            default:
                throw new ArgumentOutOfRangeException(nameof(op), op, "Unknown remote operation.");
        }
    }

    /// <summary>
    /// Uploads a local file under <paramref name="key"/> as a new version. Null if the file is gone, unreadable, or no
    /// longer has <paramref name="expectedHash"/>.
    /// </summary>
    private async Task<(NewVersion? Version, long Uploaded)> UploadAsync(string path, byte[] expectedHash, NodeKey key, Guid? baseVersion, CancellationToken cancellationToken, uint keyGeneration = 0)
    {
        using var fileKeys = key.DeriveFileKeys();
        var os = LocalNames.ToOsPath(root, path);
        UploadedVersion uploaded;
        try
        {
            var stream = new FileStream(os, new FileStreamOptions
            {
                Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read | FileShare.Delete, Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            });
            await using (stream.ConfigureAwait(false))
            {
                var modified = File.GetLastWriteTimeUtc(os);
                uploaded = await uploads.UploadAsync(stream, fileKeys, key.NodeId, Guid.CreateVersion7(), new ManifestMetadata(new DateTimeOffset(modified, TimeSpan.Zero), 0),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, 0); // gone, locked or unreadable: the next scan sees what's there now
        }

        if (!uploaded.FileHash.AsSpan().SequenceEqual(expectedHash))
        {
            return (null, uploaded.BytesUploaded); // changed since it was hashed
        }

        return (uploaded.ToNewVersion(fileKeys, account.IdentitySigning, account.AccountId, key.NodeId, baseVersion, keyGeneration), uploaded.BytesUploaded);
    }

    private static (ByteString Name, ByteString Index) Seal(NodeKey parent, Guid child, Guid parentId, string name)
    {
        using var folder = parent.DeriveFolderKeys();
        return (B(folder.SealName(child, parentId, name)), B(folder.NameIndex(name)));
    }

    private static ByteString Id(Guid id) => ByteString.CopyFrom(id.ToByteArray(bigEndian: true));

    private static ByteString B(byte[] bytes) => ByteString.CopyFrom(bytes);
}

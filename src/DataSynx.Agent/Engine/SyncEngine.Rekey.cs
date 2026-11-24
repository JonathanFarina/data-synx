using DataSynx.Keys;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Sync.Local;
using DataSynx.Sync.State;
using Google.Protobuf;
using StateKind = DataSynx.Sync.State.NodeKind;

namespace DataSynx.Agent.Engine;

public sealed partial class SyncEngine
{
    /// <summary>
    /// Runs <paramref name="use"/> with the synced node at <paramref name="localPath"/> (relative to the sync root) and its
    /// key, between rounds: to share it (F-6.5). The key is the engine's; it's only valid during the call.
    /// </summary>
    /// <exception cref="InvalidOperationException">Nothing at that path has synced yet, or it's inside a share.</exception>
    public async Task<T> WithNodeAsync<T>(string localPath, Func<RemoteNode, NodeKey, Task<T>> use, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(localPath);
        ArgumentNullException.ThrowIfNull(use);
        var path = LocalNames.Normalize(localPath.Replace('\\', '/').Trim('/'));
        await _exclusive.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RemoteNode node;
            NodeKey key;
            lock (_gate)
            {
                if (InsideMount(path))
                {
                    throw new InvalidOperationException($"\"{path}\" is in a folder shared with you. Only its owner's side shares it.");
                }

                node = _state.GetLocal(path) is { NodeId: { } id } && _state.GetSynced(id) is not null && _state.GetRemote(id) is { Deleted: false, Kind: StateKind.Folder or StateKind.File } n
                    ? n
                    : throw new InvalidOperationException($"\"{path}\" isn't in the sync folder, or hasn't synced yet.");
                key = _keyring.KeyOf(node.NodeId, Live) ?? throw new InvalidOperationException($"\"{path}\" has no key on this device.");
            }

            return await use(node, key).ConfigureAwait(false);
        }
        finally
        {
            _exclusive.Release();
        }
    }

    /// <summary>
    /// Gives a folder a new key (encryption.md §6.3), after a share of it ended: one generation later, wrapped under its
    /// parent, with each direct child's key re-wrapped and name re-sealed under it. Files inside keep their keys, so nothing
    /// is uploaded again; what the former recipient never had, they can't read. Then <paramref name="afterwards"/> runs
    /// with the new key (to renew the folder's other shares) before the next round.
    /// </summary>
    /// <exception cref="InvalidOperationException">Not a folder in this tree, or it kept changing.</exception>
    public async Task<T> RekeyFolderAsync<T>(Guid folderId, Func<NodeKey, Task<T>> afterwards, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(afterwards);
        await _exclusive.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                await _fetcher.FetchAsync(cancellationToken).ConfigureAwait(false);
                using var next = NewKey(folderId, out var request);
                var response = await _api.CommitAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.OutcomeCase == CommitResponse.OutcomeOneofCase.Committed)
                {
                    if (!await _fetcher.ApplyCommittedAsync(response.Committed.Nodes, cancellationToken).ConfigureAwait(false))
                    {
                        lock (_gate)
                        {
                            using var tx = _state.Begin();
                            tx.ClearCursor();
                            tx.Commit();
                        }
                    }

                    Wake();
                    return await afterwards(next).ConfigureAwait(false);
                }

                if (attempt == 2)
                {
                    throw new InvalidOperationException("The folder kept changing while it was being re-keyed. Try again.");
                }
            }
        }
        finally
        {
            _exclusive.Release();
        }
    }

    /// <summary>The folder's next key and the commit that installs it.</summary>
    private NodeKey NewKey(Guid folderId, out CommitRequest request)
    {
        lock (_gate)
        {
            if (folderId == _rootId || _state.GetRemote(folderId) is not { Deleted: false, Kind: StateKind.Folder, ParentId: { } parentId } folder)
            {
                throw new InvalidOperationException("Only a folder inside this tree can be re-keyed.");
            }

            var current = _keyring.KeyOf(folderId, Live) ?? throw new InvalidOperationException("The folder has no key on this device.");
            var parent = _keyring.KeyOf(parentId, Live) ?? throw new InvalidOperationException("The folder's parent has no key on this device.");
            var next = current.Rekey();
            try
            {
                var op = new RekeyNode
                {
                    NodeId = Id(folderId),
                    BaseSeq = (ulong)folder.Seq,
                    NewGeneration = next.Generation,
                    WrappedKey = ByteString.CopyFrom(parent.WrapChild(next)),
                };
                using var names = next.DeriveFolderKeys();
                foreach (var child in _state.RemoteChildren(folderId).Where(c => !c.Deleted))
                {
                    var name = child.Name ?? throw new InvalidOperationException($"A child of the folder ({child.NodeId}) has no name on this device.");
                    var wrapped = child.Kind == StateKind.Mount ? ByteString.Empty
                        : ByteString.CopyFrom(next.WrapChild(_keyring.KeyOf(child.NodeId, Live) ?? throw new InvalidOperationException($"A child of the folder ({child.NodeId}) has no key on this device.")));
                    op.Children.Add(new RewrappedChild
                    {
                        NodeId = Id(child.NodeId),
                        WrappedKey = wrapped,
                        EncName = ByteString.CopyFrom(names.SealName(child.NodeId, folderId, name)),
                        NameIndex = ByteString.CopyFrom(names.NameIndex(name)),
                    });
                }

                request = new CommitRequest { Scope = new NamespaceScope(), IdempotencyKey = ByteString.CopyFrom(Guid.NewGuid().ToByteArray()) };
                request.Operations.Add(new Operation { Rekey = op });
                return next;
            }
            catch
            {
                next.Dispose();
                throw;
            }
        }
    }

    /// <summary>Whether a local path is a mount's folder or inside one (call holding the gate).</summary>
    private bool InsideMount(string path)
    {
        for (var at = path; at.Length > 0; at = at.LastIndexOf('/') is var i and >= 0 ? at[..i] : string.Empty)
        {
            if (_state.GetLocal(at) is { NodeId: { } id } && _state.GetRemote(id) is { Kind: StateKind.Mount })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Brings this device's copy of the server's tree up to date without syncing anything (between rounds).</summary>
    public async Task RefreshRemoteAsync(CancellationToken cancellationToken)
    {
        await _exclusive.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _fetcher.FetchAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _exclusive.Release();
        }
    }

    /// <summary>Where a node of this tree is in the sync folder, if it's here.</summary>
    public string? LocalPathOf(Guid nodeId)
    {
        lock (_gate)
        {
            return _state.LocalByNode(nodeId)?.Path;
        }
    }

    private RemoteNode? Live(Guid id) => _state.GetRemote(id) is { Deleted: false } r ? r : null;
}

using DataSynx.Protocol.Sharing.V1;
using DataSynx.Sync.Local;
using DataSynx.Sync.Planning;
using Google.Protobuf;
using StateKind = DataSynx.Sync.State.NodeKind;

namespace DataSynx.Agent.Engine;

/// <summary>Where an accepted share was placed.</summary>
/// <param name="MountId">The mount node.</param>
/// <param name="LocalPath">Its folder, relative to the sync root.</param>
public sealed record PlacedMount(Guid MountId, string LocalPath);

public sealed partial class SyncEngine
{
    /// <summary>The folder accepted shares go in by default (F-6.3, F-6.5).</summary>
    public const string SharedFolderName = "Shared with me";

    /// <summary>
    /// Places a share in this tree (F-6.5): in <paramref name="folder"/> under the root (created if missing; empty for the
    /// root itself), named <paramref name="name"/> or, if that's taken, with " (2)", " (3)"… added. The name is sealed under
    /// the folder's keys like any other, and <paramref name="accept"/> sends the accept with the new mount. Runs between
    /// rounds, then wakes the engine so the mount's folder appears.
    /// </summary>
    /// <exception cref="InvalidOperationException">The folder couldn't be created, or its name is taken by a file.</exception>
    public async Task<PlacedMount> PlaceMountAsync(Guid shareId, string folder, string name, Func<AcceptShareRequest, CancellationToken, Task> accept, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(accept);
        name = LocalNames.Normalize(name ?? throw new ArgumentNullException(nameof(name))).Trim();
        folder = LocalNames.Normalize(folder).Trim();
        if (name.Length == 0 || name.Contains('/', StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal) || name is "." or "..")
        {
            throw new ArgumentException("A share's folder name can't be empty or contain slashes.", nameof(name));
        }

        await _exclusive.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _fetcher.FetchAsync(cancellationToken).ConfigureAwait(false); // the tree as the server has it now
            var parentId = _rootId;
            var parentPath = string.Empty;
            if (folder.Length > 0)
            {
                parentPath = folder;
                var existing = Child(_rootId, folder);
                if (existing is { Kind: not StateKind.Folder })
                {
                    throw new InvalidOperationException($"\"{folder}\" is taken by something that isn't a folder.");
                }

                if (existing is null && Path.Exists(LocalNames.ToOsPath(_options.Root, folder)))
                {
                    Wake();
                    throw new InvalidOperationException($"\"{folder}\" hasn't synced yet. Try again in a moment.");
                }

                if (existing is null)
                {
                    var created = Guid.CreateVersion7();
                    var run = await _committer.CommitAsync([new CreateRemoteFolder(created, _rootId, folder)], cancellationToken).ConfigureAwait(false);
                    if (run.Committed != 1)
                    {
                        throw new InvalidOperationException($"Couldn't create \"{folder}\".");
                    }

                    parentId = created;
                }
                else
                {
                    parentId = existing.NodeId;
                }
            }

            var unique = name;
            for (var n = 2; Taken(parentId, parentPath, unique); n++)
            {
                unique = $"{name} ({n})";
            }

            var mountId = Guid.CreateVersion7();
            NodeKeyOrThrow(parentId, out var parentKey);
            using (var keys = parentKey.DeriveFolderKeys())
            {
                await accept(new AcceptShareRequest
                {
                    ShareId = Id(shareId),
                    MountNodeId = Id(mountId),
                    ParentId = Id(parentId),
                    EncName = ByteString.CopyFrom(keys.SealName(mountId, parentId, unique)),
                    NameIndex = ByteString.CopyFrom(keys.NameIndex(unique)),
                }, cancellationToken).ConfigureAwait(false);
            }

            Wake();
            return new PlacedMount(mountId, LocalNames.Child(parentPath, unique));
        }
        finally
        {
            _exclusive.Release();
        }
    }

    private Sync.State.RemoteNode? Child(Guid parentId, string name)
    {
        lock (_gate)
        {
            return _state.RemoteChildren(parentId).FirstOrDefault(c => !c.Deleted && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>A name in use on the server or on disk (a local item not uploaded yet keeps its name).</summary>
    private bool Taken(Guid parentId, string parentPath, string name) =>
        Child(parentId, name) is not null || Path.Exists(LocalNames.ToOsPath(_options.Root, LocalNames.Child(parentPath, name)));

    private void NodeKeyOrThrow(Guid folderId, out Keys.NodeKey key)
    {
        lock (_gate)
        {
            key = _keyring.KeyOf(folderId, id => _state.GetRemote(id) is { Deleted: false } r ? r : null)
                ?? throw new InvalidOperationException("The folder for shares isn't in this tree.");
        }
    }

    private static ByteString Id(Guid id) => ByteString.CopyFrom(id.ToByteArray(bigEndian: true));
}

using DataSynx.Keys;
using DataSynx.Sync.Remote;
using DataSynx.Sync.State;
using KeyKind = DataSynx.Keys.NodeKind;
using StateKind = DataSynx.Sync.State.NodeKind;

namespace DataSynx.Sync.Tests;

/// <summary>The node keys unwrapped from the root down (F-5.13).</summary>
public sealed class RemoteKeyringTests
{
    [Fact]
    public void Keys_unwrap_down_the_tree_survive_moves_and_follow_a_rekey()
    {
        using var root = NodeKey.Create(Guid.CreateVersion7(), KeyKind.Folder);
        var (folder, folderWrapped) = root.CreateChild(Guid.CreateVersion7(), KeyKind.Folder);
        var (file, fileWrapped) = folder.CreateChild(Guid.CreateVersion7(), KeyKind.File);
        using (folder)
        using (file)
        {
            var nodes = new Dictionary<Guid, RemoteNode>
            {
                [folder.NodeId] = Node(folder.NodeId, root.NodeId, StateKind.Folder, 0, folderWrapped),
                [file.NodeId] = Node(file.NodeId, folder.NodeId, StateKind.File, 0, fileWrapped),
            };
            using var keyring = new RemoteKeyring(root);
            Assert.Same(root, keyring.KeyOf(root.NodeId, nodes.GetValueOrDefault));
            var got = keyring.KeyOf(file.NodeId, nodes.GetValueOrDefault)!;
            using (var a = got.DeriveFileKeys())
            using (var b = file.DeriveFileKeys())
            {
                Assert.True(a.ContentKey.FixedTimeEquals(b.ContentKey.Span));
            }

            // Moved to the root: re-wrapped, same key.
            nodes[file.NodeId] = Node(file.NodeId, root.NodeId, StateKind.File, 0, root.WrapChild(file));
            Assert.Same(got, keyring.KeyOf(file.NodeId, nodes.GetValueOrDefault));

            // Re-keyed (a new generation): the new key, not the cached one.
            using var rekeyed = file.Rekey();
            nodes[file.NodeId] = Node(file.NodeId, root.NodeId, StateKind.File, rekeyed.Generation, root.WrapChild(rekeyed));
            var fresh = keyring.KeyOf(file.NodeId, nodes.GetValueOrDefault)!;
            Assert.Equal(1, fresh.Generation);
            using (var a = fresh.DeriveFileKeys())
            using (var b = rekeyed.DeriveFileKeys())
            {
                Assert.True(a.ContentKey.FixedTimeEquals(b.ContentKey.Span));
            }

            // Unknown nodes, unknown parents and mounts have no key here; a forgotten key is unwrapped again.
            Assert.Null(keyring.KeyOf(Guid.CreateVersion7(), nodes.GetValueOrDefault));
            var mount = Guid.CreateVersion7();
            nodes[mount] = Node(mount, root.NodeId, StateKind.Mount, 0, []);
            Assert.Null(keyring.KeyOf(mount, nodes.GetValueOrDefault));
            keyring.Forget(file.NodeId);
            Assert.Equal(1, keyring.KeyOf(file.NodeId, nodes.GetValueOrDefault)!.Generation);
        }
    }

    private static RemoteNode Node(Guid id, Guid parent, StateKind kind, int generation, byte[] wrapped) =>
        new(id, parent, kind, "n", 1, generation, false, null, null, null, null, wrapped, [], []);
}

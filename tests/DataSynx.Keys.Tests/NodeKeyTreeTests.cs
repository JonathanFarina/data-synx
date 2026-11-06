namespace DataSynx.Keys.Tests;

public sealed class NodeKeyTreeTests
{
    private static NodeKey Root() => NodeKey.Create(Guid.CreateVersion7(), NodeKind.Folder);

    [Fact]
    public void Child_keys_unwrap_only_in_their_exact_context()
    {
        using var root = Root();
        using var other = Root();
        var (child, wrapped) = root.CreateChild(Guid.CreateVersion7(), NodeKind.File);
        using (child)
        {
            using (var ok = root.UnwrapChild(child.NodeId, NodeKind.File, 0, wrapped))
            {
                Assert.True(ok.Key.FixedTimeEquals(child.Key.Span));
            }

            Assert.Throws<KeyUnwrapException>(() => other.UnwrapChild(child.NodeId, NodeKind.File, 0, wrapped));          // wrong parent
            Assert.Throws<KeyUnwrapException>(() => root.UnwrapChild(Guid.CreateVersion7(), NodeKind.File, 0, wrapped));  // re-attached to another node
            Assert.Throws<KeyUnwrapException>(() => root.UnwrapChild(child.NodeId, NodeKind.Folder, 0, wrapped));       // file presented as folder
            Assert.Throws<KeyUnwrapException>(() => root.UnwrapChild(child.NodeId, NodeKind.File, 1, wrapped));         // wrong generation
            var tampered = (byte[])wrapped.Clone();
            tampered[20] ^= 0x80;
            Assert.Throws<KeyUnwrapException>(() => root.UnwrapChild(child.NodeId, NodeKind.File, 0, tampered));
            Assert.Throws<KeyUnwrapException>(() => root.UnwrapChild(child.NodeId, NodeKind.File, 0, wrapped.AsSpan(0, 60)));
        }
    }

    [Fact]
    public void Moving_a_folder_rewraps_only_that_folder()
    {
        using var root = Root();
        var (a, wrappedA) = root.CreateChild(Guid.CreateVersion7(), NodeKind.Folder);
        var (b, _) = root.CreateChild(Guid.CreateVersion7(), NodeKind.Folder);
        using (a)
        using (b)
        {
            var (file, wrappedFile) = a.CreateChild(Guid.CreateVersion7(), NodeKind.File);
            using (file)
            {
                // Move A into B: one re-wrap (a few hundred bytes), whatever A contains.
                var movedA = b.WrapChild(a);
                using var reopenedA = b.UnwrapChild(a.NodeId, NodeKind.Folder, 0, movedA);
                using var reopenedFile = reopenedA.UnwrapChild(file.NodeId, NodeKind.File, 0, wrappedFile);
                Assert.True(reopenedFile.Key.FixedTimeEquals(file.Key.Span));
                Assert.NotEqual(wrappedA, movedA);
            }
        }
    }

    [Fact]
    public void Copying_a_file_shares_its_key_so_chunks_deduplicate()
    {
        using var root = Root();
        var (file, _) = root.CreateChild(Guid.CreateVersion7(), NodeKind.File);
        using (file)
        using (var copy = file.CopyAs(Guid.CreateVersion7()))
        using (var fk = file.DeriveFileKeys())
        using (var ck = copy.DeriveFileKeys())
        {
            var data = "same chunk content"u8;
            Assert.Equal(fk.ComputeChunkId(data), ck.ComputeChunkId(data));
            var wrappedCopy = root.WrapChild(copy);
            using var reopened = root.UnwrapChild(copy.NodeId, NodeKind.File, 0, wrappedCopy);
            Assert.True(reopened.Key.FixedTimeEquals(file.Key.Span));
        }
    }

    [Fact]
    public void Unrelated_files_get_unrelated_chunk_ids_and_keys()
    {
        using var root = Root();
        var (f1, _) = root.CreateChild(Guid.CreateVersion7(), NodeKind.File);
        var (f2, _) = root.CreateChild(Guid.CreateVersion7(), NodeKind.File);
        using (f1)
        using (f2)
        using (var k1 = f1.DeriveFileKeys())
        using (var k2 = f2.DeriveFileKeys())
        {
            var data = "identical bytes in two files"u8;
            var id1 = k1.ComputeChunkId(data);
            Assert.NotEqual(id1, k2.ComputeChunkId(data));
            using var c1 = k1.DeriveChunkKey(id1);
            using var c1Again = k1.DeriveChunkKey(id1);
            using var c1Other = k1.DeriveChunkKey(k1.ComputeChunkId("different"u8));
            Assert.True(c1.FixedTimeEquals(c1Again.Span));
            Assert.False(c1.FixedTimeEquals(c1Other.Span));
        }
    }

    [Fact]
    public void Rekeying_bumps_the_generation_and_old_keys_cannot_open_new_wrappings()
    {
        using var root = Root();
        var (folder, _) = root.CreateChild(Guid.CreateVersion7(), NodeKind.Folder);
        using (folder)
        {
            var (child, _) = folder.CreateChild(Guid.CreateVersion7(), NodeKind.File);
            using (child)
            using (var rekeyed = folder.Rekey())
            {
                Assert.Equal(1, rekeyed.Generation);
                Assert.False(rekeyed.Key.FixedTimeEquals(folder.Key.Span));
                var wrappedRekeyed = root.WrapChild(rekeyed);
                var childUnderNew = rekeyed.WrapChild(child);
                using var reopened = root.UnwrapChild(folder.NodeId, NodeKind.Folder, 1, wrappedRekeyed);
                using var reopenedChild = reopened.UnwrapChild(child.NodeId, NodeKind.File, 0, childUnderNew);
                Assert.True(reopenedChild.Key.FixedTimeEquals(child.Key.Span));
                Assert.Throws<KeyUnwrapException>(() => folder.UnwrapChild(child.NodeId, NodeKind.File, 0, childUnderNew));
                Assert.Throws<KeyUnwrapException>(() => root.UnwrapChild(folder.NodeId, NodeKind.Folder, 0, wrappedRekeyed));
            }
        }
    }

    [Fact]
    public void Kind_rules_are_enforced()
    {
        using var root = Root();
        var (file, _) = root.CreateChild(Guid.CreateVersion7(), NodeKind.File);
        using (file)
        {
            Assert.Throws<InvalidOperationException>(() => file.CreateChild(Guid.CreateVersion7(), NodeKind.File));
            Assert.Throws<InvalidOperationException>(() => file.DeriveFolderKeys());
            Assert.Throws<InvalidOperationException>(() => root.DeriveFileKeys());
            Assert.Throws<InvalidOperationException>(() => root.CopyAs(Guid.CreateVersion7()));
        }
    }

    [Fact]
    public void Folder_name_keys_are_distinct_purposes()
    {
        using var root = Root();
        using var keys = root.DeriveFolderKeys();
        Assert.False(keys.NameKey.FixedTimeEquals(keys.NameIndexKey.Span));
        Assert.DoesNotContain("0x", root.ToString(), StringComparison.Ordinal);
    }
}

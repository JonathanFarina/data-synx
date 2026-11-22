using System.Text;
using DataSynx.Core.Crypto;
using DataSynx.Data.Nodes;
using DataSynx.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static DataSynx.Testing.CommitBuilder;

namespace DataSynx.Data.Tests;

/// <summary>The commit protocol (F-4.3) on real PostgreSQL.</summary>
public sealed class CommitTests : IAsyncLifetime
{
    private readonly Ed25519KeyPair _author = Ed25519KeyPair.Generate();
    private readonly DateTimeOffset _now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    private PostgresTestDatabase _db = null!;
    private Guid _account;
    private Guid _device = Guid.CreateVersion7();
    private Guid _root;
    private Guid _seedVersion; // an existing version whose (empty) chunk set new versions can reuse
    private CommitBuilder _b = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NpgsqlDataSource Db => _db.DataSource;

    public async ValueTask InitializeAsync()
    {
        _db = await PostgresTestDatabase.CreateAsync();
        await new MigrationRunner(Db, NullLogger<MigrationRunner>.Instance).MigrateAsync(Ct);
        _account = await TestAccounts.InsertAsync(Db, new() { ["identity_ed25519_pub"] = _author.PublicKey });
        _root = await TestNamespace.RootAsync(Db, _account);
        _seedVersion = (await TestNamespace.AddFileAsync(Db, _account, _root)).Version;
        _b = new CommitBuilder(_account, _author);
    }

    public async ValueTask DisposeAsync()
    {
        _author.Dispose();
        await _db.DisposeAsync();
    }

    private static byte[] Serialize(CommitOutcome o) => Encoding.UTF8.GetBytes(FormattableString.Invariant($"seq={o.Seq};nodes={o.Nodes.Count}"));

    private async Task<CommitOutcome> Commit(params CommitOp[] ops) => await CommitWithKey(SecureRandom.GetBytes(16), ops);

    private async Task<CommitOutcome> CommitWithKey(byte[] key, params CommitOp[] ops)
    {
        var (outcome, replay) = await NamespaceCommitter.CommitAsync(Db, _account, _device, key, SecureRandom.GetBytes(32), ops, Serialize, _now, Ct);
        Assert.Null(replay);
        return outcome!;
    }

    private async Task<long> Head() => (await NamespaceReader.HeadAsync(Db, _account, Ct))!.Seq;

    private async Task<NodeRecord> Node(Guid id)
    {
        await using var c = await Db.OpenConnectionAsync(Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        return Assert.Single(await NamespaceReader.NodesAsync(c, tx, _account, [id], Ct));
    }

    private static CommitConflict Conflicted(CommitOutcome o, int index, CommitConflictReason reason)
    {
        Assert.False(o.Committed);
        Assert.Equal((index, reason), (o.Conflict!.OperationIndex, o.Conflict.Reason));
        return o.Conflict;
    }

    private async Task<(Guid Node, Guid Version, long Seq)> NewFile(Guid parent, byte[]? index = null)
    {
        var id = Guid.CreateVersion7();
        var v = _b.Version(id, _seedVersion);
        var o = await Commit(new CreateFileOp(id, Place(parent, index), v));
        Assert.True(o.Committed);
        return (id, v.VersionId, o.Seq);
    }

    private async Task<(Guid Node, long Seq)> NewFolder(Guid parent, byte[]? index = null)
    {
        var id = Guid.CreateVersion7();
        var o = await Commit(new CreateFolderOp(id, Place(parent, index)));
        Assert.True(o.Committed);
        return (id, o.Seq);
    }

    [Fact]
    public async Task A_commit_applies_all_its_operations_atomically_each_at_the_next_position()
    {
        var folder = Guid.CreateVersion7();
        var file = Guid.CreateVersion7();
        var version = _b.Version(file, _seedVersion, size: 4096);
        var head = await Head();

        var o = await Commit(new CreateFolderOp(folder, Place(_root)), new CreateFileOp(file, Place(folder), version));

        Assert.True(o.Committed);
        Assert.Equal(head + 2, o.Seq);
        Assert.Equal([folder, file], o.Nodes.Select(n => n.NodeId));
        Assert.Equal([head + 1, head + 2], o.Nodes.Select(n => n.Seq));
        var f = o.Nodes[1];
        Assert.Equal((folder, (short)2, version.VersionId, 4096L), (f.ParentId!.Value, f.Kind, f.CurrentVersion!.VersionId, f.CurrentVersion.SizeBytes));
        Assert.Equal((_device, _account), (f.CurrentVersion.DeviceId!.Value, f.CurrentVersion.AuthorAccountId));

        // The journal says what happened, at which position, from which device.
        await using var cmd = Db.CreateCommand("SELECT op, node_id, version_id, device_id FROM journal WHERE account_id = @a AND seq > @s ORDER BY seq");
        cmd.Parameters.AddWithValue("a", _account);
        cmd.Parameters.AddWithValue("s", head);
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct));
        Assert.Equal(((short)JournalOp.Create, folder, true, _device), (r.GetInt16(0), r.GetGuid(1), r.IsDBNull(2), r.GetGuid(3)));
        Assert.True(await r.ReadAsync(Ct));
        Assert.Equal(((short)JournalOp.Create, file, version.VersionId), (r.GetInt16(0), r.GetGuid(1), r.GetGuid(2)));
        Assert.False(await r.ReadAsync(Ct));

        // And the change feed shows both.
        var changes = await NamespaceReader.ChangesAsync(Db, _account, head, 10, Ct);
        Assert.Equal([folder, file], changes.Nodes.Select(n => n.NodeId));
    }

    [Fact]
    public async Task One_conflicting_operation_means_nothing_is_applied()
    {
        var taken = Index();
        var (existing, _) = await NewFolder(_root, taken);
        var head = await Head();
        var first = Guid.CreateVersion7();

        var o = await Commit(new CreateFolderOp(first, Place(_root)), new CreateFolderOp(Guid.CreateVersion7(), Place(_root, taken)));

        var c = Conflicted(o, 1, CommitConflictReason.NameTaken);
        Assert.Equal(existing, c.Current!.NodeId); // the sibling that has the name
        Assert.Equal(head, await Head());          // positions given back
        await using var cmd = Db.CreateCommand("SELECT count(*) FROM nodes WHERE account_id = @a AND node_id = @n");
        cmd.Parameters.AddWithValue("a", _account);
        cmd.Parameters.AddWithValue("n", first);
        Assert.Equal(0L, await cmd.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task Operations_derived_from_an_old_state_conflict_with_the_current_one()
    {
        var (file, version, seq) = await NewFile(_root);
        await Commit(new MoveOp(file, seq, Place(_root))); // someone renames it first
        var now = await Node(file);

        Assert.Equal(now.Seq, Conflicted(await Commit(new UpdateFileOp(file, seq, _b.Version(file, _seedVersion, baseVersion: version))), 0, CommitConflictReason.Changed).Current!.Seq);
        Conflicted(await Commit(new MoveOp(file, seq, Place(_root))), 0, CommitConflictReason.Changed);
        Conflicted(await Commit(new DeleteOp(file, seq)), 0, CommitConflictReason.Changed);

        // A new version must build on the current one, under the current key generation.
        Conflicted(await Commit(new UpdateFileOp(file, now.Seq, _b.Version(file, _seedVersion, baseVersion: Guid.CreateVersion7()))), 0, CommitConflictReason.Changed);
        Conflicted(await Commit(new UpdateFileOp(file, now.Seq, _b.Version(file, _seedVersion, baseVersion: version, keyGeneration: 1))), 0, CommitConflictReason.Changed);

        // From the current state it works, and the superseded version leaves history after the tier's retention.
        var next = _b.Version(file, _seedVersion, baseVersion: version);
        var ok = await Commit(new UpdateFileOp(file, now.Seq, next));
        Assert.True(ok.Committed);
        Assert.Equal(next.VersionId, ok.Nodes[0].CurrentVersion!.VersionId);
        await using var cmd = Db.CreateCommand("SELECT expires_at FROM versions WHERE account_id = @a AND version_id = @v");
        cmd.Parameters.AddWithValue("a", _account);
        cmd.Parameters.AddWithValue("v", version);
        await using (var r = await cmd.ExecuteReaderAsync(Ct))
        {
            Assert.True(await r.ReadAsync(Ct));
            Assert.Equal(_now.AddDays(30), r.GetFieldValue<DateTimeOffset>(0));
        }

        // Operations on nodes that don't exist, or aren't files, are refused as missing.
        Conflicted(await Commit(new UpdateFileOp(Guid.CreateVersion7(), 0, _b.Version(file, _seedVersion))), 0, CommitConflictReason.NodeMissing);
        var (folder, folderSeq) = await NewFolder(_root);
        Conflicted(await Commit(new UpdateFileOp(folder, folderSeq, _b.Version(folder, _seedVersion))), 0, CommitConflictReason.NodeMissing);
    }

    [Fact]
    public async Task Names_are_unique_per_folder_case_insensitively_by_index()
    {
        var index = Index();
        var (a, aSeq) = await NewFolder(_root, index);
        Conflicted(await Commit(new CreateFolderOp(Guid.CreateVersion7(), Place(_root, index))), 0, CommitConflictReason.NameTaken);
        var (b, bSeq) = await NewFolder(_root);
        Conflicted(await Commit(new MoveOp(b, bSeq, Place(_root, index))), 0, CommitConflictReason.NameTaken);

        // The same name elsewhere is fine, renaming a node to its own name is fine, and trash frees a name.
        await NewFolder(a, index);
        Assert.True((await Commit(new MoveOp(a, aSeq, Place(_root, index)))).Committed);
        var aNow = await Node(a);
        Assert.True((await Commit(new DeleteOp(a, aNow.Seq))).Committed);
        Assert.True((await Commit(new MoveOp(b, bSeq, Place(_root, index)))).Committed);

        // Two creations with one name in a single commit: the second conflicts.
        var twice = Index();
        Conflicted(await Commit(new CreateFolderOp(Guid.CreateVersion7(), Place(_root, twice)), new CreateFolderOp(Guid.CreateVersion7(), Place(_root, twice))), 1, CommitConflictReason.NameTaken);
    }

    [Fact]
    public async Task Moves_rewrap_the_key_and_can_never_create_a_cycle()
    {
        var (outer, outerSeq) = await NewFolder(_root);
        var (inner, _) = await NewFolder(outer);
        var (deep, _) = await NewFolder(inner);
        var (file, _, fileSeq) = await NewFile(outer);

        var place = Place(inner);
        var moved = await Commit(new MoveOp(file, fileSeq, place));
        Assert.True(moved.Committed);
        var f = moved.Nodes[0];
        Assert.Equal(inner, f.ParentId);
        Assert.Equal(place.EncName, f.EncName);
        Assert.Equal(place.NameIndex, f.NameIndex);
        Assert.Equal(place.WrappedKey, f.WrappedKey);

        Conflicted(await Commit(new MoveOp(outer, outerSeq, Place(deep))), 0, CommitConflictReason.Cycle);
        Conflicted(await Commit(new MoveOp(outer, outerSeq, Place(outer))), 0, CommitConflictReason.Cycle);
        Conflicted(await Commit(new MoveOp(outer, outerSeq, Place(file))), 0, CommitConflictReason.ParentMissing); // not a folder
        Conflicted(await Commit(new MoveOp(outer, outerSeq, Place(Guid.CreateVersion7()))), 0, CommitConflictReason.ParentMissing);
        Conflicted(await Commit(new MoveOp(Guid.CreateVersion7(), 0, Place(_root))), 0, CommitConflictReason.NodeMissing);
        await Assert.ThrowsAsync<CommitRefusedException>(() => Commit(new MoveOp(_root, 0, Place(outer))));

        // Moving a folder down a sibling branch is fine.
        var (side, _) = await NewFolder(_root);
        Assert.True((await Commit(new MoveOp(outer, outerSeq, Place(side)))).Committed);
    }

    [Fact]
    public async Task Trash_takes_the_subtree_and_undelete_brings_it_back()
    {
        var index = Index();
        var (folder, folderSeq) = await NewFolder(_root, index);
        var (child, _) = await NewFolder(folder);
        var (file, _, _) = await NewFile(child);

        var deleted = await Commit(new DeleteOp(folder, folderSeq));
        Assert.True(deleted.Committed);
        Assert.NotNull(deleted.Nodes[0].DeletedAt);
        Assert.NotNull((await Node(file)).DeletedAt);
        Assert.Equal(_root, Assert.Single((await NamespaceReader.SnapshotAsync(Db, _account, null, 100, Ct)).Nodes, n => n.Kind == 1).NodeId);

        // Things in trash can't be changed, moved into, or restored except from the top.
        Conflicted(await Commit(new CreateFolderOp(Guid.CreateVersion7(), Place(child))), 0, CommitConflictReason.ParentMissing);
        Conflicted(await Commit(new DeleteOp(folder, deleted.Seq)), 0, CommitConflictReason.NodeMissing);
        Conflicted(await Commit(new UndeleteOp(child, (await Node(child)).Seq, null)), 0, CommitConflictReason.NodeMissing);
        Conflicted(await Commit(new UndeleteOp(folder, folderSeq, null)), 0, CommitConflictReason.Changed);

        // Its name was taken meanwhile: restoring in place conflicts; restoring under a new name works.
        var (squatter, _) = await NewFolder(_root, index);
        Assert.Equal(squatter, Conflicted(await Commit(new UndeleteOp(folder, deleted.Seq, null)), 0, CommitConflictReason.NameTaken).Current!.NodeId);
        var beforeUndelete = (await NamespaceReader.HeadAsync(Db, _account, Ct))!.Seq;
        var back = await Commit(new UndeleteOp(folder, deleted.Seq, Place(_root)));
        Assert.True(back.Committed);
        Assert.Null(back.Nodes[0].DeletedAt);
        Assert.Null((await Node(file)).DeletedAt);

        // The change feed brings the whole subtree back, parents first, each at its own position.
        var feed = await NamespaceReader.ChangesAsync(Db, _account, beforeUndelete, 10, Ct);
        Assert.Equal([folder, child, file], feed.Nodes.Select(n => n.NodeId));
        Assert.Equal(feed.Nodes.Count, feed.Nodes.Select(n => n.Seq).Distinct().Count());
        Assert.Equal(back.Seq, feed.Nodes.Max(n => n.Seq));

        // Something trashed on its own inside a folder stays in trash when the folder is restored.
        var (lone, loneSeq) = await NewFolder(folder);
        await Commit(new DeleteOp(lone, loneSeq));
        var folderNow = await Node(folder);
        await Commit(new DeleteOp(folder, folderNow.Seq));
        await Commit(new UndeleteOp(folder, (await Node(folder)).Seq, null));
        Assert.NotNull((await Node(lone)).DeletedAt);
        Assert.Null((await Node(child)).DeletedAt);

        // Restoring into a parent that's in trash isn't possible.
        var parentNow = await Node(folder);
        await Commit(new DeleteOp(folder, parentNow.Seq));
        Conflicted(await Commit(new UndeleteOp(lone, (await Node(lone)).Seq, null)), 0, CommitConflictReason.ParentMissing);
        await Assert.ThrowsAsync<CommitRefusedException>(() => Commit(new DeleteOp(_root, 0)));
    }

    [Fact]
    public async Task Versions_must_verify_and_reuse_only_chunks_that_match_what_they_declare()
    {
        var id = Guid.CreateVersion7();
        var good = _b.Version(id, _seedVersion);

        await Assert.ThrowsAsync<CommitRefusedException>(() => Commit(new CreateFileOp(id, Place(_root), good with { ManifestHash = new byte[32] })));
        await Assert.ThrowsAsync<CommitRefusedException>(() => Commit(new CreateFileOp(id, Place(_root), good with { AuthorSig = new byte[64] })));
        var lying = await Assert.ThrowsAsync<CommitRefusedException>(() => Commit(new CreateFileOp(id, Place(_root), _b.Version(id, _seedVersion, signedHash: SecureRandom.GetBytes(32)))));
        Assert.Contains("manifest_hash", lying.Message, StringComparison.Ordinal); // signed, but not the root's hash
        await Assert.ThrowsAsync<CommitRefusedException>(() => Commit(new CreateFileOp(Guid.CreateVersion7(), Place(_root), good))); // signed for another node
        await Assert.ThrowsAsync<CommitRefusedException>(() => Commit(new CreateFileOp(id, Place(_root), good with { BaseVersionId = Guid.CreateVersion7() })));

        // Signed by someone else's key.
        using var stranger = Ed25519KeyPair.Generate();
        await Assert.ThrowsAsync<CommitRefusedException>(() => Commit(new CreateFileOp(id, Place(_root), new CommitBuilder(_account, stranger).Version(id, _seedVersion))));

        // Chunk sources that don't match, or don't exist yet.
        Conflicted(await Commit(new CreateFileOp(id, Place(_root), good with { ChunkCount = 1 })), 0, CommitConflictReason.UploadIncomplete);
        Conflicted(await Commit(new CreateFileOp(id, Place(_root), good with { ChunkSetDigest = new byte[32] })), 0, CommitConflictReason.UploadIncomplete);
        Conflicted(await Commit(new CreateFileOp(id, Place(_root), _b.Version(id, Guid.CreateVersion7()))), 0, CommitConflictReason.UploadIncomplete);
        Conflicted(await Commit(new CreateFileOp(id, Place(_root), good with { ManifestPages = 2 })), 0, CommitConflictReason.UploadIncomplete);
        Conflicted(await Commit(new CreateFileOp(id, Place(_root), good with { UploadId = Guid.CreateVersion7(), FromVersionId = null })), 0, CommitConflictReason.UploadIncomplete);

        Assert.True((await Commit(new CreateFileOp(id, Place(_root), good))).Committed);

        // IDs are never reused.
        Conflicted(await Commit(new CreateFileOp(id, Place(_root), _b.Version(id, _seedVersion))), 0, CommitConflictReason.AlreadyExists);
        var other = Guid.CreateVersion7();
        Conflicted(await Commit(new CreateFileOp(other, Place(_root), _b.Version(other, _seedVersion, versionId: good.VersionId))), 0, CommitConflictReason.AlreadyExists);
        Conflicted(await Commit(new CreateFolderOp(id, Place(_root))), 0, CommitConflictReason.AlreadyExists);
    }

    [Fact]
    public async Task A_restore_or_copy_references_exactly_the_source_versions_chunks()
    {
        // A version with three chunks (as F-4.4 will record them), then a copy that reuses them.
        var (file, version, _) = await NewFile(_root);
        byte[][] chunks = [SecureRandom.GetBytes(32), SecureRandom.GetBytes(32), SecureRandom.GetBytes(32)];
        await TestNamespace.StoreChunksAsync(Db, _account, version, chunks);

        var copy = Guid.CreateVersion7();
        Conflicted(await Commit(new CreateFileOp(copy, Place(_root), _b.Version(copy, version))), 0, CommitConflictReason.UploadIncomplete); // declares no chunks
        var v = _b.Version(copy, version, chunkCount: 3, digest: NamespaceCommitter.ChunkSetDigest(Enumerable.Reverse(chunks)));
        Assert.True((await Commit(new CreateFileOp(copy, Place(_root), v))).Committed);
        await using var read = Db.CreateCommand("SELECT chunk_id FROM version_chunks WHERE account_id = @a AND version_id = @v ORDER BY chunk_id");
        read.Parameters.AddWithValue("a", _account);
        read.Parameters.AddWithValue("v", v.VersionId);
        var got = new List<byte[]>();
        await using (var r = await read.ExecuteReaderAsync(Ct))
        {
            while (await r.ReadAsync(Ct))
            {
                got.Add((byte[])r[0]);
            }
        }

        Assert.Equal(chunks.Select(Convert.ToHexString).Order(StringComparer.Ordinal), got.Select(Convert.ToHexString));

        // The digest is order- and duplicate-independent, and the empty set's is BLAKE3("").
        Assert.Equal(NamespaceCommitter.ChunkSetDigest(chunks), NamespaceCommitter.ChunkSetDigest([chunks[2], chunks[0], chunks[1], chunks[0]]));
        Assert.Equal(Blake3Hashing.Hash([]).AsSpan().ToArray(), EmptySetDigest);
        Assert.Equal(file, (await Node(file)).NodeId);
    }

    [Fact]
    public async Task A_version_whose_chunks_were_collected_meanwhile_is_not_committed()
    {
        // GC (F-4.7) deletes unreferenced chunks concurrently with commits. A commit that finds one of its chunks gone
        // when it takes the references applies nothing.
        var (_, version, _) = await NewFile(_root);
        byte[][] chunks = [SecureRandom.GetBytes(32), SecureRandom.GetBytes(32)];
        await TestNamespace.StoreChunksAsync(Db, _account, version, chunks);
        await using (var gc = Db.CreateCommand("DELETE FROM chunks WHERE account_id = @a AND chunk_id = @c"))
        {
            gc.Parameters.AddWithValue("a", _account);
            gc.Parameters.AddWithValue("c", chunks[1]);
            await gc.ExecuteNonQueryAsync(Ct);
        }

        var head = await Head();
        var copy = Guid.CreateVersion7();
        var v = _b.Version(copy, version, chunkCount: 2, digest: NamespaceCommitter.ChunkSetDigest(chunks));
        Conflicted(await Commit(new CreateFileOp(copy, Place(_root), v)), 0, CommitConflictReason.UploadIncomplete);
        Assert.Equal(head, await Head());
        await using var refs = Db.CreateCommand("SELECT refcount FROM chunks WHERE account_id = @a AND chunk_id = @c");
        refs.Parameters.AddWithValue("a", _account);
        refs.Parameters.AddWithValue("c", chunks[0]);
        Assert.Equal(1, await refs.ExecuteScalarAsync(Ct)); // unchanged: the attempt rolled back
    }

    [Fact]
    public async Task Rekeying_replaces_the_key_and_rewraps_every_live_child()
    {
        var (folder, folderSeq) = await NewFolder(_root);
        var (a, _) = await NewFolder(folder);
        var (b, _, _) = await NewFile(folder);
        var (gone, goneSeq) = await NewFolder(folder);
        await Commit(new DeleteOp(gone, goneSeq)); // in trash: not re-wrapped
        var key = Key();
        RewrappedChild Child(Guid id) => new(id, Key(), Name(), Index());

        Conflicted(await Commit(new RekeyOp(folder, folderSeq, 1, key, [Child(a)])), 0, CommitConflictReason.Changed);                        // b missing
        Conflicted(await Commit(new RekeyOp(folder, folderSeq, 1, key, [Child(a), Child(b), Child(gone)])), 0, CommitConflictReason.Changed);  // gone included
        await Assert.ThrowsAsync<CommitRefusedException>(() => Commit(new RekeyOp(folder, folderSeq, 2, key, [Child(a), Child(b)])));          // skips a generation
        await Assert.ThrowsAsync<CommitRefusedException>(() => Commit(new RekeyOp(folder, folderSeq, 1, key, [Child(a), Child(b) with { WrappedKey = [] }])));
        await Assert.ThrowsAsync<CommitRefusedException>(() => Commit(new RekeyOp(_root, 0, 1, key, [])));

        var (ca, cb) = (Child(a), Child(b));
        var head = await Head();
        var o = await Commit(new RekeyOp(folder, folderSeq, 1, key, [ca, cb]));
        Assert.True(o.Committed);
        Assert.Equal([folder, a, b], o.Nodes.Select(n => n.NodeId));
        Assert.Equal([head + 1, head + 2, head + 3], o.Nodes.Select(n => n.Seq));
        Assert.Equal(key, o.Nodes[0].WrappedKey);
        Assert.Equal(1, o.Nodes[0].KeyGeneration);
        Assert.Equal(ca.WrappedKey, o.Nodes[1].WrappedKey);
        Assert.Equal(ca.EncName, o.Nodes[1].EncName);
        Assert.Equal(ca.NameIndex, o.Nodes[1].NameIndex);
        Assert.Equal(cb.WrappedKey, o.Nodes[2].WrappedKey);
        Assert.All(o.Nodes, n => Assert.Null(n.DeletedAt));
        Assert.NotNull((await Node(gone)).DeletedAt);

        // Siblings may swap names in a re-key; two children given one name is refused.
        var swap = await Commit(new RekeyOp(folder, o.Seq - 2, 2, Key(), [ca with { NameIndex = cb.NameIndex }, cb with { NameIndex = ca.NameIndex }]));
        Assert.True(swap.Committed);
        var dup = Index();
        await Assert.ThrowsAsync<CommitRefusedException>(() => Commit(new RekeyOp(folder, swap.Seq - 2, 3, Key(), [ca with { NameIndex = dup }, cb with { NameIndex = dup }])));
    }

    [Fact]
    public async Task Retrying_with_the_same_idempotency_key_returns_the_original_reply_once()
    {
        var key = SecureRandom.GetBytes(16);
        var hash = SecureRandom.GetBytes(32);
        var op = new CreateFolderOp(Guid.CreateVersion7(), Place(_root));
        var (first, _) = await NamespaceCommitter.CommitAsync(Db, _account, _device, key, hash, [op], Serialize, _now, Ct);
        Assert.True(first!.Committed);
        var head = await Head();

        var (again, replay) = await NamespaceCommitter.CommitAsync(Db, _account, _device, key, hash, [op], Serialize, _now, Ct);
        Assert.Null(again);
        Assert.Equal(Serialize(first), replay);
        Assert.Equal(head, await Head());

        await Assert.ThrowsAsync<CommitRefusedException>(() => NamespaceCommitter.CommitAsync(Db, _account, _device, key, SecureRandom.GetBytes(32), [op], Serialize, _now, Ct));

        // Keys are per account.
        var other = await TestAccounts.InsertAsync(Db);
        var otherRoot = await TestNamespace.RootAsync(Db, other);
        var (elsewhere, _) = await NamespaceCommitter.CommitAsync(Db, other, _device, key, hash, [new CreateFolderOp(Guid.CreateVersion7(), Place(otherRoot))], Serialize, _now, Ct);
        Assert.True(elsewhere!.Committed);

        // A conflict isn't kept: once the cause is gone, the same retry applies.
        var taken = Index();
        var (blocker, blockerSeq) = await NewFolder(_root, taken);
        var conflictKey = SecureRandom.GetBytes(16);
        var conflictOp = new CreateFolderOp(Guid.CreateVersion7(), Place(_root, taken));
        Conflicted(await CommitWithKey(conflictKey, conflictOp), 0, CommitConflictReason.NameTaken);
        await Commit(new DeleteOp(blocker, blockerSeq));
        Assert.True((await CommitWithKey(conflictKey, conflictOp)).Committed);
    }

    [Fact]
    public async Task Fifty_concurrent_commits_race_safely()
    {
        // Fifty devices create the same name in one folder at once: exactly one wins, the rest see the name taken.
        var index = Index();
        var creates = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => Commit(new CreateFolderOp(Guid.CreateVersion7(), Place(_root, index))), Ct)));
        Assert.Single(creates, o => o.Committed);
        Assert.All(creates.Where(o => !o.Committed), o => Assert.Equal(CommitConflictReason.NameTaken, o.Conflict!.Reason));

        // Fifty devices update the same file from the same base: exactly one wins, the rest conflict as changed.
        var (file, version, seq) = await NewFile(_root);
        var updates = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => Commit(new UpdateFileOp(file, seq, _b.Version(file, _seedVersion, baseVersion: version))), Ct)));
        var winner = Assert.Single(updates, o => o.Committed);
        Assert.All(updates.Where(o => !o.Committed), o => Assert.Equal((CommitConflictReason.Changed, winner.Seq), (o.Conflict!.Reason, o.Conflict.Current!.Seq)));

        // Fifty retries of one request at once apply it once and all get the same reply.
        var key = SecureRandom.GetBytes(16);
        var hash = SecureRandom.GetBytes(32);
        var op = new CreateFolderOp(Guid.CreateVersion7(), Place(_root));
        var retries = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => NamespaceCommitter.CommitAsync(Db, _account, _device, key, hash, [op], Serialize, _now, Ct), Ct)));
        var applied = Assert.Single(retries, r => r.Outcome is not null);
        Assert.All(retries.Where(r => r.Outcome is null), r => Assert.Equal(Serialize(applied.Outcome!), r.Replay));

        // Fifty unrelated commits all apply, and the journal stays gap-free throughout.
        var many = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => Commit(new CreateFolderOp(Guid.CreateVersion7(), Place(_root))), Ct)));
        Assert.All(many, o => Assert.True(o.Committed));
        var head = await Head();
        await using var cmd = Db.CreateCommand("SELECT count(*), min(seq), max(seq) FROM journal WHERE account_id = @a");
        cmd.Parameters.AddWithValue("a", _account);
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        await r.ReadAsync(Ct);
        Assert.Equal((head, 1L, head), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
    }
}

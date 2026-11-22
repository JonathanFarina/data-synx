using System.Text;
using DataSynx.Core.Crypto;
using DataSynx.Data.Nodes;
using DataSynx.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static DataSynx.Testing.CommitBuilder;

namespace DataSynx.Data.Tests;

/// <summary>Version history, trash, purging and the retention sweep (F-4.6) on real PostgreSQL.</summary>
public sealed class HistoryTests : IAsyncLifetime
{
    private readonly Ed25519KeyPair _author = Ed25519KeyPair.Generate();
    private DateTimeOffset _now = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
    private PostgresTestDatabase _db = null!;
    private Guid _account;
    private Guid _root;
    private readonly Guid _device = Guid.CreateVersion7();
    private CommitBuilder _b = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NpgsqlDataSource Db => _db.DataSource;

    public async ValueTask InitializeAsync()
    {
        _db = await PostgresTestDatabase.CreateAsync();
        await new MigrationRunner(Db, NullLogger<MigrationRunner>.Instance).MigrateAsync(Ct);
        _account = await TestAccounts.InsertAsync(Db, new() { ["identity_ed25519_pub"] = _author.PublicKey });
        _root = await TestNamespace.RootAsync(Db, _account);
        _b = new CommitBuilder(_account, _author);
        await Exec("INSERT INTO stores (id, provider, display_name, settings) VALUES ('history-test', 4, 'History test', '{}')");
    }

    public async ValueTask DisposeAsync()
    {
        _author.Dispose();
        await _db.DisposeAsync();
    }

    // ---- Helpers ----

    private async Task Exec(string sql, params (string Name, object Value)[] args)
    {
        await using var cmd = Db.CreateCommand(sql);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync(Ct);
    }

    private async Task<T> Scalar<T>(string sql, params (string Name, object Value)[] args)
    {
        await using var cmd = Db.CreateCommand(sql);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return (T)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    private async Task<CommitOutcome> Commit(params CommitOp[] ops)
    {
        var (outcome, _) = await NamespaceCommitter.CommitAsync(Db, _account, _device, SecureRandom.GetBytes(16), SecureRandom.GetBytes(32), ops, o => Encoding.UTF8.GetBytes("x"), _now, Ct);
        return outcome!;
    }

    private async Task<CommitOutcome> Committed(params CommitOp[] ops)
    {
        var o = await Commit(ops);
        Assert.True(o.Committed, o.Conflict?.Reason.ToString());
        return o;
    }

    private async Task<NodeRecord> Node(Guid id)
    {
        await using var c = await Db.OpenConnectionAsync(Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        return Assert.Single(await NamespaceReader.NodesAsync(c, tx, _account, [id], Ct));
    }

    /// <summary>A stored version whose chunk set is <paramref name="chunks"/> (stored chunks, referenced once by it).</summary>
    private async Task<(Guid Version, long Count, byte[] Digest)> Source(params byte[][] chunks)
    {
        var pack = Guid.CreateVersion7();
        await Exec(
            "INSERT INTO packs (account_id, pack_id, upload_id, store_id, object_key, size_bytes, checksum_sha256, checksum_md5, state, index_hash, confirmed_at) VALUES (@a, @p, @p, 'history-test', 'k', 100, @s, @m, 2, @s, now())",
            ("a", _account), ("p", pack), ("s", new byte[32]), ("m", new byte[16]));
        var (_, version) = await TestNamespace.AddFileAsync(Db, _account, _root);
        var digest = NamespaceCommitter.ChunkSetDigest(chunks);
        foreach (var (chunk, i) in chunks.Select((c, i) => (c, i)))
        {
            await Exec(
                "INSERT INTO chunks (account_id, chunk_id, pack_id, \"offset\", length, refcount) VALUES (@a, @c, @p, @o, 10, 0) ON CONFLICT DO NOTHING",
                ("a", _account), ("c", chunk), ("p", pack), ("o", (long)i * 10));
            await Exec("INSERT INTO version_chunks (account_id, version_id, chunk_id) VALUES (@a, @v, @c)", ("a", _account), ("v", version), ("c", chunk));
            await Exec("UPDATE chunks SET refcount = refcount + 1 WHERE account_id = @a AND chunk_id = @c", ("a", _account), ("c", chunk));
        }

        await Exec("UPDATE versions SET chunk_count = @n, chunk_set_digest = @d WHERE account_id = @a AND version_id = @v", ("n", (long)chunks.Length), ("d", digest), ("a", _account), ("v", version));
        return (version, chunks.Length, digest);
    }

    private NewVersionSpec From((Guid Version, long Count, byte[] Digest) source, Guid node, Guid? baseVersion = null) =>
        _b.Version(node, source.Version, baseVersion, chunkCount: source.Count, digest: source.Digest);

    private async Task<int> Refs(byte[] chunk) => await Scalar<int>("SELECT refcount FROM chunks WHERE account_id = @a AND chunk_id = @c", ("a", _account), ("c", chunk));

    private async Task<long> VersionCount(Guid node) => await Scalar<long>("SELECT count(*) FROM versions WHERE account_id = @a AND node_id = @n", ("a", _account), ("n", node));

    private async Task<(Guid Node, Guid Version)> NewFile(Guid parent, (Guid, long, byte[]) source)
    {
        var id = Guid.CreateVersion7();
        var v = From(source, id);
        await Committed(new CreateFileOp(id, Place(parent), v));
        return (id, v.VersionId);
    }

    private async Task<Guid> NewFolder(Guid parent)
    {
        var id = Guid.CreateVersion7();
        await Committed(new CreateFolderOp(id, Place(parent)));
        return id;
    }

    private async Task Delete(Guid node) => await Committed(new DeleteOp(node, (await Node(node)).Seq));

    private async Task<Guid> Update(Guid node, (Guid, long, byte[]) source)
    {
        var n = await Node(node);
        var v = From(source, node, n.CurrentVersion!.VersionId);
        await Committed(new UpdateFileOp(node, n.Seq, v));
        return v.VersionId;
    }

    private async Task<List<Guid>> AllTrash()
    {
        var all = new List<Guid>();
        (DateTimeOffset, Guid)? after = null;
        do
        {
            var page = await NamespaceHistory.TrashAsync(Db, _account, 2, after, Ct);
            all.AddRange(page.Nodes.Select(n => n.NodeId));
            after = page.Next;
        }
        while (after is not null);
        return all;
    }

    // ---- Versions ----

    [Fact]
    public async Task A_files_versions_are_listed_newest_first_in_pages_with_superseded_ones_expiring_after_the_retention_period()
    {
        var source = await Source(SecureRandom.GetBytes(32));
        var (file, first) = await NewFile(_root, source);
        var created = new List<Guid> { first };
        for (var i = 0; i < 4; i++)
        {
            _now = _now.AddMinutes(1);
            created.Add(await Update(file, source));
        }

        var seen = new List<VersionRecord>();
        (DateTimeOffset, Guid)? after = null;
        var pages = 0;
        do
        {
            var page = (await NamespaceHistory.VersionsAsync(Db, _account, file, 2, after, Ct))!;
            Assert.InRange(page.Versions.Count, 1, 2);
            seen.AddRange(page.Versions);
            after = page.Next;
            pages++;
        }
        while (after is not null);

        Assert.Equal(3, pages);
        Assert.Equal(Enumerable.Reverse(created), seen.Select(v => v.VersionId));
        Assert.Null(seen[0].ExpiresAt); // the current version never expires
        var start = new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
        for (var i = 1; i < seen.Count; i++)
        {
            // Superseded at the next update: 30 days (the default tier's retention) from then.
            Assert.Equal(start.AddMinutes(5 - i).AddDays(30), seen[i].ExpiresAt);
        }

        // Folders have no versions; nodes that don't exist (or are another account's) aren't found.
        Assert.Empty((await NamespaceHistory.VersionsAsync(Db, _account, _root, 10, null, Ct))!.Versions);
        Assert.Null(await NamespaceHistory.VersionsAsync(Db, _account, Guid.CreateVersion7(), 10, null, Ct));
        var other = await TestAccounts.InsertAsync(Db);
        Assert.Null(await NamespaceHistory.VersionsAsync(Db, other, file, 10, null, Ct));
    }

    [Fact]
    public async Task An_older_version_is_restored_by_committing_a_new_version_with_its_chunks()
    {
        var c1 = SecureRandom.GetBytes(32);
        var c2 = SecureRandom.GetBytes(32);
        var (file, first) = await NewFile(_root, await Source(c1));
        _now = _now.AddMinutes(1);
        await Update(file, await Source(c2));
        Assert.Equal(2, await Refs(c1)); // its source version and the file's first version

        // Restoring: a new version from the first one's chunk set (count and digest must match).
        var old = (await NamespaceHistory.VersionsAsync(Db, _account, file, 10, null, Ct))!.Versions.Single(v => v.VersionId == first);
        var n = await Node(file);
        var restored = _b.Version(file, first, n.CurrentVersion!.VersionId, chunkCount: 1, digest: NamespaceCommitter.ChunkSetDigest([c1]));
        _now = _now.AddMinutes(1);
        await Committed(new UpdateFileOp(file, n.Seq, restored));
        Assert.Equal(restored.VersionId, (await Node(file)).CurrentVersion!.VersionId);
        Assert.Equal(3, await Refs(c1));
        Assert.NotNull(old.ExpiresAt);
    }

    // ---- Trash ----

    [Fact]
    public async Task Trash_lists_top_level_deletions_newest_first_in_pages()
    {
        var folder = await NewFolder(_root);
        var inner = await NewFolder(folder);
        var a = await NewFolder(_root);
        var b = await NewFolder(_root);
        var restoredLater = await NewFolder(_root);

        await Delete(a);
        _now = _now.AddMinutes(1);
        await Delete(folder); // takes inner with it: only the folder is listed
        _now = _now.AddMinutes(1);
        await Delete(restoredLater);
        _now = _now.AddMinutes(1);
        await Delete(b);
        await Committed(new UndeleteOp(restoredLater, (await Node(restoredLater)).Seq, null));

        Assert.Equal([b, folder, a], await AllTrash());
        var first = await NamespaceHistory.TrashAsync(Db, _account, 10, null, Ct);
        Assert.All(first.Nodes, n => Assert.NotNull(n.DeletedAt));
        Assert.Null(first.Next);
        Assert.DoesNotContain(inner, first.Nodes.Select(n => n.NodeId));
        Assert.Empty((await NamespaceHistory.TrashAsync(Db, await TestAccounts.InsertAsync(Db), 10, null, Ct)).Nodes);
    }

    [Fact]
    public async Task Purging_removes_the_subtrees_versions_and_references_and_leaves_tombstones_in_the_change_feed()
    {
        var shared = SecureRandom.GetBytes(32);
        var own = SecureRandom.GetBytes(32);
        var source = await Source(shared, own);
        var folder = await NewFolder(_root);
        var (inside, _) = await NewFile(folder, source);
        _now = _now.AddMinutes(1);
        await Update(inside, source);
        var (keeper, _) = await NewFile(_root, await Source(shared));
        Assert.Equal((5, 3), (await Refs(shared), await Refs(own))); // both sources, two versions of `inside`, keeper (shared only)

        await Delete(folder);
        var head = (await NamespaceReader.HeadAsync(Db, _account, Ct))!.Seq;
        _now = _now.AddMinutes(5);
        var seq = await NamespaceHistory.PurgeAsync(Db, _account, null, [folder], _now, Ct);

        Assert.Equal(head + 1, seq);
        Assert.Equal(0, await VersionCount(inside));
        Assert.Equal((3, 1), (await Refs(shared), await Refs(own)));
        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM version_chunks vc JOIN versions v USING (account_id, version_id) WHERE v.account_id = @a AND v.node_id = @n", ("a", _account), ("n", inside)));
        Assert.Equal(2L, await Scalar<long>("SELECT count(*) FROM nodes WHERE account_id = @a AND purged_at = @t", ("a", _account), ("t", _now)));
        Assert.Equal(keeper, (await Node(keeper)).NodeId);
        Assert.Equal(1, await VersionCount(keeper));

        // The journal records it; the change feed shows the folder still deleted, the file without a version.
        Assert.Equal((short)JournalOp.Purge, await Scalar<short>("SELECT op FROM journal WHERE account_id = @a AND seq = @s", ("a", _account), ("s", seq)));
        var changes = await NamespaceReader.ChangesAsync(Db, _account, head, 10, Ct);
        var f = Assert.Single(changes.Nodes);
        Assert.Equal((folder, seq), (f.NodeId, f.Seq));
        Assert.NotNull(f.DeletedAt);
        var file = await Node(inside);
        Assert.Null(file.CurrentVersion);
        Assert.NotNull(file.DeletedAt);

        // Gone from trash, and can't be restored or purged again.
        Assert.Empty(await AllTrash());
        var undelete = await Commit(new UndeleteOp(folder, seq, null));
        Assert.Equal(CommitConflictReason.NodeMissing, undelete.Conflict!.Reason);
        await Assert.ThrowsAsync<PurgeRefusedException>(() => NamespaceHistory.PurgeAsync(Db, _account, null, [folder], _now, Ct));
    }

    [Fact]
    public async Task Only_nodes_at_the_top_of_something_in_trash_can_be_purged_and_a_refusal_purges_nothing()
    {
        var source = await Source(SecureRandom.GetBytes(32));
        var folder = await NewFolder(_root);
        var (inside, _) = await NewFile(folder, source);
        var (live, _) = await NewFile(_root, source);
        var (trashed, _) = await NewFile(_root, source);
        await Delete(folder);
        _now = _now.AddMinutes(1);
        await Delete(trashed);
        var head = (await NamespaceReader.HeadAsync(Db, _account, Ct))!.Seq;

        foreach (var bad in new[] { live, inside, _root, Guid.CreateVersion7() })
        {
            await Assert.ThrowsAsync<PurgeRefusedException>(() => NamespaceHistory.PurgeAsync(Db, _account, null, [trashed, bad], _now, Ct));
        }

        // Another account's trash is out of reach.
        var stranger = await TestAccounts.InsertAsync(Db);
        await Assert.ThrowsAsync<PurgeRefusedException>(() => NamespaceHistory.PurgeAsync(Db, stranger, null, [trashed], _now, Ct));

        Assert.Equal(head, (await NamespaceReader.HeadAsync(Db, _account, Ct))!.Seq);
        Assert.Equal(1, await VersionCount(trashed));
        Assert.Equal([trashed, folder], await AllTrash());

        // Duplicates count once; several at a time each get a position.
        var seq = await NamespaceHistory.PurgeAsync(Db, _account, null, [trashed, folder, trashed], _now, Ct);
        Assert.Equal(head + 2, seq);
        Assert.Empty(await AllTrash());
    }

    // ---- Retention sweep ----

    [Fact]
    public async Task The_sweep_removes_expired_versions_and_old_trash_by_each_accounts_tier()
    {
        var chunk = SecureRandom.GetBytes(32);
        var source = await Source(chunk);
        var (file, _) = await NewFile(_root, source);
        _now = _now.AddDays(1);
        var second = await Update(file, source); // superseded the first on day 1: it expires on day 31
        _now = _now.AddDays(10);
        var third = await Update(file, source);  // day 11: the second expires on day 41
        var (oldTrash, _) = await NewFile(_root, source);
        var (newTrash, _) = await NewFile(_root, source);
        await Delete(oldTrash);                  // day 11: due on day 41
        _now = _now.AddDays(25);
        await Delete(newTrash);                  // day 36
        Assert.Equal(6, await Refs(chunk));

        // Day 31: the first version expires exactly then, not a moment before. Nothing in trash is 30 days old yet.
        var expiry = _now.AddDays(-5);
        Assert.Equal((0, 0), await NamespaceHistory.SweepAsync(Db, expiry.AddTicks(-10), 100, Ct));
        Assert.Equal((1, 0), await NamespaceHistory.SweepAsync(Db, expiry, 100, Ct));
        Assert.Equal((0, 0), await NamespaceHistory.SweepAsync(Db, _now.AddDays(1), 100, Ct));
        Assert.Equal([third, second], (await NamespaceHistory.VersionsAsync(Db, _account, file, 10, null, Ct))!.Versions.Select(v => v.VersionId));
        Assert.Equal(5, await Refs(chunk));

        // Day 42: the second version and the older trash item.
        Assert.Equal((1, 1), await NamespaceHistory.SweepAsync(Db, _now.AddDays(6), 100, Ct));
        Assert.Equal([third], (await NamespaceHistory.VersionsAsync(Db, _account, file, 10, null, Ct))!.Versions.Select(v => v.VersionId));
        Assert.Equal([newTrash], await AllTrash());
        Assert.Equal(3, await Refs(chunk));

        // A tier with 7-day retention: the remaining trash item goes once it's 7 days old (day 43). Versions superseded
        // from now on get 7 days too.
        await Exec("INSERT INTO tiers (id, display_name, quota_bytes, quota_basis, version_retention_days) VALUES ('short', 'Short', 1000000, 1, 7)");
        await Exec("UPDATE accounts SET tier_id = 'short' WHERE id = @a", ("a", _account));
        Assert.Equal((0, 0), await NamespaceHistory.SweepAsync(Db, _now.AddDays(6), 100, Ct));
        Assert.Equal((0, 1), await NamespaceHistory.SweepAsync(Db, _now.AddDays(7), 100, Ct));
        Assert.Empty(await AllTrash());
        Assert.Equal(2, await Refs(chunk));
        var fourth = await Update(file, source);
        Assert.Equal(_now.AddDays(7), (await NamespaceHistory.VersionsAsync(Db, _account, file, 10, null, Ct))!.Versions.Single(v => v.VersionId == third).ExpiresAt);

        // The current version is never swept, however far ahead.
        Assert.Equal((1, 0), await NamespaceHistory.SweepAsync(Db, _now.AddYears(5), 100, Ct));
        Assert.Equal([fourth], (await NamespaceHistory.VersionsAsync(Db, _account, file, 10, null, Ct))!.Versions.Select(v => v.VersionId));
        Assert.Equal(2, await Refs(chunk)); // the source and the current version
    }

    [Fact]
    public async Task Concurrent_sweeps_remove_everything_due_exactly_once()
    {
        var chunk = SecureRandom.GetBytes(32);
        var source = await Source(chunk);
        var files = new List<Guid>();
        for (var i = 0; i < 10; i++)
        {
            var (f, _) = await NewFile(_root, source);
            files.Add(f);
            for (var u = 0; u < 3; u++)
            {
                _now = _now.AddSeconds(1);
                await Update(f, source);
            }
        }

        foreach (var f in files.Take(6))
        {
            await Delete(f);
        }

        // 10 files × 3 superseded versions, then 6 trashed files (their current versions go with them).
        Assert.Equal(1 + 40, await Refs(chunk));
        var later = _now.AddDays(31);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            int v = 0, n = 0;
            while (true)
            {
                var (dv, dn) = await NamespaceHistory.SweepAsync(Db, later, 3, Ct);
                (v, n) = (v + dv, n + dn);
                if (dv == 0 && dn == 0)
                {
                    return (v, n);
                }
            }
        })));

        // Every trash item purged once; expired versions go through the version step or, for trashed files, with their
        // purge (whichever gets there first), so only the live files' current versions remain.
        Assert.Equal(6, results.Sum(r => r.n));
        Assert.InRange(results.Sum(r => r.v), 30 - (6 * 3), 30);
        Assert.Equal(4L, await Scalar<long>("SELECT count(*) FROM versions v JOIN nodes n USING (account_id, node_id) WHERE v.account_id = @a AND n.parent_id IS NOT NULL AND v.version_id <> @s", ("a", _account), ("s", source.Version)));
        Assert.Equal(1 + 4, await Refs(chunk)); // the source and the four live files' current versions
        Assert.Empty(await AllTrash());
    }

    [Fact]
    public async Task Trash_found_due_is_rechecked_before_purging()
    {
        var restored = await NewFolder(_root);
        var purged = await NewFolder(_root);
        var due = await NewFolder(_root);
        foreach (var f in new[] { restored, purged, due })
        {
            await Delete(f);
        }

        // Between finding them and purging, one was restored and one purged by someone else: only the third goes.
        await Committed(new UndeleteOp(restored, (await Node(restored)).Seq, null));
        await NamespaceHistory.PurgeAsync(Db, _account, null, [purged], _now, Ct);
        var head = (await NamespaceReader.HeadAsync(Db, _account, Ct))!.Seq;
        Assert.Equal(1, await NamespaceHistory.PurgeDueAsync(Db, [(_account, restored), (_account, purged), (_account, due)], _now, Ct));
        Assert.Equal(head + 1, (await NamespaceReader.HeadAsync(Db, _account, Ct))!.Seq);
        Assert.Null((await Node(restored)).DeletedAt);
        Assert.Empty(await AllTrash());
    }

    [Fact]
    public async Task The_retention_service_sweeps_in_batches_until_nothing_is_due()
    {
        var source = await Source(SecureRandom.GetBytes(32));
        var (file, _) = await NewFile(_root, source);
        for (var i = 0; i < 7; i++)
        {
            _now = _now.AddSeconds(1);
            await Update(file, source);
        }

        var time = new ManualTime();
        time.Advance(_now.AddDays(31) - time.GetUtcNow());
        var service = new RetentionService(Db, new RetentionOptions { BatchSize = 2 }, time, NullLogger<RetentionService>.Instance);
        Assert.Equal((7, 0), await service.RunOnceAsync(Ct));
        Assert.Equal((0, 0), await service.RunOnceAsync(Ct));
        Assert.Equal(1, await VersionCount(file));
    }
}

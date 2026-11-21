using System.Collections.Concurrent;
using DataSynx.Data.Nodes;
using DataSynx.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace DataSynx.Data.Tests;

/// <summary>The namespace schema, journal and reads (F-4.2), on real PostgreSQL.</summary>
public sealed class NamespaceTests : IAsyncLifetime
{
    private PostgresTestDatabase _db = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NpgsqlDataSource Db => _db.DataSource;

    public async ValueTask InitializeAsync()
    {
        _db = await PostgresTestDatabase.CreateAsync();
        await new MigrationRunner(Db, NullLogger<MigrationRunner>.Instance).MigrateAsync(Ct);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    private async Task<T> Scalar<T>(string sql, params (string, object)[] ps)
    {
        await using var cmd = Db.CreateCommand(sql);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return (T)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    private async Task Exec(string sql, params (string, object)[] ps)
    {
        await using var cmd = Db.CreateCommand(sql);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        await cmd.ExecuteNonQueryAsync(Ct);
    }

    private async Task<List<NodeRecord>> AllSnapshotAsync(Guid account, int pageSize)
    {
        var all = new List<NodeRecord>();
        Guid? after = null;
        do
        {
            var page = await NamespaceReader.SnapshotAsync(Db, account, after, pageSize, Ct);
            Assert.True(page.Nodes.Count <= pageSize);
            all.AddRange(page.Nodes);
            after = page.NextAfter;
        }
        while (after is not null);
        return all;
    }

    [Fact]
    public async Task Every_account_starts_with_a_head_and_a_root_whose_key_comes_from_the_account()
    {
        var root = Guid.CreateVersion7();
        var wrapped = new byte[61];
        wrapped[0] = 7;
        var account = await TestAccounts.InsertAsync(Db, new() { ["root_folder_id"] = root, ["root_folder_generation"] = (short)3, ["wrapped_root_folder_key"] = wrapped });

        Assert.Equal(new NamespaceHead(0, 0), await NamespaceReader.HeadAsync(Db, account, Ct));
        var node = Assert.Single((await NamespaceReader.SnapshotAsync(Db, account, null, 10, Ct)).Nodes);
        Assert.Equal((root, (Guid?)null, (short)1, (short)3, 0L), (node.NodeId, node.ParentId, node.Kind, node.KeyGeneration, node.Seq));
        Assert.Equal(wrapped, node.WrappedKey);
        Assert.Null(node.EncName);

        // The root follows the account's key changes (password change, recovery) without touching nodes.
        var rewrapped = new byte[61];
        rewrapped[0] = 9;
        await Exec("UPDATE accounts SET wrapped_root_folder_key = @k, root_folder_generation = 4 WHERE id = @a", ("k", rewrapped), ("a", account));
        node = Assert.Single((await NamespaceReader.SnapshotAsync(Db, account, null, 10, Ct)).Nodes);
        Assert.Equal(rewrapped, node.WrappedKey);
        Assert.Equal(4, node.KeyGeneration);

        Assert.Null(await NamespaceReader.HeadAsync(Db, Guid.NewGuid(), Ct));
    }

    [Fact]
    public async Task Accounts_that_existed_before_the_migration_get_a_namespace_too()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var all = new MigrationRunner(db.DataSource, NullLogger<MigrationRunner>.Instance).Migrations;
        var before = all.Where(m => m.Version < 11).ToList();
        await new MigrationRunner(db.DataSource, NullLogger<MigrationRunner>.Instance, before).MigrateAsync(Ct);
        var account = await TestAccounts.InsertAsync(db.DataSource);
        await new MigrationRunner(db.DataSource, NullLogger<MigrationRunner>.Instance).MigrateAsync(Ct);

        Assert.Equal(new NamespaceHead(0, 0), await NamespaceReader.HeadAsync(db.DataSource, account, Ct));
        Assert.Single((await NamespaceReader.SnapshotAsync(db.DataSource, account, null, 10, Ct)).Nodes);
    }

    [Fact]
    public async Task Positions_are_consecutive_and_a_rollback_gives_them_back()
    {
        var account = await TestAccounts.InsertAsync(Db);
        var root = await TestNamespace.RootAsync(Db, account);
        await using (var c = await Db.OpenConnectionAsync(Ct))
        {
            await using var tx = await c.BeginTransactionAsync(Ct);
            var seqs = await NamespaceJournal.AppendAsync(c, tx, account, null, [new(JournalOp.Create, Guid.NewGuid()), new(JournalOp.Create, Guid.NewGuid())], DateTimeOffset.UtcNow, Ct);
            Assert.Equal([1L, 2L], seqs);
            await tx.RollbackAsync(Ct);
        }

        await TestNamespace.AddFolderAsync(Db, account, root);
        await TestNamespace.AddFolderAsync(Db, account, root);
        Assert.Equal(new NamespaceHead(2, 0), await NamespaceReader.HeadAsync(Db, account, Ct));
        Assert.Equal(2L, await Scalar<long>("SELECT count(*) FROM journal WHERE account_id = @a AND seq IN (1, 2)", ("a", account)));

        // Each account counts on its own.
        var other = await TestAccounts.InsertAsync(Db);
        await TestNamespace.AddFolderAsync(Db, other, await TestNamespace.RootAsync(Db, other));
        Assert.Equal(1L, (await NamespaceReader.HeadAsync(Db, other, Ct))!.Seq);

        await using var c2 = await Db.OpenConnectionAsync(Ct);
        await using var tx2 = await c2.BeginTransactionAsync(Ct);
        Assert.Empty(await NamespaceJournal.AppendAsync(c2, tx2, account, null, [], DateTimeOffset.UtcNow, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NamespaceJournal.AppendAsync(c2, tx2, Guid.NewGuid(), null, [new(JournalOp.Create, Guid.NewGuid())], DateTimeOffset.UtcNow, Ct));
    }

    /// <summary>
    /// The property the change feed rests on: under concurrent writers (some rolling back) positions stay gap-free, and
    /// readers tailing the feed at the same time never skip a committed change.
    /// </summary>
    [Fact]
    public async Task Concurrent_writers_never_leave_gaps_and_tailing_readers_never_skip_a_change()
    {
        var account = await TestAccounts.InsertAsync(Db);
        var root = await TestNamespace.RootAsync(Db, account);
        var committed = new ConcurrentDictionary<Guid, long>();
        using var done = new CancellationTokenSource();

        async Task Writer(int w)
        {
            var random = new Random(w);
            for (var i = 0; i < 8; i++)
            {
                await using var c = await Db.OpenConnectionAsync(Ct);
                await using var tx = await c.BeginTransactionAsync(Ct);
                var id = Guid.CreateVersion7();
                var seq = (await NamespaceJournal.AppendAsync(c, tx, account, null, [new(JournalOp.Create, id)], DateTimeOffset.UtcNow, Ct))[0];
                await using (var cmd = new NpgsqlCommand("INSERT INTO nodes (account_id, node_id, parent_id, kind, enc_name, name_index, wrapped_key, seq) VALUES (@a, @n, @p, 1, @name, @idx, @key, @seq)", c, tx))
                {
                    cmd.Parameters.AddWithValue("a", account);
                    cmd.Parameters.AddWithValue("n", id);
                    cmd.Parameters.AddWithValue("p", root);
                    cmd.Parameters.AddWithValue("name", new byte[61]);
                    cmd.Parameters.AddWithValue("idx", id.ToByteArray().Concat(id.ToByteArray()).ToArray());
                    cmd.Parameters.AddWithValue("key", new byte[61]);
                    cmd.Parameters.AddWithValue("seq", seq);
                    await cmd.ExecuteNonQueryAsync(Ct);
                }

                await Task.Delay(random.Next(0, 3), Ct); // hold the head a moment, so others queue behind it
                if (random.Next(4) == 0)
                {
                    await tx.RollbackAsync(Ct);
                }
                else
                {
                    await tx.CommitAsync(Ct);
                    committed[id] = seq;
                }
            }
        }

        async Task<HashSet<Guid>> Reader()
        {
            var seen = new HashSet<Guid>();
            long cursor = 0;
            while (true)
            {
                var finished = done.IsCancellationRequested;
                var batch = await NamespaceReader.ChangesAsync(Db, account, cursor, 7, Ct);
                foreach (var n in batch.Nodes)
                {
                    Assert.True(n.Seq > cursor);
                    Assert.True(seen.Add(n.NodeId));
                }

                Assert.True(batch.Position >= cursor);
                cursor = batch.Position;
                if (finished && !batch.HasMore)
                {
                    return seen;
                }
            }
        }

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(Reader, Ct)).ToList();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(w => Task.Run(() => Writer(w), Ct)));
        await done.CancelAsync();
        foreach (var seen in await Task.WhenAll(readers))
        {
            Assert.Equal(committed.Keys.Order(), seen.Order());
        }

        var head = (await NamespaceReader.HeadAsync(Db, account, Ct))!.Seq;
        Assert.Equal(committed.Count, head);
        Assert.Equal(Enumerable.Range(1, committed.Count).Select(i => (long)i), committed.Values.Order());
        Assert.Equal(head, await Scalar<long>("SELECT count(*) FROM journal WHERE account_id = @a", ("a", account)));
    }

    [Fact]
    public async Task Snapshots_page_through_live_nodes_in_order_and_leave_out_trash()
    {
        var account = await TestAccounts.InsertAsync(Db);
        var root = await TestNamespace.RootAsync(Db, account);
        var folder = await TestNamespace.AddFolderAsync(Db, account, root);
        var expected = new HashSet<Guid> { root, folder };
        for (var i = 0; i < 24; i++)
        {
            expected.Add((await TestNamespace.AddFileAsync(Db, account, i % 2 == 0 ? root : folder)).Node);
        }

        var trashed = await TestNamespace.AddFolderAsync(Db, account, root);
        var inside = await TestNamespace.AddFolderAsync(Db, account, trashed);
        var deep = (await TestNamespace.AddFileAsync(Db, account, inside)).Node;
        await TestNamespace.TrashAsync(Db, account, trashed);

        var all = await AllSnapshotAsync(account, 5);
        Assert.Equal(expected.Order(), all.Select(n => n.NodeId).Order());
        Assert.Equal(all.Select(n => n.NodeId).Order(), all.Select(n => n.NodeId)); // node-ID order across pages
        Assert.DoesNotContain(all, n => n.NodeId == inside || n.NodeId == deep);

        // Files carry their current version; folders don't.
        Assert.All(all.Where(n => n.Kind == 2), n => Assert.Equal(1234, n.CurrentVersion!.SizeBytes));
        Assert.All(all.Where(n => n.Kind == 1), n => Assert.Null(n.CurrentVersion));

        // Another account's nodes never appear.
        var other = await TestAccounts.InsertAsync(Db);
        await TestNamespace.AddFolderAsync(Db, other, await TestNamespace.RootAsync(Db, other));
        Assert.Equal(expected.Count, (await AllSnapshotAsync(account, 1000)).Count);
        Assert.Equal(2, (await AllSnapshotAsync(other, 1)).Count);

        // A page exactly the size of what's left says there's nothing more.
        var exact = await NamespaceReader.SnapshotAsync(Db, other, null, 2, Ct);
        Assert.Null(exact.NextAfter);
    }

    [Fact]
    public async Task The_change_feed_shows_each_node_once_at_its_latest_change()
    {
        var account = await TestAccounts.InsertAsync(Db);
        var root = await TestNamespace.RootAsync(Db, account);
        var a = await TestNamespace.AddFolderAsync(Db, account, root);  // 1
        var b = (await TestNamespace.AddFileAsync(Db, account, a)).Node; // 2
        var c = await TestNamespace.AddFolderAsync(Db, account, root);  // 3
        await TestNamespace.RenameAsync(Db, account, a);                // 4
        await TestNamespace.TrashAsync(Db, account, c);                 // 5

        var all = await NamespaceReader.ChangesAsync(Db, account, 0, 100, Ct);
        Assert.Equal([b, a, c], all.Nodes.Select(n => n.NodeId));
        Assert.Equal([2L, 4L, 5L], all.Nodes.Select(n => n.Seq));
        Assert.Equal((5L, false), (all.Position, all.HasMore));
        Assert.NotNull(all.Nodes[2].DeletedAt);
        Assert.Equal(b, all.Nodes[0].CurrentVersion!.NodeId);

        var first = await NamespaceReader.ChangesAsync(Db, account, 0, 2, Ct);
        Assert.Equal([b, a], first.Nodes.Select(n => n.NodeId));
        Assert.Equal((4L, true), (first.Position, first.HasMore));
        var rest = await NamespaceReader.ChangesAsync(Db, account, first.Position, 2, Ct);
        Assert.Equal([c], rest.Nodes.Select(n => n.NodeId));
        Assert.Equal((5L, false), (rest.Position, rest.HasMore));
        var exact = await NamespaceReader.ChangesAsync(Db, account, 0, 3, Ct); // exactly what's left: nothing more
        Assert.Equal((3, 5L, false), (exact.Nodes.Count, exact.Position, exact.HasMore));
        var none = await NamespaceReader.ChangesAsync(Db, account, 5, 2, Ct);
        Assert.Equal((0, 5L, false), (none.Nodes.Count, none.Position, none.HasMore));

        // Children of a trashed folder keep their positions: the folder's change covers its subtree.
        var d = await TestNamespace.AddFolderAsync(Db, account, root);  // 6
        var e = await TestNamespace.AddFolderAsync(Db, account, d);     // 7
        await TestNamespace.TrashAsync(Db, account, d);                 // 8
        var after = await NamespaceReader.ChangesAsync(Db, account, 5, 100, Ct);
        Assert.Equal([e, d], after.Nodes.Select(n => n.NodeId));
        Assert.Equal([7L, 8L], after.Nodes.Select(n => n.Seq));
    }

    [Fact]
    public async Task The_schema_refuses_malformed_or_inconsistent_nodes()
    {
        var account = await TestAccounts.InsertAsync(Db);
        var root = await TestNamespace.RootAsync(Db, account);
        var folder = await TestNamespace.AddFolderAsync(Db, account, root);

        async Task Refused(string values, string state = PostgresErrorCodes.CheckViolation)
        {
            var e = await Assert.ThrowsAsync<PostgresException>(() => Exec(
                "INSERT INTO nodes (account_id, node_id, parent_id, kind, enc_name, name_index, wrapped_key, current_version_id, mount_share_id, seq) VALUES " + values,
                ("a", account), ("r", root), ("n", Guid.NewGuid()), ("name", new byte[61]), ("idx", new byte[32]), ("key", new byte[61])));
            Assert.Equal(state, e.SqlState);
        }

        await Refused("(@a, @n, @r, 1, '\\x00'::bytea, @idx, @key, NULL, NULL, 1)");          // name too short
        await Refused("(@a, @n, @r, 1, @name, '\\x00'::bytea, @key, NULL, NULL, 1)");          // name index wrong size
        await Refused("(@a, @n, @r, 1, @name, @idx, '\\x00'::bytea, NULL, NULL, 1)");          // wrapped key wrong size
        await Refused("(@a, @n, @r, 1, NULL, @idx, @key, NULL, NULL, 1)");                     // a child without a name
        await Refused("(@a, @n, @r, 1, @name, @idx, NULL, NULL, NULL, 1)");                    // a folder without a key
        await Refused("(@a, @n, @r, 2, @name, @idx, @key, NULL, NULL, 1)");                    // a file without a version
        await Refused("(@a, @n, @r, 3, @name, @idx, NULL, NULL, NULL, 1)");                    // a mount without a share
        await Refused("(@a, @n, @r, 4, @name, @idx, @key, NULL, NULL, 1)");                    // unknown kind
        await Refused("(@a, @n, NULL, 1, NULL, NULL, NULL, NULL, NULL, 1)", PostgresErrorCodes.UniqueViolation); // a second root
        await Refused("(@a, @n, @n, 1, @name, @idx, @key, NULL, NULL, 1)");                    // its own parent
        await Refused("(@a, @n, gen_random_uuid(), 1, @name, @idx, @key, NULL, NULL, 1)", PostgresErrorCodes.ForeignKeyViolation); // no such parent

        // A mount needs no key: it comes from the share's grant.
        await Exec("INSERT INTO nodes (account_id, node_id, parent_id, kind, enc_name, name_index, mount_share_id, seq) VALUES (@a, @n, @r, 3, @name, @idx, gen_random_uuid(), 1)",
            ("a", account), ("r", root), ("n", Guid.NewGuid()), ("name", new byte[61]), ("idx", Enumerable.Repeat((byte)5, 32).ToArray()));

        // Names are unique among a folder's live children; trash doesn't count, and other folders don't clash.
        var idx = Enumerable.Repeat((byte)1, 32).ToArray();
        async Task Add(Guid parent, Guid id) => await Exec(
            "INSERT INTO nodes (account_id, node_id, parent_id, kind, enc_name, name_index, wrapped_key, seq) VALUES (@a, @n, @p, 1, @name, @idx, @key, 1)",
            ("a", account), ("n", id), ("p", parent), ("name", new byte[61]), ("idx", idx), ("key", new byte[61]));
        var first = Guid.NewGuid();
        await Add(root, first);
        var dup = await Assert.ThrowsAsync<PostgresException>(() => Add(root, Guid.NewGuid()));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, dup.SqlState);
        await Add(folder, Guid.NewGuid());
        await TestNamespace.TrashAsync(Db, account, first);
        await Add(root, Guid.NewGuid());

        // A file and its first version reference each other: allowed within one transaction (deferred), not otherwise.
        var orphan = await Assert.ThrowsAsync<PostgresException>(() => Exec("""
            INSERT INTO versions (account_id, version_id, node_id, size_bytes, manifest_hash, manifest_root, version_mac, author_account_id, author_sig)
            VALUES (@a, gen_random_uuid(), gen_random_uuid(), 1, @h, '\x01', @h, @a, @s)
            """, ("a", account), ("h", new byte[32]), ("s", new byte[64])));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, orphan.SqlState);
        _ = await TestNamespace.AddFileAsync(Db, account, root);
    }
}

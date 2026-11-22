using System.Text;
using DataSynx.Core.Crypto;
using DataSynx.Data.Nodes;
using DataSynx.Data.Usage;
using DataSynx.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static DataSynx.Testing.CommitBuilder;

namespace DataSynx.Data.Tests;

/// <summary>Quota accounting (F-4.8): live usage counters, limits at commit, releases and the daily reconcile.</summary>
public sealed class QuotaAccountingTests : IAsyncLifetime
{
    private readonly Ed25519KeyPair _author = Ed25519KeyPair.Generate();
    private readonly DateTimeOffset _now = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
    private PostgresTestDatabase _db = null!;
    private Guid _account;
    private Guid _root;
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
        await Exec("INSERT INTO stores (id, provider, display_name, settings) VALUES ('quota-test', 4, 'Quota test', '{}')");
    }

    public async ValueTask DisposeAsync()
    {
        _author.Dispose();
        await _db.DisposeAsync();
    }

    private async Task Exec(string sql, params (string Name, object Value)[] args)
    {
        await using var cmd = Db.CreateCommand(sql);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync(Ct);
    }

    private async Task<(long Logical, long Physical)> Usage()
    {
        await using var cmd = Db.CreateCommand("SELECT logical_bytes, physical_bytes FROM usage_current WHERE account_id = @a");
        cmd.Parameters.AddWithValue("a", _account);
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct));
        return (r.GetInt64(0), r.GetInt64(1));
    }

    private async Task<CommitOutcome> Commit(params CommitOp[] ops) =>
        (await NamespaceCommitter.CommitAsync(Db, _account, Guid.CreateVersion7(), SecureRandom.GetBytes(16), SecureRandom.GetBytes(32), ops, _ => Encoding.UTF8.GetBytes("x"), _now, Ct)).Outcome!;

    private async Task<long> Head() => (await NamespaceReader.HeadAsync(Db, _account, Ct))!.Seq;

    private async Task<NodeRecord> Node(Guid id)
    {
        await using var c = await Db.OpenConnectionAsync(Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        return Assert.Single(await NamespaceReader.NodesAsync(c, tx, _account, [id], Ct));
    }

    /// <summary>
    /// A version of <paramref name="node"/> whose content arrived through an upload session: <paramref name="chunks"/>
    /// new chunks of <paramref name="chunkLength"/> stored bytes each, not yet referenced by anything.
    /// </summary>
    private async Task<NewVersionSpec> Uploaded(Guid node, Guid? baseVersion, int chunks, long size, int chunkLength = 100)
    {
        var ids = Enumerable.Range(0, chunks).Select(_ => SecureRandom.GetBytes(32)).ToArray();
        var upload = Guid.CreateVersion7();
        var pack = Guid.CreateVersion7();
        var spec = _b.Version(node, Guid.Empty, baseVersion, size: size, chunkCount: chunks, digest: NamespaceCommitter.ChunkSetDigest(ids)) with { UploadId = upload, FromVersionId = null };
        await Exec(
            """
            INSERT INTO upload_sessions (account_id, upload_id, node_id, version_id, expires_at) VALUES (@a, @u, @n, @v, @exp);
            INSERT INTO upload_session_chunks (account_id, upload_id, chunk_id) SELECT @a, @u, unnest(@ids);
            INSERT INTO packs (account_id, pack_id, upload_id, store_id, object_key, size_bytes, checksum_sha256, checksum_md5, state, index_hash, confirmed_at)
                VALUES (@a, @p, @u, 'quota-test', 'k', 1, @h, @m, 2, @h, now());
            INSERT INTO chunks (account_id, chunk_id, pack_id, "offset", length) SELECT @a, c, @p, 0, @len FROM unnest(@ids) AS t(c);
            """,
            ("a", _account), ("u", upload), ("n", node), ("v", spec.VersionId), ("exp", _now.AddHours(1)), ("ids", ids), ("p", pack), ("h", new byte[32]), ("m", new byte[16]), ("len", chunkLength));
        return spec;
    }

    /// <summary>A version that reuses <paramref name="source"/>'s chunks (a copy or restore).</summary>
    private async Task<NewVersionSpec> CopyOf(Guid node, Guid source, Guid? baseVersion, long size)
    {
        await using var cmd = Db.CreateCommand("SELECT chunk_count, chunk_set_digest FROM versions WHERE account_id = @a AND version_id = @v");
        cmd.Parameters.AddWithValue("a", _account);
        cmd.Parameters.AddWithValue("v", source);
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct));
        return _b.Version(node, source, baseVersion, size: size, chunkCount: r.GetInt64(0), digest: (byte[])r[1]);
    }

    private async Task<(Guid Node, Guid Version)> NewFile(Func<Guid, Task<NewVersionSpec>> version)
    {
        var node = Guid.CreateVersion7();
        var v = await version(node);
        var o = await Commit(new CreateFileOp(node, Place(_root), v));
        Assert.True(o.Committed, o.Conflict?.Reason.ToString());
        return (node, v.VersionId);
    }

    private async Task<Guid> Update(Guid node, Func<Guid, Guid, Task<NewVersionSpec>> version)
    {
        var n = await Node(node);
        var v = await version(node, n.CurrentVersion!.VersionId);
        var o = await Commit(new UpdateFileOp(node, n.Seq, v));
        Assert.True(o.Committed, o.Conflict?.Reason.ToString());
        return v.VersionId;
    }

    private async Task Tier(long? quota, QuotaBasis basis, long? maxFile = null)
    {
        await Exec(
            "INSERT INTO tiers (id, display_name, quota_bytes, quota_basis, max_file_bytes) VALUES ('t', 'T', @q, @b, @m) ON CONFLICT (id) DO UPDATE SET quota_bytes = @q, quota_basis = @b, max_file_bytes = @m",
            ("q", quota is { } q ? q : DBNull.Value), ("b", (short)basis), ("m", maxFile is { } m ? m : DBNull.Value));
        await Exec("UPDATE accounts SET tier_id = 't' WHERE id = @a", ("a", _account));
    }

    private async Task<int> Corrected() => (await Quotas.ReconcileAsync(Db, _now, Ct)).Corrected;

    [Fact]
    public async Task Commits_charge_each_versions_size_and_only_the_stored_bytes_it_adds()
    {
        Assert.Equal((0L, 0L), await Usage()); // every account starts with counters

        var (file, first) = await NewFile(n => Uploaded(n, null, chunks: 3, size: 1000));
        Assert.Equal((1000L, 300L), await Usage());

        // A copy reuses the chunks: its size counts, its bytes are already stored.
        await NewFile(n => CopyOf(n, first, null, 1000));
        Assert.Equal((2000L, 300L), await Usage());

        // A new version with two new chunks; the old one stays in history (and in logical usage).
        await Update(file, (n, b) => Uploaded(n, b, chunks: 2, size: 500));
        Assert.Equal((2500L, 500L), await Usage());
        Assert.Equal(0, await Corrected()); // the counters match the data exactly
    }

    [Fact]
    public async Task Over_quota_and_too_large_versions_are_refused_and_nothing_is_applied()
    {
        await Tier(450, QuotaBasis.Physical);
        var (file, first) = await NewFile(n => Uploaded(n, null, chunks: 3, size: 1000));
        var head = await Head();
        var n = await Node(file);

        var tooMuch = await Commit(new UpdateFileOp(file, n.Seq, await Uploaded(file, first, chunks: 2, size: 10)));
        Assert.Equal(CommitConflictReason.QuotaExceeded, tooMuch.Conflict!.Reason);
        Assert.Equal(head, await Head());
        Assert.Equal((1000L, 300L), await Usage());
        Assert.Equal(first, (await Node(file)).CurrentVersion!.VersionId);

        // Reusing stored chunks adds no physical bytes, so it fits even when the plan is nearly full.
        await NewFile(id => CopyOf(id, first, null, 1000));

        // On a logical plan, sizes count.
        await Tier(2500, QuotaBasis.Logical);
        var over = Guid.CreateVersion7();
        Assert.Equal(CommitConflictReason.QuotaExceeded, (await Commit(new CreateFileOp(over, Place(_root), await CopyOf(over, first, null, 501)))).Conflict!.Reason);
        var fits = Guid.CreateVersion7();
        Assert.True((await Commit(new CreateFileOp(fits, Place(_root), await CopyOf(fits, first, null, 500)))).Committed);

        // An unlimited plan still has a largest-file limit.
        await Tier(null, QuotaBasis.Physical, maxFile: 999);
        var large = Guid.CreateVersion7();
        Assert.Equal(CommitConflictReason.QuotaExceeded, (await Commit(new CreateFileOp(large, Place(_root), await CopyOf(large, first, null, 1000)))).Conflict!.Reason);
        Assert.True((await Commit(new CreateFileOp(large, Place(_root), await CopyOf(large, first, null, 999)))).Committed);
        Assert.Equal(0, await Corrected());
    }

    [Fact]
    public async Task Purges_and_retention_release_sizes_and_bytes_nothing_references_any_more()
    {
        var (a, aFirst) = await NewFile(n => Uploaded(n, null, chunks: 2, size: 1000));
        var (b, _) = await NewFile(n => CopyOf(n, aFirst, null, 700));
        await Update(a, (n, bv) => Uploaded(n, bv, chunks: 1, size: 300));
        Assert.Equal((2000L, 300L), await Usage());

        // Purging the copy frees its size; its chunks are still referenced by a's old version.
        await Commit(new DeleteOp(b, (await Node(b)).Seq));
        await NamespaceHistory.PurgeAsync(Db, _account, null, [b], _now, Ct);
        Assert.Equal((1300L, 300L), await Usage());

        // Retention removes a's old version: now its two chunks are referenced by nothing.
        Assert.Equal((1, 0), await NamespaceHistory.SweepAsync(Db, _now.AddDays(31), 100, Ct));
        Assert.Equal((300L, 100L), await Usage());

        // And purging a itself leaves nothing.
        await Commit(new DeleteOp(a, (await Node(a)).Seq));
        await NamespaceHistory.PurgeAsync(Db, _account, null, [a], _now, Ct);
        Assert.Equal((0L, 0L), await Usage());
        Assert.Equal(0, await Corrected());
    }

    [Fact]
    public async Task The_reconcile_corrects_drifted_counters_from_the_data()
    {
        await NewFile(n => Uploaded(n, null, chunks: 4, size: 1234));
        var other = await TestAccounts.InsertAsync(Db);
        await Exec("UPDATE usage_current SET logical_bytes = 1, physical_bytes = 999999 WHERE account_id = @a", ("a", _account));
        await Exec("DELETE FROM usage_current WHERE account_id = @a", ("a", other)); // a missing row is recreated

        var (checkedCount, corrected) = await Quotas.ReconcileAsync(Db, _now, Ct);

        Assert.True(checkedCount >= 2);
        Assert.Equal(1, corrected);
        Assert.Equal((1234L, 400L), await Usage());
        Assert.Equal(0, await Corrected());
    }

    [Fact]
    public async Task Concurrent_commits_never_squeeze_past_the_quota()
    {
        await Tier(1000, QuotaBasis.Physical);
        var specs = new List<(Guid Node, NewVersionSpec Version)>();
        for (var i = 0; i < 8; i++)
        {
            var node = Guid.CreateVersion7();
            specs.Add((node, await Uploaded(node, null, chunks: 3, size: 10)));
        }

        var outcomes = await Task.WhenAll(specs.Select(s => Task.Run(() => Commit(new CreateFileOp(s.Node, Place(_root), s.Version)))));

        Assert.Equal(3, outcomes.Count(o => o.Committed));
        Assert.All(outcomes.Where(o => !o.Committed), o => Assert.Equal(CommitConflictReason.QuotaExceeded, o.Conflict!.Reason));
        Assert.Equal((30L, 900L), await Usage());
        Assert.Equal(0, await Corrected());
    }
}

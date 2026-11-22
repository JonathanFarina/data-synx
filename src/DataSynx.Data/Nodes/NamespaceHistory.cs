using Npgsql;
using NpgsqlTypes;

namespace DataSynx.Data.Nodes;

/// <summary>A page of versions, newest first, and where the next page starts.</summary>
public sealed record VersionPage(IReadOnlyList<VersionRecord> Versions, (DateTimeOffset CreatedAt, Guid VersionId)? Next);

/// <summary>A page of trash, most recently deleted first, and where the next page starts.</summary>
public sealed record TrashPage(IReadOnlyList<NodeRecord> Nodes, (DateTimeOffset DeletedAt, Guid NodeId)? Next);

/// <summary>Why a purge was refused (safe to show).</summary>
public sealed class PurgeRefusedException(string message) : Exception(message);

/// <summary>
/// Version history, trash and retention (F-4.6, D-25). Superseded versions stay restorable until their <c>expires_at</c>
/// (the tier's retention when they were superseded); deleted nodes stay in trash for the tier's retention, counted from
/// the deletion. Purging (by the user, or the retention sweep) removes a trashed subtree's versions and lowers the
/// reference counts of their chunks in the same transaction; the node rows stay as tombstones (<c>purged_at</c>), so the
/// change feed can still say they're gone. Unreferenced chunks are collected by GC (F-4.7).
/// </summary>
public static class NamespaceHistory
{
    /// <summary>
    /// The tail of a statement that deleted versions (a CTE <c>gone</c> returning <c>account_id, version_id,
    /// size_bytes</c>): drops their chunks' reference counts, then takes their sizes off each owner's logical usage and
    /// the stored length of chunks no longer referenced off physical usage (F-4.8). Chunk rows are locked before usage
    /// rows, as in commits. Usage never goes below zero; the daily reconcile corrects any drift.
    /// </summary>
    private const string ReleaseSql = """
        refs AS (SELECT vc.account_id, vc.chunk_id, count(*) AS n FROM version_chunks vc JOIN gone ON vc.account_id = gone.account_id AND vc.version_id = gone.version_id GROUP BY vc.account_id, vc.chunk_id),
                 dec AS (UPDATE chunks k SET refcount = k.refcount - refs.n FROM refs WHERE k.account_id = refs.account_id AND k.chunk_id = refs.chunk_id RETURNING k.account_id, k.length, k.refcount),
                 logical AS (SELECT account_id, sum(size_bytes) AS bytes FROM gone GROUP BY account_id),
                 physical AS (SELECT account_id, sum(length) AS bytes FROM dec WHERE refcount = 0 GROUP BY account_id),
                 usage AS (
                     UPDATE usage_current u SET logical_bytes = greatest(0, u.logical_bytes - logical.bytes),
                                                physical_bytes = greatest(0, u.physical_bytes - coalesce(physical.bytes, 0)), updated_at = @now
                     FROM logical LEFT JOIN physical USING (account_id) WHERE u.account_id = logical.account_id)
        """;

    /// <summary>A node's versions, newest first, or null if the account has no such node.</summary>
    public static async Task<VersionPage?> VersionsAsync(NpgsqlDataSource db, Guid accountId, Guid nodeId, int pageSize, (DateTimeOffset CreatedAt, Guid VersionId)? after, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        await using (var exists = db.CreateCommand("SELECT EXISTS (SELECT 1 FROM nodes WHERE account_id = @a AND node_id = @n)"))
        {
            exists.Parameters.AddWithValue("a", accountId);
            exists.Parameters.AddWithValue("n", nodeId);
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                return null;
            }
        }

        await using var cmd = db.CreateCommand("""
            SELECT version_id, node_id, base_version_id, size_bytes, stored_bytes, manifest_hash, manifest_root, manifest_pages,
                   version_mac, author_account_id, author_sig, device_id, key_generation, created_at, expires_at
            FROM versions WHERE account_id = @a AND node_id = @n
              AND (@after_at::timestamptz IS NULL OR (created_at, version_id) < (@after_at, @after_id))
            ORDER BY created_at DESC, version_id DESC LIMIT @limit
            """);
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("n", nodeId);
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("after_at", after?.CreatedAt) { NpgsqlDbType = NpgsqlDbType.TimestampTz });
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("after_id", after?.VersionId) { NpgsqlDbType = NpgsqlDbType.Uuid });
        cmd.Parameters.AddWithValue("limit", pageSize + 1);
        var list = new List<VersionRecord>();
        await using (var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                list.Add(new VersionRecord(
                    r.GetGuid(0), r.GetGuid(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.GetInt64(3), r.GetInt64(4), (byte[])r[5], (byte[])r[6], r.GetInt32(7),
                    (byte[])r[8], r.GetGuid(9), (byte[])r[10], r.IsDBNull(11) ? null : r.GetGuid(11), r.GetInt16(12), r.GetFieldValue<DateTimeOffset>(13),
                    r.IsDBNull(14) ? null : r.GetFieldValue<DateTimeOffset>(14)));
            }
        }

        var more = list.Count > pageSize;
        if (more)
        {
            list.RemoveAt(list.Count - 1);
        }

        return new VersionPage(list, more ? (list[^1].CreatedAt, list[^1].VersionId) : null);
    }

    /// <summary>Nodes deleted on their own (not with an ancestor) and not purged, most recently deleted first.</summary>
    public static async Task<TrashPage> TrashAsync(NpgsqlDataSource db, Guid accountId, int pageSize, (DateTimeOffset DeletedAt, Guid NodeId)? after, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var ids = new List<(Guid Id, DateTimeOffset At)>();
        await using (var cmd = db.CreateCommand("""
            SELECT node_id, deleted_at FROM nodes
            WHERE account_id = @a AND trashed_by = node_id AND purged_at IS NULL
              AND (@after_at::timestamptz IS NULL OR (deleted_at, node_id) < (@after_at, @after_id))
            ORDER BY deleted_at DESC, node_id DESC LIMIT @limit
            """))
        {
            cmd.Parameters.AddWithValue("a", accountId);
            cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("after_at", after?.DeletedAt) { NpgsqlDbType = NpgsqlDbType.TimestampTz });
            cmd.Parameters.Add(new NpgsqlParameter<Guid?>("after_id", after?.NodeId) { NpgsqlDbType = NpgsqlDbType.Uuid });
            cmd.Parameters.AddWithValue("limit", pageSize + 1);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add((r.GetGuid(0), r.GetFieldValue<DateTimeOffset>(1)));
            }
        }

        var more = ids.Count > pageSize;
        if (more)
        {
            ids.RemoveAt(ids.Count - 1);
        }

        await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var nodes = await NamespaceReader.NodesAsync(c, tx, accountId, [.. ids.Select(i => i.Id)], cancellationToken).ConfigureAwait(false);
        return new TrashPage(nodes, more ? (ids[^1].At, ids[^1].Id) : null);
    }

    /// <summary>
    /// Removes trashed nodes (each with the subtree that went to trash with it) for good: all or nothing. Each must be at
    /// the top of something in trash and not purged already.
    /// </summary>
    /// <returns>The journal position after the purge.</returns>
    /// <exception cref="PurgeRefusedException">A node isn't at the top of something in trash.</exception>
    public static async Task<long> PurgeAsync(NpgsqlDataSource db, Guid accountId, Guid? deviceId, IReadOnlyList<Guid> nodeIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(nodeIds);
        return await Transient.RetryAsync(
            async () =>
            {
                await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                var seq = await PurgeAsync(c, tx, accountId, deviceId, nodeIds, now, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return seq;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<long> PurgeAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, Guid? deviceId, IReadOnlyList<Guid> nodeIds, DateTimeOffset now, CancellationToken ct)
    {
        var distinct = nodeIds.Distinct().ToArray();

        // One namespace change at a time per account (as commits do).
        await using (var head = new NpgsqlCommand("SELECT seq FROM namespace_heads WHERE account_id = @a FOR UPDATE", c, tx))
        {
            head.Parameters.AddWithValue("a", accountId);
            if (await head.ExecuteScalarAsync(ct).ConfigureAwait(false) is not long current)
            {
                throw new PurgeRefusedException("No namespace.");
            }

            if (distinct.Length == 0)
            {
                return current;
            }
        }

        await using (var check = new NpgsqlCommand("SELECT count(*) FROM nodes WHERE account_id = @a AND node_id = ANY(@ids) AND trashed_by = node_id AND purged_at IS NULL", c, tx))
        {
            check.Parameters.AddWithValue("a", accountId);
            check.Parameters.AddWithValue("ids", distinct);
            if ((long)(await check.ExecuteScalarAsync(ct).ConfigureAwait(false))! != distinct.Length)
            {
                throw new PurgeRefusedException("Only nodes at the top of something in trash can be purged.");
            }
        }

        // The nodes (each top with what went to trash with it) become tombstones...
        await using (var detach = new NpgsqlCommand("UPDATE nodes SET current_version_id = NULL, purged_at = @now WHERE account_id = @a AND trashed_by = ANY(@ids)", c, tx))
        {
            detach.Parameters.AddWithValue("a", accountId);
            detach.Parameters.AddWithValue("ids", distinct);
            detach.Parameters.AddWithValue("now", now);
            await detach.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // ...and every version of theirs goes, with its chunk references, and off the owner's usage (F-4.8): their sizes,
        // and the stored length of chunks nothing references any more. (Manifest pages and unreferenced chunks are left
        // for GC, F-4.7, which deletes the objects too.)
        var doomed = new List<(Guid Account, Guid Version)>();
        await using (var versions = new NpgsqlCommand("""
            SELECT v.account_id, v.version_id FROM versions v JOIN nodes n ON n.account_id = v.account_id AND n.node_id = v.node_id
            WHERE v.account_id = @a AND n.trashed_by = ANY(@ids) ORDER BY v.version_id FOR UPDATE OF v
            """, c, tx))
        {
            versions.Parameters.AddWithValue("a", accountId);
            versions.Parameters.AddWithValue("ids", distinct);
            await using var r = await versions.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                doomed.Add((r.GetGuid(0), r.GetGuid(1)));
            }
        }

        await DeleteVersionsAsync(c, tx, doomed, now, ct).ConfigureAwait(false);

        var seqs = await NamespaceJournal.AppendAsync(c, tx, accountId, deviceId, [.. distinct.Select(id => new JournalEntry(JournalOp.Purge, id))], now, ct).ConfigureAwait(false);
        await using (var stamp = new NpgsqlCommand("UPDATE nodes SET seq = s.seq FROM unnest(@ids, @seqs) AS s(id, seq) WHERE account_id = @a AND node_id = s.id", c, tx))
        {
            stamp.Parameters.AddWithValue("a", accountId);
            stamp.Parameters.AddWithValue("ids", distinct);
            stamp.Parameters.AddWithValue("seqs", seqs.ToArray());
            await stamp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return seqs[^1];
    }

    /// <summary>
    /// One retention pass (the Workers' sweep): deletes superseded versions whose retention has ended (never a current
    /// version), and purges trash older than each account's tier retention. Returns (versions, nodes) removed. Safe on
    /// several instances at once. <paramref name="batch"/> bounds each step's work.
    /// </summary>
    public static async Task<(int Versions, int Nodes)> SweepAsync(NpgsqlDataSource db, DateTimeOffset now, int batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var versions = await Transient.RetryAsync(
            async () =>
            {
                await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                var due = new List<(Guid Account, Guid Version)>();
                await using (var find = new NpgsqlCommand("""
                    SELECT v.account_id, v.version_id FROM versions v
                    WHERE v.expires_at <= @now
                      AND NOT EXISTS (SELECT 1 FROM nodes n WHERE n.account_id = v.account_id AND n.current_version_id = v.version_id)
                    ORDER BY v.expires_at LIMIT @batch FOR UPDATE SKIP LOCKED
                    """, c, tx))
                {
                    find.Parameters.AddWithValue("now", now);
                    find.Parameters.AddWithValue("batch", batch);
                    await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        due.Add((r.GetGuid(0), r.GetGuid(1)));
                    }
                }

                var n = await DeleteVersionsAsync(c, tx, due, now, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return n;
            },
            cancellationToken).ConfigureAwait(false);

        var due = new List<(Guid Account, Guid Node)>();
        await using (var find = db.CreateCommand("""
            SELECT n.account_id, n.node_id FROM nodes n JOIN accounts a ON a.id = n.account_id JOIN tiers t ON t.id = a.tier_id
            WHERE n.trashed_by = n.node_id AND n.purged_at IS NULL AND n.deleted_at + make_interval(days => t.version_retention_days) <= @now
            ORDER BY n.deleted_at LIMIT @batch
            """))
        {
            find.Parameters.AddWithValue("now", now);
            find.Parameters.AddWithValue("batch", batch);
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                due.Add((r.GetGuid(0), r.GetGuid(1)));
            }
        }

        return (versions, await PurgeDueAsync(db, due, now, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Purges trash items found due, account by account, re-checking each under the account's lock first: another
    /// sweeper (or the user) may have purged or restored some since they were found. Returns how many were purged.
    /// </summary>
    internal static async Task<int> PurgeDueAsync(NpgsqlDataSource db, IReadOnlyList<(Guid Account, Guid Node)> due, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var nodes = 0;
        foreach (var account in due.GroupBy(d => d.Account))
        {
            nodes += await Transient.RetryAsync(() => PurgeDueAccountAsync(db, account.Key, [.. account.Select(d => d.Node)], now, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        return nodes;
    }

    private static async Task<int> PurgeDueAccountAsync(NpgsqlDataSource db, Guid account, Guid[] candidates, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var lockHead = new NpgsqlCommand("SELECT 1 FROM namespace_heads WHERE account_id = @a FOR UPDATE", c, tx))
        {
            lockHead.Parameters.AddWithValue("a", account);
            await lockHead.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var still = new List<Guid>();
        await using (var recheck = new NpgsqlCommand("SELECT node_id FROM nodes WHERE account_id = @a AND node_id = ANY(@ids) AND trashed_by = node_id AND purged_at IS NULL", c, tx))
        {
            recheck.Parameters.AddWithValue("a", account);
            recheck.Parameters.AddWithValue("ids", candidates);
            await using var r = await recheck.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                still.Add(r.GetGuid(0));
            }
        }

        if (still.Count > 0)
        {
            await PurgeAsync(c, tx, account, null, still, now, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return still.Count;
    }

    /// <summary>
    /// Deletes versions whose rows the caller has locked, with their chunk references, and releases their usage (F-4.8).
    /// Chunk rows, then usage rows, are locked in key order first, the order every writer uses, so concurrent commits,
    /// purges, sweeps and GC don't deadlock over them.
    /// </summary>
    private static async Task<int> DeleteVersionsAsync(NpgsqlConnection c, NpgsqlTransaction tx, List<(Guid Account, Guid Version)> versions, DateTimeOffset now, CancellationToken ct)
    {
        if (versions.Count == 0)
        {
            return 0;
        }

        var accounts = versions.Select(v => v.Account).ToArray();
        var ids = versions.Select(v => v.Version).ToArray();
        await using (var lockChunks = new NpgsqlCommand("""
            SELECT 1 FROM chunks k
            WHERE (k.account_id, k.chunk_id) IN (SELECT vc.account_id, vc.chunk_id FROM version_chunks vc JOIN unnest(@accounts, @versions) AS t(a, v) ON vc.account_id = t.a AND vc.version_id = t.v)
            ORDER BY k.account_id, k.chunk_id FOR UPDATE OF k;
            SELECT 1 FROM usage_current WHERE account_id = ANY(@accounts) ORDER BY account_id FOR UPDATE;
            """, c, tx))
        {
            lockChunks.Parameters.AddWithValue("accounts", accounts);
            lockChunks.Parameters.AddWithValue("versions", ids);
            await lockChunks.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var delete = new NpgsqlCommand($"""
            WITH gone AS (
                     DELETE FROM versions v USING unnest(@accounts, @versions) AS t(a, v) WHERE v.account_id = t.a AND v.version_id = t.v
                     RETURNING v.account_id, v.version_id, v.size_bytes),
                 {ReleaseSql}
            SELECT count(*) FROM gone
            """, c, tx);
        delete.Parameters.AddWithValue("accounts", accounts);
        delete.Parameters.AddWithValue("versions", ids);
        delete.Parameters.AddWithValue("now", now);
        return (int)(long)(await delete.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }
}

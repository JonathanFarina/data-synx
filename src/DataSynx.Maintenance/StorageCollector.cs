using DataSynx.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DataSynx.Maintenance;

/// <summary>Why an object was queued for deletion (<c>object_deletions.reason</c>).</summary>
public enum DeletionReason : short
{
    /// <summary>A retired pack, after the grace period.</summary>
    RetiredPack = 1,

    /// <summary>A pack planned for an upload that never confirmed it.</summary>
    AbandonedUpload = 2,

    /// <summary>A manifest page whose version is gone, or was never committed.</summary>
    ManifestPage = 3,
}

/// <summary>
/// The database half of storage maintenance (F-4.7): each step is one bounded, idempotent transaction, safe to run on
/// several workers at once. Objects are never deleted here: a step that forgets an object queues it in
/// <c>object_deletions</c> in the same transaction, and <see cref="DeleteQueuedObjectsAsync"/> deletes it from its store.
/// </summary>
public static partial class StorageCollector
{
    /// <summary>
    /// Deletes chunks no version references, that no open upload relies on, and whose pin has passed, and takes their
    /// bytes off their packs' live counts. A commit that wants one of them at the same moment either gets it first (and
    /// the chunk survives) or finds it gone and applies nothing (NamespaceCommitter); see the race test.
    /// </summary>
    /// <returns>Chunks deleted.</returns>
    public static async Task<int> CollectChunksAsync(NpgsqlDataSource db, DateTimeOffset now, int batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await Data.Transient.RetryAsync(() => CollectChunksOnceAsync(db, now, batch, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> CollectChunksOnceAsync(NpgsqlDataSource db, DateTimeOffset now, int batch, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        var gone = new List<(Guid Account, Guid Pack, int Length)>();
        await using (var delete = new NpgsqlCommand("""
            WITH dead AS (
                SELECT k.account_id, k.chunk_id FROM chunks k
                WHERE k.refcount = 0 AND (k.pinned_until IS NULL OR k.pinned_until <= @now)
                  AND NOT EXISTS (
                      SELECT 1 FROM upload_session_chunks s JOIN upload_sessions u ON u.account_id = s.account_id AND u.upload_id = s.upload_id
                      WHERE s.account_id = k.account_id AND s.chunk_id = k.chunk_id AND u.committed_at IS NULL AND u.expires_at > @now)
                ORDER BY k.pinned_until NULLS FIRST
                LIMIT @batch FOR UPDATE OF k SKIP LOCKED)
            DELETE FROM chunks k USING dead WHERE k.account_id = dead.account_id AND k.chunk_id = dead.chunk_id AND k.refcount = 0
            RETURNING k.account_id, k.pack_id, k.length
            """, c, tx))
        {
            delete.Parameters.AddWithValue("now", now);
            delete.Parameters.AddWithValue("batch", batch);
            await using var r = await delete.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                gone.Add((r.GetGuid(0), r.GetGuid(1), r.GetInt32(2)));
            }
        }

        // Then their packs' live counts, pack rows locked in key order (as compaction does after its chunks).
        var perPack = gone.GroupBy(g => (g.Account, g.Pack)).Select(g => (g.Key.Account, g.Key.Pack, Bytes: g.Sum(x => (long)x.Length))).OrderBy(p => p.Account).ThenBy(p => p.Pack).ToList();
        if (perPack.Count > 0)
        {
            await using var live = new NpgsqlCommand("""
                SELECT 1 FROM packs WHERE (account_id, pack_id) IN (SELECT * FROM unnest(@accounts, @packs)) ORDER BY account_id, pack_id FOR UPDATE;
                UPDATE packs p SET live_bytes = p.live_bytes - t.b FROM unnest(@accounts, @packs, @bytes) AS t(a, p, b) WHERE p.account_id = t.a AND p.pack_id = t.p;
                """, c, tx);
            live.Parameters.AddWithValue("accounts", perPack.Select(p => p.Account).ToArray());
            live.Parameters.AddWithValue("packs", perPack.Select(p => p.Pack).ToArray());
            live.Parameters.AddWithValue("bytes", perPack.Select(p => p.Bytes).ToArray());
            await live.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return gone.Count;
    }

    /// <summary>Retires confirmed packs that no chunk calls home any more (their objects go after the grace period).</summary>
    /// <returns>Packs retired.</returns>
    public static async Task<int> RetireEmptyPacksAsync(NpgsqlDataSource db, DateTimeOffset now, int batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("""
            UPDATE packs p SET retired_at = @now, compact_until = NULL
            WHERE (p.account_id, p.pack_id) IN (
                SELECT q.account_id, q.pack_id FROM packs q
                WHERE q.state = 2 AND q.retired_at IS NULL AND q.live_bytes = 0
                  AND NOT EXISTS (SELECT 1 FROM chunks k WHERE k.account_id = q.account_id AND k.pack_id = q.pack_id)
                LIMIT @batch FOR UPDATE SKIP LOCKED)
            """);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("batch", batch);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Forgets packs retired at least <paramref name="grace"/> ago, queueing every copy of their objects for deletion.
    /// </summary>
    /// <returns>Packs forgotten.</returns>
    public static async Task<int> ForgetRetiredPacksAsync(NpgsqlDataSource db, DateTimeOffset now, TimeSpan grace, int batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var due = new List<(Guid Account, Guid Pack)>();
        await using (var find = new NpgsqlCommand("""
            SELECT p.account_id, p.pack_id FROM packs p
            WHERE p.retired_at <= @cutoff
              AND NOT EXISTS (SELECT 1 FROM chunks k WHERE k.account_id = p.account_id AND k.pack_id = p.pack_id)
            ORDER BY p.retired_at LIMIT @batch FOR UPDATE SKIP LOCKED
            """, c, tx))
        {
            find.Parameters.AddWithValue("cutoff", now - grace);
            find.Parameters.AddWithValue("batch", batch);
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                due.Add((r.GetGuid(0), r.GetGuid(1)));
            }
        }

        if (due.Count > 0)
        {
            await using var forget = new NpgsqlCommand("""
                WITH targets AS (SELECT * FROM unnest(@accounts, @packs) AS t(account_id, pack_id)),
                     objects AS (
                         SELECT p.store_id, p.object_key FROM packs p JOIN targets t USING (account_id, pack_id)
                         UNION
                         SELECT l.store_id, l.object_key FROM pack_locations l JOIN targets t USING (account_id, pack_id)),
                     queued AS (INSERT INTO object_deletions (store_id, object_key, reason, queued_at) SELECT store_id, object_key, 1, @now FROM objects)
                DELETE FROM packs p USING targets t WHERE p.account_id = t.account_id AND p.pack_id = t.pack_id
                """, c, tx);
            forget.Parameters.AddWithValue("accounts", due.Select(d => d.Account).ToArray());
            forget.Parameters.AddWithValue("packs", due.Select(d => d.Pack).ToArray());
            forget.Parameters.AddWithValue("now", now);
            await forget.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return due.Count;
    }

    /// <summary>
    /// The upload janitor: forgets packs planned but never confirmed (once their session is closed, or after
    /// <paramref name="plannedLifetime"/>), queueing their objects (a client may have uploaded them); deletes expired
    /// sessions and committed ones older than <paramref name="sessionLifetime"/>; and removes idempotency keys older than
    /// <paramref name="idempotencyLifetime"/>.
    /// </summary>
    /// <returns>Planned packs forgotten, sessions deleted and idempotency keys removed.</returns>
    public static async Task<(int Packs, int Sessions, int Keys)> SweepUploadsAsync(
        NpgsqlDataSource db, DateTimeOffset now, TimeSpan plannedLifetime, TimeSpan sessionLifetime, TimeSpan idempotencyLifetime, int batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        int packs, sessions, keys;

        // A planned pack can only be confirmed through its open session (TransferLedger), so once the session is closed
        // it never will be. Deleting the row is what stops a late confirmation, so the object is queued with it.
        await using (var cmd = db.CreateCommand("""
            WITH gone AS (
                DELETE FROM packs p WHERE (p.account_id, p.pack_id) IN (
                    SELECT q.account_id, q.pack_id FROM packs q
                    WHERE q.state = 1 AND (q.created_at <= @planned_cutoff OR NOT EXISTS (
                        SELECT 1 FROM upload_sessions u WHERE u.account_id = q.account_id AND u.upload_id = q.upload_id AND u.committed_at IS NULL AND u.expires_at > @now))
                    LIMIT @batch FOR UPDATE SKIP LOCKED)
                AND p.state = 1
                RETURNING p.store_id, p.object_key),
            queued AS (INSERT INTO object_deletions (store_id, object_key, reason, queued_at) SELECT store_id, object_key, 2, @now FROM gone)
            SELECT count(*) FROM gone
            """))
        {
            cmd.Parameters.AddWithValue("planned_cutoff", now - plannedLifetime);
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("batch", batch);
            packs = (int)(long)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        await using (var cmd = db.CreateCommand("""
            DELETE FROM upload_sessions u WHERE (u.account_id, u.upload_id) IN (
                SELECT s.account_id, s.upload_id FROM upload_sessions s
                WHERE (s.committed_at IS NULL AND s.expires_at <= @now) OR s.committed_at <= @session_cutoff
                LIMIT @batch FOR UPDATE SKIP LOCKED)
            """))
        {
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("session_cutoff", now - sessionLifetime);
            cmd.Parameters.AddWithValue("batch", batch);
            sessions = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var cmd = db.CreateCommand("""
            DELETE FROM commit_requests r WHERE (r.account_id, r.idempotency_key) IN (
                SELECT q.account_id, q.idempotency_key FROM commit_requests q WHERE q.created_at <= @cutoff LIMIT @batch FOR UPDATE SKIP LOCKED)
            """))
        {
            cmd.Parameters.AddWithValue("cutoff", now - idempotencyLifetime);
            cmd.Parameters.AddWithValue("batch", batch);
            keys = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return (packs, sessions, keys);
    }

    /// <summary>
    /// Forgets manifest pages that no version needs: their version is gone (purged or past retention) or was never
    /// committed, and no open upload session is still writing them. Queues their objects.
    /// </summary>
    /// <returns>Pages forgotten.</returns>
    public static async Task<int> CollectManifestPagesAsync(NpgsqlDataSource db, DateTimeOffset now, int batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("""
            WITH gone AS (
                DELETE FROM manifest_pages m WHERE (m.account_id, m.version_id, m.page_index) IN (
                    SELECT p.account_id, p.version_id, p.page_index FROM manifest_pages p
                    WHERE NOT EXISTS (SELECT 1 FROM versions v WHERE v.account_id = p.account_id AND v.version_id = p.version_id)
                      AND NOT EXISTS (SELECT 1 FROM upload_sessions u WHERE u.account_id = p.account_id AND u.upload_id = p.upload_id AND u.committed_at IS NULL AND u.expires_at > @now)
                    LIMIT @batch FOR UPDATE SKIP LOCKED)
                RETURNING m.store_id, m.object_key),
            queued AS (INSERT INTO object_deletions (store_id, object_key, reason, queued_at) SELECT store_id, object_key, 3, @now FROM gone)
            SELECT count(*) FROM gone
            """);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("batch", batch);
        return (int)(long)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>
    /// Deletes queued objects from their stores. A failure (store down, unknown store) leaves the entry for the next pass
    /// with its attempt count raised; entries are tried fewest-attempts first, so one stuck store doesn't block others.
    /// </summary>
    /// <returns>Objects deleted and failures.</returns>
    public static async Task<(int Deleted, int Failed)> DeleteQueuedObjectsAsync(NpgsqlDataSource db, IMaintenanceStores stores, int batch, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(stores);
        await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var work = new List<(long Id, string Store, string Key)>();
        await using (var find = new NpgsqlCommand("SELECT id, store_id, object_key FROM object_deletions ORDER BY attempts, id LIMIT @batch FOR UPDATE SKIP LOCKED", c, tx))
        {
            find.Parameters.AddWithValue("batch", batch);
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                work.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
            }
        }

        var done = new List<long>();
        var failed = new List<(long Id, string Error)>();
        foreach (var (id, storeId, key) in work)
        {
            try
            {
                var store = await stores.GetAsync(storeId, cancellationToken).ConfigureAwait(false);
                await store.DeleteAsync(new BlobKey(key), cancellationToken).ConfigureAwait(false);
                done.Add(id);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failed.Add((id, e.GetType().Name));
                LogDeleteFailed(logger, storeId, e.GetType().Name);
            }
        }

        await using (var remove = new NpgsqlCommand("DELETE FROM object_deletions WHERE id = ANY(@ids)", c, tx))
        {
            remove.Parameters.AddWithValue("ids", done.ToArray());
            await remove.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var retry = new NpgsqlCommand("UPDATE object_deletions d SET attempts = d.attempts + 1, last_error = f.e FROM unnest(@ids, @errors) AS f(id, e) WHERE d.id = f.id", c, tx))
        {
            retry.Parameters.AddWithValue("ids", failed.Select(f => f.Id).ToArray());
            retry.Parameters.AddWithValue("errors", failed.Select(f => f.Error[..Math.Min(f.Error.Length, 200)]).ToArray());
            await retry.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (done.Count, failed.Count);
    }

    [LoggerMessage(EventId = 4201, Level = LogLevel.Warning, Message = "Couldn't delete an object from store {StoreId} ({Error}); it stays queued.")]
    private static partial void LogDeleteFailed(ILogger logger, string storeId, string error);
}

using DataSynx.Core.Crypto;
using DataSynx.Secrets;
using DataSynx.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DataSynx.Maintenance;

/// <summary>
/// Writes the daily disaster-recovery exports (F-4.10): each account whose namespace changed since its last export, and
/// whose last export is at least <see cref="MaintenanceOptions.ExportInterval"/> old, is exported to the export store
/// (or the account's write store) under <c>exports/&lt;account&gt;/</c>. Only the newest
/// <see cref="MaintenanceOptions.ExportsKept"/> are kept per account; older ones are deleted through the deletion queue.
/// Several workers can run this at once: an account is exported by one at a time (an advisory lock).
/// </summary>
public static partial class ExportScheduler
{
    /// <summary>Exports a batch of due accounts. Returns how many were exported.</summary>
    public static async Task<int> ExportDueAsync(NpgsqlDataSource db, ServerSecretProtector protector, IMaintenanceStores stores, MaintenanceOptions options, DateTimeOffset now, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(options);
        var due = new List<(Guid Account, long Seq)>();
        await using (var find = db.CreateCommand("""
            SELECT h.account_id, h.seq FROM namespace_heads h
            LEFT JOIN LATERAL (SELECT e.seq, e.created_at FROM namespace_exports e WHERE e.account_id = h.account_id ORDER BY e.created_at DESC LIMIT 1) last ON true
            WHERE last.created_at IS NULL OR (last.created_at <= @cutoff AND last.seq <> h.seq)
            ORDER BY last.created_at NULLS FIRST
            LIMIT @batch
            """))
        {
            find.Parameters.AddWithValue("cutoff", now - options.ExportInterval);
            find.Parameters.AddWithValue("batch", Math.Max(1, options.ExportBatchSize));
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                due.Add((r.GetGuid(0), r.GetInt64(1)));
            }
        }

        var exported = 0;
        foreach (var (account, _) in due)
        {
            try
            {
                if (await ExportOneAsync(db, protector, stores, options, account, now, cancellationToken).ConfigureAwait(false))
                {
                    exported++;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogExportFailed(logger, account, e.GetType().Name);
            }
        }

        return exported;
    }

    private static async Task<bool> ExportOneAsync(NpgsqlDataSource db, ServerSecretProtector protector, IMaintenanceStores stores, MaintenanceOptions options, Guid account, DateTimeOffset now, CancellationToken ct)
    {
        // One worker per account: held for the export on this connection, released when it closes.
        await using var lockConnection = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (var tryLock = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended('dsx-export:' || @a::text, 0))", lockConnection))
        {
            tryLock.Parameters.AddWithValue("a", account);
            if (await tryLock.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
            {
                return false;
            }
        }

        var store = options.ExportStoreId is { Length: > 0 } id
            ? await stores.GetAsync(id, ct).ConfigureAwait(false)
            : await stores.WriteStoreAsync(account, ct).ConfigureAwait(false);
        var exportId = Guid.CreateVersion7();
        var temp = Path.Combine(Path.GetTempPath(), "dsx-export-" + exportId.ToString("N"));
        await using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        var summary = await NamespaceExporter.ExportAsync(db, protector, account, file, now, ct).ConfigureAwait(false);
        file.Position = 0;
        var (checksum, size) = await BlobChecksum.ComputeAsync(file, ct).ConfigureAwait(false);
        file.Position = 0;
        var key = FormattableString.Invariant($"exports/{account:N}/{now.UtcDateTime:yyyyMMdd'-'HHmmss}-{summary.Seq}.dsxe"); // sorts by time
        await store.WriteAsync(new BlobKey(key), file, size, checksum, ct).ConfigureAwait(false);

        // Record it, then retire all but the newest few (queued for deletion in the same transaction).
        await using var c = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var record = new NpgsqlCommand("""
            INSERT INTO namespace_exports (account_id, export_id, store_id, object_key, seq, schema, rows, size_bytes, created_at, key_provider, key_id)
            VALUES (@a, @e, @s, @k, @seq, @schema, @rows, @size, @now, @kp, @kid);
            WITH old AS (
                DELETE FROM namespace_exports WHERE account_id = @a AND export_id IN (
                    SELECT export_id FROM namespace_exports WHERE account_id = @a ORDER BY created_at DESC, export_id DESC OFFSET @kept)
                RETURNING store_id, object_key)
            INSERT INTO object_deletions (store_id, object_key, reason, queued_at) SELECT store_id, object_key, 4, @now FROM old;
            """, c, tx))
        {
            record.Parameters.AddWithValue("a", account);
            record.Parameters.AddWithValue("e", exportId);
            record.Parameters.AddWithValue("s", store.Id.Value);
            record.Parameters.AddWithValue("k", key);
            record.Parameters.AddWithValue("seq", summary.Seq);
            record.Parameters.AddWithValue("schema", summary.Schema);
            record.Parameters.AddWithValue("rows", summary.Rows);
            record.Parameters.AddWithValue("size", size);
            record.Parameters.AddWithValue("now", now);
            record.Parameters.AddWithValue("kept", Math.Max(1, options.ExportsKept));
            record.Parameters.AddWithValue("kp", summary.KeyProvider!);
            record.Parameters.AddWithValue("kid", summary.KeyId!);
            await record.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(EventId = 4207, Level = LogLevel.Error, Message = "The disaster-recovery export of account {AccountId} failed ({Error}); it will be retried.")]
    private static partial void LogExportFailed(ILogger logger, Guid accountId, string error);
}

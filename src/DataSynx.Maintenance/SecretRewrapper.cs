using DataSynx.Core.Crypto;
using DataSynx.Secrets;
using DataSynx.Storage;
using DataSynx.Storage.Registry;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace DataSynx.Maintenance;

/// <summary>What one re-wrap step did.</summary>
/// <param name="Rewrapped">Envelopes and exports moved onto the active master key.</param>
/// <param name="Failed">Ones that couldn't be opened (logged; tried again next pass).</param>
/// <param name="Left">Still on another key after this step (0 once a move or rotation is finished).</param>
public sealed record RewrapResult(int Rewrapped, int Failed, long Left);

/// <summary>
/// Moves every stored server secret onto the active master key (F-2.6 rotation, F-2.10 provider moves): the envelopes
/// in <see cref="Columns"/>, and the headers of disaster-recovery exports. Only each 32-byte data key is re-wrapped; the
/// secrets, and the exports' frames, are never decrypted. Safe on several workers at once: a row is only replaced if it
/// still holds the envelope that was re-wrapped, and an export is only swapped for its re-written copy while its row
/// still points at the original. The step's <see cref="RewrapResult.Left"/> is what the runbook waits on before the old
/// key, or the previous provider, is removed.
/// </summary>
public static partial class SecretRewrapper
{
    /// <summary>
    /// Every column holding a server-secret envelope, with its key column and the purpose its rows were protected for.
    /// A test checks this against the schema, so a new envelope column can't be missed.
    /// </summary>
    public static IReadOnlyList<(string Table, string Key, string Column, Func<object, string> Purpose)> Columns { get; } =
    [
        ("server_secrets", "purpose", "envelope", k => (string)k),
        ("mfa_totp", "account_id", "secret_enc", k => SecretPurposes.TotpSecret((Guid)k)),
        ("admins", "id", "totp_secret_enc", k => SecretPurposes.AdminTotpSecret((Guid)k)),
        ("stores", "id", "credentials_enc", k => SecretPurposes.StoreCredentials((string)k)),
    ];

    /// <summary>Re-wraps up to <paramref name="batch"/> envelopes per column and <paramref name="batch"/> exports.</summary>
    public static async Task<RewrapResult> RewrapAsync(NpgsqlDataSource db, ServerSecretProtector protector, IMaintenanceStores stores, int batch, DateTimeOffset now, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(protector);
        await protector.Provider.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var prefix = protector.CurrentPrefix();
        int rewrapped = 0, failed = 0;
        foreach (var (table, key, column, purposeOf) in Columns)
        {
            var due = new List<(object Key, byte[] Envelope)>();
            await using (var find = db.CreateCommand($"SELECT {key}, {column} FROM {table} WHERE {column} IS NOT NULL AND substring({column} from 1 for @n) <> @prefix ORDER BY {key} LIMIT @batch"))
            {
                find.Parameters.AddWithValue("n", prefix.Length);
                find.Parameters.AddWithValue("prefix", NpgsqlDbType.Bytea, prefix);
                find.Parameters.AddWithValue("batch", Math.Max(1, batch));
                await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    due.Add((r.GetValue(0), (byte[])r[1]));
                }
            }

            foreach (var (id, envelope) in due)
            {
                byte[] moved;
                try
                {
                    moved = await protector.RewrapAsync(purposeOf(id), envelope, cancellationToken).ConfigureAwait(false);
                }
                catch (ServerSecretException e)
                {
                    failed++;
                    LogSecretFailed(logger, table, e.Message);
                    continue;
                }

                await using var update = db.CreateCommand($"UPDATE {table} SET {column} = @moved WHERE {key} = @k AND {column} = @old");
                update.Parameters.AddWithValue("moved", moved);
                update.Parameters.AddWithValue("k", id);
                update.Parameters.AddWithValue("old", envelope);
                rewrapped += await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        var (exportsMoved, exportsFailed) = await RewrapExportsAsync(db, protector, stores, batch, now, logger, cancellationToken).ConfigureAwait(false);
        rewrapped += exportsMoved;
        failed += exportsFailed;
        var left = await LeftAsync(db, protector, cancellationToken).ConfigureAwait(false);
        if (rewrapped > 0 || failed > 0)
        {
            LogRewrapped(logger, rewrapped, failed, left, protector.Provider.Name, protector.Provider.ActiveKeyId);
        }

        return new RewrapResult(rewrapped, failed, left);
    }

    /// <summary>How many envelopes and exports aren't on the active master key yet.</summary>
    public static async Task<long> LeftAsync(NpgsqlDataSource db, ServerSecretProtector protector, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(protector);
        var prefix = protector.CurrentPrefix();
        var counts = string.Join(" + ", Columns.Select(c => $"(SELECT count(*) FROM {c.Table} WHERE {c.Column} IS NOT NULL AND substring({c.Column} from 1 for @n) <> @prefix)"));
        await using var cmd = db.CreateCommand($"""
            SELECT {counts}
                 + (SELECT count(*) FROM namespace_exports WHERE key_provider IS DISTINCT FROM @provider OR key_id IS DISTINCT FROM @key)
            """);
        cmd.Parameters.AddWithValue("n", prefix.Length);
        cmd.Parameters.AddWithValue("prefix", NpgsqlDbType.Bytea, prefix);
        cmd.Parameters.AddWithValue("provider", protector.Provider.Name);
        cmd.Parameters.AddWithValue("key", protector.Provider.ActiveKeyId);
        return (long)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private static async Task<(int Moved, int Failed)> RewrapExportsAsync(NpgsqlDataSource db, ServerSecretProtector protector, IMaintenanceStores stores, int batch, DateTimeOffset now, ILogger logger, CancellationToken ct)
    {
        var due = new List<(Guid Account, Guid Export, string Store, string Key)>();
        await using (var find = db.CreateCommand("""
            SELECT account_id, export_id, store_id, object_key FROM namespace_exports
            WHERE key_provider IS DISTINCT FROM @provider OR key_id IS DISTINCT FROM @key
            ORDER BY created_at LIMIT @batch
            """))
        {
            find.Parameters.AddWithValue("provider", protector.Provider.Name);
            find.Parameters.AddWithValue("key", protector.Provider.ActiveKeyId);
            find.Parameters.AddWithValue("batch", Math.Max(1, batch));
            await using var r = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                due.Add((r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3)));
            }
        }

        int moved = 0, failed = 0;
        foreach (var (account, export, storeId, key) in due)
        {
            try
            {
                if (await RewrapExportAsync(db, protector, await stores.GetAsync(storeId, ct).ConfigureAwait(false), account, export, key, now, ct).ConfigureAwait(false))
                {
                    moved++;
                }
            }
            catch (Exception e) when (e is ServerSecretException or InvalidDataException or StoreUnavailableException or IOException or BlobStoreException)
            {
                failed++;
                LogExportFailed(logger, account, e.GetType().Name);
            }
        }

        return (moved, failed);
    }

    // True if the export was re-written (or found already current and recorded as such).
    private static async Task<bool> RewrapExportAsync(NpgsqlDataSource db, ServerSecretProtector protector, IBlobStore store, Guid account, Guid export, string key, DateTimeOffset now, CancellationToken ct)
    {
        // Rows from before migration 0027 don't say which key they're on: one may already be current.
        byte[] wrapped;
        await using (var head = await store.OpenReadAsync(new BlobKey(key), null, ct).ConfigureAwait(false))
        {
            (_, wrapped) = await ExportCipher.ReadHeaderAsync(head, ct).ConfigureAwait(false);
        }

        if (protector.IsCurrent(wrapped))
        {
            return await RecordAsync(db, store.Id.Value, account, export, key, key, null, protector, now, ct).ConfigureAwait(false);
        }

        var temp = Path.Combine(Path.GetTempPath(), "dsx-rewrap-" + Guid.NewGuid().ToString("N"));
        await using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await using (var source = await store.OpenReadAsync(new BlobKey(key), null, ct).ConfigureAwait(false))
        {
            await ExportCipher.CopyWithKeyAsync(source, file, old => protector.RewrapAsync(ExportCipher.Purpose(account), old, ct), ct).ConfigureAwait(false);
        }

        file.Position = 0;
        var (checksum, size) = await BlobChecksum.ComputeAsync(file, ct).ConfigureAwait(false);
        file.Position = 0;

        // A new object beside the old one (same prefix, so it still sorts by time); the old one goes once the row points
        // here. "…-rw<time>.dsxe", replacing an earlier "-rw" suffix.
        var stem = key.EndsWith(".dsxe", StringComparison.Ordinal) ? key[..^5] : key;
        var at = stem.LastIndexOf("-rw", StringComparison.Ordinal);
        stem = at > stem.LastIndexOf('/') ? stem[..at] : stem;
        var newKey = FormattableString.Invariant($"{stem}-rw{now.ToUnixTimeMilliseconds()}.dsxe");
        if (newKey == key)
        {
            newKey = FormattableString.Invariant($"{stem}-rw{now.ToUnixTimeMilliseconds()}{Guid.NewGuid().ToString("N")[..6]}.dsxe");
        }

        await store.WriteAsync(new BlobKey(newKey), file, size, checksum, ct).ConfigureAwait(false);
        return await RecordAsync(db, store.Id.Value, account, export, key, newKey, size, protector, now, ct).ConfigureAwait(false);
    }

    private static async Task<bool> RecordAsync(NpgsqlDataSource db, string storeId, Guid account, Guid export, string oldKey, string newKey, long? size, ServerSecretProtector protector, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        bool swapped;
        await using (var update = new NpgsqlCommand("""
            UPDATE namespace_exports SET object_key = @new, size_bytes = coalesce(@size, size_bytes), key_provider = @provider, key_id = @key
            WHERE account_id = @a AND export_id = @e AND object_key = @old
            """, c, tx))
        {
            update.Parameters.AddWithValue("new", newKey);
            update.Parameters.AddWithValue("size", NpgsqlDbType.Bigint, (object?)size ?? DBNull.Value);
            update.Parameters.AddWithValue("provider", protector.Provider.Name);
            update.Parameters.AddWithValue("key", protector.Provider.ActiveKeyId);
            update.Parameters.AddWithValue("a", account);
            update.Parameters.AddWithValue("e", export);
            update.Parameters.AddWithValue("old", oldKey);
            swapped = await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }

        if (newKey != oldKey)
        {
            // Swapped: the original goes. Not swapped (the export was retired meanwhile, or another worker got there
            // first): the copy goes instead.
            await using var queue = new NpgsqlCommand("INSERT INTO object_deletions (store_id, object_key, reason, queued_at) VALUES (@s, @k, 4, @now)", c, tx);
            queue.Parameters.AddWithValue("s", storeId);
            queue.Parameters.AddWithValue("k", swapped ? oldKey : newKey);
            queue.Parameters.AddWithValue("now", now);
            await queue.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return swapped;
    }

    [LoggerMessage(EventId = 4230, Level = LogLevel.Information, Message = "Server secrets: {Rewrapped} moved onto key provider {Provider} key {KeyId}, {Failed} couldn't be opened, {Left} still on another key.")]
    private static partial void LogRewrapped(ILogger logger, int rewrapped, int failed, long left, string provider, string keyId);

    [LoggerMessage(EventId = 4231, Level = LogLevel.Error, Message = "A server secret in {Table} couldn't be re-wrapped: {Reason}")]
    private static partial void LogSecretFailed(ILogger logger, string table, string reason);

    [LoggerMessage(EventId = 4232, Level = LogLevel.Error, Message = "An export of account {AccountId} couldn't be re-wrapped ({Error}); it will be retried.")]
    private static partial void LogExportFailed(ILogger logger, Guid accountId, string error);
}

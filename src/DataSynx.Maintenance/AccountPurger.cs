using System.Globalization;
using System.Text.Json;
using DataSynx.Data;
using DataSynx.Data.Nodes;
using DataSynx.Mail;
using DataSynx.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DataSynx.Maintenance;

/// <summary>
/// Deleting accounts once their grace period is over (F-3.9, D-69), as steps of the maintenance pass, each idempotent
/// and safe on several workers at once:
/// <list type="number">
/// <item>the day-before reminder email;</item>
/// <item>the purge, one account per transaction: its shares (and re-shares made through them) end, every object it
/// stores is queued for deletion (the pass's object step deletes them), and its rows are deleted;</item>
/// <item>the recipients of the ended shares have their mounts sent to their trash, as a revoke does;</item>
/// <item>the check that nothing is left: no rows in the database, nothing queued, and nothing under the account's
/// prefixes in any store. Then the last email goes and the address is forgotten.</item>
/// </list>
/// The daily usage records (D-31) are kept, with the account ID only; so is the admin audit trail.
/// </summary>
public static partial class AccountPurger
{
    /// <summary>Why an object was queued: it belonged to a deleted account.</summary>
    public const short DeletedAccountReason = 5;

    /// <summary>Queues the reminder for accounts deleted within a day. Returns how many.</summary>
    public static async Task<int> RemindAsync(NpgsqlDataSource db, AccountDeletionEmails emails, DateTimeOffset now, int batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(emails);
        await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var due = new List<(string Email, DateTimeOffset Requested)>();
        await using (var cmd = new NpgsqlCommand("""
            WITH due AS (
                SELECT id FROM accounts
                WHERE deletion_requested_at IS NOT NULL AND deletion_reminded_at IS NULL
                  AND deletion_requested_at <= @remindFrom AND deletion_requested_at > @purgeFrom
                ORDER BY deletion_requested_at LIMIT @batch FOR UPDATE SKIP LOCKED)
            UPDATE accounts a SET deletion_reminded_at = @now FROM due WHERE a.id = due.id
            RETURNING a.email_normalized, a.deletion_requested_at
            """, c, tx))
        {
            cmd.Parameters.AddWithValue("remindFrom", now - AccountDeletionPolicy.GracePeriod + AccountDeletionPolicy.ReminderBefore);
            cmd.Parameters.AddWithValue("purgeFrom", now - AccountDeletionPolicy.GracePeriod);
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("batch", batch);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                due.Add((r.GetString(0), r.GetFieldValue<DateTimeOffset>(1)));
            }
        }

        foreach (var (email, requested) in due)
        {
            await EmailOutbox.EnqueueAsync(c, tx, EmailKind.AccountDeletionReminder, emails.Reminder(email, AccountDeletionPolicy.DeletesAt(requested)), cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return due.Count;
    }

    /// <summary>Purges the next account whose grace period is over. Returns its ID, or null if none is due.</summary>
    public static async Task<Guid?> PurgeNextAsync(NpgsqlDataSource db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await Transient.RetryAsync(() => PurgeNextOnceAsync(db, now, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Guid?> PurgeNextOnceAsync(NpgsqlDataSource db, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        Guid account;
        string email;
        DateTimeOffset requested;
        await using (var find = new NpgsqlCommand("""
            SELECT id, email_normalized, deletion_requested_at FROM accounts
            WHERE deletion_requested_at <= @cutoff ORDER BY deletion_requested_at LIMIT 1 FOR UPDATE SKIP LOCKED
            """, c, tx))
        {
            find.Parameters.AddWithValue("cutoff", now - AccountDeletionPolicy.GracePeriod);
            await using var r = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            (account, email, requested) = (r.GetGuid(0), r.GetString(1), r.GetFieldValue<DateTimeOffset>(2));
        }

        // Its shares end as a revoke ends them, re-shares made through them too (their rows go with the account's).
        var live = new List<Guid>();
        await using (var shares = new NpgsqlCommand("""
            SELECT share_id FROM shares WHERE (owner_account_id = @a OR granter_account_id = @a) AND status IN (1, 2, 3)
            ORDER BY share_id FOR UPDATE
            """, c, tx))
        {
            shares.Parameters.AddWithValue("a", account);
            await using var r = await shares.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                live.Add(r.GetGuid(0));
            }
        }

        var ended = new HashSet<Guid>();
        foreach (var share in live)
        {
            ended.UnionWith(await ShareEnding.EndCascadeAsync(c, tx, share, includeSelf: true, ShareEnding.RevokedStatus, now, ct).ConfigureAwait(false));
        }

        // Every object it stores, wherever: queued in this transaction, so none is ever forgotten untracked.
        await Exec(c, tx, """
            INSERT INTO object_deletions (store_id, object_key, reason, queued_at)
            SELECT DISTINCT store_id, object_key, @reason, @now FROM (
                SELECT store_id, object_key FROM packs WHERE account_id = @a
                UNION SELECT store_id, object_key FROM pack_locations WHERE account_id = @a
                UNION SELECT store_id, object_key FROM manifest_pages WHERE account_id = @a
                UNION SELECT store_id, object_key FROM namespace_exports WHERE account_id = @a) o
            """, ct, ("a", account), ("reason", DeletedAccountReason), ("now", now)).ConfigureAwait(false);

        // Rows without a foreign key to the account; everything else goes with its row (ON DELETE CASCADE).
        await Exec(c, tx, "DELETE FROM manifest_pages WHERE account_id = @a", ct, ("a", account)).ConfigureAwait(false);
        await Exec(c, tx, "DELETE FROM namespace_exports WHERE account_id = @a", ct, ("a", account)).ConfigureAwait(false);
        await Exec(c, tx, """
            INSERT INTO account_deletions (account_id, email, requested_at, purged_at, ended_shares) VALUES (@a, @e, @r, @now, @ended)
            ON CONFLICT (account_id) DO NOTHING
            """, ct, ("a", account), ("e", email), ("r", requested), ("now", now), ("ended", ended.Order().ToArray())).ConfigureAwait(false);
        await Exec(c, tx, "DELETE FROM accounts WHERE id = @a", ct, ("a", account)).ConfigureAwait(false);
        await Exec(c, tx, """
            INSERT INTO admin_audit (admin_id, action, target, outcome, details, at) VALUES (NULL, 'users.deleted', @t, 1, @d::jsonb, @now)
            """, ct, ("t", "account:" + account.ToString("D")),
            ("d", JsonSerializer.Serialize(new { requested_at = requested.ToString("O", CultureInfo.InvariantCulture), shares_ended = ended.Count })), ("now", now)).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return account;
    }

    /// <summary>Sends the mounts of shares ended by purges to their recipients' trash. Returns how many purges were finished.</summary>
    public static async Task<int> TrashEndedMountsAsync(NpgsqlDataSource db, TimeProvider time, int batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var work = new List<(Guid Account, Guid[] Shares)>();
        await using (var cmd = db.CreateCommand("SELECT account_id, ended_shares FROM account_deletions WHERE cardinality(ended_shares) > 0 ORDER BY purged_at LIMIT @batch"))
        {
            cmd.Parameters.AddWithValue("batch", batch);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                work.Add((r.GetGuid(0), r.GetFieldValue<Guid[]>(1)));
            }
        }

        foreach (var (account, shares) in work)
        {
            await ShareEnding.TrashMountsAsync(db, shares, time, cancellationToken).ConfigureAwait(false);
            await using var done = db.CreateCommand("UPDATE account_deletions SET ended_shares = '{}' WHERE account_id = @a");
            done.Parameters.AddWithValue("a", account);
            await done.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return work.Count;
    }

    /// <summary>
    /// Checks purged accounts that aren't confirmed gone yet. Returns how many were confirmed; one with something left
    /// (an object still queued, a store that couldn't be listed) is checked again next pass, with the problem recorded.
    /// </summary>
    public static async Task<int> VerifyAsync(NpgsqlDataSource db, IMaintenanceStores stores, AccountDeletionEmails emails, DateTimeOffset now, int batch, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(stores);
        ArgumentNullException.ThrowIfNull(emails);
        var pending = new List<Guid>();
        await using (var cmd = db.CreateCommand("SELECT account_id FROM account_deletions WHERE verified_at IS NULL AND cardinality(ended_shares) = 0 ORDER BY purged_at LIMIT @batch"))
        {
            cmd.Parameters.AddWithValue("batch", batch);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                pending.Add(r.GetGuid(0));
            }
        }

        var storeIds = new List<string>();
        if (pending.Count > 0)
        {
            await using var cmd = db.CreateCommand("SELECT id FROM stores ORDER BY id");
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                storeIds.Add(r.GetString(0));
            }
        }

        var verified = 0;
        foreach (var account in pending)
        {
            var problem = await ProblemAsync(db, stores, storeIds, account, cancellationToken).ConfigureAwait(false);
            await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (problem is not null)
            {
                await Exec(c, tx, "UPDATE account_deletions SET last_check_problem = @p WHERE account_id = @a", cancellationToken, ("p", problem), ("a", account)).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                LogNotYetGone(logger, account, problem);
                continue;
            }

            string? email;
            await using (var read = new NpgsqlCommand("SELECT email FROM account_deletions WHERE account_id = @a AND verified_at IS NULL FOR UPDATE", c, tx))
            {
                read.Parameters.AddWithValue("a", account);
                var found = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (found is null)
                {
                    continue; // another worker confirmed it meanwhile
                }

                email = found as string;
            }

            await Exec(c, tx, "UPDATE account_deletions SET verified_at = @now, last_check_problem = NULL, email = NULL WHERE account_id = @a", cancellationToken, ("now", now), ("a", account)).ConfigureAwait(false);
            if (email is not null)
            {
                await EmailOutbox.EnqueueAsync(c, tx, EmailKind.AccountDeleted, emails.Deleted(email), cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            LogGone(logger, account);
            verified++;
        }

        return verified;
    }

    /// <summary>What's left of an account, in words for operators (no keys or addresses), or null if nothing.</summary>
    private static async Task<string?> ProblemAsync(NpgsqlDataSource db, IMaintenanceStores stores, IReadOnlyList<string> storeIds, Guid account, CancellationToken ct)
    {
        await using (var rows = db.CreateCommand("""
            SELECT t FROM (VALUES
                ('accounts', EXISTS (SELECT 1 FROM accounts WHERE id = @a)),
                ('devices', EXISTS (SELECT 1 FROM devices WHERE account_id = @a)),
                ('sessions', EXISTS (SELECT 1 FROM sessions WHERE account_id = @a)),
                ('audit_log', EXISTS (SELECT 1 FROM audit_log WHERE account_id = @a)),
                ('nodes', EXISTS (SELECT 1 FROM nodes WHERE account_id = @a)),
                ('versions', EXISTS (SELECT 1 FROM versions WHERE account_id = @a)),
                ('journal', EXISTS (SELECT 1 FROM journal WHERE account_id = @a)),
                ('chunks', EXISTS (SELECT 1 FROM chunks WHERE account_id = @a)),
                ('packs', EXISTS (SELECT 1 FROM packs WHERE account_id = @a)),
                ('pack_locations', EXISTS (SELECT 1 FROM pack_locations WHERE account_id = @a)),
                ('manifest_pages', EXISTS (SELECT 1 FROM manifest_pages WHERE account_id = @a)),
                ('upload_sessions', EXISTS (SELECT 1 FROM upload_sessions WHERE account_id = @a)),
                ('namespace_exports', EXISTS (SELECT 1 FROM namespace_exports WHERE account_id = @a)),
                ('shares', EXISTS (SELECT 1 FROM shares WHERE @a IN (owner_account_id, granter_account_id, recipient_account_id))),
                ('links', EXISTS (SELECT 1 FROM links WHERE @a IN (owner_account_id, created_by))),
                ('usage_current', EXISTS (SELECT 1 FROM usage_current WHERE account_id = @a))) AS v(t, left_over)
            WHERE left_over ORDER BY t LIMIT 1
            """))
        {
            rows.Parameters.AddWithValue("a", account);
            if (await rows.ExecuteScalarAsync(ct).ConfigureAwait(false) is string table)
            {
                return $"rows left in {table}";
            }
        }

        var prefixes = Prefixes(account);
        await using (var queued = db.CreateCommand("SELECT count(*) FROM object_deletions WHERE object_key LIKE ANY(@p)"))
        {
            queued.Parameters.AddWithValue("p", prefixes.Select(p => p + "%").ToArray());
            if (await queued.ExecuteScalarAsync(ct).ConfigureAwait(false) is long n and > 0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{n} objects still queued for deletion");
            }
        }

        foreach (var storeId in storeIds)
        {
            try
            {
                var store = await stores.GetAsync(storeId, ct).ConfigureAwait(false);
                foreach (var prefix in prefixes)
                {
                    await foreach (var _ in store.ListAsync(prefix, ct).ConfigureAwait(false))
                    {
                        return $"objects left in store {storeId}";
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return $"store {storeId} couldn't be checked ({e.GetType().Name})";
            }
        }

        return null;
    }

    /// <summary>Where an account's objects live in a store (TransferLedger, ExportScheduler).</summary>
    internal static string[] Prefixes(Guid account) =>
        [$"packs/{account:N}/", $"manifests/{account:N}/", $"exports/{account:N}/"];

    private static async Task Exec(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] p)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx);
        foreach (var (name, value) in p)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    [LoggerMessage(EventId = 4220, Level = LogLevel.Information, Message = "Deleted account {AccountId} is gone: nothing left in the database or any store.")]
    private static partial void LogGone(ILogger logger, Guid accountId);

    [LoggerMessage(EventId = 4221, Level = LogLevel.Information, Message = "Deleted account {AccountId} isn't gone yet: {Problem}. Checked again next pass.")]
    private static partial void LogNotYetGone(ILogger logger, Guid accountId, string problem);
}

using Npgsql;

namespace DataSynx.Data.Usage;

/// <summary>What a quota counts.</summary>
public enum QuotaBasis : short
{
    /// <summary>The sum of file sizes the user sees (current versions and history, before dedup).</summary>
    Logical = 1,

    /// <summary>The encrypted bytes actually stored for the account, after per-lineage dedup (what storage costs).</summary>
    Physical = 2,
}

/// <summary>A tier: the defaults an account inherits.</summary>
public sealed record Tier(string Id, string DisplayName, long? QuotaBytes, QuotaBasis QuotaBasis, long? MaxFileBytes, int VersionRetentionDays);

/// <summary>An account's quota position right now.</summary>
/// <param name="Tier">The account's tier.</param>
/// <param name="QuotaBytes">The quota in force: the account's override if set, else the tier's. Null means unlimited.</param>
/// <param name="LogicalBytes">Current logical usage.</param>
/// <param name="PhysicalBytes">Current physical usage.</param>
public sealed record QuotaStatus(Tier Tier, long? QuotaBytes, long LogicalBytes, long PhysicalBytes)
{
    /// <summary>Usage on the tier's basis.</summary>
    public long UsedBytes => Tier.QuotaBasis == QuotaBasis.Logical ? LogicalBytes : PhysicalBytes;

    /// <summary>Bytes left (null if unlimited; never negative).</summary>
    public long? RemainingBytes => QuotaBytes is { } q ? Math.Max(0, q - UsedBytes) : null;
}

/// <summary>Why an upload doesn't fit.</summary>
public enum QuotaRefusal
{
    /// <summary>It would take the account over its quota.</summary>
    OverQuota,

    /// <summary>One file is larger than the tier allows.</summary>
    FileTooLarge,
}

/// <summary>An upload doesn't fit. The message is safe to show the user.</summary>
public sealed class QuotaExceededException(QuotaRefusal reason, string message) : Exception(message)
{
    /// <summary>The reason.</summary>
    public QuotaRefusal Reason { get; } = reason;
}

/// <summary>
/// Tiers and quotas (F-3.8, D-44). The quota in force is the account's override if set, else its tier's; it counts
/// logical or physical bytes as the tier says. <see cref="EnsureFitsAsync"/> is what upload preparation and commit
/// call (F-4.4, F-4.8); it locks the account's counters, so concurrent uploads can't both squeeze into the last bytes.
/// </summary>
public static class Quotas
{
    /// <summary>A tier by ID, or null.</summary>
    public static async Task<Tier?> GetTierAsync(NpgsqlDataSource db, string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("SELECT id, display_name, quota_bytes, quota_basis, max_file_bytes, version_retention_days FROM tiers WHERE id = @id");
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadTier(r, 0) : null;
    }

    /// <summary>The account's quota position (no locks).</summary>
    public static async Task<QuotaStatus> StatusAsync(NpgsqlDataSource db, Guid accountId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadStatusAsync(connection, null, accountId, lockCounters: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses an upload that would exceed the quota or the tier's file-size limit. Call inside the transaction that
    /// records the upload: the account's counter row is locked until it ends.
    /// </summary>
    /// <param name="connection">The caller's connection.</param>
    /// <param name="tx">The caller's transaction.</param>
    /// <param name="accountId">The account.</param>
    /// <param name="addedLogicalBytes">Logical bytes the upload adds.</param>
    /// <param name="addedPhysicalBytes">Physical bytes the upload adds (after dedup).</param>
    /// <param name="largestFileBytes">The largest single file in the upload.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="QuotaExceededException">It doesn't fit.</exception>
    public static async Task<QuotaStatus> EnsureFitsAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid accountId, long addedLogicalBytes, long addedPhysicalBytes, long largestFileBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(addedLogicalBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(addedPhysicalBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(largestFileBytes);
        var status = await ReadStatusAsync(connection, tx, accountId, lockCounters: true, cancellationToken).ConfigureAwait(false);
        if (status.Tier.MaxFileBytes is { } maxFile && largestFileBytes > maxFile)
        {
            throw new QuotaExceededException(QuotaRefusal.FileTooLarge, $"This file is larger than your plan allows ({Format(maxFile)}).");
        }

        var added = status.Tier.QuotaBasis == QuotaBasis.Logical ? addedLogicalBytes : addedPhysicalBytes;
        if (status.QuotaBytes is { } quota && added > 0 && status.UsedBytes + added > quota)
        {
            throw new QuotaExceededException(QuotaRefusal.OverQuota, $"This would take you over your storage quota ({Format(quota)}). Free up space or ask for more.");
        }

        return status;
    }

    /// <summary>
    /// Recomputes every account's usage from the data (logical: the sum of its versions' sizes; physical: the stored
    /// length of its referenced chunks) and corrects counters that drifted (F-4.8). Each account is corrected under its
    /// usage row's lock, from values read under that lock, so commits running meanwhile aren't lost.
    /// </summary>
    /// <returns>Accounts checked, and those whose counters were wrong.</returns>
    public static async Task<(int Checked, int Corrected)> ReconcileAsync(NpgsqlDataSource db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var accounts = new List<Guid>();
        await using (var list = db.CreateCommand("SELECT id FROM accounts ORDER BY id"))
        await using (var r = await list.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                accounts.Add(r.GetGuid(0));
            }
        }

        var corrected = 0;
        foreach (var account in accounts)
        {
            await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (var ensure = new NpgsqlCommand("INSERT INTO usage_current (account_id) VALUES (@a) ON CONFLICT (account_id) DO NOTHING", c, tx))
            {
                ensure.Parameters.AddWithValue("a", account);
                await ensure.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // Lock first, then read in a new statement: its snapshot then includes every change committed before the lock
            // was granted, and changes still in flight apply their own deltas after this, under the same lock.
            await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM usage_current WHERE account_id = @a FOR UPDATE", c, tx))
            {
                lockRow.Parameters.AddWithValue("a", account);
                await lockRow.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var fix = new NpgsqlCommand("""
                WITH actual AS (
                    SELECT coalesce((SELECT sum(size_bytes) FROM versions WHERE account_id = @a), 0)::bigint AS logical,
                           coalesce((SELECT sum(length) FROM chunks WHERE account_id = @a AND refcount > 0), 0)::bigint AS physical)
                UPDATE usage_current u SET logical_bytes = actual.logical, physical_bytes = actual.physical, updated_at = @now
                FROM actual WHERE u.account_id = @a AND (u.logical_bytes, u.physical_bytes) IS DISTINCT FROM (actual.logical, actual.physical)
                """, c, tx))
            {
                fix.Parameters.AddWithValue("a", account);
                fix.Parameters.AddWithValue("now", now);
                corrected += await fix.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return (accounts.Count, corrected);
    }

    internal static Tier ReadTier(NpgsqlDataReader r, int at) => new(
        r.GetString(at), r.GetString(at + 1), r.IsDBNull(at + 2) ? null : r.GetInt64(at + 2), (QuotaBasis)r.GetInt16(at + 3),
        r.IsDBNull(at + 4) ? null : r.GetInt64(at + 4), r.GetInt32(at + 5));

    private static async Task<QuotaStatus> ReadStatusAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid accountId, bool lockCounters, CancellationToken ct)
    {
        if (lockCounters)
        {
            // Make sure the counter row exists, then lock it: concurrent uploads for one account serialise here.
            await using var ensure = new NpgsqlCommand("INSERT INTO usage_current (account_id) VALUES (@a) ON CONFLICT (account_id) DO NOTHING", c, tx);
            ensure.Parameters.AddWithValue("a", accountId);
            await ensure.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var cmd = new NpgsqlCommand($"""
            SELECT t.id, t.display_name, t.quota_bytes, t.quota_basis, t.max_file_bytes, t.version_retention_days,
                   a.quota_bytes_override, coalesce(u.logical_bytes, 0), coalesce(u.physical_bytes, 0)
            FROM accounts a JOIN tiers t ON t.id = a.tier_id {(lockCounters ? "JOIN" : "LEFT JOIN")} usage_current u ON u.account_id = a.id
            WHERE a.id = @a
            {(lockCounters ? "FOR UPDATE OF u" : string.Empty)}
            """, c, tx);
        cmd.Parameters.AddWithValue("a", accountId);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("No such account.");
        }

        var tier = ReadTier(r, 0);
        var quota = r.IsDBNull(6) ? tier.QuotaBytes : r.GetInt64(6);
        return new QuotaStatus(tier, quota, r.GetInt64(7), r.GetInt64(8));
    }

    private static string Format(long bytes) => bytes switch
    {
        >= 1L << 40 => $"{bytes / (double)(1L << 40):0.#} TiB",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GiB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MiB",
        _ => $"{bytes} bytes",
    };
}

using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace DataSynx.Data.Usage;

/// <summary>Export formats.</summary>
public enum UsageExportFormat
{
    /// <summary>RFC 4180 CSV with a header row.</summary>
    Csv,

    /// <summary>A JSON array of objects.</summary>
    Json,
}

/// <summary>
/// Usage metering for billing later (F-3.8, D-31): per account and UTC day, the bytes uploaded, downloaded and served
/// through public links (recorded as they happen), and, once the day ends, a snapshot of stored logical and physical
/// bytes, the tier and the quota. Kept <see cref="RetentionMonths"/> months and exportable as CSV or JSON. Content
/// never appears here: only byte counts.
/// </summary>
public sealed class UsageMeter(NpgsqlDataSource db, TimeProvider time)
{
    /// <summary>How long daily rows are kept.</summary>
    public const int RetentionMonths = 24;

    /// <summary>
    /// Adds transfer bytes to today's row (one atomic upsert; safe under concurrency). Called by the upload and download
    /// paths (F-4.4) and the public-link service (F-6).
    /// </summary>
    public async Task RecordTransferAsync(Guid accountId, long uploadBytes, long downloadBytes, long linkBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(uploadBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(downloadBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(linkBytes);
        if (uploadBytes + downloadBytes + linkBytes == 0)
        {
            return;
        }

        await using var cmd = db.CreateCommand("""
            INSERT INTO usage_daily (account_id, day, upload_bytes, download_bytes, link_bytes) VALUES (@a, @d, @u, @dl, @l)
            ON CONFLICT (account_id, day) DO UPDATE SET
                upload_bytes = usage_daily.upload_bytes + EXCLUDED.upload_bytes,
                download_bytes = usage_daily.download_bytes + EXCLUDED.download_bytes,
                link_bytes = usage_daily.link_bytes + EXCLUDED.link_bytes
            """);
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("d", Today);
        cmd.Parameters.AddWithValue("u", uploadBytes);
        cmd.Parameters.AddWithValue("dl", downloadBytes);
        cmd.Parameters.AddWithValue("l", linkBytes);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Today, as a UTC date.</summary>
    public DateOnly Today => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    /// <summary>
    /// Snapshots stored bytes, tier and quota for every account that existed by the end of <paramref name="day"/>.
    /// Idempotent and safe to run on several workers at once: a day already snapshotted for an account is left alone.
    /// A late (catch-up) snapshot records the values at the time it runs; <c>snapshot_at</c> says when that was.
    /// </summary>
    /// <returns>Accounts snapshotted by this call.</returns>
    public async Task<int> SnapshotAsync(DateOnly day, CancellationToken cancellationToken)
    {
        if (day >= Today)
        {
            throw new ArgumentOutOfRangeException(nameof(day), "Only finished days can be snapshotted.");
        }

        await using var cmd = db.CreateCommand("""
            INSERT INTO usage_daily (account_id, day, logical_bytes, physical_bytes, tier_id, quota_bytes, snapshot_at)
            SELECT a.id, @day, coalesce(u.logical_bytes, 0), coalesce(u.physical_bytes, 0), a.tier_id, coalesce(a.quota_bytes_override, t.quota_bytes), @now
            FROM accounts a JOIN tiers t ON t.id = a.tier_id LEFT JOIN usage_current u ON u.account_id = a.id
            WHERE a.created_at < @dayEnd
            ON CONFLICT (account_id, day) DO UPDATE SET
                logical_bytes = EXCLUDED.logical_bytes, physical_bytes = EXCLUDED.physical_bytes,
                tier_id = EXCLUDED.tier_id, quota_bytes = EXCLUDED.quota_bytes, snapshot_at = EXCLUDED.snapshot_at
            WHERE usage_daily.snapshot_at IS NULL
            """);
        cmd.Parameters.AddWithValue("day", day);
        cmd.Parameters.AddWithValue("dayEnd", new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Recomputes every account's usage counters from the data and fixes drift (<see cref="Quotas.ReconcileAsync"/>).</summary>
    public Task<(int Checked, int Corrected)> ReconcileAsync(CancellationToken cancellationToken) => Quotas.ReconcileAsync(db, time.GetUtcNow(), cancellationToken);

    /// <summary>The most recent snapshotted day, or null if there is none.</summary>
    public async Task<DateOnly?> LastSnapshotDayAsync(CancellationToken cancellationToken)
    {
        await using var cmd = db.CreateCommand("SELECT max(day) FROM usage_daily WHERE snapshot_at IS NOT NULL");
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is DateOnly d ? d : null;
    }

    /// <summary>Deletes rows older than the retention period. Returns how many.</summary>
    public async Task<int> PurgeAsync(CancellationToken cancellationToken)
    {
        await using var cmd = db.CreateCommand("DELETE FROM usage_daily WHERE day < @cutoff");
        cmd.Parameters.AddWithValue("cutoff", Today.AddMonths(-RetentionMonths));
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes daily rows for days <paramref name="from"/>–<paramref name="to"/> (inclusive), ordered by day then
    /// account, optionally for one account. Streams: memory use doesn't grow with the range. Stored-bytes columns are
    /// empty for a day not yet snapshotted (today).
    /// </summary>
    public async Task ExportAsync(DateOnly from, DateOnly to, Guid? accountId, UsageExportFormat format, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (to < from)
        {
            throw new ArgumentException("The range ends before it starts.", nameof(to));
        }

        await using var cmd = db.CreateCommand("""
            SELECT account_id, day, logical_bytes, physical_bytes, upload_bytes, download_bytes, link_bytes, tier_id, quota_bytes
            FROM usage_daily WHERE day BETWEEN @from AND @to AND (@a::uuid IS NULL OR account_id = @a)
            ORDER BY day, account_id
            """);
        cmd.Parameters.AddWithValue("from", from);
        cmd.Parameters.AddWithValue("to", to);
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("a", accountId) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        await using var r = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
        if (format == UsageExportFormat.Csv)
        {
            await using var w = new StreamWriter(output, new System.Text.UTF8Encoding(false), 1 << 16, leaveOpen: true) { NewLine = "\r\n" };
            await w.WriteLineAsync("account_id,day,logical_bytes,physical_bytes,upload_bytes,download_bytes,link_bytes,tier,quota_bytes").ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = Read(r);
                await w.WriteLineAsync(string.Join(',',
                    row.AccountId.ToString("D"), row.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), N(row.Logical), N(row.Physical),
                    N(row.Upload), N(row.Download), N(row.Link), row.Tier ?? string.Empty, N(row.Quota))).ConfigureAwait(false);
            }

            return;
        }

        await using var j = new Utf8JsonWriter(output);
        j.WriteStartArray();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = Read(r);
            j.WriteStartObject();
            j.WriteString("account_id", row.AccountId.ToString("D"));
            j.WriteString("day", row.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            Num(j, "logical_bytes", row.Logical);
            Num(j, "physical_bytes", row.Physical);
            Num(j, "upload_bytes", row.Upload);
            Num(j, "download_bytes", row.Download);
            Num(j, "link_bytes", row.Link);
            if (row.Tier is null)
            {
                j.WriteNull("tier");
            }
            else
            {
                j.WriteString("tier", row.Tier);
            }

            Num(j, "quota_bytes", row.Quota);
            j.WriteEndObject();
            if (j.BytesPending > 1 << 16)
            {
                await j.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        j.WriteEndArray();
        await j.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static (Guid AccountId, DateOnly Day, long? Logical, long? Physical, long? Upload, long? Download, long? Link, string? Tier, long? Quota) Read(NpgsqlDataReader r) =>
        (r.GetGuid(0), r.GetFieldValue<DateOnly>(1), L(r, 2), L(r, 3), L(r, 4), L(r, 5), L(r, 6), r.IsDBNull(7) ? null : r.GetString(7), L(r, 8));

    private static long? L(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);

    private static string N(long? v) => v?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    private static void Num(Utf8JsonWriter j, string name, long? v)
    {
        if (v is { } n)
        {
            j.WriteNumber(name, n);
        }
        else
        {
            j.WriteNull(name);
        }
    }
}

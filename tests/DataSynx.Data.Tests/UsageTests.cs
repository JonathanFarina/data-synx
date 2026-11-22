using System.Text;
using System.Text.Json;
using DataSynx.Data.Usage;
using DataSynx.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace DataSynx.Data.Tests;

/// <summary>Tiers, quotas and usage metering (F-3.8).</summary>
public sealed class UsageTests : IAsyncLifetime
{
    private const long GiB = 1L << 30;
    private readonly ManualTime _time = new();
    private PostgresTestDatabase _db = null!;
    private UsageMeter _meter = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await PostgresTestDatabase.CreateAsync();
        await new MigrationRunner(_db.DataSource, NullLogger<MigrationRunner>.Instance).MigrateAsync(Ct);
        _meter = new UsageMeter(_db.DataSource, _time);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    private Task<Guid> Account(DateTimeOffset? createdAt = null, string? tier = null, long? overrideBytes = null)
    {
        var o = new Dictionary<string, object?> { ["created_at"] = createdAt ?? _time.GetUtcNow().AddDays(-30) };
        if (tier is not null)
        {
            o["tier_id"] = tier;
        }

        if (overrideBytes is not null)
        {
            o["quota_bytes_override"] = overrideBytes;
        }

        return TestAccounts.InsertAsync(_db.DataSource, o);
    }

    private async Task Exec(string sql, params (string, object?)[] p)
    {
        await using var cmd = _db.DataSource.CreateCommand(sql);
        foreach (var (k, v) in p)
        {
            cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        }

        await cmd.ExecuteNonQueryAsync(Ct);
    }

    private Task SetUsage(Guid a, long logical, long physical) =>
        Exec("INSERT INTO usage_current (account_id, logical_bytes, physical_bytes) VALUES (@a, @l, @p) ON CONFLICT (account_id) DO UPDATE SET logical_bytes = @l, physical_bytes = @p", ("a", a), ("l", logical), ("p", physical));

    private Task Tier(string id, long? quota, QuotaBasis basis = QuotaBasis.Physical, long? maxFile = null) =>
        Exec("INSERT INTO tiers (id, display_name, quota_bytes, quota_basis, max_file_bytes) VALUES (@id, @id, @q, @b, @m)", ("id", id), ("q", quota), ("b", (short)basis), ("m", maxFile));

    private async Task<QuotaStatus> Fits(Guid a, long logical, long physical, long largest = 0)
    {
        await using var c = await _db.DataSource.OpenConnectionAsync(Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        var s = await Quotas.EnsureFitsAsync(c, tx, a, logical, physical, largest, Ct);
        await tx.CommitAsync(Ct);
        return s;
    }

    // ---- Quotas ----

    [Fact]
    public async Task New_accounts_get_the_default_tier()
    {
        var a = await Account();
        var s = await Quotas.StatusAsync(_db.DataSource, a, Ct);
        Assert.Equal(("default", 50 * GiB, QuotaBasis.Physical, 30), (s.Tier.Id, s.QuotaBytes, s.Tier.QuotaBasis, s.Tier.VersionRetentionDays));
        Assert.Equal((0L, 0L, 0L, 50 * GiB), (s.LogicalBytes, s.PhysicalBytes, s.UsedBytes, s.RemainingBytes));
    }

    [Fact]
    public async Task A_physical_quota_counts_stored_bytes_only()
    {
        await Tier("small", 100);
        var a = await Account(tier: "small");
        await SetUsage(a, logical: 10_000, physical: 60);
        _ = await Fits(a, logical: 1_000_000, physical: 40); // exactly to the limit, however large the logical size
        await SetUsage(a, logical: 10_000, physical: 100);
        Assert.Equal(QuotaRefusal.OverQuota, (await Assert.ThrowsAsync<QuotaExceededException>(() => Fits(a, 0, 1))).Reason);
        _ = await Fits(a, logical: 5, physical: 0); // fully deduplicated: costs nothing, so it fits even when full
    }

    [Fact]
    public async Task A_logical_quota_counts_file_sizes()
    {
        await Tier("logical", 100, QuotaBasis.Logical);
        var a = await Account(tier: "logical");
        await SetUsage(a, logical: 90, physical: 1);
        _ = await Fits(a, logical: 10, physical: 500);
        Assert.Equal(QuotaRefusal.OverQuota, (await Assert.ThrowsAsync<QuotaExceededException>(() => Fits(a, 11, 0))).Reason);
    }

    [Fact]
    public async Task An_account_override_beats_the_tier_either_way()
    {
        await Tier("t100", 100);
        var lower = await Account(tier: "t100", overrideBytes: 10);
        var higher = await Account(tier: "t100", overrideBytes: 1000);
        var zero = await Account(tier: "t100", overrideBytes: 0);
        Assert.Equal(10, (await Quotas.StatusAsync(_db.DataSource, lower, Ct)).QuotaBytes);
        _ = await Assert.ThrowsAsync<QuotaExceededException>(() => Fits(lower, 0, 11));
        _ = await Fits(higher, 0, 999);
        _ = await Assert.ThrowsAsync<QuotaExceededException>(() => Fits(zero, 0, 1));

        // Quota lowered below what's already stored: nothing new fits, but uploads that add no bytes still do.
        await SetUsage(lower, 0, 50);
        _ = await Fits(lower, 1000, 0);
        _ = await Assert.ThrowsAsync<QuotaExceededException>(() => Fits(lower, 0, 1));
    }

    [Fact]
    public async Task Unlimited_tiers_never_refuse_but_still_cap_file_size()
    {
        await Tier("unlimited", null, maxFile: 1000);
        var a = await Account(tier: "unlimited");
        await SetUsage(a, long.MaxValue / 4, long.MaxValue / 4);
        var s = await Fits(a, GiB, GiB, largest: 1000);
        Assert.Null(s.QuotaBytes);
        Assert.Null(s.RemainingBytes);
        Assert.Equal(QuotaRefusal.FileTooLarge, (await Assert.ThrowsAsync<QuotaExceededException>(() => Fits(a, 1001, 1, largest: 1001))).Reason);
    }

    [Fact]
    public async Task Concurrent_uploads_cannot_both_take_the_last_bytes()
    {
        await Tier("race", 100);
        var a = await Account(tier: "race");
        await SetUsage(a, 0, 40);

        // The first upload has checked the quota but not yet recorded its bytes; the second must wait for it,
        // or both would see 40 used and both take 60.
        await using var c1 = await _db.DataSource.OpenConnectionAsync(Ct);
        await using var tx1 = await c1.BeginTransactionAsync(Ct);
        _ = await Quotas.EnsureFitsAsync(c1, tx1, a, 0, 60, 0, Ct);
        var second = Task.Run(() => Fits(a, 0, 60), Ct);
        await Task.Delay(300, Ct);
        Assert.False(second.IsCompleted);
        await using (var add = new NpgsqlCommand("UPDATE usage_current SET physical_bytes = physical_bytes + 60 WHERE account_id = @a", c1, tx1))
        {
            add.Parameters.AddWithValue("a", a);
            await add.ExecuteNonQueryAsync(Ct);
        }

        await tx1.CommitAsync(Ct);
        Assert.Equal(QuotaRefusal.OverQuota, (await Assert.ThrowsAsync<QuotaExceededException>(() => second)).Reason);
    }

    // ---- Metering ----

    [Fact]
    public async Task Transfer_bytes_add_up_exactly_under_concurrency()
    {
        var a = await Account();
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => _meter.RecordTransferAsync(a, 100, 10, i % 2, Ct)));
        await _meter.RecordTransferAsync(a, 0, 0, 0, Ct);
        await using var cmd = _db.DataSource.CreateCommand("SELECT upload_bytes, download_bytes, link_bytes, snapshot_at IS NULL FROM usage_daily WHERE account_id = @a");
        cmd.Parameters.AddWithValue("a", a);
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct));
        Assert.Equal((5000L, 500L, 25L, true), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetBoolean(3)));
        Assert.False(await r.ReadAsync(Ct));
    }

    [Fact]
    public async Task A_snapshot_records_each_existing_accounts_stored_bytes_tier_and_quota_once()
    {
        var yesterday = _meter.Today.AddDays(-1);
        var withUsage = await Account(overrideBytes: 5 * GiB);
        var empty = await Account();
        var tooNew = await Account(createdAt: _time.GetUtcNow()); // created today: not in yesterday's snapshot
        await SetUsage(withUsage, 300, 200);
        await Exec("INSERT INTO usage_daily (account_id, day, upload_bytes) VALUES (@a, @d, 77)", ("a", withUsage), ("d", yesterday));

        Assert.Equal(2, await _meter.SnapshotAsync(yesterday, Ct));
        var rows = await Rows(yesterday);
        Assert.Equal((300L, 200L, 77L, "default", 5 * GiB), rows[withUsage]);
        Assert.Equal((0L, 0L, 0L, "default", 50 * GiB), rows[empty]);
        Assert.False(rows.ContainsKey(tooNew));

        await SetUsage(withUsage, 999, 999);
        Assert.Equal(0, await _meter.SnapshotAsync(yesterday, Ct)); // idempotent: a day's snapshot never changes
        Assert.Equal(300L, (await Rows(yesterday))[withUsage].Logical);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _meter.SnapshotAsync(_meter.Today, Ct));
    }

    [Fact]
    public async Task The_snapshot_service_fills_recent_gaps_and_purges_old_rows()
    {
        var a = await Account(createdAt: _time.GetUtcNow().AddYears(-3));
        var service = new UsageSnapshotService(_meter, new UsageSnapshotOptions { MaxCatchUpDays = 7 }, _time, NullLogger<UsageSnapshotService>.Instance);

        Assert.Equal([_meter.Today.AddDays(-1)], await service.RunOnceAsync(Ct)); // first run: just yesterday
        _time.Advance(TimeSpan.FromDays(10));                                       // ten days down
        var filled = await service.RunOnceAsync(Ct);
        Assert.Equal(Enumerable.Range(1, 7).Select(i => _meter.Today.AddDays(-8 + i)), filled); // the last seven
        Assert.Empty(await service.RunOnceAsync(Ct));                                            // nothing new

        var keep = _meter.Today.AddMonths(-UsageMeter.RetentionMonths);
        await Exec("INSERT INTO usage_daily (account_id, day, upload_bytes) VALUES (@a, @d, 1)", ("a", a), ("d", keep));
        await Exec("INSERT INTO usage_daily (account_id, day, upload_bytes) VALUES (@a, @d, 1)", ("a", a), ("d", keep.AddDays(-1)));
        _ = await service.RunOnceAsync(Ct);
        Assert.True(await Exists(a, keep)); // exactly 24 months old: kept
        Assert.False(await Exists(a, keep.AddDays(-1)));
    }

    [Fact]
    public async Task The_snapshot_service_reconciles_the_counters_once_a_day_before_snapshotting()
    {
        var a = await Account(createdAt: _time.GetUtcNow().AddYears(-1));
        await SetUsage(a, 500, 400); // drifted: the account stores nothing
        var service = new UsageSnapshotService(_meter, new UsageSnapshotOptions(), _time, NullLogger<UsageSnapshotService>.Instance);

        _ = await service.RunOnceAsync(Ct);
        Assert.Equal((0L, 0L), ((await Rows(_meter.Today.AddDays(-1)))[a].Logical, (await Rows(_meter.Today.AddDays(-1)))[a].Physical));

        // Later the same day: no new day to snapshot, so no second reconcile.
        await SetUsage(a, 7, 7);
        _ = await service.RunOnceAsync(Ct);
        Assert.Equal(7L, (await Quotas.StatusAsync(_db.DataSource, a, Ct)).LogicalBytes);

        // The next day reconciles again.
        _time.Advance(TimeSpan.FromDays(1));
        _ = await service.RunOnceAsync(Ct);
        Assert.Equal(0L, (await Quotas.StatusAsync(_db.DataSource, a, Ct)).LogicalBytes);
    }

    [Fact]
    public async Task Usage_exports_as_csv_and_json()
    {
        var a = Guid.Parse("01900000-0000-7000-8000-000000000001");
        var b = Guid.Parse("01900000-0000-7000-8000-000000000002");
        await TestAccounts.InsertAsync(_db.DataSource, new() { ["id"] = a, ["created_at"] = _time.GetUtcNow().AddDays(-30) });
        await TestAccounts.InsertAsync(_db.DataSource, new() { ["id"] = b, ["created_at"] = _time.GetUtcNow().AddDays(-30) });
        var d1 = _meter.Today.AddDays(-2);
        var d2 = _meter.Today.AddDays(-1);
        await SetUsage(a, 10, 7);
        _ = await _meter.SnapshotAsync(d1, Ct);
        _ = await _meter.SnapshotAsync(d2, Ct);
        await _meter.RecordTransferAsync(b, 5, 6, 7, Ct); // today: not snapshotted yet

        var csv = await Export(d1, _meter.Today, null, UsageExportFormat.Csv);
        var q = 50 * GiB;
        Assert.Equal(
            "account_id,day,logical_bytes,physical_bytes,upload_bytes,download_bytes,link_bytes,tier,quota_bytes\r\n" +
            $"{a},{d1:yyyy-MM-dd},10,7,0,0,0,default,{q}\r\n{b},{d1:yyyy-MM-dd},0,0,0,0,0,default,{q}\r\n" +
            $"{a},{d2:yyyy-MM-dd},10,7,0,0,0,default,{q}\r\n{b},{d2:yyyy-MM-dd},0,0,0,0,0,default,{q}\r\n" +
            $"{b},{_meter.Today:yyyy-MM-dd},,,5,6,7,,\r\n",
            csv);

        var json = JsonDocument.Parse(await Export(d2, d2, a, UsageExportFormat.Json)).RootElement;
        var row = Assert.Single(json.EnumerateArray().ToList());
        Assert.Equal(a.ToString(), row.GetProperty("account_id").GetString());
        Assert.Equal(7, row.GetProperty("physical_bytes").GetInt64());
        Assert.Equal("default", row.GetProperty("tier").GetString());
        var today = JsonDocument.Parse(await Export(_meter.Today, _meter.Today, b, UsageExportFormat.Json)).RootElement[0];
        Assert.Equal(JsonValueKind.Null, today.GetProperty("logical_bytes").ValueKind);
        Assert.Equal("[]", await Export(d1.AddDays(-30), d1.AddDays(-29), null, UsageExportFormat.Json));
    }

    private async Task<string> Export(DateOnly from, DateOnly to, Guid? account, UsageExportFormat format)
    {
        using var ms = new MemoryStream();
        await _meter.ExportAsync(from, to, account, format, ms, Ct);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private async Task<bool> Exists(Guid a, DateOnly day)
    {
        await using var cmd = _db.DataSource.CreateCommand("SELECT EXISTS (SELECT 1 FROM usage_daily WHERE account_id = @a AND day = @d)");
        cmd.Parameters.AddWithValue("a", a);
        cmd.Parameters.AddWithValue("d", day);
        return (bool)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    private async Task<Dictionary<Guid, (long Logical, long Physical, long Upload, string Tier, long Quota)>> Rows(DateOnly day)
    {
        await using var cmd = _db.DataSource.CreateCommand("SELECT account_id, logical_bytes, physical_bytes, upload_bytes, tier_id, quota_bytes FROM usage_daily WHERE day = @d AND snapshot_at IS NOT NULL");
        cmd.Parameters.AddWithValue("d", day);
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        var rows = new Dictionary<Guid, (long, long, long, string, long)>();
        while (await r.ReadAsync(Ct))
        {
            rows[r.GetGuid(0)] = (r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.GetInt64(5));
        }

        return rows;
    }
}

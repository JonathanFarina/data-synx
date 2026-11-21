using DataSynx.Data.Usage;
using DataSynx.Protocol.Account.V1;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;

namespace DataSynx.Api.Tests;

/// <summary>QuotaService (F-3.8).</summary>
public sealed partial class SignInTests
{
    private QuotaService.QuotaServiceClient Quota => new(_channel);

    [Fact]
    public async Task GetUsage_reports_the_accounts_tier_quota_and_usage()
    {
        var a = await RegisterAsync("usage@example.com");
        var session = (await LoginAsync(a, NewDevice())).Session;
        var fresh = await Quota.GetUsageAsync(new GetUsageRequest(), Bearer(session.AccessToken), cancellationToken: Ct);
        Assert.Equal(("default", "Default", 50UL << 30, Protocol.Account.V1.QuotaBasis.Physical, 0UL, 30u), (fresh.TierId, fresh.TierName, fresh.QuotaBytes, fresh.QuotaBasis, fresh.UsedBytes, fresh.VersionRetentionDays));
        Assert.False(fresh.HasMaxFileBytes);

        await Exec("INSERT INTO usage_current (account_id, logical_bytes, physical_bytes) VALUES (@a, 5000, 1200)", ("a", a.AccountId));
        await Exec("UPDATE accounts SET quota_bytes_override = 2000 WHERE id = @a", ("a", a.AccountId));
        var meter = _factory.Services.GetRequiredService<UsageMeter>();
        await meter.RecordTransferAsync(a.AccountId, 300, 40, 9, Ct);
        await meter.RecordTransferAsync(a.AccountId, 200, 60, 0, Ct);

        var now = await Quota.GetUsageAsync(new GetUsageRequest(), Bearer(session.AccessToken), cancellationToken: Ct);
        Assert.Equal((2000UL, 1200UL, 5000UL, 1200UL, 500UL, 100UL), (now.QuotaBytes, now.UsedBytes, now.LogicalBytes, now.PhysicalBytes, now.MonthUploadBytes, now.MonthDownloadBytes));

        await Exec("INSERT INTO tiers (id, display_name, quota_bytes, max_file_bytes) VALUES ('open', 'Open', NULL, 1000)");
        await Exec("UPDATE accounts SET tier_id = 'open', quota_bytes_override = NULL WHERE id = @a", ("a", a.AccountId));
        var open = await Quota.GetUsageAsync(new GetUsageRequest(), Bearer(session.AccessToken), cancellationToken: Ct);
        Assert.False(open.HasQuotaBytes); // unlimited
        Assert.Equal(1000UL, open.MaxFileBytes);
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Quota.GetUsageAsync(new GetUsageRequest(), cancellationToken: Ct).ResponseAsync));
    }
}

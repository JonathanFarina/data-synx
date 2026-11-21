using DataSynx.Data.Usage;
using DataSynx.Protocol.Account.V1;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace DataSynx.Api.Accounts;

/// <summary>gRPC <c>QuotaService</c> (F-3.8): the signed-in account's storage use and limits.</summary>
public sealed class QuotaGrpcService(NpgsqlDataSource db, UsageMeter meter) : QuotaService.QuotaServiceBase
{
    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<GetUsageResponse> GetUsage(GetUsageRequest request, ServerCallContext context)
    {
        var claims = AccessTokenAuthenticationHandler.Claims(context);
        var status = await Quotas.StatusAsync(db, claims.AccountId, context.CancellationToken).ConfigureAwait(false);
        var today = meter.Today;
        long up = 0, down = 0;
        await using (var cmd = db.CreateCommand("SELECT coalesce(sum(upload_bytes), 0)::bigint, coalesce(sum(download_bytes), 0)::bigint FROM usage_daily WHERE account_id = @a AND day >= @from"))
        {
            cmd.Parameters.AddWithValue("a", claims.AccountId);
            cmd.Parameters.AddWithValue("from", new DateOnly(today.Year, today.Month, 1));
            await using var r = await cmd.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false);
            await r.ReadAsync(context.CancellationToken).ConfigureAwait(false);
            (up, down) = (r.GetInt64(0), r.GetInt64(1));
        }

        var response = new GetUsageResponse
        {
            TierId = status.Tier.Id,
            TierName = status.Tier.DisplayName,
            QuotaBasis = (Protocol.Account.V1.QuotaBasis)(int)status.Tier.QuotaBasis,
            UsedBytes = (ulong)status.UsedBytes,
            LogicalBytes = (ulong)status.LogicalBytes,
            PhysicalBytes = (ulong)status.PhysicalBytes,
            VersionRetentionDays = (uint)status.Tier.VersionRetentionDays,
            MonthUploadBytes = (ulong)up,
            MonthDownloadBytes = (ulong)down,
        };
        if (status.QuotaBytes is { } q)
        {
            response.QuotaBytes = (ulong)q;
        }

        if (status.Tier.MaxFileBytes is { } m)
        {
            response.MaxFileBytes = (ulong)m;
        }

        return response;
    }
}

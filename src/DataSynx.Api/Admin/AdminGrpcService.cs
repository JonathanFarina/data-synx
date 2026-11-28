using System.Globalization;
using DataSynx.Api.Accounts;
using DataSynx.Data;
using DataSynx.Data.Admin;
using DataSynx.Data.Usage;
using DataSynx.Protocol.Admin.V1;
using DataSynx.Storage.Registry;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Npgsql;
using Tier = DataSynx.Protocol.Admin.V1.Tier;

namespace DataSynx.Api.Admin;

/// <summary>
/// gRPC <c>AdminService</c> (F-3.10). Every call is recorded in <c>admin_audit</c> with its target and outcome, reads
/// of user data included; calls refused for lack of role are recorded by <see cref="AdminDenialAuditor"/>.
/// Admins see account metadata and byte counts only: never content, names or keys.
/// </summary>
public sealed class AdminGrpcService(NpgsqlDataSource db, AdminAuth auth, AdminAudit audit, AdminOptions options, FeatureFlags flags, UsageMeter meter, AuditLog userAudit, StoreAdministration stores, DataSynx.Mail.AccountDeletionEmails deletionEmails, TimeProvider time) : AdminService.AdminServiceBase
{
    private static readonly Empty Done = new();

    // ---- Sign-in ----

    /// <inheritdoc />
    public override async Task<SetupResponse> Setup(SetupRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await RequireAllowedNetworkAsync(context, "admin.setup").ConfigureAwait(false);
        var (secret, uri) = await AuthCall(() => auth.SetupAsync(request.SetupToken, request.NewPassword, context.CancellationToken)).ConfigureAwait(false);
        return new SetupResponse { TotpSecretBase32 = secret, OtpauthUri = uri.AbsoluteUri };
    }

    /// <inheritdoc />
    public override async Task<SessionResponse> ConfirmSetup(ConfirmSetupRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await RequireAllowedNetworkAsync(context, "admin.setup_confirm").ConfigureAwait(false);
        return Session(await AuthCall(() => auth.ConfirmSetupAsync(request.SetupToken, request.TotpCode, context.CancellationToken)).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public override async Task<SessionResponse> Login(LoginRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await RequireAllowedNetworkAsync(context, "admin.login").ConfigureAwait(false);
        return Session(await AuthCall(() => auth.LoginAsync(request.Email, request.Password, request.TotpCode, context.CancellationToken)).ConfigureAwait(false));
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Support)]
    public override async Task<Empty> Logout(Empty request, ServerCallContext context)
    {
        await auth.LogoutAsync(AdminAuthenticationHandler.Token(context), context.CancellationToken).ConfigureAwait(false);
        await Audit(context, "admin.logout", null).ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Support)]
    public override async Task<AdminInfo> WhoAmI(Empty request, ServerCallContext context)
    {
        var me = AdminAuthenticationHandler.Principal(context);
        return (await ListAdminInfoAsync(me.AdminId, context.CancellationToken).ConfigureAwait(false)).Single();
    }

    // ---- Users (support+) ----

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Support)]
    public override async Task<SearchUsersResponse> SearchUsers(SearchUsersRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var query = request.Query.Trim();
        var size = request.PageSize == 0 ? 25 : (int)Math.Min(request.PageSize, 100u);
        var byId = Guid.TryParse(query, out var id);
        if (!byId && query.Length < 3)
        {
            await Audit(context, "users.search", null, AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw Invalid("Search by account ID or at least 3 characters of an email address.");
        }

        (string Email, Guid Id)? after = null;
        if (request.PageToken.Length > 0)
        {
            after = Base64Url.TryDecode(request.PageToken, out var raw) && System.Text.Encoding.UTF8.GetString(raw).Split('\0') is [var e, var g] && Guid.TryParse(g, out var gid)
                ? (e, gid)
                : throw Invalid("page_token is not one this server issued.");
        }

        await using var cmd = db.CreateCommand($"""
            SELECT id, email_normalized, email_verified_at IS NOT NULL, suspended_at IS NOT NULL, tier_id, created_at, deletion_requested_at FROM accounts
            WHERE {(byId ? "id = @id" : "email_normalized LIKE @prefix ESCAPE '\\'")}
              AND (@ae::text IS NULL OR (email_normalized, id) > (@ae, @ai))
            ORDER BY email_normalized, id LIMIT @n
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("prefix", query.ToLowerInvariant().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%");
        cmd.Parameters.Add(new NpgsqlParameter<string?>("ae", after?.Email) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        cmd.Parameters.AddWithValue("ai", after?.Id ?? Guid.Empty);
        cmd.Parameters.AddWithValue("n", size + 1);
        var users = new List<UserSummary>();
        await using (var r = await cmd.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(context.CancellationToken).ConfigureAwait(false))
            {
                users.Add(new UserSummary
                {
                    AccountId = Id(r.GetGuid(0)), Email = r.GetString(1), EmailVerified = r.GetBoolean(2), Suspended = r.GetBoolean(3), TierId = r.GetString(4), CreatedUnixSeconds = r.GetFieldValue<DateTimeOffset>(5).ToUnixTimeSeconds(),
                    DeletionUnixSeconds = r.IsDBNull(6) ? 0 : AccountDeletionPolicy.DeletesAt(r.GetFieldValue<DateTimeOffset>(6)).ToUnixTimeSeconds(),
                });
            }
        }

        var response = new SearchUsersResponse();
        response.Users.AddRange(users.Take(size));
        if (users.Count > size)
        {
            var last = users[size - 1];
            response.NextPageToken = Base64Url.Encode(System.Text.Encoding.UTF8.GetBytes(last.Email + "\0" + new Guid(last.AccountId.ToByteArray(), bigEndian: true).ToString("D")));
        }

        // The query is recorded (it may be an address); the results aren't.
        await Audit(context, "users.search", null, details: new { query, results = response.Users.Count }).ConfigureAwait(false);
        return response;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Support)]
    public override async Task<UserDetails> GetUser(UserRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var accountId = await AccountAsync(context, "users.get", request.AccountId).ConfigureAwait(false);
        var status = await Quotas.StatusAsync(db, accountId, context.CancellationToken).ConfigureAwait(false);
        await using var cmd = db.CreateCommand("""
            SELECT a.email_normalized, a.email_verified_at IS NOT NULL, a.suspended_at, a.tier_id, a.created_at, a.quota_bytes_override,
                   (SELECT count(*) FROM devices d WHERE d.account_id = a.id AND d.revoked_at IS NULL),
                   EXISTS (SELECT 1 FROM mfa_totp m WHERE m.account_id = a.id AND m.confirmed_at IS NOT NULL),
                   (SELECT max(d.last_seen_at) FROM devices d WHERE d.account_id = a.id),
                   a.deletion_requested_at,
                   (SELECT count(*) FROM shares s WHERE (s.owner_account_id = a.id OR s.granter_account_id = a.id) AND s.status IN (1, 2, 3)),
                   (SELECT count(*) FROM links l WHERE l.created_by = a.id AND l.revoked_at IS NULL AND l.taken_down_at IS NULL)
            FROM accounts a WHERE a.id = @a
            """);
        cmd.Parameters.AddWithValue("a", accountId);
        UserDetails details;

        // Disposed once, at the end of this block: a reader from a data-source command returns its connection to the
        // pool when disposed, so a second dispose later would act on a connection another call may already have.
        await using (var r = await cmd.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false))
        {
            await r.ReadAsync(context.CancellationToken).ConfigureAwait(false);
            details = new UserDetails
            {
                Summary = new UserSummary
                {
                    AccountId = Id(accountId), Email = r.GetString(0), EmailVerified = r.GetBoolean(1), Suspended = !r.IsDBNull(2), TierId = r.GetString(3), CreatedUnixSeconds = r.GetFieldValue<DateTimeOffset>(4).ToUnixTimeSeconds(),
                    DeletionUnixSeconds = r.IsDBNull(9) ? 0 : AccountDeletionPolicy.DeletesAt(r.GetFieldValue<DateTimeOffset>(9)).ToUnixTimeSeconds(),
                },
                QuotaBasis = (uint)status.Tier.QuotaBasis,
                LogicalBytes = (ulong)status.LogicalBytes,
                PhysicalBytes = (ulong)status.PhysicalBytes,
                ActiveDevices = (uint)r.GetInt64(6),
                MfaEnabled = r.GetBoolean(7),
                SuspendedUnixSeconds = r.IsDBNull(2) ? 0 : r.GetFieldValue<DateTimeOffset>(2).ToUnixTimeSeconds(),
                LastSeenUnixSeconds = r.IsDBNull(8) ? 0 : r.GetFieldValue<DateTimeOffset>(8).ToUnixTimeSeconds(),
                DeletionRequestedUnixSeconds = r.IsDBNull(9) ? 0 : r.GetFieldValue<DateTimeOffset>(9).ToUnixTimeSeconds(),
                SharesPaused = r.IsDBNull(9) ? 0 : (uint)r.GetInt64(10),
                LinksPaused = r.IsDBNull(9) ? 0 : (uint)r.GetInt64(11),
            };
            if (!r.IsDBNull(5))
            {
                details.QuotaOverrideBytes = (ulong)r.GetInt64(5);
            }
        }

        if (status.QuotaBytes is { } q)
        {
            details.QuotaBytes = (ulong)q;
        }

        if (await StoreRegistry.ResolveProfileAsync(db, accountId, context.CancellationToken).ConfigureAwait(false) is { } profile)
        {
            (details.StorageProfileId, details.WriteStoreId, details.StorageProfileSource) = profile;
        }

        await Audit(context, "users.get", Target("account", accountId)).ConfigureAwait(false);
        return details;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Support)]
    public override async Task<UserUsageResponse> GetUserUsage(UserUsageRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var accountId = await AccountAsync(context, "users.usage", request.AccountId).ConfigureAwait(false);
        var (from, to) = Range(request.From, request.To, maxDays: 366);
        await using var cmd = db.CreateCommand("SELECT day, logical_bytes, physical_bytes, upload_bytes, download_bytes, link_bytes FROM usage_daily WHERE account_id = @a AND day BETWEEN @f AND @t ORDER BY day");
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("f", from);
        cmd.Parameters.AddWithValue("t", to);
        var response = new UserUsageResponse();
        await using (var r = await cmd.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(context.CancellationToken).ConfigureAwait(false))
            {
                var d = new UsageDay { Day = r.GetFieldValue<DateOnly>(0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), UploadBytes = (ulong)r.GetInt64(3), DownloadBytes = (ulong)r.GetInt64(4), LinkBytes = (ulong)r.GetInt64(5) };
                if (!r.IsDBNull(1))
                {
                    d.LogicalBytes = (ulong)r.GetInt64(1);
                    d.PhysicalBytes = (ulong)r.GetInt64(2);
                }

                response.Days.Add(d);
            }
        }

        await Audit(context, "users.usage", Target("account", accountId), details: new { from = request.From, to = request.To }).ConfigureAwait(false);
        return response;
    }

    // ---- Users (operator+) ----

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> SuspendUser(SuspendUserRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var accountId = await AccountAsync(context, "users.suspend", request.AccountId).ConfigureAwait(false);
        var reason = request.Reason.Trim();
        if (reason.Length is < 1 or > 200)
        {
            await Audit(context, "users.suspend", Target("account", accountId), AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw Invalid("Give a reason (1–200 characters).");
        }

        var now = time.GetUtcNow();
        await using var c = await db.OpenConnectionAsync(context.CancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(context.CancellationToken).ConfigureAwait(false);
        if (await Exec(c, tx, "UPDATE accounts SET suspended_at = @now WHERE id = @a AND suspended_at IS NULL", context, ("now", now), ("a", accountId)).ConfigureAwait(false) == 1)
        {
            await Exec(c, tx, "UPDATE sessions SET revoked_at = @now, revoke_reason = @r WHERE account_id = @a AND revoked_at IS NULL", context, ("now", now), ("r", (short)SessionRevokeReason.AccountSuspended), ("a", accountId)).ConfigureAwait(false);
            await userAudit.WriteAsync(c, tx, accountId, null, AuditEvent.AccountSuspended, context.CancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(context.CancellationToken).ConfigureAwait(false);
        await Audit(context, "users.suspend", Target("account", accountId), details: new { reason }).ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> TakedownLink(TakedownLinkRequest request, ServerCallContext context)
    {
        // Abuse handling (F-6.7): the link stops opening at once and its sessions end. The server can't see what a link
        // holds, so this acts on a report; the reason goes to the audit trail.
        ArgumentNullException.ThrowIfNull(request);
        if (request.LinkId.Length != 16)
        {
            await Audit(context, "links.takedown", null, AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw Invalid("link_id must be 16 bytes.");
        }

        var linkId = new Guid(request.LinkId.Span, bigEndian: true);
        var reason = request.Reason.Trim();
        if (reason.Length is < 1 or > 200)
        {
            await Audit(context, "links.takedown", Target("link", linkId), AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw Invalid("Give a reason (1–200 characters).");
        }

        await using var c = await db.OpenConnectionAsync(context.CancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(context.CancellationToken).ConfigureAwait(false);
        if (!await TakeDownAsync(c, tx, linkId, context).ConfigureAwait(false))
        {
            await tx.RollbackAsync(context.CancellationToken).ConfigureAwait(false);
            await Audit(context, "links.takedown", Target("link", linkId), AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.NotFound, "No such link."));
        }

        await ResolveReportsAsync(c, tx, linkId, 1, context).ConfigureAwait(false);
        await tx.CommitAsync(context.CancellationToken).ConfigureAwait(false);
        await Audit(context, "links.takedown", Target("link", linkId), details: new { reason }).ConfigureAwait(false);
        return Done;
    }

    /// <summary>Stops a link opening at once and ends its sessions; false if there's no such link.</summary>
    private async Task<bool> TakeDownAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid linkId, ServerCallContext context)
    {
        if (await Exec(c, tx, "UPDATE links SET taken_down_at = coalesce(taken_down_at, @now) WHERE link_id = @l", context, ("now", time.GetUtcNow()), ("l", linkId)).ConfigureAwait(false) == 0)
        {
            return false;
        }

        await Exec(c, tx, "DELETE FROM link_sessions WHERE link_id = @l", context, ("l", linkId)).ConfigureAwait(false);
        return true;
    }

    /// <summary>Resolves every open report on a link (1 taken down, 2 dismissed); returns how many.</summary>
    private Task<int> ResolveReportsAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid linkId, short resolution, ServerCallContext context) =>
        Exec(c, tx, "UPDATE link_reports SET resolved_at = @now, resolved_by = @a, resolution = @r WHERE link_id = @l AND resolved_at IS NULL", context,
            ("now", time.GetUtcNow()), ("a", AdminAuthenticationHandler.Principal(context).AdminId), ("r", resolution), ("l", linkId));

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Support)]
    public override async Task<ListLinkReportsResponse> ListLinkReports(ListLinkReportsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var size = request.PageSize == 0 ? 100 : (int)Math.Min(request.PageSize, 500u);
        long? before = null;
        if (request.PageToken.Length > 0)
        {
            before = long.TryParse(request.PageToken, NumberStyles.None, CultureInfo.InvariantCulture, out var b) && b > 0 ? b : throw Invalid("page_token is not one this server issued.");
        }

        await using var cmd = db.CreateCommand("""
            SELECT r.report_id, r.link_id, r.reason, r.details, coalesce(r.network, ''), r.created_at, r.resolved_at, coalesce(r.resolution, 0),
                   l.revoked_at IS NULL AND l.taken_down_at IS NULL AND (l.expires_at IS NULL OR l.expires_at > @now)
            FROM link_reports r JOIN links l ON l.link_id = r.link_id
            WHERE (@all OR r.resolved_at IS NULL) AND (@before::bigint IS NULL OR r.report_id < @before)
            ORDER BY r.report_id DESC LIMIT @n
            """);
        cmd.Parameters.AddWithValue("all", request.IncludeResolved);
        cmd.Parameters.Add(new NpgsqlParameter<long?>("before", before) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint });
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        cmd.Parameters.AddWithValue("n", size + 1);
        var rows = new List<LinkReport>();
        await using (var r = await cmd.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(context.CancellationToken).ConfigureAwait(false))
            {
                rows.Add(new LinkReport
                {
                    ReportId = (ulong)r.GetInt64(0),
                    LinkId = Id(r.GetGuid(1)),
                    Reason = (uint)r.GetInt16(2),
                    Details = r.GetString(3),
                    Network = r.GetString(4),
                    CreatedUnixSeconds = r.GetFieldValue<DateTimeOffset>(5).ToUnixTimeSeconds(),
                    ResolvedUnixSeconds = r.IsDBNull(6) ? 0 : r.GetFieldValue<DateTimeOffset>(6).ToUnixTimeSeconds(),
                    Resolution = (uint)r.GetInt16(7),
                    LinkLive = r.GetBoolean(8),
                });
            }
        }

        var response = new ListLinkReportsResponse();
        response.Reports.AddRange(rows.Take(size));
        if (rows.Count > size)
        {
            response.NextPageToken = rows[size - 1].ReportId.ToString(CultureInfo.InvariantCulture);
        }

        await Audit(context, "links.reports.list", null).ConfigureAwait(false);
        return response;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> ResolveLinkReports(ResolveLinkReportsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var action = request.TakeDown ? "links.reports.takedown" : "links.reports.dismiss";
        if (request.LinkId.Length != 16)
        {
            await Audit(context, action, null, AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw Invalid("link_id must be 16 bytes.");
        }

        var linkId = new Guid(request.LinkId.Span, bigEndian: true);
        var reason = request.Reason.Trim();
        if (reason.Length is < 1 or > 200)
        {
            await Audit(context, action, Target("link", linkId), AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw Invalid("Give a reason (1–200 characters).");
        }

        await using var c = await db.OpenConnectionAsync(context.CancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(context.CancellationToken).ConfigureAwait(false);
        if (request.TakeDown && !await TakeDownAsync(c, tx, linkId, context).ConfigureAwait(false))
        {
            await tx.RollbackAsync(context.CancellationToken).ConfigureAwait(false);
            await Audit(context, action, Target("link", linkId), AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.NotFound, "No such link."));
        }

        var resolved = await ResolveReportsAsync(c, tx, linkId, request.TakeDown ? (short)1 : (short)2, context).ConfigureAwait(false);
        if (resolved == 0 && !request.TakeDown)
        {
            await tx.RollbackAsync(context.CancellationToken).ConfigureAwait(false);
            await Audit(context, action, Target("link", linkId), AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.NotFound, "That link has no open reports."));
        }

        await tx.CommitAsync(context.CancellationToken).ConfigureAwait(false);
        await Audit(context, action, Target("link", linkId), details: new { reason, reports = resolved }).ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> UnsuspendUser(UserRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var accountId = await AccountAsync(context, "users.unsuspend", request.AccountId).ConfigureAwait(false);
        await using var c = await db.OpenConnectionAsync(context.CancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(context.CancellationToken).ConfigureAwait(false);
        if (await Exec(c, tx, "UPDATE accounts SET suspended_at = NULL WHERE id = @a AND suspended_at IS NOT NULL", context, ("a", accountId)).ConfigureAwait(false) == 1)
        {
            await userAudit.WriteAsync(c, tx, accountId, null, AuditEvent.AccountUnsuspended, context.CancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(context.CancellationToken).ConfigureAwait(false);
        await Audit(context, "users.unsuspend", Target("account", accountId)).ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Support)]
    public override async Task<Empty> CancelUserDeletion(CancelUserDeletionRequest request, ServerCallContext context)
    {
        // Only at the user's request (F-3.9): a user who can't sign in to keep their account asks support. Starting a
        // deletion is never an admin action.
        ArgumentNullException.ThrowIfNull(request);
        var accountId = await AccountAsync(context, "users.cancel_deletion", request.AccountId).ConfigureAwait(false);
        var reason = request.Reason.Trim();
        if (reason.Length is < 1 or > 200)
        {
            await Audit(context, "users.cancel_deletion", Target("account", accountId), AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw Invalid("Give a reason (1–200 characters).");
        }

        await using var c = await db.OpenConnectionAsync(context.CancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(context.CancellationToken).ConfigureAwait(false);
        if (!await AccountDeletion.CancelAsync(c, tx, accountId, deletionEmails, userAudit, time.GetUtcNow(), context.CancellationToken).ConfigureAwait(false))
        {
            await tx.RollbackAsync(context.CancellationToken).ConfigureAwait(false);
            await Audit(context, "users.cancel_deletion", Target("account", accountId), AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "This account isn't waiting to be deleted."));
        }

        await tx.CommitAsync(context.CancellationToken).ConfigureAwait(false);
        await Audit(context, "users.cancel_deletion", Target("account", accountId), details: new { reason }).ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> SetQuotaOverride(SetQuotaOverrideRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var accountId = await AccountAsync(context, "users.set_quota", request.AccountId).ConfigureAwait(false);
        long? quota = request.HasQuotaBytes ? (long)Math.Min(request.QuotaBytes, long.MaxValue) : null;
        await using (var cmd = db.CreateCommand("UPDATE accounts SET quota_bytes_override = @q WHERE id = @a"))
        {
            cmd.Parameters.Add(new NpgsqlParameter<long?>("q", quota) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint });
            cmd.Parameters.AddWithValue("a", accountId);
            await cmd.ExecuteNonQueryAsync(context.CancellationToken).ConfigureAwait(false);
        }

        await Audit(context, "users.set_quota", Target("account", accountId), details: new { quota_bytes = quota }).ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> SetUserTier(SetUserTierRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var accountId = await AccountAsync(context, "users.set_tier", request.AccountId).ConfigureAwait(false);
        try
        {
            await using var cmd = db.CreateCommand("UPDATE accounts SET tier_id = @t WHERE id = @a");
            cmd.Parameters.AddWithValue("t", request.TierId);
            cmd.Parameters.AddWithValue("a", accountId);
            await cmd.ExecuteNonQueryAsync(context.CancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            await Audit(context, "users.set_tier", Target("account", accountId), AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.NotFound, "No such tier."));
        }

        await Audit(context, "users.set_tier", Target("account", accountId), details: new { tier = request.TierId }).ConfigureAwait(false);
        return Done;
    }

    // ---- Tiers (operator+) ----

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<ListTiersResponse> ListTiers(Empty request, ServerCallContext context)
    {
        await using var cmd = db.CreateCommand("""
            SELECT t.id, t.display_name, t.quota_bytes, t.quota_basis, t.max_file_bytes, t.version_retention_days, (SELECT count(*) FROM accounts a WHERE a.tier_id = t.id), coalesce(t.storage_profile_id, '')
            FROM tiers t ORDER BY t.id
            """);
        var response = new ListTiersResponse();
        await using (var r = await cmd.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(context.CancellationToken).ConfigureAwait(false))
            {
                var t = new Tier { Id = r.GetString(0), DisplayName = r.GetString(1), QuotaBasis = (uint)r.GetInt16(3), VersionRetentionDays = (uint)r.GetInt32(5), Accounts = (ulong)r.GetInt64(6), StorageProfileId = r.GetString(7) };
                if (!r.IsDBNull(2))
                {
                    t.QuotaBytes = (ulong)r.GetInt64(2);
                }

                if (!r.IsDBNull(4))
                {
                    t.MaxFileBytes = (ulong)r.GetInt64(4);
                }

                response.Tiers.Add(t);
            }
        }

        await Audit(context, "tiers.list", null).ConfigureAwait(false);
        return response;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> UpsertTier(Tier request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = "tier:" + request.Id;
        if (!System.Text.RegularExpressions.Regex.IsMatch(request.Id, "^[a-z0-9][a-z0-9-]{0,31}$") || request.DisplayName.Trim().Length is < 1 or > 100 ||
            request.QuotaBasis is not (1 or 2) || request.VersionRetentionDays is < 1 or > 3650 || (request.HasMaxFileBytes && request.MaxFileBytes == 0))
        {
            await Audit(context, "tiers.upsert", target, AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw Invalid("Check the tier: id (a–z, 0–9, '-', up to 32), name (1–100), basis (1 or 2), retention (1–3650 days), max file size (> 0).");
        }

        await using (var cmd = db.CreateCommand("""
            INSERT INTO tiers (id, display_name, quota_bytes, quota_basis, max_file_bytes, version_retention_days) VALUES (@id, @n, @q, @b, @m, @r)
            ON CONFLICT (id) DO UPDATE SET display_name = @n, quota_bytes = @q, quota_basis = @b, max_file_bytes = @m, version_retention_days = @r, updated_at = now()
            """))
        {
            cmd.Parameters.AddWithValue("id", request.Id);
            cmd.Parameters.AddWithValue("n", request.DisplayName.Trim());
            cmd.Parameters.Add(new NpgsqlParameter<long?>("q", request.HasQuotaBytes ? (long)Math.Min(request.QuotaBytes, long.MaxValue) : null) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint });
            cmd.Parameters.AddWithValue("b", (short)request.QuotaBasis);
            cmd.Parameters.Add(new NpgsqlParameter<long?>("m", request.HasMaxFileBytes ? (long)Math.Min(request.MaxFileBytes, long.MaxValue) : null) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint });
            cmd.Parameters.AddWithValue("r", (int)request.VersionRetentionDays);
            await cmd.ExecuteNonQueryAsync(context.CancellationToken).ConfigureAwait(false);
        }

        await Audit(context, "tiers.upsert", target, details: new { quota_bytes = request.HasQuotaBytes ? (ulong?)request.QuotaBytes : null, basis = request.QuotaBasis, retention_days = request.VersionRetentionDays }).ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> DeleteTier(DeleteTierRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = "tier:" + request.Id;
        await using var cmd = db.CreateCommand("DELETE FROM tiers WHERE id = @id AND id <> 'default' AND NOT EXISTS (SELECT 1 FROM accounts WHERE tier_id = @id)");
        cmd.Parameters.AddWithValue("id", request.Id);
        if (await cmd.ExecuteNonQueryAsync(context.CancellationToken).ConfigureAwait(false) != 1)
        {
            await Audit(context, "tiers.delete", target, AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Only an unused tier other than \"default\" can be deleted."));
        }

        await Audit(context, "tiers.delete", target).ConfigureAwait(false);
        return Done;
    }

    // ---- Flags and export (operator+) ----

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<ListFeatureFlagsResponse> ListFeatureFlags(Empty request, ServerCallContext context)
    {
        var response = new ListFeatureFlagsResponse();
        response.Flags.AddRange((await flags.ListAsync(context.CancellationToken).ConfigureAwait(false)).Select(f => new FeatureFlag { Key = f.Key, Description = f.Description, Enabled = f.Enabled, Overridden = f.Overridden }));
        await Audit(context, "flags.list", null).ConfigureAwait(false);
        return response;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> SetFeatureFlag(SetFeatureFlagRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var me = AdminAuthenticationHandler.Principal(context);
        var target = "flag:" + request.Key;
        if (!await flags.SetAsync(request.Key, request.HasEnabled ? request.Enabled : null, me.AdminId, context.CancellationToken).ConfigureAwait(false))
        {
            await Audit(context, "flags.set", target, AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.NotFound, "No such feature flag."));
        }

        await Audit(context, "flags.set", target, details: new { enabled = request.HasEnabled ? (bool?)request.Enabled : null }).ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task ExportUsage(ExportUsageRequest request, IServerStreamWriter<ExportChunk> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        var (from, to) = Range(request.From, request.To, maxDays: 800);
        var format = request.Format is "" or "csv" ? UsageExportFormat.Csv : request.Format == "json" ? UsageExportFormat.Json : throw Invalid("format must be csv or json.");
        Guid? account = request.AccountId.IsEmpty ? null : ParseId(request.AccountId);
        await using (var stream = new ChunkStream(responseStream, context.CancellationToken))
        {
            await meter.ExportAsync(from, to, account, format, stream, context.CancellationToken).ConfigureAwait(false);
        }

        await Audit(context, "usage.export", account is { } a ? Target("account", a) : null, details: new { from = request.From, to = request.To, format = format.ToString().ToLowerInvariant() }).ConfigureAwait(false);
    }

    // ---- Stores and storage profiles (operator+) ----

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<ListStoresResponse> ListStores(Empty request, ServerCallContext context)
    {
        var response = new ListStoresResponse();
        response.Stores.AddRange(await StoresAsync(context.CancellationToken).ConfigureAwait(false));
        await Audit(context, "stores.list", null).ConfigureAwait(false);
        return response;
    }

    private async Task<List<Store>> StoresAsync(CancellationToken ct)
    {
        var list = new List<Store>();
        foreach (var st in await stores.ListAsync(ct).ConfigureAwait(false))
        {
            var p = new Store { Id = st.Id, Provider = (Protocol.Admin.V1.StoreProvider)(short)st.Provider, DisplayName = st.DisplayName, SettingsJson = st.Settings.ToJsonString(), Version = (uint)st.Version, Disabled = st.Disabled, LastProbeUnixSeconds = st.LastProbeAt?.ToUnixTimeSeconds() ?? 0, LoadError = st.LoadError ?? string.Empty };
            p.CredentialKeys.AddRange(st.CredentialKeys);
            if (st.LastProbeOk is { } ok)
            {
                p.LastProbeOk = ok;
            }

            list.Add(p);
        }

        return list;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Support)]
    public override async Task<SystemHealth> GetSystemHealth(Empty request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ct = context.CancellationToken;
        var started = time.GetTimestamp();
        await using (var ping = db.CreateCommand("SELECT 1"))
        {
            await ping.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }

        var health = new SystemHealth
        {
            ServerVersion = typeof(AdminGrpcService).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "unknown",
            DatabaseMilliseconds = (uint)Math.Min(uint.MaxValue, time.GetElapsedTime(started).TotalMilliseconds),
        };
        await using (var cmd = db.CreateCommand("""
            SELECT (SELECT coalesce(max(version), 0) FROM schema_migrations),
                   (SELECT count(*) FROM accounts),
                   (SELECT count(*) FROM email_outbox WHERE sent_at IS NULL AND failed_at IS NULL),
                   (SELECT count(*) FROM email_outbox WHERE failed_at IS NOT NULL),
                   (SELECT min(created_at) FROM email_outbox WHERE sent_at IS NULL AND failed_at IS NULL),
                   (SELECT count(*) FROM upload_sessions WHERE committed_at IS NULL AND expires_at > @now)
            """))
        {
            cmd.Parameters.AddWithValue("now", time.GetUtcNow());
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await r.ReadAsync(ct).ConfigureAwait(false);
            health.SchemaVersion = (uint)Convert.ToInt64(r.GetValue(0), System.Globalization.CultureInfo.InvariantCulture);
            health.Accounts = (ulong)r.GetInt64(1);
            health.EmailsWaiting = (ulong)r.GetInt64(2);
            health.EmailsFailed = (ulong)r.GetInt64(3);
            health.OldestWaitingEmailUnixSeconds = r.IsDBNull(4) ? 0 : r.GetFieldValue<DateTimeOffset>(4).ToUnixTimeSeconds();
            health.OpenUploadSessions = (ulong)r.GetInt64(5);
        }

        health.Stores.AddRange(await StoresAsync(ct).ConfigureAwait(false));
        await Audit(context, "health.read", null).ConfigureAwait(false);
        return health;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<StoreChangeResponse> AddStore(AddStoreRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = "store:" + request.Id;
        var spec = new StoreSpec(request.Id, (Storage.Registry.StoreProvider)(short)request.Provider, JsonObjectOf(request.SettingsJson, "settings_json") ?? [], JsonObjectOf(request.CredentialsJson, "credentials_json"));
        var (probe, saved) = await StoreCall(context, "stores.add", target, () => stores.AddAsync(spec, request.DisplayName, AdminAuthenticationHandler.Principal(context).AdminId, context.CancellationToken)).ConfigureAwait(false);
        await Audit(context, "stores.add", target, saved ? AdminAudit.Outcome.Ok : AdminAudit.Outcome.Failed,
            new { provider = request.Provider.ToString(), settings = spec.Settings.ToJsonString(), credential_keys = spec.Credentials?.Select(k => k.Key).ToArray(), probe = probe.FirstError }).ConfigureAwait(false);
        return new StoreChangeResponse { Saved = saved, Probe = ToProto(probe) };
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<StoreChangeResponse> UpdateStore(UpdateStoreRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = "store:" + request.Id;
        var settings = request.HasSettingsJson ? JsonObjectOf(request.SettingsJson, "settings_json") ?? [] : null;
        var credentials = request.HasCredentialsJson ? JsonObjectOf(request.CredentialsJson, "credentials_json") ?? [] : null;
        var (probe, saved) = await StoreCall(context, "stores.update", target, () => stores.UpdateAsync(request.Id, request.HasDisplayName ? request.DisplayName : null, settings, credentials, AdminAuthenticationHandler.Principal(context).AdminId, context.CancellationToken)).ConfigureAwait(false);
        await Audit(context, "stores.update", target, saved ? AdminAudit.Outcome.Ok : AdminAudit.Outcome.Failed,
            new { settings = settings?.ToJsonString(), credentials_replaced = credentials is not null, probe = probe?.FirstError }).ConfigureAwait(false);
        var response = new StoreChangeResponse { Saved = saved };
        if (probe is not null)
        {
            response.Probe = ToProto(probe);
        }

        return response;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<ProbeResponse> ProbeStore(StoreRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var probe = await StoreCall(context, "stores.probe", "store:" + request.Id, () => stores.ProbeAsync(request.Id, context.CancellationToken)).ConfigureAwait(false);
        await Audit(context, "stores.probe", "store:" + request.Id, details: new { ok = probe.Ok, probe = probe.FirstError }).ConfigureAwait(false);
        return ToProto(probe);
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> SetStoreDisabled(SetStoreDisabledRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var action = request.Disabled ? "stores.disable" : "stores.enable";
        await StoreCall(context, action, "store:" + request.Id, async () =>
        {
            await stores.SetDisabledAsync(request.Id, request.Disabled, AdminAuthenticationHandler.Principal(context).AdminId, context.CancellationToken).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        await Audit(context, action, "store:" + request.Id).ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<ListStorageProfilesResponse> ListStorageProfiles(Empty request, ServerCallContext context)
    {
        var response = new ListStorageProfilesResponse();
        response.Profiles.AddRange((await stores.ListProfilesAsync(context.CancellationToken).ConfigureAwait(false))
            .Select(p => new StorageProfile { Id = p.Id, DisplayName = p.DisplayName, WriteStoreId = p.WriteStoreId, IsDefault = p.IsDefault, Tiers = (ulong)p.Tiers, Accounts = (ulong)p.Accounts }));
        await Audit(context, "profiles.list", null).ConfigureAwait(false);
        return response;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> UpsertStorageProfile(StorageProfile request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = "profile:" + request.Id;
        await StoreCall(context, "profiles.upsert", target, async () =>
        {
            await stores.UpsertProfileAsync(request.Id, request.DisplayName, request.WriteStoreId, request.IsDefault, context.CancellationToken).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        await Audit(context, "profiles.upsert", target, details: new { write_store = request.WriteStoreId, is_default = request.IsDefault }).ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> DeleteStorageProfile(StorageProfileRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        await StoreCall(context, "profiles.delete", "profile:" + request.Id, async () =>
        {
            await stores.DeleteProfileAsync(request.Id, context.CancellationToken).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        await Audit(context, "profiles.delete", "profile:" + request.Id).ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> SetTierStorageProfile(SetTierStorageProfileRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = request.ProfileId.Length == 0 ? null : request.ProfileId;
        await StoreCall(context, "tiers.set_profile", "tier:" + request.TierId, async () =>
        {
            await stores.SetTierProfileAsync(request.TierId, profile, context.CancellationToken).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        await Audit(context, "tiers.set_profile", "tier:" + request.TierId, details: new { profile }).ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Operator)]
    public override async Task<Empty> SetUserStorageProfile(SetUserStorageProfileRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var accountId = await AccountAsync(context, "users.set_profile", request.AccountId).ConfigureAwait(false);
        var profile = request.ProfileId.Length == 0 ? null : request.ProfileId;
        await StoreCall(context, "users.set_profile", Target("account", accountId), async () =>
        {
            await stores.SetAccountProfileAsync(accountId, profile, context.CancellationToken).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        await Audit(context, "users.set_profile", Target("account", accountId), details: new { profile }).ConfigureAwait(false);
        return Done;
    }

    private static ProbeResponse ToProto(ProbeResult probe)
    {
        var p = new ProbeResponse { Ok = probe.Ok };
        p.Steps.AddRange(probe.Steps.Select(s => new Protocol.Admin.V1.ProbeStep { Name = s.Name, Ok = s.Ok, Milliseconds = (ulong)s.Milliseconds, Error = s.Error ?? string.Empty }));
        return p;
    }

    private static System.Text.Json.Nodes.JsonObject? JsonObjectOf(string json, string field)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject ?? throw Invalid(field + " must be a JSON object.");
        }
        catch (System.Text.Json.JsonException)
        {
            throw Invalid(field + " isn't valid JSON."); // the parser's message could quote the (secret) input, so it isn't passed on
        }
    }

    /// <summary>Runs a registry call, turning refusals into gRPC errors and recording failures.</summary>
    private async Task<T> StoreCall<T>(ServerCallContext context, string action, string target, Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (StoreConfigurationException e)
        {
            await Audit(context, action, target, AdminAudit.Outcome.Failed, new { error = e.Message }).ConfigureAwait(false);
            throw Invalid(e.Message);
        }
        catch (StoreAdminException e)
        {
            await Audit(context, action, target, AdminAudit.Outcome.Failed, new { error = e.Message }).ConfigureAwait(false);
            throw new RpcException(new Status(e.Reason == StoreAdminRefusal.NotFound ? StatusCode.NotFound : StatusCode.FailedPrecondition, e.Message));
        }
    }

    // ---- Admins (owner) ----

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Owner)]
    public override async Task<SetupTokenResponse> CreateAdmin(CreateAdminRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var me = AdminAuthenticationHandler.Principal(context);
        AdminSetupToken created;
        try
        {
            created = await AdminProvisioning.CreateAsync(db, request.Email, request.DisplayName, (AdminRole)(short)request.Role, me.AdminId, time, context.CancellationToken).ConfigureAwait(false);
        }
        catch (AdminProvisioningException e)
        {
            await Audit(context, "admins.create", null, AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw Invalid(e.Message);
        }

        await Audit(context, "admins.create", Target("admin", created.AdminId), details: new { role = request.Role.ToString().ToLowerInvariant() }).ConfigureAwait(false);
        return new SetupTokenResponse { AdminId = Id(created.AdminId), SetupToken = created.Token, ExpiresUnixSeconds = created.ExpiresAt.ToUnixTimeSeconds() };
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Owner)]
    public override async Task<ListAdminsResponse> ListAdmins(Empty request, ServerCallContext context)
    {
        var response = new ListAdminsResponse();
        response.Admins.AddRange(await ListAdminInfoAsync(null, context.CancellationToken).ConfigureAwait(false));
        await Audit(context, "admins.list", null).ConfigureAwait(false);
        return response;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Owner)]
    public override async Task<Empty> SetAdminRole(SetAdminRoleRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = ParseId(request.AdminId);
        if (!Enum.IsDefined((AdminRole)(short)request.Role))
        {
            throw Invalid("Unknown role.");
        }

        await ChangeAdminAsync(context, "admins.set_role", target, keepsOwnership: request.Role == Role.Owner, "UPDATE admins SET role = @r WHERE id = @id", ("r", (short)request.Role)).ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Owner)]
    public override async Task<Empty> DisableAdmin(AdminRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = ParseId(request.AdminId);
        await ChangeAdminAsync(context, "admins.disable", target, keepsOwnership: false, "UPDATE admins SET disabled_at = now() WHERE id = @id AND disabled_at IS NULL; UPDATE admin_sessions SET revoked_at = now() WHERE admin_id = @id AND revoked_at IS NULL").ConfigureAwait(false);
        return Done;
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Owner)]
    public override async Task<SetupTokenResponse> ResetAdmin(AdminRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = ParseId(request.AdminId);
        await using var c = await db.OpenConnectionAsync(context.CancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(context.CancellationToken).ConfigureAwait(false);
        AdminSetupToken token;
        try
        {
            token = await AdminProvisioning.ResetAsync(c, tx, target, time, context.CancellationToken).ConfigureAwait(false);
        }
        catch (AdminProvisioningException)
        {
            await tx.RollbackAsync(context.CancellationToken).ConfigureAwait(false);
            await Audit(context, "admins.reset", Target("admin", target), AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.NotFound, "No such admin."));
        }

        await tx.CommitAsync(context.CancellationToken).ConfigureAwait(false);
        await Audit(context, "admins.reset", Target("admin", target)).ConfigureAwait(false);
        return new SetupTokenResponse { AdminId = Id(target), SetupToken = token.Token, ExpiresUnixSeconds = token.ExpiresAt.ToUnixTimeSeconds() };
    }

    /// <inheritdoc />
    [Authorize(Policy = AdminPolicies.Owner)]
    public override async Task<ListAdminAuditResponse> ListAdminAudit(ListAdminAuditRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var size = request.PageSize == 0 ? 50 : (int)Math.Min(request.PageSize, 200u);
        long? before = null;
        if (request.PageToken.Length > 0)
        {
            before = long.TryParse(request.PageToken, NumberStyles.None, CultureInfo.InvariantCulture, out var b) && b > 0 ? b : throw Invalid("page_token is not one this server issued.");
        }

        await using var cmd = db.CreateCommand("""
            SELECT id, admin_id, action, target, outcome, host(ip_prefix) || '/' || masklen(ip_prefix), at, details::text FROM admin_audit
            WHERE (@before::bigint IS NULL OR id < @before) ORDER BY id DESC LIMIT @n
            """);
        cmd.Parameters.Add(new NpgsqlParameter<long?>("before", before) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint });
        cmd.Parameters.AddWithValue("n", size + 1);
        var rows = new List<(long Id, AdminAuditEntry Entry)>();
        await using (var r = await cmd.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(context.CancellationToken).ConfigureAwait(false))
            {
                rows.Add((r.GetInt64(0), new AdminAuditEntry
                {
                    AdminId = r.IsDBNull(1) ? ByteString.Empty : Id(r.GetGuid(1)),
                    Action = r.GetString(2),
                    Target = r.IsDBNull(3) ? string.Empty : r.GetString(3),
                    Outcome = (uint)r.GetInt16(4),
                    IpPrefix = r.IsDBNull(5) ? string.Empty : r.GetString(5),
                    AtUnixSeconds = r.GetFieldValue<DateTimeOffset>(6).ToUnixTimeSeconds(),
                    DetailsJson = r.IsDBNull(7) ? string.Empty : r.GetString(7),
                }));
            }
        }

        var response = new ListAdminAuditResponse();
        response.Entries.AddRange(rows.Take(size).Select(x => x.Entry));
        if (rows.Count > size)
        {
            response.NextPageToken = rows[size - 1].Id.ToString(CultureInfo.InvariantCulture);
        }

        return response; // reading the trail is not itself recorded, so paging it doesn't flood it
    }

    // ---- Helpers ----

    private static SessionResponse Session((string Token, DateTimeOffset ExpiresAt, AdminRole Role) s) =>
        new() { SessionToken = s.Token, ExpiresUnixSeconds = s.ExpiresAt.ToUnixTimeSeconds(), Role = (Role)(short)s.Role };

    /// <summary>Sign-in and setup obey <c>Admin:AllowedNetworks</c> too, not just calls made with a session.</summary>
    private async Task RequireAllowedNetworkAsync(ServerCallContext context, string action)
    {
        if (!AdminAuthenticationHandler.NetworkAllowed(ClientNetwork.Address(context.GetHttpContext()), options.AllowedNetworks))
        {
            await audit.WriteAsync(null, action, null, AdminAudit.Outcome.Denied, new { reason = "network" }, context.CancellationToken).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Admin sign-in isn't available from this network."));
        }
    }

    private static async Task<T> AuthCall<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (AdminAuthException e)
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, e.Message));
        }
    }

    private Task Audit(ServerCallContext context, string action, string? target, AdminAudit.Outcome outcome = AdminAudit.Outcome.Ok, object? details = null) =>
        audit.WriteAsync(AdminAuthenticationHandler.Principal(context).AdminId, action, target, outcome, details, context.CancellationToken);

    private async Task<Guid> AccountAsync(ServerCallContext context, string action, ByteString idBytes)
    {
        var id = ParseId(idBytes);
        await using var cmd = db.CreateCommand("SELECT EXISTS (SELECT 1 FROM accounts WHERE id = @a)");
        cmd.Parameters.AddWithValue("a", id);
        if (await cmd.ExecuteScalarAsync(context.CancellationToken).ConfigureAwait(false) is not true)
        {
            await Audit(context, action, Target("account", id), AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.NotFound, "No such account."));
        }

        return id;
    }

    /// <summary>Changes an admin, refusing anything that would leave no active owner.</summary>
    private async Task ChangeAdminAsync(ServerCallContext context, string action, Guid target, bool keepsOwnership, string sql, params (string Name, object Value)[] p)
    {
        await using var c = await db.OpenConnectionAsync(context.CancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(context.CancellationToken).ConfigureAwait(false);
        var owners = new List<Guid>();
        // NO KEY UPDATE: serialises owner changes without blocking the foreign-key checks of audit inserts.
        await using (var lockOwners = new NpgsqlCommand("SELECT id FROM admins WHERE role = 1 AND disabled_at IS NULL FOR NO KEY UPDATE", c, tx))
        await using (var r = await lockOwners.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(context.CancellationToken).ConfigureAwait(false))
            {
                owners.Add(r.GetGuid(0));
            }
        }

        if (!keepsOwnership && owners.Count == 1 && owners[0] == target)
        {
            await tx.RollbackAsync(context.CancellationToken).ConfigureAwait(false);
            await Audit(context, action, Target("admin", target), AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "That would leave no active owner. Make someone else an owner first."));
        }

        if (await Exec(c, tx, sql, context, [("id", target), .. p]).ConfigureAwait(false) < 1)
        {
            await tx.RollbackAsync(context.CancellationToken).ConfigureAwait(false);
            await Audit(context, action, Target("admin", target), AdminAudit.Outcome.Failed).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.NotFound, "No such admin, or no change."));
        }

        await tx.CommitAsync(context.CancellationToken).ConfigureAwait(false);
        await Audit(context, action, Target("admin", target), details: p.Length > 0 ? new { role = ((AdminRole)(short)p[0].Value).ToString().ToLowerInvariant() } : null).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<AdminInfo>> ListAdminInfoAsync(Guid? only, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            SELECT id, email_normalized, display_name, role, disabled_at IS NOT NULL, totp_confirmed_at IS NOT NULL, created_at, last_login_at
            FROM admins WHERE (@id::uuid IS NULL OR id = @id) ORDER BY created_at, id
            """);
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("id", only) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<AdminInfo>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new AdminInfo
            {
                AdminId = Id(r.GetGuid(0)), Email = r.GetString(1), DisplayName = r.GetString(2), Role = (Role)r.GetInt16(3), Disabled = r.GetBoolean(4), SetupComplete = r.GetBoolean(5),
                CreatedUnixSeconds = r.GetFieldValue<DateTimeOffset>(6).ToUnixTimeSeconds(), LastLoginUnixSeconds = r.IsDBNull(7) ? 0 : r.GetFieldValue<DateTimeOffset>(7).ToUnixTimeSeconds(),
            });
        }

        return list;
    }

    private static async Task<int> Exec(NpgsqlConnection c, NpgsqlTransaction tx, string sql, ServerCallContext context, params (string Name, object Value)[] p)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx);
        foreach (var (n, v) in p)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return await cmd.ExecuteNonQueryAsync(context.CancellationToken).ConfigureAwait(false);
    }

    private static (DateOnly From, DateOnly To) Range(string from, string to, int maxDays)
    {
        if (!DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var f) ||
            !DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) || t < f || t.DayNumber - f.DayNumber > maxDays)
        {
            throw Invalid($"from and to must be YYYY-MM-DD, in order, at most {maxDays} days apart.");
        }

        return (f, t);
    }

    private static Guid ParseId(ByteString bytes) =>
        bytes.Length == 16 && new Guid(bytes.ToByteArray(), bigEndian: true) is var g && g != Guid.Empty ? g : throw Invalid("IDs are 16 bytes.");

    private static ByteString Id(Guid g)
    {
        var b = new byte[16];
        _ = g.TryWriteBytes(b, bigEndian: true, out _);
        return ByteString.CopyFrom(b);
    }

    private static string Target(string kind, Guid id) => kind + ":" + id.ToString("D");

    private static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, "Invalid request: " + message));

    /// <summary>A write-only stream that sends what's written as <see cref="ExportChunk"/> messages of up to 64 KiB.</summary>
    private sealed class ChunkStream(IServerStreamWriter<ExportChunk> writer, CancellationToken ct) : Stream
    {
        private readonly MemoryStream _buffer = new();

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => FlushAsync(ct).GetAwaiter().GetResult();

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            if (_buffer.Length > 0)
            {
                await writer.WriteAsync(new ExportChunk { Data = ByteString.CopyFrom(_buffer.GetBuffer(), 0, (int)_buffer.Length) }, ct).ConfigureAwait(false);
                _buffer.SetLength(0);
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _buffer.Write(buffer.Span);
            if (_buffer.Length >= 64 * 1024)
            {
                await FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override async ValueTask DisposeAsync()
        {
            await FlushAsync(ct).ConfigureAwait(false);
            await _buffer.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _buffer.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

using System.Text;
using DataSynx.Api.Admin;
using DataSynx.Core.Crypto;
using DataSynx.Data.Admin;
using DataSynx.Data.Usage;
using DataSynx.Protocol.Account.V1;
using DataSynx.Protocol.Admin.V1;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;
using AdminLogin = DataSynx.Protocol.Admin.V1.LoginRequest;
using AdminTier = DataSynx.Protocol.Admin.V1.Tier;
using Empty = DataSynx.Protocol.Admin.V1.Empty;

namespace DataSynx.Api.Tests;

/// <summary>Admins: setup, sign-in, roles, user management, tiers, flags, export, audit (F-3.10).</summary>
public sealed partial class SignInTests
{
    private const string AdminPassword = "a long admin passphrase";

    private AdminService.AdminServiceClient Admin => new(_channel);

    private sealed record TestAdmin(Guid Id, string Email, string Session, SecretBytes Totp);

    private static Metadata AdminBearer(string session, string? ip = null)
    {
        var m = new Metadata { { "authorization", "Bearer " + session } };
        if (ip is not null)
        {
            m.Add("x-test-client-ip", ip);
        }

        return m;
    }

    /// <summary>Creates an admin the way an owner (or the create-admin command) would, then completes setup as the new admin.</summary>
    private async Task<TestAdmin> NewAdminAsync(AdminRole role, string? email = null, AdminService.AdminServiceClient? client = null, string? ip = null)
    {
        client ??= Admin;
        var from = ip is null ? new Metadata() : From(ip);
        email ??= $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@ops.example.com";
        var created = await AdminProvisioning.CreateAsync(_db.DataSource, email, role + " admin", role, null, _time, Ct);
        var setup = await client.SetupAsync(new SetupRequest { SetupToken = created.Token, NewPassword = AdminPassword }, from, cancellationToken: Ct);
        var secret = SecretBytes.CopyOf(Base32Decode(setup.TotpSecretBase32));
        _disposables.Add(secret);
        var session = await client.ConfirmSetupAsync(new ConfirmSetupRequest { SetupToken = created.Token, TotpCode = CodeAt(secret) }, from, cancellationToken: Ct);
        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds)); // the confirming code's step is spent
        return new TestAdmin(created.AdminId, email, session.SessionToken, secret);
    }

    private async Task<long> AuditCount(string action, short outcome = 1) =>
        await Count("SELECT count(*) FROM admin_audit WHERE action = @a AND outcome = @o", ("a", action), ("o", outcome));

    // ---- Setup and sign-in ----

    [Fact]
    public async Task An_admin_sets_up_with_a_one_time_token_then_signs_in_with_password_and_code()
    {
        var created = await AdminProvisioning.CreateAsync(_db.DataSource, "Root@Ops.Example.com", "Root", AdminRole.Owner, null, _time, Ct);
        Assert.StartsWith(AdminProvisioning.SetupTokenPrefix, created.Token, StringComparison.Ordinal);
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Admin.SetupAsync(new SetupRequest { SetupToken = created.Token, NewPassword = "too short" }, cancellationToken: Ct).ResponseAsync));

        var setup = await Admin.SetupAsync(new SetupRequest { SetupToken = created.Token, NewPassword = AdminPassword }, cancellationToken: Ct);
        Assert.Contains("issuer=DataSynx%20Admin", setup.OtpauthUri, StringComparison.Ordinal);
        using var secret = SecretBytes.CopyOf(Base32Decode(setup.TotpSecretBase32));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Admin.LoginAsync(new AdminLogin { Email = "root@ops.example.com", Password = AdminPassword, TotpCode = CodeAt(secret) }, cancellationToken: Ct).ResponseAsync)); // not until the code is confirmed
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Admin.ConfirmSetupAsync(new ConfirmSetupRequest { SetupToken = created.Token, TotpCode = "000000" }, cancellationToken: Ct).ResponseAsync));
        var session = await Admin.ConfirmSetupAsync(new ConfirmSetupRequest { SetupToken = created.Token, TotpCode = CodeAt(secret) }, cancellationToken: Ct);
        Assert.Equal(Role.Owner, session.Role);
        Assert.StartsWith(AdminAuth.SessionPrefix, session.SessionToken, StringComparison.Ordinal);
        Assert.Equal("root@ops.example.com", (await Admin.WhoAmIAsync(new Empty(), AdminBearer(session.SessionToken), cancellationToken: Ct)).Email);

        // The setup token is spent; the stored password is an Argon2id hash, never the password.
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Admin.SetupAsync(new SetupRequest { SetupToken = created.Token, NewPassword = "another long passphrase" }, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(0L, await Count("SELECT count(*) FROM admins WHERE position(convert_to(@p, 'UTF8') in password_hash) > 0", ("p", AdminPassword)));

        // Sign-in needs both factors; every failure looks the same; a code works once.
        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        var code = CodeAt(secret);
        async Task<RpcException> Fail(string email, string password, string totp) => await Assert.ThrowsAsync<RpcException>(() => Admin.LoginAsync(new AdminLogin { Email = email, Password = password, TotpCode = totp }, cancellationToken: Ct).ResponseAsync);
        var wrongPassword = await Fail("root@ops.example.com", "not the passphrase!", code);
        var wrongCode = await Fail("root@ops.example.com", AdminPassword, "000000");
        var unknown = await Fail("nobody@ops.example.com", AdminPassword, code);
        Assert.All(new[] { wrongCode, unknown }, e => Assert.Equal((wrongPassword.StatusCode, wrongPassword.Status.Detail), (e.StatusCode, e.Status.Detail)));
        Assert.NotNull(await Admin.LoginAsync(new AdminLogin { Email = "ROOT@ops.example.com", Password = AdminPassword, TotpCode = code }, cancellationToken: Ct));
        _ = await Fail("root@ops.example.com", AdminPassword, code); // replayed

        Assert.Equal(1L, await AuditCount("admin.setup_confirm"));
        Assert.True(await AuditCount("admin.login", 2) >= 4);
    }

    [Fact]
    public async Task Setup_tokens_expire()
    {
        var created = await AdminProvisioning.CreateAsync(_db.DataSource, "late@ops.example.com", "Late", AdminRole.Support, null, _time, Ct);
        _time.Advance(AdminProvisioning.SetupLifetime + TimeSpan.FromMinutes(1));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Admin.SetupAsync(new SetupRequest { SetupToken = created.Token, NewPassword = AdminPassword }, cancellationToken: Ct).ResponseAsync));
        await Assert.ThrowsAsync<AdminProvisioningException>(() => AdminProvisioning.CreateAsync(_db.DataSource, "LATE@ops.example.com", "Again", AdminRole.Support, null, _time, Ct));
    }

    [Fact]
    public async Task User_and_admin_tokens_never_work_on_each_others_apis()
    {
        var user = await RegisterAsync("crossing@example.com");
        var userSession = (await LoginAsync(user, NewDevice())).Session;
        var admin = await NewAdminAsync(AdminRole.Owner);

        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Admin.WhoAmIAsync(new Empty(), new Metadata { { "authorization", "Bearer " + userSession.AccessToken } }, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Client.GetAccountAsync(new GetAccountRequest(), AdminBearer(admin.Session), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Admin.WhoAmIAsync(new Empty(), cancellationToken: Ct).ResponseAsync));
    }

    [Fact]
    public async Task Admin_sessions_time_out_when_idle_and_after_twelve_hours()
    {
        var admin = await NewAdminAsync(AdminRole.Support);
        Task<AdminInfo> Who() => Admin.WhoAmIAsync(new Empty(), AdminBearer(admin.Session), cancellationToken: Ct).ResponseAsync;
        for (var i = 0; i < 28; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(25)); // active every 25 minutes: stays signed in (28 × 25 min = 11 h 40)...
            _ = await Who();
        }

        _time.Advance(TimeSpan.FromMinutes(25));
        Assert.Equal(StatusCode.Unauthenticated, await Status(Who)); // ...but not past 12 hours, however active

        var other = await NewAdminAsync(AdminRole.Support);
        _time.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Admin.WhoAmIAsync(new Empty(), AdminBearer(other.Session), cancellationToken: Ct).ResponseAsync));
    }

    // ---- Roles ----

    [Fact]
    public async Task Each_role_can_do_its_own_job_and_nothing_more_and_refusals_are_audited()
    {
        var user = await RegisterAsync("roles@example.com");
        var support = await NewAdminAsync(AdminRole.Support);
        var op = await NewAdminAsync(AdminRole.Operator);
        var owner = await NewAdminAsync(AdminRole.Owner);
        var userId = Id(user.AccountId);

        Task Search(TestAdmin a) => Admin.SearchUsersAsync(new SearchUsersRequest { Query = "roles@" }, AdminBearer(a.Session), cancellationToken: Ct).ResponseAsync;
        Task Suspend(TestAdmin a) => Admin.SuspendUserAsync(new SuspendUserRequest { AccountId = userId, Reason = "test" }, AdminBearer(a.Session), cancellationToken: Ct).ResponseAsync;
        Task Unsuspend(TestAdmin a) => Admin.UnsuspendUserAsync(new UserRequest { AccountId = userId }, AdminBearer(a.Session), cancellationToken: Ct).ResponseAsync;
        Task Flags(TestAdmin a) => Admin.ListFeatureFlagsAsync(new Empty(), AdminBearer(a.Session), cancellationToken: Ct).ResponseAsync;
        Task Admins(TestAdmin a) => Admin.ListAdminsAsync(new Empty(), AdminBearer(a.Session), cancellationToken: Ct).ResponseAsync;

        await Search(support);
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Suspend(support)));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Flags(support)));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Admins(support)));
        await Suspend(op);
        await Unsuspend(op);
        await Flags(op);
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Admins(op)));
        await Admins(owner);
        await Suspend(owner);

        Assert.Equal(1L, await Count("SELECT count(*) FROM admin_audit WHERE action = 'denied.suspend_user' AND admin_id = @a AND outcome = 2", ("a", support.Id)));
        Assert.Equal(1L, await Count("SELECT count(*) FROM admin_audit WHERE action = 'denied.list_admins' AND admin_id = @a", ("a", op.Id)));
    }

    // ---- Users ----

    [Fact]
    public async Task Suspending_a_user_ends_their_sessions_at_once_and_shows_in_their_security_log()
    {
        var user = await RegisterAsync("suspendme@example.com");
        var device = NewDevice();
        var session = (await LoginAsync(user, device)).Session;
        var op = await NewAdminAsync(AdminRole.Operator);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Admin.SuspendUserAsync(new SuspendUserRequest { AccountId = Id(user.AccountId), Reason = " " }, AdminBearer(op.Session), cancellationToken: Ct).ResponseAsync));

        await Admin.SuspendUserAsync(new SuspendUserRequest { AccountId = Id(user.AccountId), Reason = "reported for abuse (ticket 42)" }, AdminBearer(op.Session), cancellationToken: Ct);
        Assert.Equal(StatusCode.Unauthenticated, await WhoAmIStatus(session.AccessToken));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(session.RefreshToken, device)));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => LoginAsync(user, NewDevice())));
        Assert.Equal(0L, await Count("SELECT count(*) FROM sessions WHERE account_id = @a AND revoked_at IS NULL", ("a", user.AccountId))); // ended, not just blocked
        Assert.True((await Admin.GetUserAsync(new UserRequest { AccountId = Id(user.AccountId) }, AdminBearer(op.Session), cancellationToken: Ct)).Summary.Suspended);
        Assert.Equal(1L, await Count("SELECT count(*) FROM admin_audit WHERE action = 'users.suspend' AND target = @t AND details->>'reason' = 'reported for abuse (ticket 42)'", ("t", "account:" + user.AccountId)));

        await Admin.UnsuspendUserAsync(new UserRequest { AccountId = Id(user.AccountId) }, AdminBearer(op.Session), cancellationToken: Ct);
        var back = (await LoginAsync(user, NewDevice())).Session;
        var log = await Client.ListSecurityEventsAsync(new ListSecurityEventsRequest(), new Metadata { { "authorization", "Bearer " + back.AccessToken } }, cancellationToken: Ct);
        Assert.Contains(log.Events, e => e.Type == SecurityEventType.AccountSuspended);
        Assert.Contains(log.Events, e => e.Type == SecurityEventType.AccountUnsuspended);
        Assert.Equal(StatusCode.NotFound, await Status(() => Admin.SuspendUserAsync(new SuspendUserRequest { AccountId = Id(Guid.NewGuid()), Reason = "x" }, AdminBearer(op.Session), cancellationToken: Ct).ResponseAsync));
    }

    [Fact]
    public async Task Users_can_be_found_by_address_prefix_or_id_with_paging()
    {
        var support = await NewAdminAsync(AdminRole.Support);
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add((await RegisterAsync($"findme{i}@example.com")).AccountId);
        }

        _ = await RegisterAsync("find_me%x@example.com");
        _ = await RegisterAsync("findXmeYx@example.com"); // what "find_me%" would match if _ and % weren't escaped
        Task<SearchUsersResponse> Search(string q, string token = "", uint size = 0) =>
            Admin.SearchUsersAsync(new SearchUsersRequest { Query = q, PageToken = token, PageSize = size }, AdminBearer(support.Session), cancellationToken: Ct).ResponseAsync;

        var page1 = await Search("FINDME", size: 3);
        Assert.Equal(["findme0@example.com", "findme1@example.com", "findme2@example.com"], page1.Users.Select(u => u.Email));
        var page2 = await Search("findme", page1.NextPageToken, 3);
        Assert.Equal(["findme3@example.com", "findme4@example.com"], page2.Users.Select(u => u.Email));
        Assert.Empty(page2.NextPageToken);
        Assert.Equal("findme2@example.com", Assert.Single((await Search(ids[2].ToString())).Users).Email);
        Assert.Equal("find_me%x@example.com", Assert.Single((await Search("find_me%")).Users).Email); // wildcards are literal
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Search("fi")));
        Assert.Equal(1L, await Count("SELECT count(*) FROM admin_audit WHERE action = 'users.search' AND details->>'query' = 'FINDME'"));
    }

    [Fact]
    public async Task Quotas_tiers_and_usage_can_be_managed_and_read()
    {
        var user = await RegisterAsync("quota-admin@example.com");
        var session = (await LoginAsync(user, NewDevice())).Session;
        var op = await NewAdminAsync(AdminRole.Operator);
        var auth = AdminBearer(op.Session);
        var uid = Id(user.AccountId);

        await Admin.SetQuotaOverrideAsync(new SetQuotaOverrideRequest { AccountId = uid, QuotaBytes = 12345 }, auth, cancellationToken: Ct);
        Assert.Equal(12345UL, (await Quota.GetUsageAsync(new GetUsageRequest(), Bearer(session.AccessToken), cancellationToken: Ct)).QuotaBytes);
        var details = await Admin.GetUserAsync(new UserRequest { AccountId = uid }, auth, cancellationToken: Ct);
        Assert.Equal((12345UL, 12345UL, 1u), (details.QuotaOverrideBytes, details.QuotaBytes, details.ActiveDevices));
        await Admin.SetQuotaOverrideAsync(new SetQuotaOverrideRequest { AccountId = uid }, auth, cancellationToken: Ct);
        Assert.False((await Admin.GetUserAsync(new UserRequest { AccountId = uid }, auth, cancellationToken: Ct)).HasQuotaOverrideBytes);

        await Admin.UpsertTierAsync(new AdminTier { Id = "pro", DisplayName = "Pro", QuotaBytes = 1UL << 40, QuotaBasis = 1, VersionRetentionDays = 180 }, auth, cancellationToken: Ct);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Admin.UpsertTierAsync(new AdminTier { Id = "Bad Id", DisplayName = "x", QuotaBasis = 2, VersionRetentionDays = 30 }, auth, cancellationToken: Ct).ResponseAsync));
        await Admin.SetUserTierAsync(new SetUserTierRequest { AccountId = uid, TierId = "pro" }, auth, cancellationToken: Ct);
        Assert.Equal(StatusCode.NotFound, await Status(() => Admin.SetUserTierAsync(new SetUserTierRequest { AccountId = uid, TierId = "missing" }, auth, cancellationToken: Ct).ResponseAsync));
        var usage = await Quota.GetUsageAsync(new GetUsageRequest(), Bearer(session.AccessToken), cancellationToken: Ct);
        Assert.Equal(("pro", 1UL << 40, 180u, Protocol.Account.V1.QuotaBasis.Logical), (usage.TierId, usage.QuotaBytes, usage.VersionRetentionDays, usage.QuotaBasis));
        Assert.Equal(1UL, (await Admin.ListTiersAsync(new Empty(), auth, cancellationToken: Ct)).Tiers.Single(t => t.Id == "pro").Accounts);

        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Admin.DeleteTierAsync(new DeleteTierRequest { Id = "pro" }, auth, cancellationToken: Ct).ResponseAsync));     // in use
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Admin.DeleteTierAsync(new DeleteTierRequest { Id = "default" }, auth, cancellationToken: Ct).ResponseAsync)); // never
        await Admin.SetUserTierAsync(new SetUserTierRequest { AccountId = uid, TierId = "default" }, auth, cancellationToken: Ct);
        await Admin.DeleteTierAsync(new DeleteTierRequest { Id = "pro" }, auth, cancellationToken: Ct);

        await _factory.Services.GetRequiredService<UsageMeter>().RecordTransferAsync(user.AccountId, 10, 20, 30, Ct);
        var today = _factory.Services.GetRequiredService<UsageMeter>().Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var days = await Admin.GetUserUsageAsync(new UserUsageRequest { AccountId = uid, From = today, To = today }, auth, cancellationToken: Ct);
        Assert.Equal((10UL, 20UL, 30UL, false), (days.Days[0].UploadBytes, days.Days[0].DownloadBytes, days.Days[0].LinkBytes, days.Days[0].HasLogicalBytes));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Admin.GetUserUsageAsync(new UserUsageRequest { AccountId = uid, From = "2026-01-01", To = "2027-06-01" }, auth, cancellationToken: Ct).ResponseAsync));

        // Exported over the stream exactly as the usage meter writes it.
        using var call = Admin.ExportUsage(new ExportUsageRequest { From = today, To = today, Format = "csv" }, auth, cancellationToken: Ct);
        var bytes = new List<byte>();
        while (await call.ResponseStream.MoveNext(Ct))
        {
            bytes.AddRange(call.ResponseStream.Current.Data);
        }

        using var expected = new MemoryStream();
        await _factory.Services.GetRequiredService<UsageMeter>().ExportAsync(DateOnly.Parse(today, System.Globalization.CultureInfo.InvariantCulture), DateOnly.Parse(today, System.Globalization.CultureInfo.InvariantCulture), null, UsageExportFormat.Csv, expected, Ct);
        Assert.Equal(Encoding.UTF8.GetString(expected.ToArray()), Encoding.UTF8.GetString([.. bytes]));
        Assert.Contains(user.AccountId.ToString(), Encoding.UTF8.GetString([.. bytes]), StringComparison.Ordinal);
        Assert.Equal(1L, await AuditCount("usage.export"));
    }

    [Fact]
    public async Task Open_sign_up_is_a_feature_flag_admins_can_flip()
    {
        var op = await NewAdminAsync(AdminRole.Operator);
        var flag = (await Admin.ListFeatureFlagsAsync(new Empty(), AdminBearer(op.Session), cancellationToken: Ct)).Flags.Single(f => f.Key == FeatureFlags.RegistrationOpen);
        Assert.Equal((true, false), (flag.Enabled, flag.Overridden)); // the configured default

        await Admin.SetFeatureFlagAsync(new SetFeatureFlagRequest { Key = FeatureFlags.RegistrationOpen, Enabled = false }, AdminBearer(op.Session), cancellationToken: Ct);
        var (request, account) = RegistrationTests.NewRegistration("closed-by-flag@example.com");
        _disposables.Add(account.Keys);
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Client.RegisterAsync(request, cancellationToken: Ct).ResponseAsync));

        await Admin.SetFeatureFlagAsync(new SetFeatureFlagRequest { Key = FeatureFlags.RegistrationOpen }, AdminBearer(op.Session), cancellationToken: Ct); // back to the default
        await Client.RegisterAsync(request, cancellationToken: Ct);
        Assert.Equal(StatusCode.NotFound, await Status(() => Admin.SetFeatureFlagAsync(new SetFeatureFlagRequest { Key = "no.such.flag", Enabled = true }, AdminBearer(op.Session), cancellationToken: Ct).ResponseAsync));
    }

    // ---- Admins ----

    [Fact]
    public async Task Owners_manage_admins_and_can_never_remove_the_last_owner()
    {
        var owner = await NewAdminAsync(AdminRole.Owner);
        var auth = AdminBearer(owner.Session);
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Admin.SetAdminRoleAsync(new SetAdminRoleRequest { AdminId = Id(owner.Id), Role = Role.Support }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Admin.DisableAdminAsync(new AdminRequest { AdminId = Id(owner.Id) }, auth, cancellationToken: Ct).ResponseAsync));

        // A new admin created through the API completes setup with the token it returns.
        var created = await Admin.CreateAdminAsync(new CreateAdminRequest { Email = "second@ops.example.com", DisplayName = "Second", Role = Role.Support }, auth, cancellationToken: Ct);
        var setup = await Admin.SetupAsync(new SetupRequest { SetupToken = created.SetupToken, NewPassword = AdminPassword }, cancellationToken: Ct);
        using var secret = SecretBytes.CopyOf(Base32Decode(setup.TotpSecretBase32));
        var second = await Admin.ConfirmSetupAsync(new ConfirmSetupRequest { SetupToken = created.SetupToken, TotpCode = CodeAt(secret) }, cancellationToken: Ct);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Admin.CreateAdminAsync(new CreateAdminRequest { Email = "second@ops.example.com", DisplayName = "Dup", Role = Role.Support }, auth, cancellationToken: Ct).ResponseAsync));

        // Promote, then the first owner may step down; disabling ends the admin's session at once.
        await Admin.SetAdminRoleAsync(new SetAdminRoleRequest { AdminId = created.AdminId, Role = Role.Owner }, auth, cancellationToken: Ct);
        await Admin.SetAdminRoleAsync(new SetAdminRoleRequest { AdminId = Id(owner.Id), Role = Role.Operator }, AdminBearer(second.SessionToken), cancellationToken: Ct);
        Assert.Equal(Role.Operator, (await Admin.WhoAmIAsync(new Empty(), auth, cancellationToken: Ct)).Role);
        await Admin.DisableAdminAsync(new AdminRequest { AdminId = Id(owner.Id) }, AdminBearer(second.SessionToken), cancellationToken: Ct);
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Admin.WhoAmIAsync(new Empty(), auth, cancellationToken: Ct).ResponseAsync));

        // Reset: a forgotten password or lost phone. Old credentials stop working; the new setup token works.
        var reset = await Admin.ResetAdminAsync(new AdminRequest { AdminId = created.AdminId }, AdminBearer(second.SessionToken), cancellationToken: Ct);
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Admin.WhoAmIAsync(new Empty(), AdminBearer(second.SessionToken), cancellationToken: Ct).ResponseAsync));
        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Admin.LoginAsync(new AdminLogin { Email = "second@ops.example.com", Password = AdminPassword, TotpCode = CodeAt(secret) }, cancellationToken: Ct).ResponseAsync));
        Assert.NotNull(await Admin.SetupAsync(new SetupRequest { SetupToken = reset.SetupToken, NewPassword = "a brand new admin passphrase" }, cancellationToken: Ct));
        Assert.Equal(1L, await AuditCount("admins.reset"));

        // Disabled is disabled, even if a session somehow survived.
        var third = await NewAdminAsync(AdminRole.Support);
        await Exec("UPDATE admins SET disabled_at = now() WHERE id = @id", ("id", third.Id));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Admin.WhoAmIAsync(new Empty(), AdminBearer(third.Session), cancellationToken: Ct).ResponseAsync));
    }

    [Fact]
    public async Task Admin_calls_can_be_restricted_to_trusted_networks()
    {
        await using var host = Abuse(("Abuse:RateLimitsEnabled", "false"), ("Abuse:LockoutEnabled", "false"), ("Admin:AllowedNetworks:0", "10.0.0.0/8"));
        var admin = new AdminService.AdminServiceClient(Channel(host.Factory));
        var owner = await NewAdminAsync(AdminRole.Owner, client: admin, ip: "10.1.2.3");
        Assert.NotNull(await admin.WhoAmIAsync(new Empty(), AdminBearer(owner.Session, "10.1.2.3"), cancellationToken: Ct));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => admin.WhoAmIAsync(new Empty(), AdminBearer(owner.Session, "203.0.113.5"), cancellationToken: Ct).ResponseAsync));

        // Signing in and setting up are restricted too, not just calls with a session.
        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => admin.LoginAsync(new AdminLogin { Email = owner.Email, Password = AdminPassword, TotpCode = CodeAt(owner.Totp) }, From("203.0.113.5"), cancellationToken: Ct).ResponseAsync));
        Assert.NotNull(await admin.LoginAsync(new AdminLogin { Email = owner.Email, Password = AdminPassword, TotpCode = CodeAt(owner.Totp) }, From("10.9.9.9"), cancellationToken: Ct));
        var pending = await AdminProvisioning.CreateAsync(_db.DataSource, "netsetup@ops.example.com", "Net", AdminRole.Support, null, _time, Ct);
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => admin.SetupAsync(new SetupRequest { SetupToken = pending.Token, NewPassword = AdminPassword }, From("203.0.113.5"), cancellationToken: Ct).ResponseAsync));
        Assert.True(AdminAuthenticationHandler.NetworkAllowed(null, []));
        Assert.False(AdminAuthenticationHandler.NetworkAllowed(null, ["10.0.0.0/8"]));
    }

    [Fact]
    public async Task Repeated_failed_admin_sign_ins_lock_the_address()
    {
        await using var host = Abuse();
        var admin = new AdminService.AdminServiceClient(Channel(host.Factory));
        var a = await NewAdminAsync(AdminRole.Support);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(StatusCode.Unauthenticated, (await Refused(() => admin.LoginAsync(new AdminLogin { Email = a.Email, Password = "wrong password!!", TotpCode = "000000" }, From($"192.0.2.{i + 1}"), cancellationToken: Ct).ResponseAsync)).Status);
        }

        Assert.Equal(StatusCode.ResourceExhausted, (await Refused(() => admin.LoginAsync(new AdminLogin { Email = a.Email, Password = AdminPassword, TotpCode = CodeAt(a.Totp) }, From("192.0.2.99"), cancellationToken: Ct).ResponseAsync)).Status);
    }

    [Fact]
    public async Task The_admin_trail_records_actions_and_nothing_secret_reaches_the_logs()
    {
        var created = await AdminProvisioning.CreateAsync(_db.DataSource, "trail@ops.example.com", "Trail", AdminRole.Owner, null, _time, Ct);
        var setup = await Admin.SetupAsync(new SetupRequest { SetupToken = created.Token, NewPassword = AdminPassword }, cancellationToken: Ct);
        using var secret = SecretBytes.CopyOf(Base32Decode(setup.TotpSecretBase32));
        var session = (await Admin.ConfirmSetupAsync(new ConfirmSetupRequest { SetupToken = created.Token, TotpCode = CodeAt(secret) }, cancellationToken: Ct)).SessionToken;
        var user = await RegisterAsync("trail-user@example.com");
        _ = await Admin.GetUserAsync(new UserRequest { AccountId = Id(user.AccountId) }, AdminBearer(session, "198.51.100.23"), cancellationToken: Ct);

        var trail = await Admin.ListAdminAuditAsync(new ListAdminAuditRequest { PageSize = 2 }, AdminBearer(session), cancellationToken: Ct);
        Assert.Equal("users.get", trail.Entries[0].Action);
        Assert.Equal("account:" + user.AccountId, trail.Entries[0].Target);
        Assert.Equal("198.51.100.0/24", trail.Entries[0].IpPrefix);
        Assert.Equal(Id(created.AdminId), trail.Entries[0].AdminId);
        Assert.NotEmpty(trail.NextPageToken);

        var records = _factory.Services.GetFakeLogCollector().GetSnapshot();
        Assert.Contains(records, r => r.Category == "Microsoft.AspNetCore.Hosting.Diagnostics");
        LogLeakDetector.AssertNoLeaks(records, [created.Token, session, AdminPassword, setup.TotpSecretBase32]);
    }
}

/// <summary>The admin console's health page (F-7.3).</summary>
public sealed partial class SignInTests
{
    [Fact]
    public async Task Support_and_up_see_the_servers_health_at_a_glance()
    {
        await AddFileSystemStoreAsync("fs-health");
        var (a, _, _) = await NamespaceUserAsync("health-user@example.com");
        await Exec("INSERT INTO email_outbox (kind, to_address, subject, created_at) VALUES (1, 'waiting@example.com', 'Waiting', @t)", ("t", _time.GetUtcNow().AddMinutes(-5)));
        await Exec("INSERT INTO email_outbox (kind, to_address, subject, failed_at) VALUES (1, 'failed@example.com', 'Failed', now())");
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Admin.GetSystemHealthAsync(new Protocol.Admin.V1.Empty(), cancellationToken: Ct).ResponseAsync));
        var support = await NewAdminAsync(AdminRole.Support);
        var health = await Admin.GetSystemHealthAsync(new Protocol.Admin.V1.Empty(), AdminBearer(support.Session), cancellationToken: Ct);
        var waiting = await Count("SELECT count(*) FROM email_outbox WHERE sent_at IS NULL AND failed_at IS NULL");
        Assert.Equal((await Count("SELECT max(version)::bigint FROM schema_migrations"), await Count("SELECT count(*) FROM accounts"), waiting, 1L),
            ((long)health.SchemaVersion, (long)health.Accounts, (long)health.EmailsWaiting, (long)health.EmailsFailed));
        Assert.True(health.Accounts >= 1 && health.SchemaVersion >= 24);
        Assert.InRange(health.OldestWaitingEmailUnixSeconds, 1, _time.GetUtcNow().AddMinutes(-5).ToUnixTimeSeconds());
        Assert.Contains(health.Stores, s => s.Id == "fs-health");
        Assert.NotEmpty(health.ServerVersion);
        Assert.Equal(1L, await AuditCount("health.read"));
        _ = a;
    }
}

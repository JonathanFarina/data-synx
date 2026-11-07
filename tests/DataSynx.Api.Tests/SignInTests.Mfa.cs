using System.Text.RegularExpressions;
using DataSynx.Api.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Protocol.Account.V1;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;

namespace DataSynx.Api.Tests;

/// <summary>Two-factor sign-in (F-3.4): enrollment, login challenges, replay, backup codes, step-up.</summary>
public sealed partial class SignInTests
{
    private sealed record MfaAccount(TestAccount Account, TestDevice Device, Session Session, SecretBytes Secret, IReadOnlyList<string> BackupCodes);

    private static Metadata Bearer(string token) => new() { { "authorization", "Bearer " + token } };

    private string CodeAt(SecretBytes secret, int stepOffset = 0) => Totp.Code(secret, Totp.Step(Now) + stepOffset);

    /// <summary>Registers, signs in, and turns on two-factor the way the app would (scanning the secret).</summary>
    private async Task<MfaAccount> EnrolledAsync(string email)
    {
        var account = await RegisterAsync(email);
        var device = NewDevice();
        var session = (await LoginAsync(account, device)).Session;
        var begin = await Client.BeginTotpEnrollmentAsync(new BeginTotpEnrollmentRequest(), Bearer(session.AccessToken), cancellationToken: Ct);
        var secret = SecretBytes.CopyOf(Base32Decode(begin.SecretBase32));
        _disposables.Add(secret);
        var confirm = await Client.ConfirmTotpEnrollmentAsync(new ConfirmTotpEnrollmentRequest { TotpCode = CodeAt(secret) }, Bearer(session.AccessToken), cancellationToken: Ct);
        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds)); // the confirming code's step is now spent
        return new MfaAccount(account, device, session, secret, confirm.BackupCodes);
    }

    private async Task<LoginResponse> Complete(string challenge, string? totp = null, string? backup = null)
    {
        var factor = new SecondFactor();
        if (totp is not null)
        {
            factor.TotpCode = totp;
        }

        if (backup is not null)
        {
            factor.BackupCode = backup;
        }

        return await Client.CompleteMfaAsync(new CompleteMfaRequest { MfaChallenge = challenge, Factor = factor }, cancellationToken: Ct);
    }

    private async Task<string> ChallengeAsync(TestAccount a, TestDevice d)
    {
        var r = await LoginAsync(a, d);
        Assert.True(r.MfaRequired);
        return r.MfaChallenge;
    }

    [Fact]
    public async Task Enrolling_turns_on_two_factor_and_issues_backup_codes()
    {
        var account = await RegisterAsync("enrol@example.com");
        var session = (await LoginAsync(account, NewDevice())).Session;
        var begin = await Client.BeginTotpEnrollmentAsync(new BeginTotpEnrollmentRequest(), Bearer(session.AccessToken), cancellationToken: Ct);

        Assert.Matches("^[A-Z2-7]{32}$", begin.SecretBase32); // 160 bits
        var uri = new Uri(begin.OtpauthUri);
        Assert.Equal("otpauth", uri.Scheme);
        Assert.Contains("secret=" + begin.SecretBase32, uri.Query, StringComparison.Ordinal);
        Assert.Contains("issuer=DataSynx", uri.Query, StringComparison.Ordinal);
        Assert.False((await WhoAmI(session.AccessToken)).MfaEnabled); // not until confirmed

        using var secret = SecretBytes.CopyOf(Base32Decode(begin.SecretBase32));
        var wrong = await Assert.ThrowsAsync<RpcException>(() => Client.ConfirmTotpEnrollmentAsync(new ConfirmTotpEnrollmentRequest { TotpCode = CodeAt(secret, 5) }, Bearer(session.AccessToken), cancellationToken: Ct).ResponseAsync);
        Assert.Equal(StatusCode.PermissionDenied, wrong.StatusCode);
        var codes = (await Client.ConfirmTotpEnrollmentAsync(new ConfirmTotpEnrollmentRequest { TotpCode = CodeAt(secret) }, Bearer(session.AccessToken), cancellationToken: Ct)).BackupCodes;

        Assert.Equal(10, codes.Count);
        Assert.All(codes, c => Assert.Matches("^[A-HJKMNP-TV-Z2-9]{5}-[A-HJKMNP-TV-Z2-9]{5}$", c));
        Assert.Equal(10, codes.Distinct().Count());
        var me = await WhoAmI(session.AccessToken);
        Assert.True(me.MfaEnabled);
        Assert.Equal(10u, me.BackupCodesRemaining);

        // At rest: the secret only inside its envelope, the backup codes only as keyed hashes.
        var stored = await Bytes("SELECT secret_enc FROM mfa_totp WHERE account_id = @a", ("a", account.AccountId));
        Assert.False(Contains(stored, secret.Span.ToArray()));
        foreach (var c in codes)
        {
            Assert.Equal(0L, await Count("SELECT count(*) FROM mfa_backup_codes WHERE code_hash = @h", ("h", Sha256.Hash(System.Text.Encoding.ASCII.GetBytes(c.Replace("-", "", StringComparison.Ordinal))).AsSpan().ToArray())));
        }

        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 7", ("a", account.AccountId)));

        // Setup can't be restarted while on (that would let a stolen session swap the secret).
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Client.BeginTotpEnrollmentAsync(new BeginTotpEnrollmentRequest(), Bearer(session.AccessToken), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Client.ConfirmTotpEnrollmentAsync(new ConfirmTotpEnrollmentRequest { TotpCode = CodeAt(secret, 1) }, Bearer(session.AccessToken), cancellationToken: Ct).ResponseAsync));
    }

    [Fact]
    public async Task Confirming_needs_a_started_enrollment_and_an_access_token()
    {
        var account = await RegisterAsync("noenrol@example.com");
        var session = (await LoginAsync(account, NewDevice())).Session;
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Client.ConfirmTotpEnrollmentAsync(new ConfirmTotpEnrollmentRequest { TotpCode = "123456" }, Bearer(session.AccessToken), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Client.BeginTotpEnrollmentAsync(new BeginTotpEnrollmentRequest(), cancellationToken: Ct).ResponseAsync));
    }

    [Fact]
    public async Task With_two_factor_on_a_password_alone_yields_only_a_challenge()
    {
        var mfa = await EnrolledAsync("twofactor@example.com");
        var laptop = NewDevice();
        var first = await LoginAsync(mfa.Account, laptop);

        Assert.True(first.MfaRequired);
        Assert.Null(first.Session);
        Assert.Null(first.Keys); // no wrapped keys before the second factor
        Assert.StartsWith(SignIn.MfaChallengePrefix, first.MfaChallenge, StringComparison.Ordinal);
        Assert.Equal(0L, await Count("SELECT count(*) FROM devices WHERE id = @d", ("d", laptop.Id)));
        Assert.Equal(1L, await Count("SELECT count(*) FROM sessions WHERE account_id = @a", ("a", mfa.Account.AccountId))); // just the enrolling session

        var done = await Complete(first.MfaChallenge, totp: CodeAt(mfa.Secret));
        Assert.True(done.NewDevice);
        Assert.NotNull(done.Keys);
        Assert.Equal(10u, done.BackupCodesRemaining);
        Assert.Equal(laptop.Id, new Guid((await WhoAmI(done.Session.AccessToken)).DeviceId.ToByteArray(), bigEndian: true));
        Assert.NotNull(await RefreshAsync(done.Session.RefreshToken, laptop));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Complete(first.MfaChallenge, totp: CodeAt(mfa.Secret, 1)))); // single use
    }

    [Fact]
    public async Task A_code_works_once_and_tolerates_one_step_of_drift()
    {
        var mfa = await EnrolledAsync("replay@example.com");
        var code = CodeAt(mfa.Secret);
        Assert.NotNull((await Complete(await ChallengeAsync(mfa.Account, NewDevice()), totp: code)).Session);

        // The same code again, even within its 30 s step, from a fresh challenge: refused (replay).
        Assert.Equal(StatusCode.Unauthenticated, await Status(async () => await Complete(await ChallengeAsync(mfa.Account, NewDevice()), totp: code)));

        // A code from one step ahead (the phone's clock runs fast) works; two steps is too far.
        Assert.NotNull((await Complete(await ChallengeAsync(mfa.Account, NewDevice()), totp: CodeAt(mfa.Secret, 1))).Session);
        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds * 3));
        Assert.Equal(StatusCode.Unauthenticated, await Status(async () => await Complete(await ChallengeAsync(mfa.Account, NewDevice()), totp: CodeAt(mfa.Secret, -2))));
        Assert.NotNull((await Complete(await ChallengeAsync(mfa.Account, NewDevice()), totp: CodeAt(mfa.Secret, -1))).Session);
    }

    [Fact]
    public async Task Backup_codes_work_once_in_any_reasonable_spelling()
    {
        var mfa = await EnrolledAsync("backup@example.com");
        var typed = mfa.BackupCodes[3].ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal);
        var done = await Complete(await ChallengeAsync(mfa.Account, NewDevice()), backup: typed);
        Assert.Equal(9u, done.BackupCodesRemaining);
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 9", ("a", mfa.Account.AccountId)));
        Assert.Equal(StatusCode.Unauthenticated, await Status(async () => await Complete(await ChallengeAsync(mfa.Account, NewDevice()), backup: mfa.BackupCodes[3])));
        Assert.Equal(StatusCode.Unauthenticated, await Status(async () => await Complete(await ChallengeAsync(mfa.Account, NewDevice()), backup: "AAAAA-AAAAA")));
    }

    [Fact]
    public async Task A_challenge_allows_five_wrong_codes_and_lasts_five_minutes()
    {
        var mfa = await EnrolledAsync("limits@example.com");
        var challenge = await ChallengeAsync(mfa.Account, NewDevice());
        for (var i = 0; i < SignIn.MfaMaxAttempts; i++)
        {
            Assert.Equal(StatusCode.Unauthenticated, await Status(() => Complete(challenge, totp: "000000")));
        }

        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Complete(challenge, totp: CodeAt(mfa.Secret)))); // out of attempts
        Assert.Equal(5L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 11", ("a", mfa.Account.AccountId)));

        var slow = await ChallengeAsync(mfa.Account, NewDevice());
        _time.Advance(SignIn.MfaChallengeLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Complete(slow, totp: CodeAt(mfa.Secret))));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Complete("dsx_mfa_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", totp: CodeAt(mfa.Secret))));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Complete("nonsense", totp: CodeAt(mfa.Secret))));
    }

    [Fact]
    public async Task Device_and_account_checks_still_apply_around_the_challenge()
    {
        var mfa = await EnrolledAsync("checks@example.com");
        await Exec("UPDATE devices SET revoked_at = now() WHERE id = @d", ("d", mfa.Device.Id));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => LoginAsync(mfa.Account, mfa.Device))); // refused before any challenge

        var challenge = await ChallengeAsync(mfa.Account, NewDevice());
        await Exec("UPDATE accounts SET suspended_at = now() WHERE id = @a", ("a", mfa.Account.AccountId));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Complete(challenge, totp: CodeAt(mfa.Secret))));
    }

    [Fact]
    public async Task Turning_two_factor_off_needs_the_password_and_a_code()
    {
        var mfa = await EnrolledAsync("disable@example.com");
        var token = mfa.Session.AccessToken;
        var auth = ByteString.CopyFrom(mfa.Account.Keys.PasswordKeys.AuthKey.Span.ToArray());
        Task Disable(ByteString key, SecondFactor f) => Client.DisableMfaAsync(new DisableMfaRequest { AuthKey = key, Factor = f }, Bearer(token), cancellationToken: Ct).ResponseAsync;

        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Disable(ByteString.CopyFrom(new byte[32]), new SecondFactor { TotpCode = CodeAt(mfa.Secret) })));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Disable(auth, new SecondFactor { TotpCode = "000000" })));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Disable(auth, new SecondFactor())));
        Assert.True((await WhoAmI(token)).MfaEnabled);

        await Disable(auth, new SecondFactor { BackupCode = mfa.BackupCodes[0] });
        var me = await WhoAmI(token);
        Assert.False(me.MfaEnabled);
        Assert.Equal(0u, me.BackupCodesRemaining);
        Assert.False((await LoginAsync(mfa.Account, NewDevice())).MfaRequired);
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Disable(auth, new SecondFactor { TotpCode = CodeAt(mfa.Secret) })));
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 8", ("a", mfa.Account.AccountId)));
    }

    [Fact]
    public async Task Regenerating_backup_codes_retires_the_old_ones()
    {
        var mfa = await EnrolledAsync("regen@example.com");
        var auth = ByteString.CopyFrom(mfa.Account.Keys.PasswordKeys.AuthKey.Span.ToArray());
        var fresh = (await Client.RegenerateBackupCodesAsync(new RegenerateBackupCodesRequest { AuthKey = auth, Factor = new SecondFactor { TotpCode = CodeAt(mfa.Secret) } }, Bearer(mfa.Session.AccessToken), cancellationToken: Ct)).BackupCodes;
        Assert.Equal(10, fresh.Count);
        Assert.Empty(fresh.Intersect(mfa.BackupCodes));
        Assert.Equal(StatusCode.Unauthenticated, await Status(async () => await Complete(await ChallengeAsync(mfa.Account, NewDevice()), backup: mfa.BackupCodes[1])));
        Assert.NotNull((await Complete(await ChallengeAsync(mfa.Account, NewDevice()), backup: fresh[1])).Session);
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 10", ("a", mfa.Account.AccountId)));
    }

    [Fact]
    public async Task Two_factor_secrets_and_codes_never_reach_the_logs()
    {
        var mfa = await EnrolledAsync("mfaquiet@example.com");
        var challenge = await ChallengeAsync(mfa.Account, NewDevice());
        _ = await Status(() => Complete(challenge, totp: "000000"));
        var code = CodeAt(mfa.Secret);
        var done = await Complete(challenge, totp: code);
        var backupChallenge = await ChallengeAsync(mfa.Account, NewDevice());
        _ = await Complete(backupChallenge, backup: mfa.BackupCodes[0]);

        var records = _factory.Services.GetFakeLogCollector().GetSnapshot();
        Assert.Contains(records, r => r.Category == "Microsoft.AspNetCore.Hosting.Diagnostics");
        LogLeakDetector.AssertNoLeaks(records,
        [
            DataSynx.Core.Text.Base32.Encode(mfa.Secret.Span), challenge, challenge[SignIn.MfaChallengePrefix.Length..], backupChallenge,
            .. mfa.BackupCodes, .. mfa.BackupCodes.Select(c => c.Replace("-", "", StringComparison.Ordinal)), done.Session.AccessToken, done.Session.RefreshToken,
        ]);
        Assert.DoesNotContain(records, r => Regex.IsMatch(r.Message, $@"\b{code}\b"));
    }

    private async Task<byte[]> Bytes(string sql, params (string, object)[] p)
    {
        await using var cmd = _db.DataSource.CreateCommand(sql);
        foreach (var (k, v) in p)
        {
            cmd.Parameters.AddWithValue(k, v);
        }

        return (byte[])(await cmd.ExecuteScalarAsync(Ct))!;
    }

    private static bool Contains(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle) >= 0;

    private static byte[] Base32Decode(string s)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var output = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in s)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(c, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }

        return [.. output];
    }
}

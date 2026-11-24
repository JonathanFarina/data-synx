using System.Text.RegularExpressions;
using DataSynx.Api.Accounts;
using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Protocol.Account.V1;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;
using KeyMaterial = DataSynx.Keys.AccountKeyMaterial;

namespace DataSynx.Api.Tests;

/// <summary>Changing the password and recovering with the recovery key (F-3.5).</summary>
public sealed partial class SignInTests
{
    private const string NewPassword = "a brand new passphrase";

    /// <summary>
    /// Data an account has before its keys change, kept as the server would hold it (wrapped keys only), plus a probe
    /// encrypted with each key. Every check afterwards is an AEAD unwrap, so it passes only with the exact same keys.
    /// </summary>
    private sealed record PriorData(
        Guid FileId, byte[] WrappedFile, Guid ProbeId, byte[] ProbeUnderFile,
        SealedShare Share, byte[] GranterSigningKey, Guid SharedProbeId, byte[] ProbeUnderShared);

    private static PriorData CreatePriorData(TestAccount owner, TestAccount granter)
    {
        var keys = owner.Keys.Keys;
        var fileId = Guid.CreateVersion7();
        var (file, wrappedFile) = keys.RootFolder.CreateChild(fileId, NodeKind.Folder); // a subfolder holding a file
        var probeId = Guid.CreateVersion7();
        using var probe = NodeKey.Create(probeId, NodeKind.File);
        var probeUnderFile = file.WrapChild(probe);
        file.Dispose();

        // A folder shared with this account by someone else.
        using var shared = NodeKey.Create(Guid.CreateVersion7(), NodeKind.Folder);
        var grant = new ShareGrant(Guid.CreateVersion7(), shared.NodeId, true, shared.Generation, ShareRole.Editor, false, granter.AccountId, owner.AccountId,
            ShareGrant.IdentityFingerprint(keys.IdentityAgreement.PublicKey, keys.IdentitySigning.PublicKey), DateTimeOffset.UtcNow.AddSeconds(-5), null);
        var share = ShareSeal.Create(granter.Keys.Keys.IdentitySigning, shared, grant, keys.IdentityAgreement.PublicKey, keys.IdentitySigning.PublicKey);
        var sharedProbeId = Guid.CreateVersion7();
        using var sharedProbe = NodeKey.Create(sharedProbeId, NodeKind.File);
        return new PriorData(fileId, wrappedFile, probeId, probeUnderFile, share, granter.Keys.Keys.IdentitySigning.PublicKey, sharedProbeId, shared.WrapChild(sharedProbe));
    }

    private static void AssertStillReadable(AccountKeys unlocked, PriorData d)
    {
        using var file = unlocked.RootFolder.UnwrapChild(d.FileId, NodeKind.Folder, 0, d.WrappedFile);
        using var probe = file.UnwrapChild(d.ProbeId, NodeKind.File, 0, d.ProbeUnderFile);
        var (_, sharedKey) = ShareSeal.Accept(unlocked, d.Share, d.GranterSigningKey, DateTimeOffset.UtcNow);
        using (sharedKey)
        {
            using var sharedProbe = sharedKey.UnwrapChild(d.SharedProbeId, NodeKind.File, 0, d.ProbeUnderShared);
        }
    }

    private static KeyMaterial ToMaterial(DataSynx.Protocol.Account.V1.AccountKeyMaterial k, byte[] wrappedAmkRecovery) => new()
    {
        AccountId = new Guid(k.AccountId.ToByteArray(), bigEndian: true),
        KdfSalt = k.Kdf.Salt.ToByteArray(),
        KdfMemoryKiB = (int)k.Kdf.MemoryKib,
        KdfIterations = (int)k.Kdf.Iterations,
        WrappedAmkByPassword = k.WrappedAmkPassword.ToByteArray(),
        WrappedAmkByRecovery = wrappedAmkRecovery,
        IdentityAgreementPublicKey = k.IdentityX25519Public.ToByteArray(),
        IdentitySigningPublicKey = k.IdentityEd25519Public.ToByteArray(),
        WrappedIdentityAgreementKey = k.WrappedIdentityX25519.ToByteArray(),
        WrappedIdentitySigningKey = k.WrappedIdentityEd25519.ToByteArray(),
        RootFolderId = new Guid(k.RootFolderId.ToByteArray(), bigEndian: true),
        RootFolderGeneration = (byte)k.RootFolderGeneration,
        WrappedRootFolderKey = k.WrappedRootFolderKey.ToByteArray(),
    };

    private static DataSynx.Protocol.Account.V1.NewPassword ToProto(KeyMaterial m, PasswordKeys keys) => new()
    {
        Kdf = new KdfParameters { Algorithm = 1, MemoryKib = (uint)m.KdfMemoryKiB, Iterations = (uint)m.KdfIterations, Salt = ByteString.CopyFrom(m.KdfSalt) },
        AuthKey = ByteString.CopyFrom(keys.AuthKey.Span),
        WrappedAmkPassword = ByteString.CopyFrom(m.WrappedAmkByPassword),
    };

    /// <summary>A fresh device signing in with <paramref name="password"/> from scratch, then unlocking: what a new install does.</summary>
    private async Task<AccountKeys> SignInAndUnlockAsync(TestAccount a, string password)
    {
        var pre = (await Client.PreLoginAsync(new PreLoginRequest { Email = a.Email }, cancellationToken: Ct)).Kdf;
        using var derived = PasswordKeys.Derive(password, pre.Salt.Span, new Argon2idParameters((int)pre.MemoryKib, (int)pre.Iterations));
        var login = await Client.LoginAsync(LoginRequest(a, NewDevice(), authKey: derived.AuthKey.Span.ToArray()), cancellationToken: Ct);
        return AccountKeys.Unlock(ToMaterial(login.Keys, []), derived);
    }

    private async Task<string> OutboxBody(short kind)
    {
        await using var cmd = _db.DataSource.CreateCommand("SELECT text_body FROM email_outbox WHERE kind = @k ORDER BY id DESC LIMIT 1");
        cmd.Parameters.AddWithValue("k", kind);
        return (string)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    // ---- Change password ----

    [Fact]
    public async Task Changing_the_password_keeps_every_file_and_received_share_readable()
    {
        var bob = await RegisterAsync("bob-change@example.com");
        var alice = await RegisterAsync("alice-change@example.com");
        var prior = CreatePriorData(bob, alice);
        var laptop = NewDevice();
        var phone = NewDevice();
        var onLaptop = (await LoginAsync(bob, laptop)).Session;
        var onPhone = (await LoginAsync(bob, phone)).Session;
        var oldAuth = bob.Keys.PasswordKeys.AuthKey.Span.ToArray();

        var change = bob.Keys.Keys.ChangePassword(NewPassword, Argon2idParameters.Minimum);
        _disposables.Add(change.PasswordKeys);
        var response = await Client.ChangePasswordAsync(new ChangePasswordRequest
        {
            CurrentAuthKey = ByteString.CopyFrom(oldAuth),
            NewPassword = ToProto(change.Material, change.PasswordKeys),
            ExpectedKeyMaterialVersion = 1,
        }, Bearer(onLaptop.AccessToken), cancellationToken: Ct);
        Assert.Equal(2u, response.KeyMaterialVersion);

        // This session carries on; every other session is signed out.
        Assert.NotNull(await WhoAmI(onLaptop.AccessToken));
        Assert.Equal(StatusCode.Unauthenticated, await WhoAmIStatus(onPhone.AccessToken));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(onPhone.RefreshToken, phone)));

        // The old password stops working; a new install with the new password unlocks everything made before.
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Client.LoginAsync(LoginRequest(bob, NewDevice(), authKey: oldAuth), cancellationToken: Ct).ResponseAsync));
        using (var unlocked = await SignInAndUnlockAsync(bob, NewPassword))
        {
            AssertStillReadable(unlocked, prior);
        }

        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 12", ("a", bob.AccountId)));
        Assert.Contains("password for your DataSynx account was just changed", await OutboxBody(3), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_password_change_needs_the_current_password_and_the_latest_keys()
    {
        var a = await RegisterAsync("guarded@example.com");
        var session = (await LoginAsync(a, NewDevice())).Session;
        var change = a.Keys.Keys.ChangePassword(NewPassword, Argon2idParameters.Minimum);
        _disposables.Add(change.PasswordKeys);
        var auth = ByteString.CopyFrom(a.Keys.PasswordKeys.AuthKey.Span);
        Task Change(ByteString current, uint version, Action<DataSynx.Protocol.Account.V1.NewPassword>? tamper = null)
        {
            var p = ToProto(change.Material, change.PasswordKeys);
            tamper?.Invoke(p);
            return Client.ChangePasswordAsync(new ChangePasswordRequest { CurrentAuthKey = current, NewPassword = p, ExpectedKeyMaterialVersion = version }, Bearer(session.AccessToken), cancellationToken: Ct).ResponseAsync;
        }

        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Change(ByteString.CopyFrom(new byte[32]), 1)));
        Assert.Equal(StatusCode.Aborted, await Status(() => Change(auth, 7))); // another device changed it first
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Change(auth, 1, p => p.Kdf.MemoryKib = 1024)));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Change(auth, 1, p => p.AuthKey = ByteString.CopyFrom(new byte[16]))));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Client.ChangePasswordAsync(new ChangePasswordRequest(), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(1L, await Count("SELECT key_material_version::bigint FROM accounts WHERE id = @a", ("a", a.AccountId)));
    }

    [Fact]
    public async Task A_recovery_key_replacement_needs_the_current_password_and_the_latest_keys()
    {
        var a = await RegisterAsync("guarded-recovery@example.com");
        var session = (await LoginAsync(a, NewDevice())).Session;
        var (recoveryKey, material) = a.Keys.Keys.RegenerateRecoveryKey();
        recoveryKey.Dispose();
        var auth = ByteString.CopyFrom(a.Keys.PasswordKeys.AuthKey.Span);
        Task<ReplaceRecoveryKeyResponse> Replace(ByteString current, uint version) => Client.ReplaceRecoveryKeyAsync(new ReplaceRecoveryKeyRequest
        {
            CurrentAuthKey = current,
            WrappedAmkRecovery = ByteString.CopyFrom(material.WrappedAmkByRecovery),
            ExpectedKeyMaterialVersion = version,
        }, Bearer(session.AccessToken), cancellationToken: Ct).ResponseAsync;

        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Replace(ByteString.CopyFrom(new byte[32]), 1)));
        Assert.Equal(StatusCode.Aborted, await Status(() => Replace(auth, 7))); // another device changed the keys first
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Client.ReplaceRecoveryKeyAsync(new ReplaceRecoveryKeyRequest(), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(1L, await Count("SELECT key_material_version::bigint FROM accounts WHERE id = @a", ("a", a.AccountId)));

        Assert.Equal(2u, (await Replace(auth, 1)).KeyMaterialVersion);
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 21", ("a", a.AccountId)));
    }

    // ---- Recovery ----

    private sealed record Recovered(AccountKeys Unlocked, RecoveryKey NewRecoveryKey, CompleteRecoveryRequest Request);

    /// <summary>The client side of a recovery: unlock with the recovery key, set a new password and recovery key, sign.</summary>
    private Recovered PrepareRecovery(StartRecoveryResponse start, RecoveryKey recoveryKey)
    {
        var unlocked = AccountKeys.UnlockWithRecoveryKey(ToMaterial(start.Keys, start.WrappedAmkRecovery.ToByteArray()), recoveryKey);
        _disposables.Add(unlocked);
        var change = unlocked.ChangePassword(NewPassword, Argon2idParameters.Minimum);
        _disposables.Add(change.PasswordKeys);
        var (newRecovery, material) = unlocked.RegenerateRecoveryKey();
        _disposables.Add(newRecovery);
        var signature = RecoveryProof.Sign(unlocked.IdentitySigning, unlocked.AccountId, start.RecoveryChallenge, material.KdfMemoryKiB, material.KdfIterations,
            material.KdfSalt, change.PasswordKeys.AuthKey.Span, material.WrappedAmkByPassword, material.WrappedAmkByRecovery);
        return new Recovered(unlocked, newRecovery, new CompleteRecoveryRequest
        {
            RecoveryChallenge = start.RecoveryChallenge,
            NewPassword = ToProto(material, change.PasswordKeys),
            WrappedAmkRecovery = ByteString.CopyFrom(material.WrappedAmkByRecovery),
            Signature = ByteString.CopyFrom(signature),
        });
    }

    private async Task<StartRecoveryResponse> StartRecovery(string email, bool emailCode = false) =>
        await Client.StartRecoveryAsync(new StartRecoveryRequest { Email = email, SendEmailCode = emailCode }, cancellationToken: Ct);

    private async Task CompleteRecovery(CompleteRecoveryRequest r) => await Client.CompleteRecoveryAsync(r, cancellationToken: Ct);

    [Fact]
    public async Task Recovering_with_the_recovery_key_replaces_password_and_recovery_key_and_keeps_data()
    {
        var bob = await RegisterAsync("bob-recover@example.com");
        var alice = await RegisterAsync("alice-recover@example.com");
        var prior = CreatePriorData(bob, alice);
        var device = NewDevice();
        var session = (await LoginAsync(bob, device)).Session;

        var start = await StartRecovery("Bob-Recover@example.com");
        Assert.False(start.SecondFactorRequired);
        Assert.True(start.Keys.WrappedAmkPassword.IsEmpty); // never released before sign-in
        var recovered = PrepareRecovery(start, bob.Keys.RecoveryKey);
        await CompleteRecovery(recovered.Request);

        // Every session is signed out; the new password works and unlocks everything made before.
        Assert.Equal(StatusCode.Unauthenticated, await WhoAmIStatus(session.AccessToken));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(session.RefreshToken, device)));
        using (var unlocked = await SignInAndUnlockAsync(bob, NewPassword))
        {
            AssertStillReadable(unlocked, prior);
        }

        // The old recovery key no longer opens the account; the new one does. The challenge can't be reused.
        var again = await StartRecovery("bob-recover@example.com");
        Assert.Throws<WrongRecoveryKeyException>(() => AccountKeys.UnlockWithRecoveryKey(ToMaterial(again.Keys, again.WrappedAmkRecovery.ToByteArray()), bob.Keys.RecoveryKey));
        using (AccountKeys.UnlockWithRecoveryKey(ToMaterial(again.Keys, again.WrappedAmkRecovery.ToByteArray()), recovered.NewRecoveryKey))
        {
        }

        Assert.Equal(StatusCode.PermissionDenied, await Status(() => CompleteRecovery(recovered.Request)));
        Assert.Equal(2L, await Count("SELECT key_material_version::bigint FROM accounts WHERE id = @a", ("a", bob.AccountId)));
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 13", ("a", bob.AccountId)));
        Assert.Contains("recovered with its recovery key", await OutboxBody(5), StringComparison.Ordinal);
    }

    public static TheoryData<string> RecoveryTampering() => ["wrong-recovery-key", "auth-key-swapped", "wrapped-password-swapped", "kdf-changed", "no-new-recovery-key", "unsigned"];

    [Theory]
    [MemberData(nameof(RecoveryTampering))]
    public async Task A_recovery_must_be_signed_by_the_accounts_own_identity_key_over_exactly_what_changes(string tamper)
    {
        var bob = await RegisterAsync("tamper-recover@example.com");
        var mallory = await RegisterAsync("mallory@example.com");
        var start = await StartRecovery(bob.Email);
        var request = PrepareRecovery(start, bob.Keys.RecoveryKey).Request;
        switch (tamper)
        {
            case "wrong-recovery-key":
                request.Signature = ByteString.CopyFrom(RecoveryProof.Sign(mallory.Keys.Keys.IdentitySigning, bob.AccountId, start.RecoveryChallenge, (int)request.NewPassword.Kdf.MemoryKib,
                    (int)request.NewPassword.Kdf.Iterations, request.NewPassword.Kdf.Salt.Span, request.NewPassword.AuthKey.Span, request.NewPassword.WrappedAmkPassword.Span, request.WrappedAmkRecovery.Span));
                break;
            case "auth-key-swapped": request.NewPassword.AuthKey = ByteString.CopyFrom(SecureRandom.GetBytes(32)); break;
            case "wrapped-password-swapped": request.NewPassword.WrappedAmkPassword = ByteString.CopyFrom(SecureRandom.GetBytes(61)); break;
            case "kdf-changed": request.NewPassword.Kdf.Iterations += 1; break;
            case "no-new-recovery-key": request.WrappedAmkRecovery = ByteString.Empty; break;
            case "unsigned": request.Signature = ByteString.Empty; break;
        }

        var expected = tamper == "no-new-recovery-key" ? StatusCode.InvalidArgument : StatusCode.PermissionDenied;
        Assert.Equal(expected, await Status(() => CompleteRecovery(request)));
        Assert.Equal(1L, await Count("SELECT key_material_version::bigint FROM accounts WHERE id = @a", ("a", bob.AccountId)));
        Assert.NotNull(await LoginAsync(bob, NewDevice())); // the real password still works
    }

    [Fact]
    public async Task A_recovery_challenge_allows_five_failures_and_lasts_fifteen_minutes()
    {
        var bob = await RegisterAsync("limited-recover@example.com");
        var start = await StartRecovery(bob.Email);
        var good = PrepareRecovery(start, bob.Keys.RecoveryKey).Request;
        for (var i = 0; i < AccountKeyChanges.RecoveryMaxAttempts; i++)
        {
            var bad = good.Clone();
            bad.Signature = ByteString.CopyFrom(new byte[64]);
            Assert.Equal(StatusCode.PermissionDenied, await Status(() => CompleteRecovery(bad)));
        }

        Assert.Equal(StatusCode.PermissionDenied, await Status(() => CompleteRecovery(good))); // out of attempts
        Assert.Equal(5L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 14", ("a", bob.AccountId)));

        var slow = await StartRecovery(bob.Email);
        var late = PrepareRecovery(slow, bob.Keys.RecoveryKey).Request;
        _time.Advance(AccountKeyChanges.RecoveryLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => CompleteRecovery(late)));
    }

    [Fact]
    public async Task With_two_factor_on_recovery_also_needs_a_code()
    {
        var mfa = await EnrolledAsync("mfa-recover@example.com");
        var start = await StartRecovery(mfa.Account.Email);
        Assert.True(start.SecondFactorRequired);

        var withoutCode = PrepareRecovery(start, mfa.Account.Keys.RecoveryKey).Request;
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => CompleteRecovery(withoutCode)));
        var withCode = withoutCode.Clone();
        withCode.Factor = new SecondFactor { TotpCode = CodeAt(mfa.Secret) };
        await CompleteRecovery(withCode);

        // Two-factor stays on: the next sign-in still asks for a code.
        Assert.True((await Client.LoginAsync(LoginRequest(mfa.Account, NewDevice(), authKey: await NewAuthKeyAsync(mfa.Account)), cancellationToken: Ct)).MfaRequired);
    }

    [Fact]
    public async Task Lost_phone_and_backup_codes_an_emailed_code_completes_recovery_and_turns_two_factor_off()
    {
        var mfa = await EnrolledAsync("lostphone@example.com");
        var start = await StartRecovery(mfa.Account.Email, emailCode: true);
        var body = await OutboxBody(4);
        var code = Regex.Match(body, @"Your code is: (\d{8})").Groups[1].Value;
        Assert.Equal(8, code.Length);

        var request = PrepareRecovery(start, mfa.Account.Keys.RecoveryKey).Request;
        var wrong = request.Clone();
        wrong.EmailCode = code == "00000000" ? "11111111" : "00000000";
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => CompleteRecovery(wrong)));
        request.EmailCode = code;
        await CompleteRecovery(request);

        Assert.False((await Client.LoginAsync(LoginRequest(mfa.Account, NewDevice(), authKey: await NewAuthKeyAsync(mfa.Account)), cancellationToken: Ct)).MfaRequired);
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 8", ("a", mfa.Account.AccountId)));
        Assert.Contains("Two-factor sign-in was turned off", await OutboxBody(5), StringComparison.Ordinal);

        // A code from one recovery doesn't work for another.
        var other = await StartRecovery(mfa.Account.Email);
        Assert.Null(await Scalar("SELECT email_code_hash FROM recovery_challenges WHERE token_hash = @h", ("h", Sha256.Hash(System.Text.Encoding.UTF8.GetBytes(other.RecoveryChallenge)).AsSpan().ToArray())));
    }

    [Fact]
    public async Task Recovery_does_not_reveal_whether_an_account_exists()
    {
        var real = await RegisterAsync("real-recover@example.com");
        var decoy1 = await StartRecovery("nobody-recover@example.com", emailCode: true);
        var decoy2 = await StartRecovery("  NOBODY-recover@example.com");
        var genuine = await StartRecovery(real.Email);

        // Same shape as a real reply...
        foreach (var r in new[] { decoy1, genuine })
        {
            Assert.Equal(KeyWrap.WrappedSize, r.WrappedAmkRecovery.Length);
            Assert.Equal(KeyWrap.WrappedSize, r.Keys.WrappedIdentityEd25519.Length);
            Assert.Equal(KeyWrap.WrappedSize, r.Keys.WrappedRootFolderKey.Length);
            Assert.Equal(32, r.Keys.IdentityEd25519Public.Length);
            Assert.Equal(7, new Guid(r.Keys.AccountId.ToByteArray(), bigEndian: true).Version);
            Assert.Equal(7, new Guid(r.Keys.RootFolderId.ToByteArray(), bigEndian: true).Version);
            Assert.True(r.Keys.WrappedAmkPassword.IsEmpty);
            Assert.StartsWith(AccountKeyChanges.RecoveryPrefix, r.RecoveryChallenge, StringComparison.Ordinal);
        }

        // ...stable per address (only the challenge differs), consistent with PreLogin, and failing like a wrong key.
        var d1 = decoy1.Clone();
        var d2 = decoy2.Clone();
        d1.RecoveryChallenge = d2.RecoveryChallenge = string.Empty;
        d1.ExpiresUnixSeconds = d2.ExpiresUnixSeconds = 0;
        Assert.Equal(d1, d2);
        Assert.Equal((await Client.PreLoginAsync(new PreLoginRequest { Email = "nobody-recover@example.com" }, cancellationToken: Ct)).Kdf, decoy1.Keys.Kdf);
        Assert.Equal(0L, await Count("SELECT count(*) FROM email_outbox WHERE to_address = 'nobody-recover@example.com'"));

        var forged = new CompleteRecoveryRequest
        {
            RecoveryChallenge = decoy1.RecoveryChallenge,
            NewPassword = new DataSynx.Protocol.Account.V1.NewPassword { Kdf = decoy1.Keys.Kdf, AuthKey = ByteString.CopyFrom(new byte[32]), WrappedAmkPassword = ByteString.CopyFrom(new byte[61]) },
            WrappedAmkRecovery = ByteString.CopyFrom(new byte[61]),
            Signature = ByteString.CopyFrom(new byte[64]),
        };
        var onDecoy = await Assert.ThrowsAsync<RpcException>(() => Client.CompleteRecoveryAsync(forged, cancellationToken: Ct).ResponseAsync);
        forged.RecoveryChallenge = genuine.RecoveryChallenge;
        var onReal = await Assert.ThrowsAsync<RpcException>(() => Client.CompleteRecoveryAsync(forged, cancellationToken: Ct).ResponseAsync);
        Assert.Equal((onReal.StatusCode, onReal.Status.Detail), (onDecoy.StatusCode, onDecoy.Status.Detail));
    }

    [Fact]
    public async Task Password_changes_and_recoveries_leave_nothing_secret_in_the_logs()
    {
        var mfa = await EnrolledAsync("keysquiet@example.com");
        var start = await StartRecovery(mfa.Account.Email, emailCode: true);
        var code = Regex.Match(await OutboxBody(4), @"Your code is: (\d{8})").Groups[1].Value;
        var request = PrepareRecovery(start, mfa.Account.Keys.RecoveryKey).Request;
        request.EmailCode = code;
        await CompleteRecovery(request);

        var records = _factory.Services.GetFakeLogCollector().GetSnapshot();
        Assert.Contains(records, r => r.Category == "Microsoft.AspNetCore.Hosting.Diagnostics");
        var newAuth = request.NewPassword.AuthKey.ToByteArray();
        LogLeakDetector.AssertNoLeaks(records,
        [
            start.RecoveryChallenge, start.RecoveryChallenge[AccountKeyChanges.RecoveryPrefix.Length..], mfa.Account.Keys.RecoveryKey.ToWords(),
            Convert.ToBase64String(newAuth), Convert.ToHexString(newAuth), Convert.ToHexStringLower(newAuth), "keysquiet@example.com",
        ]);
        Assert.DoesNotContain(records, r => Regex.IsMatch(r.Message, $@"\b{code}\b"));
    }

    private async Task<byte[]> NewAuthKeyAsync(TestAccount a)
    {
        var pre = (await Client.PreLoginAsync(new PreLoginRequest { Email = a.Email }, cancellationToken: Ct)).Kdf;
        using var derived = PasswordKeys.Derive(NewPassword, pre.Salt.Span, new Argon2idParameters((int)pre.MemoryKib, (int)pre.Iterations));
        return derived.AuthKey.Span.ToArray();
    }

    private async Task<object?> Scalar(string sql, params (string, object)[] p)
    {
        await using var cmd = _db.DataSource.CreateCommand(sql);
        foreach (var (k, v) in p)
        {
            cmd.Parameters.AddWithValue(k, v);
        }

        var r = await cmd.ExecuteScalarAsync(Ct);
        return r is DBNull ? null : r;
    }
}

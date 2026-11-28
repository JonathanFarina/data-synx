using DataSynx.Protocol.Account.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;

namespace DataSynx.Api.Accounts;

/// <summary>gRPC <c>AccountService</c>: registration and email verification (F-3.2), sign-in and sessions (F-3.3).</summary>
public sealed class AccountGrpcService(Registration registration, SignIn signIn, Mfa mfa, AccountKeyChanges keyChanges, AccountDeletion deletion, Npgsql.NpgsqlDataSource db) : AccountService.AccountServiceBase
{
    /// <inheritdoc />
    public override async Task<RegisterResponse> Register(RegisterRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var kdf = request.Kdf ?? throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid registration: kdf is required."));
        try
        {
            await registration.RegisterAsync(new RegistrationInput(
                request.AccountId.ToByteArray(),
                request.Email,
                kdf.Algorithm,
                kdf.MemoryKib,
                kdf.Iterations,
                kdf.Salt.ToByteArray(),
                request.AuthKey.ToByteArray(),
                request.WrappedAmkPassword.ToByteArray(),
                request.WrappedAmkRecovery.ToByteArray(),
                request.IdentityX25519Public.ToByteArray(),
                request.IdentityEd25519Public.ToByteArray(),
                request.WrappedIdentityX25519.ToByteArray(),
                request.WrappedIdentityEd25519.ToByteArray(),
                request.RootFolderId.ToByteArray(),
                request.RootFolderGeneration,
                request.WrappedRootFolderKey.ToByteArray(),
                request.RegistrationSignature.ToByteArray()), context.CancellationToken).ConfigureAwait(false);
        }
        catch (RegistrationRejectedException e)
        {
            throw new RpcException(new Status(
                e.Reason switch
                {
                    RegistrationRejection.Closed => StatusCode.PermissionDenied,
                    RegistrationRejection.IdInUse => StatusCode.AlreadyExists,
                    _ => StatusCode.InvalidArgument,
                },
                e.Message));
        }

        return new RegisterResponse();
    }

    /// <inheritdoc />
    public override async Task<VerifyEmailResponse> VerifyEmail(VerifyEmailRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return await registration.VerifyEmailAsync(request.Token, context.CancellationToken).ConfigureAwait(false)
            ? new VerifyEmailResponse()
            : throw new RpcException(new Status(StatusCode.InvalidArgument, "This verification link is invalid or has expired."));
    }

    /// <inheritdoc />
    public override async Task<ResendVerificationResponse> ResendVerification(ResendVerificationRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await registration.ResendVerificationAsync(request.Email, context.CancellationToken).ConfigureAwait(false);
        return new ResendVerificationResponse();
    }

    /// <inheritdoc />
    public override async Task<PreLoginResponse> PreLogin(PreLoginRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var (memory, iterations, salt) = await signIn.PreLoginAsync(request.Email, context.CancellationToken).ConfigureAwait(false);
        return new PreLoginResponse { Kdf = new KdfParameters { Algorithm = 1, MemoryKib = (uint)memory, Iterations = (uint)iterations, Salt = ByteString.CopyFrom(salt) } };
    }

    /// <inheritdoc />
    public override async Task<LoginResponse> Login(LoginRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var d = request.Device ?? throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid request: device is required."));
        var result = await Guard(() => signIn.LoginAsync(
            request.Email,
            request.AuthKey.ToByteArray(),
            new DeviceInput(d.DeviceId.ToByteArray(), d.EncName.ToByteArray(), (int)d.Platform, d.X25519Public.ToByteArray(), d.Ed25519Public.ToByteArray(), d.ProofUnixSeconds, d.ProofSignature.ToByteArray()),
            context.CancellationToken)).ConfigureAwait(false);
        return ToProto(result);
    }

    /// <inheritdoc />
    public override async Task<RefreshResponse> Refresh(RefreshRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var session = await Guard(() => signIn.RefreshAsync(request.RefreshToken, request.DeviceId.ToByteArray(), request.ProofUnixSeconds, request.ProofSignature.ToByteArray(), context.CancellationToken)).ConfigureAwait(false);
        return new RefreshResponse { Session = ToProto(session) };
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<LogoutResponse> Logout(LogoutRequest request, ServerCallContext context)
    {
        await signIn.LogoutAsync(AccessTokenAuthenticationHandler.Claims(context), context.CancellationToken).ConfigureAwait(false);
        return new LogoutResponse();
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<GetAccountResponse> GetAccount(GetAccountRequest request, ServerCallContext context)
    {
        var claims = AccessTokenAuthenticationHandler.Claims(context);
        var a = await Guard(() => signIn.GetAccountAsync(claims.AccountId, context.CancellationToken)).ConfigureAwait(false);
        var (enabled, remaining) = await mfa.StatusAsync(claims.AccountId, context.CancellationToken).ConfigureAwait(false);
        return new GetAccountResponse
        {
            AccountId = Id(a.AccountId), Email = a.Email, EmailVerified = a.EmailVerified, DeviceId = Id(claims.DeviceId), KeyMaterialVersion = (uint)a.KeyMaterialVersion,
            MfaEnabled = enabled, BackupCodesRemaining = (uint)remaining,
        };
    }

    /// <inheritdoc />
    public override async Task<LoginResponse> CompleteMfa(CompleteMfaRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var (totp, backup) = Factor(request.Factor);
        return ToProto(await Guard(() => signIn.CompleteMfaAsync(request.MfaChallenge, totp, backup, context.CancellationToken)).ConfigureAwait(false));
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<DeleteAccountResponse> DeleteAccount(DeleteAccountRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var claims = AccessTokenAuthenticationHandler.Claims(context);
        try
        {
            var deletesAt = await deletion.RequestAsync(claims, request.AuthKey.ToByteArray(), request.TotpCode, context.CancellationToken).ConfigureAwait(false);
            return new DeleteAccountResponse { DataDeletedByUnixSeconds = deletesAt.ToUnixTimeSeconds() };
        }
        catch (AccountDeletionRejectedException e)
        {
            throw new RpcException(new Status(e.Reason == AccountDeletionRejection.WrongState ? StatusCode.FailedPrecondition : StatusCode.PermissionDenied, e.Message));
        }
    }

    /// <inheritdoc />
    public override async Task<LoginResponse> KeepAccount(KeepAccountRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return ToProto(await Guard(() => signIn.KeepAccountAsync(request.KeepAccountToken, context.CancellationToken)).ConfigureAwait(false));
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<BeginTotpEnrollmentResponse> BeginTotpEnrollment(BeginTotpEnrollmentRequest request, ServerCallContext context)
    {
        var claims = AccessTokenAuthenticationHandler.Claims(context);
        var e = await GuardMfa(() => mfa.BeginTotpAsync(claims.AccountId, context.CancellationToken)).ConfigureAwait(false);
        return new BeginTotpEnrollmentResponse { SecretBase32 = e.SecretBase32, OtpauthUri = e.OtpAuthUri.AbsoluteUri };
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<ConfirmTotpEnrollmentResponse> ConfirmTotpEnrollment(ConfirmTotpEnrollmentRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var claims = AccessTokenAuthenticationHandler.Claims(context);
        var codes = await GuardMfa(() => mfa.ConfirmTotpAsync(claims.AccountId, claims.DeviceId, request.TotpCode, context.CancellationToken)).ConfigureAwait(false);
        return new ConfirmTotpEnrollmentResponse { BackupCodes = { codes } };
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<DisableMfaResponse> DisableMfa(DisableMfaRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var claims = AccessTokenAuthenticationHandler.Claims(context);
        var (totp, backup) = Factor(request.Factor);
        await GuardMfa(async () =>
        {
            await mfa.DisableAsync(claims.AccountId, claims.DeviceId, request.AuthKey.ToByteArray(), totp, backup, context.CancellationToken).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        return new DisableMfaResponse();
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<RegenerateBackupCodesResponse> RegenerateBackupCodes(RegenerateBackupCodesRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var claims = AccessTokenAuthenticationHandler.Claims(context);
        var (totp, backup) = Factor(request.Factor);
        var codes = await GuardMfa(() => mfa.RegenerateBackupCodesAsync(claims.AccountId, claims.DeviceId, request.AuthKey.ToByteArray(), totp, backup, context.CancellationToken)).ConfigureAwait(false);
        return new RegenerateBackupCodesResponse { BackupCodes = { codes } };
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<ChangePasswordResponse> ChangePassword(ChangePasswordRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var claims = AccessTokenAuthenticationHandler.Claims(context);
        var version = await GuardKeys(() => keyChanges.ChangePasswordAsync(claims, request.CurrentAuthKey.ToByteArray(), Material(request.NewPassword), (int)request.ExpectedKeyMaterialVersion, context.CancellationToken)).ConfigureAwait(false);
        return new ChangePasswordResponse { KeyMaterialVersion = (uint)version };
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<ReplaceRecoveryKeyResponse> ReplaceRecoveryKey(ReplaceRecoveryKeyRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var claims = AccessTokenAuthenticationHandler.Claims(context);
        var version = await GuardKeys(() => keyChanges.ReplaceRecoveryKeyAsync(claims, request.CurrentAuthKey.ToByteArray(), request.WrappedAmkRecovery.ToByteArray(), (int)request.ExpectedKeyMaterialVersion, context.CancellationToken)).ConfigureAwait(false);
        return new ReplaceRecoveryKeyResponse { KeyMaterialVersion = (uint)version };
    }

    /// <inheritdoc />
    public override async Task<StartRecoveryResponse> StartRecovery(StartRecoveryRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var r = await GuardKeys(() => keyChanges.StartRecoveryAsync(request.Email, request.SendEmailCode, context.CancellationToken)).ConfigureAwait(false);
        return new StartRecoveryResponse
        {
            RecoveryChallenge = r.Challenge,
            Keys = ToProto(r.Keys),
            WrappedAmkRecovery = ByteString.CopyFrom(r.WrappedAmkRecovery),
            SecondFactorRequired = r.SecondFactorRequired,
            ExpiresUnixSeconds = r.ExpiresAt.ToUnixTimeSeconds(),
        };
    }

    /// <inheritdoc />
    public override async Task<CompleteRecoveryResponse> CompleteRecovery(CompleteRecoveryRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var (totp, backup) = Factor(request.Factor);
        await GuardKeys(async () =>
        {
            await keyChanges.CompleteRecoveryAsync(request.RecoveryChallenge, Material(request.NewPassword), request.WrappedAmkRecovery.ToByteArray(), request.Signature.ToByteArray(),
                totp, backup, request.EmailCode, context.CancellationToken).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        return new CompleteRecoveryResponse();
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<ListSecurityEventsResponse> ListSecurityEvents(ListSecurityEventsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var claims = AccessTokenAuthenticationHandler.Claims(context);
        var size = request.PageSize == 0 ? 50 : (int)Math.Min(request.PageSize, 100u);
        long? before = null;
        if (request.PageToken.Length > 0)
        {
            before = long.TryParse(request.PageToken, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var b) && b > 0
                ? b
                : throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid request: page_token is not one this server issued."));
        }

        var page = await AuditLog.ListAsync(db, claims.AccountId, before, size + 1, context.CancellationToken).ConfigureAwait(false);
        var response = new ListSecurityEventsResponse();
        foreach (var e in page.Take(size))
        {
            response.Events.Add(new SecurityEvent
            {
                Type = (SecurityEventType)(int)e.Event,
                DeviceId = e.DeviceId is { } d ? Id(d) : ByteString.Empty,
                IpPrefix = e.IpPrefix ?? string.Empty,
                AtUnixSeconds = e.At.ToUnixTimeSeconds(),
            });
        }

        if (page.Count > size)
        {
            response.NextPageToken = page[size - 1].Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return response;
    }

    private static NewPasswordMaterial Material(NewPassword? p)
    {
        var kdf = p?.Kdf ?? throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid request: new_password.kdf is required."));
        return new NewPasswordMaterial(kdf.Algorithm, kdf.MemoryKib, kdf.Iterations, kdf.Salt.ToByteArray(), p.AuthKey.ToByteArray(), p.WrappedAmkPassword.ToByteArray());
    }

    private static async Task<T> GuardKeys<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (KeyChangeRejectedException e)
        {
            throw new RpcException(new Status(
                e.Reason switch
                {
                    KeyChangeRejection.Unauthenticated => StatusCode.PermissionDenied,
                    KeyChangeRejection.Conflict => StatusCode.Aborted,
                    _ => StatusCode.InvalidArgument,
                },
                e.Message));
        }
    }

    private static (string? Totp, string? Backup) Factor(SecondFactor? f) => f?.CodeCase switch
    {
        SecondFactor.CodeOneofCase.TotpCode => (f.TotpCode, null),
        SecondFactor.CodeOneofCase.BackupCode => (null, f.BackupCode),
        _ => (null, null),
    };

    private static async Task<T> GuardMfa<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (MfaRejectedException e)
        {
            throw new RpcException(new Status(e.Reason == MfaRejection.WrongCode ? StatusCode.PermissionDenied : StatusCode.FailedPrecondition, e.Message));
        }
    }

    internal static LoginResponse ToProto(LoginResult result)
    {
        var response = new LoginResponse { EmailVerified = result.EmailVerified, NewDevice = result.NewDevice };
        if (result.KeepToken is { } keep)
        {
            response.DeletionScheduledUnixSeconds = result.DeletionScheduledAt!.Value.ToUnixTimeSeconds();
            response.KeepAccountToken = keep;
            return response;
        }

        if (result.MfaChallenge is { } challenge)
        {
            response.MfaRequired = true;
            response.MfaChallenge = challenge;
            response.MfaChallengeExpiresUnixSeconds = result.MfaChallengeExpiresAt!.Value.ToUnixTimeSeconds();
            return response;
        }

        var k = result.Keys!;
        response.Session = ToProto(result.Session!);
        if (result.BackupCodesRemaining is { } remaining)
        {
            response.BackupCodesRemaining = (uint)remaining;
        }

        response.Keys = ToProto(k);
        return response;
    }

    private static AccountKeyMaterial ToProto(AccountKeyMaterialRecord k) => new()
    {
        AccountId = Id(k.AccountId),
        Kdf = new KdfParameters { Algorithm = 1, MemoryKib = (uint)k.KdfMemoryKiB, Iterations = (uint)k.KdfIterations, Salt = ByteString.CopyFrom(k.KdfSalt) },
        WrappedAmkPassword = ByteString.CopyFrom(k.WrappedAmkPassword),
        IdentityX25519Public = ByteString.CopyFrom(k.IdentityX25519Public),
        IdentityEd25519Public = ByteString.CopyFrom(k.IdentityEd25519Public),
        WrappedIdentityX25519 = ByteString.CopyFrom(k.WrappedIdentityX25519),
        WrappedIdentityEd25519 = ByteString.CopyFrom(k.WrappedIdentityEd25519),
        RootFolderId = Id(k.RootFolderId),
        RootFolderGeneration = (uint)k.RootFolderGeneration,
        WrappedRootFolderKey = ByteString.CopyFrom(k.WrappedRootFolderKey),
        KeyMaterialVersion = (uint)k.KeyMaterialVersion,
    };

    private static async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (SignInRejectedException e)
        {
            throw new RpcException(new Status(
                e.Reason switch
                {
                    SignInRejection.Unauthenticated => StatusCode.Unauthenticated,
                    SignInRejection.Suspended or SignInRejection.DeviceRevoked => StatusCode.PermissionDenied,
                    SignInRejection.DeviceIdInUse => StatusCode.AlreadyExists,
                    _ => StatusCode.InvalidArgument,
                },
                e.Message));
        }
    }

    private static Session ToProto(SessionTokens s) => new()
    {
        AccessToken = s.AccessToken,
        AccessExpiresUnixSeconds = s.AccessExpiresAt.ToUnixTimeSeconds(),
        RefreshToken = s.RefreshToken,
        RefreshExpiresUnixSeconds = s.RefreshExpiresAt.ToUnixTimeSeconds(),
    };

    private static ByteString Id(Guid id)
    {
        var b = new byte[16];
        _ = id.TryWriteBytes(b, bigEndian: true, out _);
        return ByteString.CopyFrom(b);
    }
}

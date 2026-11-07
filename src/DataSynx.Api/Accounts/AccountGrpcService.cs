using DataSynx.Protocol.Account.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;

namespace DataSynx.Api.Accounts;

/// <summary>gRPC <c>AccountService</c>: registration and email verification (F-3.2), sign-in and sessions (F-3.3).</summary>
public sealed class AccountGrpcService(Registration registration, SignIn signIn) : AccountService.AccountServiceBase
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
        var k = result.Keys;
        return new LoginResponse
        {
            Session = ToProto(result.Session),
            EmailVerified = result.EmailVerified,
            NewDevice = result.NewDevice,
            Keys = new AccountKeyMaterial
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
            },
        };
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
        return new GetAccountResponse { AccountId = Id(a.AccountId), Email = a.Email, EmailVerified = a.EmailVerified, DeviceId = Id(claims.DeviceId), KeyMaterialVersion = (uint)a.KeyMaterialVersion };
    }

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

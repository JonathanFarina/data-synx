using DataSynx.Protocol.Account.V1;
using Grpc.Core;

namespace DataSynx.Api.Accounts;

/// <summary>gRPC <c>AccountService</c> (registration and email verification so far; login arrives in F-3.3).</summary>
public sealed class AccountGrpcService(Registration registration) : AccountService.AccountServiceBase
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
}

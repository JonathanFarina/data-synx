using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Keys;
using DataSynx.Protocol.Account.V1;
using Google.Protobuf;
using Grpc.Core;

namespace DataSynx.Agent.Session;

/// <summary>
/// Creating an account from the agent (encryption.md §5): every key is made on this device: the account master key, the
/// identity key pairs, the root folder key and the recovery key. Only wrapped keys, public keys and the password's
/// authentication key go to the server, with a registration proof signed by the new identity key. The recovery key is
/// returned once, for the user to write down; nothing keeps it.
/// </summary>
public static class AgentSignUp
{
    /// <summary>Registers <paramref name="email"/>. Returns the recovery key's 24 words (shown once). The server then emails a verification link.</summary>
    /// <exception cref="SignInFailedException">The server refused the registration (an address in use, registration closed, a weak request).</exception>
    public static async Task<string> SignUpAsync(AccountService.AccountServiceClient accounts, string email, string password, Argon2idParameters? kdf = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentException.ThrowIfNullOrEmpty(password);
        var normalized = EmailAddresses.Normalize(email) ?? throw new SignInFailedException("That isn't an email address.");
        var accountId = Guid.CreateVersion7();
        var created = AccountKeys.Create(accountId, password, kdf ?? Argon2idParameters.Default);
        using var keys = created.Keys;
        using var recovery = created.RecoveryKey;
        using var passwordKeys = created.PasswordKeys;
        var m = created.Material;
        try
        {
            await accounts.RegisterAsync(new RegisterRequest
            {
                AccountId = Id(accountId),
                Email = email,
                Kdf = new KdfParameters { Algorithm = 1, MemoryKib = (uint)m.KdfMemoryKiB, Iterations = (uint)m.KdfIterations, Salt = ByteString.CopyFrom(m.KdfSalt) },
                AuthKey = ByteString.CopyFrom(passwordKeys.AuthKey.Span),
                WrappedAmkPassword = ByteString.CopyFrom(m.WrappedAmkByPassword),
                WrappedAmkRecovery = ByteString.CopyFrom(m.WrappedAmkByRecovery),
                IdentityX25519Public = ByteString.CopyFrom(m.IdentityAgreementPublicKey),
                IdentityEd25519Public = ByteString.CopyFrom(m.IdentitySigningPublicKey),
                WrappedIdentityX25519 = ByteString.CopyFrom(m.WrappedIdentityAgreementKey),
                WrappedIdentityEd25519 = ByteString.CopyFrom(m.WrappedIdentitySigningKey),
                RootFolderId = Id(m.RootFolderId),
                RootFolderGeneration = m.RootFolderGeneration,
                WrappedRootFolderKey = ByteString.CopyFrom(m.WrappedRootFolderKey),
                RegistrationSignature = ByteString.CopyFrom(RegistrationProof.Sign(keys.IdentitySigning, accountId, normalized, m.IdentityAgreementPublicKey, m.RootFolderId)),
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RpcException e) when (e.StatusCode is StatusCode.AlreadyExists or StatusCode.InvalidArgument or StatusCode.PermissionDenied or StatusCode.FailedPrecondition)
        {
            throw new SignInFailedException(e.Status.Detail, e);
        }

        return recovery.ToWords();
    }

    /// <summary>Confirms the email address with the token from the verification link (the part after <c>#</c>).</summary>
    /// <exception cref="SignInFailedException">The token is wrong, used or expired.</exception>
    public static async Task VerifyEmailAsync(AccountService.AccountServiceClient accounts, string token, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        try
        {
            await accounts.VerifyEmailAsync(new VerifyEmailRequest { Token = token.Trim() }, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RpcException e) when (e.StatusCode is StatusCode.InvalidArgument or StatusCode.NotFound or StatusCode.FailedPrecondition or StatusCode.PermissionDenied)
        {
            throw new SignInFailedException(e.Status.Detail, e);
        }
    }

    private static ByteString Id(Guid id) => ByteString.CopyFrom(id.ToByteArray(bigEndian: true));
}

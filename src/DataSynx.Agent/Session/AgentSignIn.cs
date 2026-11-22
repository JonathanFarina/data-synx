using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Keys;
using DataSynx.Protocol.Account.V1;
using DataSynx.Sync.Secrets;
using Google.Protobuf;
using Grpc.Core;
using KeyMaterial = DataSynx.Keys.AccountKeyMaterial;
using ProtoMaterial = DataSynx.Protocol.Account.V1.AccountKeyMaterial;

namespace DataSynx.Agent.Session;

/// <summary>The password was wrong (or there's no such account; the server doesn't say which).</summary>
public sealed class SignInFailedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Signing this device in (clients.md §1): the KDF parameters for the email, the password stretched on the device (it never
/// leaves), a fresh device key pair registered with a signed proof, a second factor if the account has one, then the account
/// keys unlocked from the returned key material and the session saved: the non-secret part in <c>session.json</c>, the
/// account master key, device keys and refresh token in the OS secret store. The device's name is sealed for the account's
/// devices once the account is unlocked (<see cref="DeviceNames"/>).
/// </summary>
public static class AgentSignIn
{
    /// <summary>Signs in and saves the session. Returns it, with the unlocked account keys (the caller disposes them).</summary>
    /// <param name="channelAccount">The account service.</param>
    /// <param name="devices">The device service.</param>
    /// <param name="server">The server's address (saved with the session).</param>
    /// <param name="email">The account's email.</param>
    /// <param name="password">The password.</param>
    /// <param name="deviceName">This device's name, as the user's other devices will show it.</param>
    /// <param name="secondFactor">Asked for a TOTP or backup code when the account has MFA.</param>
    /// <param name="store">Where the session goes.</param>
    /// <param name="time">The clock (the device proof is timestamped).</param>
    /// <param name="cancellationToken">Cancels the sign-in.</param>
    /// <exception cref="SignInFailedException">The email or password is wrong, or the second factor was refused.</exception>
    public static async Task<(AgentSession Session, AccountKeys Account, string AccessToken)> SignInAsync(
        AccountService.AccountServiceClient channelAccount, DeviceService.DeviceServiceClient devices, Uri server, string email, string password, string deviceName,
        Func<CancellationToken, Task<SecondFactor>> secondFactor, SessionStore store, TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channelAccount);
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(secondFactor);
        ArgumentNullException.ThrowIfNull(store);
        var normalized = EmailAddresses.Normalize(email) ?? throw new SignInFailedException("That isn't an email address.");
        time ??= TimeProvider.System;

        var pre = await Call(() => channelAccount.PreLoginAsync(new PreLoginRequest { Email = normalized }, cancellationToken: cancellationToken).ResponseAsync).ConfigureAwait(false);
        using var passwordKeys = PasswordKeys.Derive(password, pre.Kdf.Salt.Span, new Argon2idParameters((int)pre.Kdf.MemoryKib, (int)pre.Kdf.Iterations));
        var device = DeviceKeys.Generate();
        try
        {
            var deviceId = Guid.CreateVersion7();
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            var x = device.Agreement.PublicKey;
            var login = await Call(() => channelAccount.LoginAsync(new LoginRequest
            {
                Email = normalized,
                AuthKey = ByteString.CopyFrom(passwordKeys.AuthKey.Span),
                Device = new DeviceRegistration
                {
                    DeviceId = Id(deviceId),
                    EncName = ByteString.CopyFrom(DeviceNames.Pending),
                    Platform = OperatingSystem.IsWindows() ? DevicePlatform.Windows : OperatingSystem.IsMacOS() ? DevicePlatform.Macos : DevicePlatform.Cli,
                    X25519Public = ByteString.CopyFrom(x),
                    Ed25519Public = ByteString.CopyFrom(device.Signing.PublicKey),
                    ProofUnixSeconds = now,
                    ProofSignature = ByteString.CopyFrom(DeviceProof.SignLogin(device.Signing, normalized, deviceId, x, now)),
                },
            }, cancellationToken: cancellationToken).ResponseAsync).ConfigureAwait(false);

            if (login.MfaRequired)
            {
                var factor = await secondFactor(cancellationToken).ConfigureAwait(false);
                login = await Call(() => channelAccount.CompleteMfaAsync(new CompleteMfaRequest { MfaChallenge = login.MfaChallenge, Factor = factor }, cancellationToken: cancellationToken).ResponseAsync)
                    .ConfigureAwait(false);
            }

            var material = FromProto(login.Keys);
            AccountKeys account;
            try
            {
                account = AccountKeys.Unlock(material, passwordKeys);
            }
            catch (WrongPasswordException e)
            {
                throw new SignInFailedException("The key material doesn't open with this password.", e);
            }

            try
            {
                var auth = new Metadata { { "authorization", "Bearer " + login.Session.AccessToken } };
                await devices.RenameDeviceAsync(new RenameDeviceRequest { DeviceId = Id(deviceId), EncName = ByteString.CopyFrom(account.SealDeviceName(deviceId, deviceName)) },
                    auth, cancellationToken: cancellationToken).ConfigureAwait(false);
                var session = new AgentSession(server, material.AccountId, deviceId, normalized, material, time.GetUtcNow());
                using var secrets = SessionSecrets.From(account, device, login.Session.RefreshToken);
                store.Save(session, secrets);
                return (session, account, login.Session.AccessToken);
            }
            catch
            {
                account.Dispose();
                throw;
            }
        }
        finally
        {
            device.Dispose();
        }
    }

    /// <summary>Signs this device out: ends the session on the server (if it can be reached) and forgets everything locally.</summary>
    public static async Task SignOutAsync(AccountService.AccountServiceClient account, string? accessToken, SessionStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(store);
        try
        {
            if (accessToken is not null)
            {
                await account.LogoutAsync(new LogoutRequest(), new Metadata { { "authorization", "Bearer " + accessToken } }, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        catch (RpcException e) when (e.StatusCode is StatusCode.Unavailable or StatusCode.Unauthenticated or StatusCode.DeadlineExceeded)
        {
            // Offline or already ended: signing out here still happens.
        }
        finally
        {
            store.Clear();
        }
    }

    /// <summary>The key material as the client keeps it. The recovery wrap isn't sent at sign-in (recovery has its own flow).</summary>
    public static KeyMaterial FromProto(ProtoMaterial k)
    {
        ArgumentNullException.ThrowIfNull(k);
        return new KeyMaterial
        {
            AccountId = new Guid(k.AccountId.Span, bigEndian: true),
            KdfSalt = k.Kdf.Salt.ToByteArray(),
            KdfMemoryKiB = (int)k.Kdf.MemoryKib,
            KdfIterations = (int)k.Kdf.Iterations,
            WrappedAmkByPassword = k.WrappedAmkPassword.ToByteArray(),
            WrappedAmkByRecovery = [],
            IdentityAgreementPublicKey = k.IdentityX25519Public.ToByteArray(),
            IdentitySigningPublicKey = k.IdentityEd25519Public.ToByteArray(),
            WrappedIdentityAgreementKey = k.WrappedIdentityX25519.ToByteArray(),
            WrappedIdentitySigningKey = k.WrappedIdentityEd25519.ToByteArray(),
            RootFolderId = new Guid(k.RootFolderId.Span, bigEndian: true),
            RootFolderGeneration = checked((byte)k.RootFolderGeneration),
            WrappedRootFolderKey = k.WrappedRootFolderKey.ToByteArray(),
        };
    }

    private static async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (RpcException e) when (e.StatusCode is StatusCode.Unauthenticated or StatusCode.PermissionDenied or StatusCode.NotFound)
        {
            throw new SignInFailedException(e.Status.Detail, e);
        }
    }

    private static ByteString Id(Guid id) => ByteString.CopyFrom(id.ToByteArray(bigEndian: true));
}

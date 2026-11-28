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

/// <summary>The account is waiting to be deleted and the user chose not to keep it (F-3.9): not signed in.</summary>
public sealed class AccountLeftToDeleteException(DateTimeOffset deletesAt) : Exception("This account is set to be deleted.")
{
    /// <summary>When it will be deleted.</summary>
    public DateTimeOffset DeletesAt { get; } = deletesAt;
}

/// <summary>
/// Signing this device in (clients.md §1): the KDF parameters for the email, the password stretched on the device (it never
/// leaves), a fresh device key pair registered with a signed proof, a second factor if the account has one, then the account
/// keys unlocked from the returned key material and the session saved: the non-secret part in <c>session.json</c>, the
/// account master key, device keys and refresh token in the OS secret store. The device's name is sealed for the account's
/// devices once the account is unlocked (<see cref="DeviceNames"/>).
/// </summary>
public static class AgentSignIn
{
    /// <summary>Signs in and saves the session, refusing an account that's waiting to be deleted (see the overload that asks).</summary>
    public static Task<(AgentSession Session, AccountKeys Account, string AccessToken)> SignInAsync(
        AccountService.AccountServiceClient channelAccount, DeviceService.DeviceServiceClient devices, Uri server, string email, string password, string deviceName,
        Func<CancellationToken, Task<SecondFactor>> secondFactor, SessionStore store, TimeProvider? time = null, CancellationToken cancellationToken = default) =>
        SignInAsync(channelAccount, devices, server, email, password, deviceName, secondFactor, null, store, time, cancellationToken);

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
    /// <param name="keepAccount">
    /// Asked, with the date, when the account is waiting to be deleted (F-3.9): true keeps it (the deletion is cancelled
    /// and the sign-in finishes); false leaves it (<see cref="AccountLeftToDeleteException"/>). Null: refused as failed.
    /// </param>
    /// <exception cref="SignInFailedException">The email or password is wrong, or the second factor was refused.</exception>
    /// <exception cref="AccountLeftToDeleteException">The account is waiting to be deleted and wasn't kept.</exception>
    public static async Task<(AgentSession Session, AccountKeys Account, string AccessToken)> SignInAsync(
        AccountService.AccountServiceClient channelAccount, DeviceService.DeviceServiceClient devices, Uri server, string email, string password, string deviceName,
        Func<CancellationToken, Task<SecondFactor>> secondFactor, Func<DateTimeOffset, CancellationToken, Task<bool>>? keepAccount, SessionStore store, TimeProvider? time = null,
        CancellationToken cancellationToken = default)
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

            if (login.KeepAccountToken.Length > 0)
            {
                var deletesAt = DateTimeOffset.FromUnixTimeSeconds(login.DeletionScheduledUnixSeconds);
                if (keepAccount is null)
                {
                    throw new SignInFailedException($"This account is set to be deleted on {deletesAt.UtcDateTime.ToString("d MMMM", System.Globalization.CultureInfo.InvariantCulture)}.");
                }

                if (!await keepAccount(deletesAt, cancellationToken).ConfigureAwait(false))
                {
                    throw new AccountLeftToDeleteException(deletesAt);
                }

                var token = login.KeepAccountToken;
                login = await Call(() => channelAccount.KeepAccountAsync(new KeepAccountRequest { KeepAccountToken = token }, cancellationToken: cancellationToken).ResponseAsync).ConfigureAwait(false);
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

    /// <summary>A request to join the account, approved from a signed-in device (no password on this one).</summary>
    /// <param name="Email">The account's address (normalised).</param>
    /// <param name="DeviceId">This device's ID.</param>
    /// <param name="Device">This device's keys (the caller disposes them).</param>
    /// <param name="Response">The server's request ID, poll token and expiry.</param>
    public sealed record ApprovalRequest(string Email, Guid DeviceId, DeviceKeys Device, RequestDeviceApprovalResponse Response)
    {
        /// <summary>The phrase to compare on the approving device.</summary>
        public string Phrase => Device.ComparisonPhrase();
    }

    /// <summary>Asks to join <paramref name="email"/>'s account from this device; a signed-in device approves it.</summary>
    /// <exception cref="SignInFailedException">Not an email address, or refused.</exception>
    public static async Task<ApprovalRequest> RequestApprovalAsync(DeviceService.DeviceServiceClient devices, string email, TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var normalized = EmailAddresses.Normalize(email) ?? throw new SignInFailedException("That isn't an email address.");
        time ??= TimeProvider.System;
        var device = DeviceKeys.Generate();
        try
        {
            var deviceId = Guid.CreateVersion7();
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            var x = device.Agreement.PublicKey;
            var response = await Call(() => devices.RequestDeviceApprovalAsync(new RequestDeviceApprovalRequest
            {
                Email = normalized,
                Device = new DeviceRegistration
                {
                    DeviceId = Id(deviceId),
                    Platform = OperatingSystem.IsWindows() ? DevicePlatform.Windows : OperatingSystem.IsMacOS() ? DevicePlatform.Macos : DevicePlatform.Cli,
                    X25519Public = ByteString.CopyFrom(x),
                    Ed25519Public = ByteString.CopyFrom(device.Signing.PublicKey),
                    ProofUnixSeconds = now,
                    ProofSignature = ByteString.CopyFrom(DeviceProof.SignLogin(device.Signing, normalized, deviceId, x, now)),
                },
            }, cancellationToken: cancellationToken).ResponseAsync).ConfigureAwait(false);
            return new ApprovalRequest(normalized, deviceId, device, response);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Asks once whether the request was answered. Approved: opens the AMK sealed to this device, unlocks the account,
    /// names the device and saves the session (returned, with the keys). Still pending: null.
    /// </summary>
    /// <exception cref="SignInFailedException">Denied, expired, or the sealed key doesn't open (not for this device).</exception>
    public static async Task<(AgentSession Session, AccountKeys Account)?> CollectApprovalAsync(
        DeviceService.DeviceServiceClient devices, ApprovalRequest request, Uri server, string deviceName, SessionStore store, TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(store);
        time ??= TimeProvider.System;
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var poll = await Call(() => devices.GetDeviceApprovalAsync(new GetDeviceApprovalRequest
        {
            RequestId = request.Response.RequestId,
            PollToken = request.Response.PollToken,
            ProofUnixSeconds = now,
            ProofSignature = ByteString.CopyFrom(DeviceProof.SignApprovalPoll(request.Device.Signing, request.Response.PollToken, request.DeviceId, now)),
        }, cancellationToken: cancellationToken).ResponseAsync).ConfigureAwait(false);
        switch (poll.State)
        {
            case ApprovalState.Pending:
                return null;
            case ApprovalState.Denied:
                throw new SignInFailedException("The request was refused on your other device.");
            case ApprovalState.Approved:
                break;
            default:
                throw new SignInFailedException("The request expired. Ask again.");
        }

        var material = FromProto(poll.Login.Keys);
        AccountKeys account;
        try
        {
            using var amk = request.Device.OpenApproval(material.AccountId, poll.SealedAmk.Span);
            account = AccountKeys.UnlockWithAmk(material, SecretBytes.CopyOf(amk.Span));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new SignInFailedException("The approval didn't open on this device. Ask again.", e);
        }

        try
        {
            var auth = new Metadata { { "authorization", "Bearer " + poll.Login.Session.AccessToken } };
            await devices.RenameDeviceAsync(new RenameDeviceRequest { DeviceId = Id(request.DeviceId), EncName = ByteString.CopyFrom(account.SealDeviceName(request.DeviceId, deviceName)) },
                auth, cancellationToken: cancellationToken).ConfigureAwait(false);
            var session = new AgentSession(server, material.AccountId, request.DeviceId, request.Email, material, time.GetUtcNow());
            using var secrets = SessionSecrets.From(account, request.Device, poll.Login.Session.RefreshToken);
            store.Save(session, secrets);
            return (session, account);
        }
        catch
        {
            account.Dispose();
            throw;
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

using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Sync.Secrets;
using DataSynx.Sync.Sharing;
using Google.Protobuf;
using Grpc.Core;
using Account = DataSynx.Protocol.Account.V1;
using AgentV1 = DataSynx.Protocol.Agent.V1;

namespace DataSynx.Agent.Session;

/// <summary>
/// The app's security screens (F-8.6): a summary with recent security events, changing the password, replacing the
/// recovery key, approving (or denying) a new device after comparing its phrase, and the contacts whose keys are pinned,
/// with their safety numbers. Keys are changed here; the server only ever gets wrapped keys and an auth key.
/// </summary>
/// <param name="accounts">The account service.</param>
/// <param name="devices">The device service.</param>
/// <param name="account">The unlocked account keys.</param>
/// <param name="store">The saved session (its key material moves on with each change).</param>
/// <param name="pins">The pinned identities.</param>
/// <param name="auth">The current access token as call headers.</param>
public sealed class SecurityActions(
    Account.AccountService.AccountServiceClient accounts, Account.DeviceService.DeviceServiceClient devices, AccountKeys account, SessionStore store, IdentityPins pins, Func<Metadata> auth)
{
    /// <summary>The account's security at a glance, with its recent security events.</summary>
    public async Task<AgentV1.SecurityOverview> OverviewAsync(DeviceActions? deviceNames, CancellationToken cancellationToken)
    {
        var me = await accounts.GetAccountAsync(new Account.GetAccountRequest(), auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
        var events = await accounts.ListSecurityEventsAsync(new Account.ListSecurityEventsRequest { PageSize = 30 }, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
        var names = new Dictionary<ByteString, string>();
        if (deviceNames is not null)
        {
            foreach (var d in await deviceNames.ListAsync(cancellationToken).ConfigureAwait(false))
            {
                names[d.DeviceId] = d.Name;
            }
        }

        var overview = new AgentV1.SecurityOverview { AccountEmail = me.Email, MfaEnabled = me.MfaEnabled, BackupCodesRemaining = me.BackupCodesRemaining };
        overview.Events.AddRange(events.Events.Select(e => new AgentV1.AccountSecurityEvent
        {
            Description = Describe(e.Type),
            Device = e.DeviceId.IsEmpty ? string.Empty : names.GetValueOrDefault(e.DeviceId, "a device no longer on the account"),
            IpPrefix = e.IpPrefix,
            AtUnixSeconds = e.AtUnixSeconds,
        }));
        return overview;
    }

    /// <summary>A security event in words.</summary>
    public static string Describe(Account.SecurityEventType type) => type switch
    {
        Account.SecurityEventType.AccountRegistered => "Account created",
        Account.SecurityEventType.EmailVerified => "Email confirmed",
        Account.SecurityEventType.SignedIn => "Signed in",
        Account.SecurityEventType.DeviceAdded => "New device added",
        Account.SecurityEventType.RefreshTokenReused => "A session was ended because its token was used twice (possibly stolen)",
        Account.SecurityEventType.SignedOut => "Signed out",
        Account.SecurityEventType.MfaEnabled => "Two-step verification turned on",
        Account.SecurityEventType.MfaDisabled => "Two-step verification turned off",
        Account.SecurityEventType.BackupCodeUsed => "A backup code was used",
        Account.SecurityEventType.BackupCodesRegenerated => "New backup codes made",
        Account.SecurityEventType.MfaFailed => "A wrong two-step code was entered",
        Account.SecurityEventType.PasswordChanged => "Password changed",
        Account.SecurityEventType.AccountRecovered => "Account recovered with the recovery key",
        Account.SecurityEventType.RecoveryFailed => "A recovery attempt failed",
        Account.SecurityEventType.DeviceRevoked => "A device was revoked",
        Account.SecurityEventType.DeviceApproved => "A new device was approved",
        Account.SecurityEventType.DeviceApprovalDenied => "A new device was refused",
        Account.SecurityEventType.DeviceRenamed => "A device was renamed",
        Account.SecurityEventType.AccountSuspended => "The account was suspended",
        Account.SecurityEventType.AccountUnsuspended => "The account was reinstated",
        Account.SecurityEventType.RecoveryKeyReplaced => "Recovery key replaced",
        Account.SecurityEventType.AccountDeletionRequested => "Asked to delete the account",
        Account.SecurityEventType.AccountKept => "Kept the account (the deletion was cancelled)",
        _ => "Security event",
    };

    private AgentSession Session() => store.Load() is var (session, secrets) ? Dispose(secrets, session) : throw new RpcException(new Status(StatusCode.FailedPrecondition, "Not signed in."));

    private static AgentSession Dispose(SessionSecrets secrets, AgentSession session)
    {
        secrets.Dispose();
        return session;
    }

    /// <summary>The current password's auth key, from the saved key material's KDF settings.</summary>
    private static PasswordKeys Current(AgentSession session, string password)
    {
        if (string.IsNullOrEmpty(password))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Enter your current password."));
        }

        var m = session.KeyMaterial;
        return PasswordKeys.Derive(password, m.KdfSalt, new Argon2idParameters(m.KdfMemoryKiB, m.KdfIterations));
    }

    /// <summary>Changes the password: the AMK's password wrap is made again here; other devices are signed out.</summary>
    public async Task ChangePasswordAsync(string currentPassword, string newPassword, Argon2idParameters? kdf, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 10)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Choose a password of at least 10 characters."));
        }

        if (newPassword == currentPassword)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "That's your current password. Choose a new one."));
        }

        var session = Session();
        using var current = Current(session, currentPassword);
        var version = await VersionAsync(cancellationToken).ConfigureAwait(false);
        var change = account.ChangePassword(newPassword, kdf ?? session.KeyMaterial.KdfParameters);
        using var newKeys = change.PasswordKeys;
        var response = await Call(() => accounts.ChangePasswordAsync(new Account.ChangePasswordRequest
        {
            CurrentAuthKey = ByteString.CopyFrom(current.AuthKey.Span),
            NewPassword = new Account.NewPassword
            {
                Kdf = new Account.KdfParameters { Algorithm = 1, MemoryKib = (uint)change.Material.KdfMemoryKiB, Iterations = (uint)change.Material.KdfIterations, Salt = ByteString.CopyFrom(change.Material.KdfSalt) },
                AuthKey = ByteString.CopyFrom(newKeys.AuthKey.Span),
                WrappedAmkPassword = ByteString.CopyFrom(change.Material.WrappedAmkByPassword),
            },
            ExpectedKeyMaterialVersion = version,
        }, auth(), cancellationToken: cancellationToken).ResponseAsync).ConfigureAwait(false);
        Save(session with { KeyMaterial = change.Material });
    }

    /// <summary>
    /// Asks to delete the account (F-3.9), with the password and, with two-step verification on, a code. Every device is
    /// signed out (this one too); the account is deleted at the returned time unless someone signs in and keeps it.
    /// </summary>
    public async Task<DateTimeOffset> DeleteAccountAsync(string currentPassword, string? code, CancellationToken cancellationToken)
    {
        var session = Session();
        using var current = Current(session, currentPassword);
        try
        {
            var response = await accounts.DeleteAccountAsync(new Account.DeleteAccountRequest { AuthKey = ByteString.CopyFrom(current.AuthKey.Span), TotpCode = code?.Trim() ?? string.Empty },
                auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
            return DateTimeOffset.FromUnixTimeSeconds(response.DataDeletedByUnixSeconds);
        }
        catch (RpcException e) when (e.StatusCode is StatusCode.PermissionDenied or StatusCode.FailedPrecondition)
        {
            throw new RpcException(new Status(e.StatusCode, e.Status.Detail)); // the server's words: wrong password, wrong or missing code
        }
    }

    /// <summary>Makes a new recovery key (the old one stops working); returns it, for the user to write down.</summary>
    public async Task<string> ReplaceRecoveryKeyAsync(string currentPassword, CancellationToken cancellationToken)
    {
        var session = Session();
        using var current = Current(session, currentPassword);
        var version = await VersionAsync(cancellationToken).ConfigureAwait(false);
        var (recoveryKey, material) = account.RegenerateRecoveryKey();
        using var _ = recoveryKey;
        await Call(() => accounts.ReplaceRecoveryKeyAsync(new Account.ReplaceRecoveryKeyRequest
        {
            CurrentAuthKey = ByteString.CopyFrom(current.AuthKey.Span),
            WrappedAmkRecovery = ByteString.CopyFrom(material.WrappedAmkByRecovery),
            ExpectedKeyMaterialVersion = version,
        }, auth(), cancellationToken: cancellationToken).ResponseAsync).ConfigureAwait(false);
        Save(session with { KeyMaterial = session.KeyMaterial with { WrappedAmkByRecovery = material.WrappedAmkByRecovery } });
        return recoveryKey.ToWords();
    }

    /// <summary>The key material's version on the server (a change made elsewhere meanwhile is refused, not overwritten).</summary>
    private async Task<uint> VersionAsync(CancellationToken cancellationToken) =>
        (await accounts.GetAccountAsync(new Account.GetAccountRequest(), auth(), cancellationToken: cancellationToken).ConfigureAwait(false)).KeyMaterialVersion;

    private void Save(AgentSession session)
    {
        if (store.Load() is not var (_, secrets))
        {
            return; // signed out meanwhile
        }

        using (secrets)
        {
            store.Save(session, secrets);
        }
    }

    /// <summary>New devices waiting for approval, each with the phrase computed here from the keys the server relayed.</summary>
    public async Task<IReadOnlyList<AgentV1.DeviceApprovalRequest>> ApprovalsAsync(CancellationToken cancellationToken)
    {
        var pending = await devices.ListPendingApprovalsAsync(new Account.ListPendingApprovalsRequest(), auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
        return [.. pending.Requests.Select(r => new AgentV1.DeviceApprovalRequest
        {
            RequestId = r.RequestId,
            Platform = r.Platform switch
            {
                Account.DevicePlatform.Macos => "Mac",
                Account.DevicePlatform.Windows => "Windows",
                Account.DevicePlatform.Web => "Web",
                _ => "Linux or command line",
            },
            Phrase = DeviceKeys.ComparisonPhrase(r.X25519Public.Span, r.Ed25519Public.Span),
            CreatedUnixSeconds = r.CreatedUnixSeconds,
            ExpiresUnixSeconds = r.ExpiresUnixSeconds,
        })];
    }

    /// <summary>
    /// Approves a waiting device (the user compared its phrase): the AMK is sealed here to the key whose phrase was shown.
    /// The new device names itself once it's in.
    /// </summary>
    public async Task ApproveAsync(ByteString requestId, CancellationToken cancellationToken)
    {
        var pending = await devices.ListPendingApprovalsAsync(new Account.ListPendingApprovalsRequest(), auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
        var request = pending.Requests.FirstOrDefault(r => r.RequestId == requestId)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "That request isn't waiting any more (it was answered or it expired)."));
        await Call(() => devices.ApproveDeviceAsync(new Account.ApproveDeviceRequest
        {
            RequestId = requestId,
            SealedAmk = ByteString.CopyFrom(account.ApproveDevice(request.X25519Public.Span)),
            EncName = ByteString.CopyFrom(DeviceNames.Pending),
        }, auth(), cancellationToken: cancellationToken).ResponseAsync).ConfigureAwait(false);
    }

    /// <summary>Refuses a waiting device.</summary>
    public async Task DenyAsync(ByteString requestId, CancellationToken cancellationToken) =>
        await Call(() => devices.DenyDeviceAsync(new Account.DenyDeviceRequest { RequestId = requestId }, auth(), cancellationToken: cancellationToken).ResponseAsync).ConfigureAwait(false);

    /// <summary>The people whose keys are pinned here, with the safety number to compare with each.</summary>
    public IReadOnlyList<AgentV1.Contact> Contacts()
    {
        var own = ShareGrant.IdentityFingerprint(account.Material.IdentityAgreementPublicKey, account.Material.IdentitySigningPublicKey);
        return [.. pins.All().Select(p => new AgentV1.Contact
        {
            AccountId = ByteString.CopyFrom(p.AccountId.ToByteArray(bigEndian: true)),
            Email = p.Email,
            SafetyNumber = IdentityPins.SafetyNumberWith(account.AccountId, own, p),
            Verified = p.Verified,
            PinnedUnixSeconds = p.PinnedAt.ToUnixTimeSeconds(),
        })];
    }

    /// <summary>Marks a contact's safety number as compared.</summary>
    public void MarkVerified(Guid accountId)
    {
        if (pins.Get(accountId) is null)
        {
            throw new RpcException(new Status(StatusCode.NotFound, "That contact isn't known here."));
        }

        pins.MarkVerified(accountId);
    }

    /// <summary>The server's refusals in the words the app shows.</summary>
    private static async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.PermissionDenied)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Your current password isn't right."));
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.Aborted)
        {
            throw new RpcException(new Status(StatusCode.Aborted, "Your keys were just changed on another device. Sign out and in again, then try again."));
        }
    }
}

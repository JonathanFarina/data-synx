using System.Threading.Channels;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;
using Grpc.Core;

namespace DataSynx.Desktop.Tests;

/// <summary>
/// A stand-in for the background agent with the same contract as the real one for what the app uses (the real one is
/// tested against the real server in DataSynx.Api.Tests): signed-out onboarding, then a session with status.
/// </summary>
public sealed class FakeAgent : AgentService.AgentServiceBase
{
    private readonly Lock _gate = new();
    private readonly List<Channel<AgentStatus>> _watchers = [];
    private string[]? _recovery;
    private bool _mfaPending;
    private bool _keepPending;
    private AgentStatus _status = new() { State = SyncState.SignedOut };

    public const string Words = "abandon ability able about above absent absorb abstract absurd abuse access accident account accuse achieve acid acoustic acquire across act action actor actress actual";

    public List<string> Calls { get; } = [];
    public string? Server { get; set; }
    public string? Email { get; set; }
    public string Password { get; set; } = "a good long password";
    public bool Mfa { get; set; }
    public string TotpCode { get; set; } = "123456";
    public bool Verified { get; set; }
    public string Token { get; set; } = "the-verification-token-0123456789abcdefghijk";
    public bool SignedIn { get; set; }
    public string? Folder { get; set; }
    public bool SelectionDone { get; set; }
    public bool Attached { get; set; }
    public HashSet<string> Excluded { get; } = [];
    public string DefaultFolder { get; set; } = "/home/me/DataSynx";

    /// <summary>The account is waiting to be deleted then (F-3.9); null if not.</summary>
    public DateTimeOffset? DeletesAt { get; set; }

    /// <summary>The account's folders: path → (id, child folder paths).</summary>
    public Dictionary<string, string[]> Tree { get; } = new()
    {
        [""] = ["Docs", "Photos"],
        ["Docs"] = ["Docs/Old"],
        ["Docs/Old"] = [],
        ["Photos"] = [],
    };

    private void Log(string call)
    {
        lock (_gate)
        {
            Calls.Add(call);
        }
    }

    private static RpcException Fail(StatusCode code, string detail) => new(new Status(code, detail));

    public override Task<Setup> GetSetup(GetSetupRequest request, ServerCallContext context) => Task.FromResult(new Setup
    {
        Server = Server ?? string.Empty,
        SignedIn = SignedIn,
        AccountEmail = SignedIn ? Email ?? string.Empty : string.Empty,
        Folder = Folder ?? string.Empty,
        SelectionPending = SignedIn && Folder is not null && !SelectionDone,
        RecoveryKeyPending = _recovery is not null,
        MfaPending = _mfaPending,
        KeepAccountPendingUnixSeconds = _keepPending && DeletesAt is { } at ? at.ToUnixTimeSeconds() : 0,
        DefaultFolder = DefaultFolder,
        ApprovalPending = ApprovalPhrase is not null && !SignedIn,
        ApprovalPhrase = SignedIn ? string.Empty : ApprovalPhrase ?? string.Empty,
        ApprovalError = ApprovalError,
    });

    public override Task<SignUpResponse> SignUp(SignUpRequest request, ServerCallContext context)
    {
        Log($"SignUp {request.Email}");
        if (!request.Server.StartsWith("https://", StringComparison.Ordinal))
        {
            throw Fail(StatusCode.InvalidArgument, "The server's address must start with https://.");
        }

        (Server, Email, Password) = (request.Server, request.Email.ToLowerInvariant(), request.Password);
        _recovery = Words.Split(' ');
        return Task.FromResult(new SignUpResponse { RecoveryKey = Words, Words = 24 });
    }

    public override Task<ConfirmRecoveryKeyResponse> ConfirmRecoveryKey(ConfirmRecoveryKeyRequest request, ServerCallContext context)
    {
        Log("ConfirmRecoveryKey " + string.Join(",", request.Words.Select(w => $"{w.Position}={w.Word}")));
        var words = _recovery ?? throw Fail(StatusCode.FailedPrecondition, "There's no recovery key to confirm.");
        if (request.Words.Count < 3)
        {
            throw Fail(StatusCode.InvalidArgument, "Check at least three words.");
        }

        var ok = request.Words.All(w => w.Position >= 1 && w.Position <= words.Length && string.Equals(words[w.Position - 1], w.Word.Trim(), StringComparison.OrdinalIgnoreCase));
        if (ok)
        {
            _recovery = null;
        }

        return Task.FromResult(new ConfirmRecoveryKeyResponse { Confirmed = ok });
    }

    public override Task<VerifyEmailResponse> VerifyEmail(VerifyEmailRequest request, ServerCallContext context)
    {
        Log($"VerifyEmail {request.Token}");
        if (request.Token != Token)
        {
            throw Fail(StatusCode.Unauthenticated, "That link has expired or was already used.");
        }

        Verified = true;
        return Task.FromResult(new VerifyEmailResponse());
    }

    public override async Task<SignInResponse> SignIn(SignInRequest request, ServerCallContext context)
    {
        Log($"SignIn {request.Email} as {request.DeviceName}");
        await Task.Yield();
        if (SignedIn)
        {
            throw Fail(StatusCode.FailedPrecondition, "Already signed in. Sign out first.");
        }

        if (!string.Equals(request.Email, Email, StringComparison.OrdinalIgnoreCase) || request.Password != Password)
        {
            throw Fail(StatusCode.Unauthenticated, "Wrong email or password.");
        }

        Server = request.Server;
        if (Mfa)
        {
            _mfaPending = true;
            return new SignInResponse { MfaRequired = true };
        }

        return Finish();
    }

    /// <summary>The end of a sign-in: signed in, or (waiting to be deleted) a question to keep it.</summary>
    private SignInResponse Finish()
    {
        if (DeletesAt is { } at)
        {
            _keepPending = true;
            return new SignInResponse { DeletionScheduledUnixSeconds = at.ToUnixTimeSeconds() };
        }

        SignedIn = true;
        return new SignInResponse { SignedIn = true, AccountEmail = Email };
    }

    public override Task<SignInResponse> KeepAccount(KeepAccountRequest request, ServerCallContext context)
    {
        Log($"KeepAccount {request.Keep}");
        if (!_keepPending)
        {
            throw Fail(StatusCode.FailedPrecondition, "There's no sign-in waiting to keep an account.");
        }

        _keepPending = false;
        if (!request.Keep)
        {
            return Task.FromResult(new SignInResponse());
        }

        DeletesAt = null;
        SignedIn = true;
        return Task.FromResult(new SignInResponse { SignedIn = true, AccountEmail = Email });
    }

    public override Task<DeleteAccountResponse> DeleteAccount(DeleteAccountRequest request, ServerCallContext context)
    {
        Log($"DeleteAccount {request.Code}");
        RequireSession();
        if (request.CurrentPassword != Password)
        {
            throw Fail(StatusCode.PermissionDenied, "Your password isn't right.");
        }

        if (Security.MfaEnabled && request.Code != TotpCode)
        {
            throw Fail(StatusCode.PermissionDenied, request.Code.Length == 0 ? "Enter a code from your authenticator app, or a backup code." : "That code isn't right.");
        }

        DeletesAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddDays(7);
        SignedIn = Attached = SelectionDone = false;
        Publish(new AgentStatus { State = SyncState.SignedOut });
        return Task.FromResult(new DeleteAccountResponse { DeletesUnixSeconds = DeletesAt.Value.ToUnixTimeSeconds() });
    }

    public override Task<SignInResponse> CompleteSignIn(CompleteSignInRequest request, ServerCallContext context)
    {
        Log($"CompleteSignIn {request.FactorCase} {request.TotpCode}{request.BackupCode}");
        if (!_mfaPending)
        {
            throw Fail(StatusCode.FailedPrecondition, "There's no sign-in waiting for a code.");
        }

        _mfaPending = false;
        if (request.TotpCode != TotpCode && request.BackupCode != "backup-1")
        {
            throw Fail(StatusCode.Unauthenticated, "That code isn't right.");
        }

        return Task.FromResult(Finish());
    }

    public override Task<ChooseFolderResponse> ChooseFolder(ChooseFolderRequest request, ServerCallContext context)
    {
        Log($"ChooseFolder {request.Path}");
        if (!Path.IsPathFullyQualified(request.Path))
        {
            throw Fail(StatusCode.InvalidArgument, "Choose a folder by its full path.");
        }

        Folder = Path.TrimEndingDirectorySeparator(request.Path);
        SelectionDone = false;
        Attached = true; // the session starts (waiting for StartSync)
        return Task.FromResult(new ChooseFolderResponse { Path = Folder, ExistingItems = 3 });
    }

    private void RequireSession()
    {
        if (!Attached)
        {
            throw Fail(StatusCode.FailedPrecondition, "Not signed in.");
        }
    }

    public static ByteString IdOf(string path) => ByteString.CopyFromUtf8(path.PadRight(16, '.')[..16]);

    public override Task<ListRemoteFoldersResponse> ListRemoteFolders(ListRemoteFoldersRequest request, ServerCallContext context)
    {
        RequireSession();
        var parent = request.ParentId.IsEmpty ? string.Empty : Tree.Keys.Single(k => k.Length > 0 && IdOf(k) == request.ParentId);
        Log($"ListRemoteFolders {parent}");
        var response = new ListRemoteFoldersResponse();
        response.Folders.AddRange(Tree[parent].Select(p => new RemoteFolder { NodeId = IdOf(p), Name = p.Split('/')[^1], Excluded = Excluded.Contains(p), HasFolders = Tree[p].Length > 0 }));
        return Task.FromResult(response);
    }

    public override Task<SetExcludedResponse> SetExcluded(SetExcludedRequest request, ServerCallContext context)
    {
        RequireSession();
        var path = Tree.Keys.Single(k => k.Length > 0 && IdOf(k) == request.NodeId);
        Log($"SetExcluded {path} {request.Excluded}");
        if (request.Excluded)
        {
            Excluded.Add(path);
        }
        else
        {
            Excluded.Remove(path);
        }

        return Task.FromResult(new SetExcludedResponse());
    }

    public override Task<StartSyncResponse> StartSync(StartSyncRequest request, ServerCallContext context)
    {
        Log("StartSync");
        RequireSession();
        SelectionDone = true;
        Publish(new AgentStatus { State = SyncState.Syncing, FilesPending = 2, AccountEmail = Email, SyncRoot = Folder });
        return Task.FromResult(new StartSyncResponse());
    }

    public override Task<SignOutResponse> SignOut(SignOutRequest request, ServerCallContext context)
    {
        Log("SignOut");
        SignedIn = Attached = SelectionDone = false;
        Publish(new AgentStatus { State = SyncState.SignedOut });
        return Task.FromResult(new SignOutResponse());
    }

    public override Task<AgentStatus> GetStatus(GetStatusRequest request, ServerCallContext context) => Task.FromResult(Current);

    private AgentStatus Current
    {
        get
        {
            lock (_gate)
            {
                return _status.Clone();
            }
        }
    }

    public override Task<PauseResponse> Pause(PauseRequest request, ServerCallContext context)
    {
        Log("Pause");
        RequireSession();
        var s = Current;
        s.State = SyncState.Paused;
        Publish(s);
        return Task.FromResult(new PauseResponse());
    }

    public override Task<ResumeResponse> Resume(ResumeRequest request, ServerCallContext context)
    {
        Log("Resume");
        RequireSession();
        var s = Current;
        s.State = SyncState.UpToDate;
        Publish(s);
        return Task.FromResult(new ResumeResponse());
    }

    public void Publish(AgentStatus status)
    {
        lock (_gate)
        {
            _status = status.Clone();
            foreach (var w in _watchers)
            {
                w.Writer.TryWrite(status.Clone());
            }
        }
    }

    public int Watchers
    {
        get
        {
            lock (_gate)
            {
                return _watchers.Count;
            }
        }
    }

    public override async Task WatchStatus(WatchStatusRequest request, IServerStreamWriter<AgentStatus> responseStream, ServerCallContext context)
    {
        var channel = Channel.CreateUnbounded<AgentStatus>();
        lock (_gate)
        {
            channel.Writer.TryWrite(_status.Clone());
            _watchers.Add(channel);
        }

        try
        {
            await foreach (var s in channel.Reader.ReadAllAsync(context.CancellationToken))
            {
                await responseStream.WriteAsync(s);
            }
        }
        finally
        {
            lock (_gate)
            {
                _watchers.Remove(channel);
            }
        }
    }

    public List<Activity> Recent { get; } = [];

    public override Task<ListActivityResponse> ListActivity(ListActivityRequest request, ServerCallContext context)
    {
        RequireSession();
        var response = new ListActivityResponse();
        response.Activity.AddRange(Recent.Take(request.Limit > 0 ? (int)request.Limit : 100));
        return Task.FromResult(response);
    }

    public Preferences Prefs { get; set; } = new() { BatterySupported = true, MeteredSupported = false };

    public List<AccountDevice> AccountDevices { get; } = [];

    public override Task<Preferences> GetPreferences(GetPreferencesRequest request, ServerCallContext context) => Task.FromResult(Prefs.Clone());

    public override Task<Preferences> SetPreferences(Preferences request, ServerCallContext context)
    {
        Log($"SetPreferences up={request.UploadLimitBytesPerSecond} down={request.DownloadLimitBytesPerSecond} login={request.StartAtLogin} battery={request.PauseOnBattery} proxy={request.ProxyMode}:{request.ProxyUrl} ignore={string.Join(",", request.IgnorePatterns)} app={request.AppPath}");
        if (request.ProxyMode == ProxyMode.Manual && !request.ProxyUrl.StartsWith("http", StringComparison.Ordinal))
        {
            throw Fail(StatusCode.InvalidArgument, "A proxy address looks like http://proxy.example.com:8080 (no user name or path).");
        }

        var saved = request.Clone();
        saved.BatterySupported = Prefs.BatterySupported;
        saved.MeteredSupported = Prefs.MeteredSupported;
        Prefs = saved;
        return Task.FromResult(saved.Clone());
    }

    public override Task<MoveFolderResponse> MoveFolder(MoveFolderRequest request, ServerCallContext context)
    {
        Log($"MoveFolder {request.Path}");
        Folder = request.Path;
        return Task.FromResult(new MoveFolderResponse { Path = request.Path });
    }

    public override Task<ListAccountDevicesResponse> ListAccountDevices(ListAccountDevicesRequest request, ServerCallContext context)
    {
        RequireSession();
        var response = new ListAccountDevicesResponse();
        response.Devices.AddRange(AccountDevices.Select(d => d.Clone()));
        return Task.FromResult(response);
    }

    public override Task<RenameAccountDeviceResponse> RenameAccountDevice(RenameAccountDeviceRequest request, ServerCallContext context)
    {
        Log($"Rename {request.Name}");
        AccountDevices.Single(d => d.DeviceId == request.DeviceId).Name = request.Name.Trim();
        return Task.FromResult(new RenameAccountDeviceResponse());
    }

    public override Task<RevokeAccountDeviceResponse> RevokeAccountDevice(RevokeAccountDeviceRequest request, ServerCallContext context)
    {
        Log("Revoke");
        AccountDevices.RemoveAll(d => d.DeviceId == request.DeviceId);
        return Task.FromResult(new RevokeAccountDeviceResponse());
    }

    public List<Conflict> ConflictList { get; } = [];
    public List<Unsyncable> UnsyncableList { get; } = [];
    public Dictionary<string, List<FileVersion>> VersionsByPath { get; } = [];
    public List<ServerTrashItem> ServerTrashList { get; } = [];
    public List<TrashedItem> LocalTrashList { get; } = [];

    public override Task<ListConflictsResponse> ListConflicts(ListConflictsRequest request, ServerCallContext context)
    {
        RequireSession();
        var r = new ListConflictsResponse();
        r.Conflicts.AddRange(ConflictList.Select(c => c.Clone()));
        return Task.FromResult(r);
    }

    public override Task<DismissConflictResponse> DismissConflict(DismissConflictRequest request, ServerCallContext context)
    {
        Log($"DismissConflict {request.Id} forget={request.Forget}");
        ConflictList.RemoveAll(c => c.Id == request.Id);
        return Task.FromResult(new DismissConflictResponse());
    }

    public override Task<ListUnsyncableResponse> ListUnsyncable(ListUnsyncableRequest request, ServerCallContext context)
    {
        RequireSession();
        var r = new ListUnsyncableResponse();
        r.Items.AddRange(UnsyncableList.Select(u => u.Clone()));
        return Task.FromResult(r);
    }

    public override Task<ConfirmMassDeleteResponse> ConfirmMassDelete(ConfirmMassDeleteRequest request, ServerCallContext context)
    {
        Log($"ConfirmMassDelete {request.Proceed}");
        Publish(new AgentStatus { State = SyncState.Syncing, SyncRoot = Folder });
        return Task.FromResult(new ConfirmMassDeleteResponse());
    }

    public override Task<ListVersionsResponse> ListVersions(ListVersionsRequest request, ServerCallContext context)
    {
        RequireSession();
        if (!VersionsByPath.TryGetValue(request.Path, out var versions))
        {
            throw Fail(StatusCode.FailedPrecondition, $"\"{request.Path}\" isn't a synced file here.");
        }

        var r = new ListVersionsResponse();
        r.Versions.AddRange(versions.Select(v => v.Clone()));
        return Task.FromResult(r);
    }

    public override Task<RestoreVersionResponse> RestoreVersion(RestoreVersionRequest request, ServerCallContext context)
    {
        Log($"RestoreVersion {request.Path} {request.VersionId.ToStringUtf8()} copy={request.AsCopy}");
        var path = request.AsCopy ? request.Path.Replace(".txt", " (restored 2026-11-24 1530).txt", StringComparison.Ordinal) : request.Path;
        if (!request.AsCopy)
        {
            var versions = VersionsByPath[request.Path];
            var restored = versions.Single(v => v.VersionId == request.VersionId).Clone();
            foreach (var v in versions)
            {
                v.Current = false;
            }

            restored.Current = true;
            restored.VersionId = Google.Protobuf.ByteString.CopyFromUtf8("v-new");
            versions.Insert(0, restored);
        }

        return Task.FromResult(new RestoreVersionResponse { Path = path });
    }

    public override Task<ListServerTrashResponse> ListServerTrash(ListServerTrashRequest request, ServerCallContext context)
    {
        RequireSession();
        var r = new ListServerTrashResponse();
        r.Items.AddRange(ServerTrashList.Select(t => t.Clone()));
        return Task.FromResult(r);
    }

    public override Task<RestoreFromServerTrashResponse> RestoreFromServerTrash(RestoreFromServerTrashRequest request, ServerCallContext context)
    {
        Log("RestoreFromServerTrash " + string.Join(",", request.NodeIds.Select(i => i.ToStringUtf8())));
        ServerTrashList.RemoveAll(t => request.NodeIds.Contains(t.NodeId));
        return Task.FromResult(new RestoreFromServerTrashResponse());
    }

    public override Task<PurgeFromServerTrashResponse> PurgeFromServerTrash(PurgeFromServerTrashRequest request, ServerCallContext context)
    {
        Log("PurgeFromServerTrash " + string.Join(",", request.NodeIds.Select(i => i.ToStringUtf8())));
        ServerTrashList.RemoveAll(t => request.NodeIds.Contains(t.NodeId));
        return Task.FromResult(new PurgeFromServerTrashResponse());
    }

    public override Task<ListLocalTrashResponse> ListLocalTrash(ListLocalTrashRequest request, ServerCallContext context)
    {
        RequireSession();
        var r = new ListLocalTrashResponse();
        r.Items.AddRange(LocalTrashList.Select(t => t.Clone()));
        return Task.FromResult(r);
    }

    public override Task<RestoreLocalTrashResponse> RestoreLocalTrash(RestoreLocalTrashRequest request, ServerCallContext context)
    {
        Log($"RestoreLocalTrash {request.Id}");
        var restored = request.Id != "blocked";
        if (restored)
        {
            LocalTrashList.RemoveAll(t => t.Id == request.Id);
        }

        return Task.FromResult(new RestoreLocalTrashResponse { Restored = restored });
    }

    // Security (F-8.6).
    public SecurityOverview Security { get; } = new() { MfaEnabled = true, BackupCodesRemaining = 8 };
    public List<DeviceApprovalRequest> ApprovalRequests { get; } = [];
    public List<Contact> ContactList { get; } = [];
    public string NewRecoveryKey { get; set; } = "alpha bravo charlie delta echo foxtrot golf hotel india juliet kilo lima mike november oscar papa quebec romeo sierra tango uniform victor whiskey xray";
    public string? ApprovalPhrase { get; set; }
    public string ApprovalError { get; set; } = string.Empty;

    public override Task<SecurityOverview> GetSecurity(GetSecurityRequest request, ServerCallContext context)
    {
        RequireSession();
        var o = Security.Clone();
        o.AccountEmail = Email ?? string.Empty;
        return Task.FromResult(o);
    }

    public override Task<ChangePasswordResponse> ChangePassword(ChangePasswordRequest request, ServerCallContext context)
    {
        Log($"ChangePassword {request.NewPassword}");
        if (request.CurrentPassword != Password)
        {
            throw Fail(StatusCode.PermissionDenied, "Your current password isn't right.");
        }

        if (request.NewPassword.Length < 10)
        {
            throw Fail(StatusCode.InvalidArgument, "Choose a password of at least 10 characters.");
        }

        Password = request.NewPassword;
        return Task.FromResult(new ChangePasswordResponse());
    }

    public override Task<ReplaceRecoveryKeyResponse> ReplaceRecoveryKey(ReplaceRecoveryKeyRequest request, ServerCallContext context)
    {
        Log("ReplaceRecoveryKey");
        if (request.CurrentPassword != Password)
        {
            throw Fail(StatusCode.PermissionDenied, "Your current password isn't right.");
        }

        return Task.FromResult(new ReplaceRecoveryKeyResponse { RecoveryKey = NewRecoveryKey });
    }

    public override Task<ListDeviceApprovalsResponse> ListDeviceApprovals(ListDeviceApprovalsRequest request, ServerCallContext context)
    {
        RequireSession();
        var r = new ListDeviceApprovalsResponse();
        r.Requests.AddRange(ApprovalRequests.Select(a => a.Clone()));
        return Task.FromResult(r);
    }

    public override Task<ApproveDeviceResponse> ApproveDevice(ApproveDeviceRequest request, ServerCallContext context)
    {
        Log($"ApproveDevice {request.RequestId.ToStringUtf8()}");
        ApprovalRequests.RemoveAll(a => a.RequestId == request.RequestId);
        return Task.FromResult(new ApproveDeviceResponse());
    }

    public override Task<DenyDeviceResponse> DenyDevice(DenyDeviceRequest request, ServerCallContext context)
    {
        Log($"DenyDevice {request.RequestId.ToStringUtf8()}");
        ApprovalRequests.RemoveAll(a => a.RequestId == request.RequestId);
        return Task.FromResult(new DenyDeviceResponse());
    }

    public override Task<ListContactsResponse> ListContacts(ListContactsRequest request, ServerCallContext context)
    {
        RequireSession();
        var r = new ListContactsResponse();
        r.Contacts.AddRange(ContactList.Select(c => c.Clone()));
        return Task.FromResult(r);
    }

    public override Task<MarkContactVerifiedResponse> MarkContactVerified(MarkContactVerifiedRequest request, ServerCallContext context)
    {
        Log($"MarkContactVerified {request.AccountId.ToStringUtf8()}");
        ContactList.Single(c => c.AccountId == request.AccountId).Verified = true;
        return Task.FromResult(new MarkContactVerifiedResponse());
    }

    public override Task<RequestApprovalResponse> RequestApproval(RequestApprovalRequest request, ServerCallContext context)
    {
        Log($"RequestApproval {request.Email} as {request.DeviceName}");
        if (SignedIn)
        {
            throw Fail(StatusCode.FailedPrecondition, "Already signed in. Sign out first.");
        }

        Server = request.Server;
        ApprovalPhrase = "orbit maple seven lantern";
        ApprovalError = string.Empty;
        return Task.FromResult(new RequestApprovalResponse { Phrase = ApprovalPhrase });
    }

    public override Task<CancelApprovalResponse> CancelApproval(CancelApprovalRequest request, ServerCallContext context)
    {
        Log("CancelApproval");
        ApprovalPhrase = null;
        return Task.FromResult(new CancelApprovalResponse());
    }

    /// <summary>The other device answered.</summary>
    public void AnswerApproval(bool approved)
    {
        if (approved)
        {
            SignedIn = true;
        }
        else
        {
            ApprovalError = "The request was refused on your other device.";
        }

        ApprovalPhrase = null;
    }

    // Sharing (F-8.7).
    public List<ReceivedShare> Received { get; } = [];
    public List<OwnedShare> Owned { get; } = [];
    public List<PublicLink> LinkList { get; } = [];
    public Dictionary<string, List<LinkAccessEntry>> AccessLogs { get; } = [];
    public HashSet<string> Accounts { get; } = new(StringComparer.OrdinalIgnoreCase) { "ana@example.com" };

    public override Task<ListSharesResponse> ListShares(ListSharesRequest request, ServerCallContext context)
    {
        RequireSession();
        var r = new ListSharesResponse();
        r.Shares.AddRange(Received.Select(s => s.Clone()));
        return Task.FromResult(r);
    }

    public override Task<AcceptShareResponse> AcceptShare(AcceptShareRequest request, ServerCallContext context)
    {
        Log($"AcceptShare {request.ShareId.ToStringUtf8()} name={request.Name}");
        var s = Received.Single(x => x.ShareId == request.ShareId);
        if (s.KeysChanged)
        {
            throw Fail(StatusCode.FailedPrecondition, "Their keys changed. Compare safety numbers first.");
        }

        s.Status = ReceivedShareStatus.Active;
        s.MountPath = "Shared with me/" + (request.Name.Length > 0 ? request.Name : s.OwnerEmail);
        return Task.FromResult(new AcceptShareResponse { MountPath = s.MountPath });
    }

    public override Task<DeclineShareResponse> DeclineShare(DeclineShareRequest request, ServerCallContext context)
    {
        Log($"DeclineShare {request.ShareId.ToStringUtf8()}");
        Received.Single(x => x.ShareId == request.ShareId).Status = ReceivedShareStatus.Ended;
        return Task.FromResult(new DeclineShareResponse());
    }

    public override Task<TrustNewKeysResponse> TrustNewKeys(TrustNewKeysRequest request, ServerCallContext context)
    {
        Log($"TrustNewKeys {request.ShareId.ToStringUtf8()}");
        var s = Received.Single(x => x.ShareId == request.ShareId);
        s.KeysChanged = false;
        s.SafetyNumber = "99999 88888 77777 66666";
        return Task.FromResult(new TrustNewKeysResponse { SafetyNumber = s.SafetyNumber });
    }

    public override Task<ShareFolderResponse> ShareFolder(ShareFolderRequest request, ServerCallContext context)
    {
        Log($"ShareFolder {request.Path} {request.Email} edit={request.CanEdit} reshare={request.CanReshare} expires={request.ExpiresUnixSeconds}");
        var id = ByteString.CopyFromUtf8("share-" + (Owned.Count + 1));
        var invited = !Accounts.Contains(request.Email);
        Owned.Insert(0, new OwnedShare
        {
            ShareId = id, Path = request.Path, RecipientEmail = request.Email, CanEdit = request.CanEdit, CanReshare = request.CanReshare,
            Status = invited ? OwnedShareStatus.Invited : OwnedShareStatus.Pending, ExpiresUnixSeconds = request.ExpiresUnixSeconds, ByMe = true,
        });
        return Task.FromResult(new ShareFolderResponse { ShareId = id, Invited = invited, SafetyNumber = invited ? string.Empty : "12345 67890 12345 67890" });
    }

    public override Task<ListOwnedSharesResponse> ListOwnedShares(ListOwnedSharesRequest request, ServerCallContext context)
    {
        RequireSession();
        var r = new ListOwnedSharesResponse();
        r.Shares.AddRange(Owned.Select(s => s.Clone()));
        return Task.FromResult(r);
    }

    public override Task<RevokeShareResponse> RevokeShare(RevokeShareRequest request, ServerCallContext context)
    {
        Log($"RevokeShare {request.ShareId.ToStringUtf8()}");
        Owned.Single(x => x.ShareId == request.ShareId).Status = OwnedShareStatus.Ended;
        var r = new RevokeShareResponse { Rekeyed = true };
        r.Notes.Add("1 public link to this folder stopped working with the new key; create it again to share the folder by link.");
        return Task.FromResult(r);
    }

    public override Task<CreateLinkResponse> CreateLink(CreateLinkRequest request, ServerCallContext context)
    {
        Log($"CreateLink {request.Path} password={request.Password.Length > 0} expires={request.ExpiresUnixSeconds} downloadOnly={request.DownloadOnly}");
        if (request.Password.Length is > 0 and < 8)
        {
            throw Fail(StatusCode.InvalidArgument, "Choose a password of at least 8 characters, or none.");
        }

        var n = LinkList.Count + 1;
        var link = new PublicLink
        {
            LinkId = ByteString.CopyFromUtf8("link-" + n), Path = request.Path, Folder = !request.Path.Contains('.', StringComparison.Ordinal),
            Url = $"https://datasynx.test/l/00000000-0000-7000-8000-00000000000{n}#secret{n}", PasswordProtected = request.Password.Length > 0,
            DownloadOnly = request.DownloadOnly, ExpiresUnixSeconds = request.ExpiresUnixSeconds, Status = LinkStatus.Active,
        };
        LinkList.Insert(0, link);
        return Task.FromResult(new CreateLinkResponse { LinkId = link.LinkId, Url = link.Url });
    }

    public override Task<ListLinksResponse> ListLinks(ListLinksRequest request, ServerCallContext context)
    {
        RequireSession();
        var r = new ListLinksResponse();
        r.Links.AddRange(LinkList.Select(l => l.Clone()));
        return Task.FromResult(r);
    }

    public override Task<UpdateLinkResponse> UpdateLink(UpdateLinkRequest request, ServerCallContext context)
    {
        Log($"UpdateLink {request.LinkId.ToStringUtf8()} expires={request.ExpiresUnixSeconds} downloadOnly={request.DownloadOnly}");
        var l = LinkList.Single(x => x.LinkId == request.LinkId);
        l.ExpiresUnixSeconds = request.ExpiresUnixSeconds;
        l.DownloadOnly = request.DownloadOnly;
        return Task.FromResult(new UpdateLinkResponse());
    }

    public override Task<RevokeLinkResponse> RevokeLink(RevokeLinkRequest request, ServerCallContext context)
    {
        Log($"RevokeLink {request.LinkId.ToStringUtf8()}");
        var l = LinkList.Single(x => x.LinkId == request.LinkId);
        l.Status = LinkStatus.Revoked;
        l.Url = string.Empty;
        return Task.FromResult(new RevokeLinkResponse());
    }

    public override Task<GetLinkAccessLogResponse> GetLinkAccessLog(GetLinkAccessLogRequest request, ServerCallContext context)
    {
        var r = new GetLinkAccessLogResponse();
        if (AccessLogs.TryGetValue(request.LinkId.ToStringUtf8(), out var entries))
        {
            r.Entries.AddRange(entries);
        }

        return Task.FromResult(r);
    }

    public bool RegisterRefused { get; set; }

    public override Task<RegisterAppResponse> RegisterApp(RegisterAppRequest request, ServerCallContext context)
    {
        Log($"RegisterApp {request.AppPath} icon={request.IconPath}");
        return RegisterRefused ? throw Fail(StatusCode.Unimplemented, "Run the agent with 'serve'.") : Task.FromResult(new RegisterAppResponse { Registered = true, Changed = true });
    }
}

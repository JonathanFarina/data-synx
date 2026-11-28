using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;
using Grpc.Core;

namespace DataSynx.Agent.Ipc;

/// <summary>
/// The local API (<c>datasynx.agent.v1.AgentService</c>) over the <see cref="AgentSupervisor"/>: the running session's
/// <see cref="AgentControl"/>, and the onboarding calls while signed out (D-61).
/// </summary>
public sealed class AgentGrpcService(AgentSupervisor supervisor) : AgentService.AgentServiceBase
{
    /// <inheritdoc />
    public override Task<AgentStatus> GetStatus(GetStatusRequest request, ServerCallContext context) => Task.FromResult(supervisor.Status);

    /// <inheritdoc />
    public override async Task WatchStatus(WatchStatusRequest request, IServerStreamWriter<AgentStatus> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            await foreach (var status in supervisor.WatchAsync(context.CancellationToken).ConfigureAwait(false))
            {
                await responseStream.WriteAsync(status, context.CancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            // the UI went away
        }
    }

    /// <inheritdoc />
    public override Task<PauseResponse> Pause(PauseRequest request, ServerCallContext context)
    {
        Control().Pause();
        return Task.FromResult(new PauseResponse());
    }

    /// <inheritdoc />
    public override Task<ResumeResponse> Resume(ResumeRequest request, ServerCallContext context)
    {
        Control().Resume();
        return Task.FromResult(new ResumeResponse());
    }

    /// <inheritdoc />
    public override Task<ListConflictsResponse> ListConflicts(ListConflictsRequest request, ServerCallContext context)
    {
        var response = new ListConflictsResponse();
        response.Conflicts.AddRange(Control().Conflicts().Select(c => new Conflict
        {
            Id = c.Id,
            Kind = c.Kind == Sync.Planning.ConflictKind.Content ? ConflictKind.Content : ConflictKind.Name,
            Path = c.Path,
            CopyPath = c.CopyPath,
            DetectedUnixMs = c.DetectedAt.ToUnixTimeMilliseconds(),
            Seen = c.Seen,
        }));
        return Task.FromResult(response);
    }

    /// <inheritdoc />
    public override Task<DismissConflictResponse> DismissConflict(DismissConflictRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        Control().DismissConflict(request.Id, request.Forget);
        return Task.FromResult(new DismissConflictResponse());
    }

    /// <inheritdoc />
    public override Task<ListUnsyncableResponse> ListUnsyncable(ListUnsyncableRequest request, ServerCallContext context)
    {
        var response = new ListUnsyncableResponse();
        response.Items.AddRange(Control().Unsyncable);
        return Task.FromResult(response);
    }

    /// <inheritdoc />
    public override Task<GetSelectiveSyncResponse> GetSelectiveSync(GetSelectiveSyncRequest request, ServerCallContext context)
    {
        var response = new GetSelectiveSyncResponse();
        response.Excluded.AddRange(Control().Excluded().Select(e => new ExcludedFolder { NodeId = ByteString.CopyFrom(e.Node.ToByteArray(bigEndian: true)), Path = e.Path }));
        return Task.FromResult(response);
    }

    /// <inheritdoc />
    public override Task<SetExcludedResponse> SetExcluded(SetExcludedRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.NodeId.Length != 16)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "node_id must be 16 bytes."));
        }

        try
        {
            Control().SetExcluded(new Guid(request.NodeId.Span, bigEndian: true), request.Excluded);
        }
        catch (ArgumentException e)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, e.Message));
        }

        return Task.FromResult(new SetExcludedResponse());
    }

    /// <inheritdoc />
    public override Task<ListLocalTrashResponse> ListLocalTrash(ListLocalTrashRequest request, ServerCallContext context)
    {
        var response = new ListLocalTrashResponse();
        response.Items.AddRange(Control().LocalTrash().Select(i => new TrashedItem
        {
            Id = i.Id,
            OriginalPath = i.OriginalPath,
            TrashedUnixMs = i.TrashedAt.ToUnixTimeMilliseconds(),
            IsFolder = i.IsFolder,
        }));
        return Task.FromResult(response);
    }

    /// <inheritdoc />
    public override Task<RestoreLocalTrashResponse> RestoreLocalTrash(RestoreLocalTrashRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.FromResult(new RestoreLocalTrashResponse { Restored = Control().RestoreLocalTrash(request.Id) });
    }

    /// <inheritdoc />
    public override Task<ConfirmMassDeleteResponse> ConfirmMassDelete(ConfirmMassDeleteRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Control().ConfirmMassDelete(request.Proceed))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "No mass delete is waiting for confirmation."));
        }

        return Task.FromResult(new ConfirmMassDeleteResponse());
    }

    /// <inheritdoc />
    public override Task<SetBandwidthLimitsResponse> SetBandwidthLimits(SetBandwidthLimitsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        Control().SetBandwidthLimits(request.UploadBytesPerSecond, request.DownloadBytesPerSecond);
        return Task.FromResult(new SetBandwidthLimitsResponse());
    }

    /// <inheritdoc />
    public override Task<ListSharesResponse> ListShares(ListSharesRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Shares().ListAsync(context.CancellationToken);
    }

    /// <inheritdoc />
    public override async Task<AcceptShareResponse> AcceptShare(AcceptShareRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var id = ShareId(request.ShareId);
        return new AcceptShareResponse { MountPath = await Shares().AcceptAsync(id, request.Name, context.CancellationToken).ConfigureAwait(false) };
    }

    /// <inheritdoc />
    public override async Task<DeclineShareResponse> DeclineShare(DeclineShareRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var id = ShareId(request.ShareId);
        await Shares().DeclineAsync(id, context.CancellationToken).ConfigureAwait(false);
        return new DeclineShareResponse();
    }

    /// <inheritdoc />
    public override async Task<TrustNewKeysResponse> TrustNewKeys(TrustNewKeysRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var id = ShareId(request.ShareId);
        return new TrustNewKeysResponse { SafetyNumber = await Shares().TrustNewKeysAsync(id, context.CancellationToken).ConfigureAwait(false) };
    }

    /// <inheritdoc />
    public override Task<ShareFolderResponse> ShareFolder(ShareFolderRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (request.Path.Length == 0 || request.Email.Length == 0)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Give the folder's path and the address to share it with."));
        }

        return Shares().ShareFolderAsync(request.Path, request.Email, request.CanEdit, request.CanReshare, request.ExpiresUnixSeconds, context.CancellationToken);
    }

    /// <inheritdoc />
    public override Task<ListOwnedSharesResponse> ListOwnedShares(ListOwnedSharesRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Shares().ListOwnedAsync(context.CancellationToken);
    }

    /// <inheritdoc />
    public override Task<RevokeShareResponse> RevokeShare(RevokeShareRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var id = ShareId(request.ShareId);
        return Shares().RevokeAsync(id, context.CancellationToken);
    }

    /// <inheritdoc />
    public override Task<CreateLinkResponse> CreateLink(CreateLinkRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Links().CreateAsync(request.Path, request.Password, request.ExpiresUnixSeconds, request.DownloadOnly, context.CancellationToken);
    }

    /// <inheritdoc />
    public override Task<ListLinksResponse> ListLinks(ListLinksRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Links().ListAsync(context.CancellationToken);
    }

    /// <inheritdoc />
    public override async Task<UpdateLinkResponse> UpdateLink(UpdateLinkRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await Links().UpdateAsync(ShareId(request.LinkId), request.ExpiresUnixSeconds, request.DownloadOnly, context.CancellationToken).ConfigureAwait(false);
        return new UpdateLinkResponse();
    }

    /// <inheritdoc />
    public override async Task<RevokeLinkResponse> RevokeLink(RevokeLinkRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await Links().RevokeAsync(ShareId(request.LinkId), context.CancellationToken).ConfigureAwait(false);
        return new RevokeLinkResponse();
    }

    /// <inheritdoc />
    public override Task<GetLinkAccessLogResponse> GetLinkAccessLog(GetLinkAccessLogRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Links().AccessLogAsync(ShareId(request.LinkId), context.CancellationToken);
    }

    private Sharing.LinkActions Links() =>
        Control().Links ?? throw new RpcException(new Status(StatusCode.Unavailable, "Links aren't available until the agent has started."));

    private Sharing.ShareActions Shares() =>
        Control().Shares ?? throw new RpcException(new Status(StatusCode.Unavailable, "Sharing isn't available until the agent has started."));

    private static Guid ShareId(Google.Protobuf.ByteString id) =>
        id.Length == 16 ? new Guid(id.Span, bigEndian: true) : throw new RpcException(new Status(StatusCode.InvalidArgument, "An ID is 16 bytes."));

    /// <inheritdoc />
    public override Task<Setup> GetSetup(GetSetupRequest request, ServerCallContext context) => Task.FromResult(Setup().Setup());

    /// <summary>Exits cleanly, as on SIGTERM, once this reply is on its way (F-8.13).</summary>
    public override Task<ShutdownResponse> Shutdown(ShutdownRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var stop = supervisor.Shutdown ?? throw new RpcException(new Status(StatusCode.FailedPrecondition, "This agent isn't running as the background service."));
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false); // let the reply reach the app first
            stop();
        });
        return Task.FromResult(new ShutdownResponse());
    }

    /// <inheritdoc />
    public override Task<SignUpResponse> SignUp(SignUpRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Setup().SignUpAsync(request, context.CancellationToken);
    }

    /// <inheritdoc />
    public override Task<ConfirmRecoveryKeyResponse> ConfirmRecoveryKey(ConfirmRecoveryKeyRequest request, ServerCallContext context) =>
        Task.FromResult(Setup().ConfirmRecoveryKey(request));

    /// <inheritdoc />
    public override async Task<VerifyEmailResponse> VerifyEmail(VerifyEmailRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        await Setup().VerifyEmailAsync(request, context.CancellationToken).ConfigureAwait(false);
        return new VerifyEmailResponse();
    }

    /// <inheritdoc />
    public override Task<SignInResponse> SignIn(SignInRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Setup().SignInAsync(request, context.CancellationToken);
    }

    /// <inheritdoc />
    public override Task<SignInResponse> CompleteSignIn(CompleteSignInRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Setup().CompleteSignInAsync(request, context.CancellationToken);
    }

    /// <inheritdoc />
    public override Task<SignInResponse> KeepAccount(KeepAccountRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Setup().KeepAccountAsync(request.Keep, context.CancellationToken);
    }

    /// <inheritdoc />
    public override Task<ChooseFolderResponse> ChooseFolder(ChooseFolderRequest request, ServerCallContext context) => Task.FromResult(Setup().ChooseFolder(request));

    /// <inheritdoc />
    public override async Task<ListRemoteFoldersResponse> ListRemoteFolders(ListRemoteFoldersRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        Guid? parent = request.ParentId.Length == 0 ? null : ShareId(request.ParentId);
        var response = new ListRemoteFoldersResponse();
        response.Folders.AddRange(await Control().RemoteFoldersAsync(parent, context.CancellationToken).ConfigureAwait(false));
        return response;
    }

    /// <inheritdoc />
    public override Task<StartSyncResponse> StartSync(StartSyncRequest request, ServerCallContext context)
    {
        Setup().SelectionDone();
        supervisor.Control?.Start();
        return Task.FromResult(new StartSyncResponse());
    }

    /// <inheritdoc />
    public override async Task<SignOutResponse> SignOut(SignOutRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        await Setup().SignOutAsync(context.CancellationToken).ConfigureAwait(false);
        return new SignOutResponse();
    }

    /// <summary>The running session's control; refused while signed out.</summary>
    private AgentControl Control() =>
        supervisor.Control ?? throw new RpcException(new Status(StatusCode.FailedPrecondition, "Not signed in, or sync hasn't started yet."));

    private Daemon.Onboarding Setup() =>
        supervisor.Onboarding ?? throw new RpcException(new Status(StatusCode.Unimplemented, "Run the agent with 'serve' for setup from the app."));

    /// <inheritdoc />
    public override Task<ListActivityResponse> ListActivity(ListActivityRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var response = new ListActivityResponse();
        response.Activity.AddRange(Control().RecentActivity((int)Math.Min(request.Limit, AgentControl.ActivityKept)));
        return Task.FromResult(response);
    }

    private Daemon.AgentPreferences Preferences() =>
        supervisor.Preferences ?? throw new RpcException(new Status(StatusCode.Unimplemented, "Run the agent with 'serve' for preferences from the app."));

    private Session.DeviceActions Devices() =>
        Control().Devices ?? throw new RpcException(new Status(StatusCode.Unavailable, "The agent is still starting. Try again in a moment."));

    /// <inheritdoc />
    public override Task<RegisterAppResponse> RegisterApp(RegisterAppRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.FromResult(Preferences().RegisterApp(request.AppPath, request.IconPath));
    }

    /// <inheritdoc />
    public override Task<Preferences> GetPreferences(GetPreferencesRequest request, ServerCallContext context) => Task.FromResult(Preferences().Get());

    /// <inheritdoc />
    public override Task<Preferences> SetPreferences(Preferences request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Preferences().SetAsync(request, context.CancellationToken);
    }

    /// <inheritdoc />
    public override async Task<MoveFolderResponse> MoveFolder(MoveFolderRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return new MoveFolderResponse { Path = await Preferences().MoveFolderAsync(request.Path, context.CancellationToken).ConfigureAwait(false) };
    }

    /// <inheritdoc />
    public override async Task<ListAccountDevicesResponse> ListAccountDevices(ListAccountDevicesRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var response = new ListAccountDevicesResponse();
        response.Devices.AddRange(await Devices().ListAsync(context.CancellationToken).ConfigureAwait(false));
        return response;
    }

    /// <inheritdoc />
    public override async Task<RenameAccountDeviceResponse> RenameAccountDevice(RenameAccountDeviceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await Devices().RenameAsync(ShareId(request.DeviceId), request.Name, context.CancellationToken).ConfigureAwait(false);
        return new RenameAccountDeviceResponse();
    }

    /// <inheritdoc />
    public override async Task<RevokeAccountDeviceResponse> RevokeAccountDevice(RevokeAccountDeviceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await Devices().RevokeAsync(ShareId(request.DeviceId), context.CancellationToken).ConfigureAwait(false);
        return new RevokeAccountDeviceResponse();
    }

    private Engine.SyncEngine Engine() =>
        Control().Engine ?? throw new RpcException(new Status(StatusCode.Unavailable, "The agent is still starting. Try again in a moment."));

    private static List<Guid> Ids(IEnumerable<Google.Protobuf.ByteString> ids) => [.. ids.Select(ShareId)];

    /// <inheritdoc />
    public override async Task<ListVersionsResponse> ListVersions(ListVersionsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var response = new ListVersionsResponse();
        response.Versions.AddRange(await Engine().ListVersionsAsync(request.Path, context.CancellationToken).ConfigureAwait(false));
        return response;
    }

    /// <inheritdoc />
    public override async Task<RestoreVersionResponse> RestoreVersion(RestoreVersionRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return new RestoreVersionResponse { Path = await Engine().RestoreVersionAsync(request.Path, ShareId(request.VersionId), request.AsCopy, context.CancellationToken).ConfigureAwait(false) };
    }

    /// <inheritdoc />
    public override async Task<ListServerTrashResponse> ListServerTrash(ListServerTrashRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var response = new ListServerTrashResponse();
        response.Items.AddRange(await Engine().ListServerTrashAsync(context.CancellationToken).ConfigureAwait(false));
        return response;
    }

    /// <inheritdoc />
    public override async Task<RestoreFromServerTrashResponse> RestoreFromServerTrash(RestoreFromServerTrashRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await Engine().RestoreFromServerTrashAsync(Ids(request.NodeIds), context.CancellationToken).ConfigureAwait(false);
        return new RestoreFromServerTrashResponse();
    }

    /// <inheritdoc />
    public override async Task<PurgeFromServerTrashResponse> PurgeFromServerTrash(PurgeFromServerTrashRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await Engine().PurgeFromServerTrashAsync(Ids(request.NodeIds), context.CancellationToken).ConfigureAwait(false);
        return new PurgeFromServerTrashResponse();
    }

    private Session.SecurityActions Security() =>
        Control().Security ?? throw new RpcException(new Status(StatusCode.Unavailable, "The agent is still starting. Try again in a moment."));

    /// <inheritdoc />
    public override async Task<SecurityOverview> GetSecurity(GetSecurityRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return await Security().OverviewAsync(Control().Devices, context.CancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task<ChangePasswordResponse> ChangePassword(ChangePasswordRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await Security().ChangePasswordAsync(request.CurrentPassword, request.NewPassword, supervisor.Onboarding?.Kdf, context.CancellationToken).ConfigureAwait(false);
        return new ChangePasswordResponse();
    }

    /// <inheritdoc />
    public override async Task<DeleteAccountResponse> DeleteAccount(DeleteAccountRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var deletesAt = await Security().DeleteAccountAsync(request.CurrentPassword, request.Code, context.CancellationToken).ConfigureAwait(false);

        // The server has signed every device out; this one stops syncing and forgets the session. Its files stay.
        await Setup().SignOutAsync(context.CancellationToken).ConfigureAwait(false);
        return new DeleteAccountResponse { DeletesUnixSeconds = deletesAt.ToUnixTimeSeconds() };
    }

    /// <inheritdoc />
    public override async Task<ReplaceRecoveryKeyResponse> ReplaceRecoveryKey(ReplaceRecoveryKeyRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return new ReplaceRecoveryKeyResponse { RecoveryKey = await Security().ReplaceRecoveryKeyAsync(request.CurrentPassword, context.CancellationToken).ConfigureAwait(false) };
    }

    /// <inheritdoc />
    public override async Task<ListDeviceApprovalsResponse> ListDeviceApprovals(ListDeviceApprovalsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var response = new ListDeviceApprovalsResponse();
        response.Requests.AddRange(await Security().ApprovalsAsync(context.CancellationToken).ConfigureAwait(false));
        return response;
    }

    /// <inheritdoc />
    public override async Task<ApproveDeviceResponse> ApproveDevice(ApproveDeviceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await Security().ApproveAsync(request.RequestId, context.CancellationToken).ConfigureAwait(false);
        return new ApproveDeviceResponse();
    }

    /// <inheritdoc />
    public override async Task<DenyDeviceResponse> DenyDevice(DenyDeviceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await Security().DenyAsync(request.RequestId, context.CancellationToken).ConfigureAwait(false);
        return new DenyDeviceResponse();
    }

    /// <inheritdoc />
    public override Task<ListContactsResponse> ListContacts(ListContactsRequest request, ServerCallContext context)
    {
        var response = new ListContactsResponse();
        response.Contacts.AddRange(Security().Contacts());
        return Task.FromResult(response);
    }

    /// <inheritdoc />
    public override Task<MarkContactVerifiedResponse> MarkContactVerified(MarkContactVerifiedRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        Security().MarkVerified(ShareId(request.AccountId));
        return Task.FromResult(new MarkContactVerifiedResponse());
    }

    /// <inheritdoc />
    public override Task<RequestApprovalResponse> RequestApproval(RequestApprovalRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Setup().RequestApprovalAsync(request, context.CancellationToken);
    }

    /// <inheritdoc />
    public override Task<CancelApprovalResponse> CancelApproval(CancelApprovalRequest request, ServerCallContext context)
    {
        Setup().CancelApproval();
        return Task.FromResult(new CancelApprovalResponse());
    }
}

using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;
using Grpc.Core;

namespace DataSynx.Agent.Ipc;

/// <summary>The local API (<c>datasynx.agent.v1.AgentService</c>) over <see cref="AgentControl"/>.</summary>
public sealed class AgentGrpcService(AgentControl control) : AgentService.AgentServiceBase
{
    /// <inheritdoc />
    public override Task<AgentStatus> GetStatus(GetStatusRequest request, ServerCallContext context) => Task.FromResult(control.Status);

    /// <inheritdoc />
    public override async Task WatchStatus(WatchStatusRequest request, IServerStreamWriter<AgentStatus> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            await foreach (var status in control.WatchAsync(context.CancellationToken).ConfigureAwait(false))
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
        control.Pause();
        return Task.FromResult(new PauseResponse());
    }

    /// <inheritdoc />
    public override Task<ResumeResponse> Resume(ResumeRequest request, ServerCallContext context)
    {
        control.Resume();
        return Task.FromResult(new ResumeResponse());
    }

    /// <inheritdoc />
    public override Task<ListConflictsResponse> ListConflicts(ListConflictsRequest request, ServerCallContext context)
    {
        var response = new ListConflictsResponse();
        response.Conflicts.AddRange(control.Conflicts().Select(c => new Conflict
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
        control.DismissConflict(request.Id, request.Forget);
        return Task.FromResult(new DismissConflictResponse());
    }

    /// <inheritdoc />
    public override Task<ListUnsyncableResponse> ListUnsyncable(ListUnsyncableRequest request, ServerCallContext context)
    {
        var response = new ListUnsyncableResponse();
        response.Items.AddRange(control.Unsyncable);
        return Task.FromResult(response);
    }

    /// <inheritdoc />
    public override Task<GetSelectiveSyncResponse> GetSelectiveSync(GetSelectiveSyncRequest request, ServerCallContext context)
    {
        var response = new GetSelectiveSyncResponse();
        response.Excluded.AddRange(control.Excluded().Select(e => new ExcludedFolder { NodeId = ByteString.CopyFrom(e.Node.ToByteArray(bigEndian: true)), Path = e.Path }));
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
            control.SetExcluded(new Guid(request.NodeId.Span, bigEndian: true), request.Excluded);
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
        response.Items.AddRange(control.LocalTrash().Select(i => new TrashedItem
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
        return Task.FromResult(new RestoreLocalTrashResponse { Restored = control.RestoreLocalTrash(request.Id) });
    }

    /// <inheritdoc />
    public override Task<ConfirmMassDeleteResponse> ConfirmMassDelete(ConfirmMassDeleteRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!control.ConfirmMassDelete(request.Proceed))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "No mass delete is waiting for confirmation."));
        }

        return Task.FromResult(new ConfirmMassDeleteResponse());
    }

    /// <inheritdoc />
    public override Task<SetBandwidthLimitsResponse> SetBandwidthLimits(SetBandwidthLimitsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        control.SetBandwidthLimits(request.UploadBytesPerSecond, request.DownloadBytesPerSecond);
        return Task.FromResult(new SetBandwidthLimitsResponse());
    }
}

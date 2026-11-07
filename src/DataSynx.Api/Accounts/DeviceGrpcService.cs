using DataSynx.Protocol.Account.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;

namespace DataSynx.Api.Accounts;

/// <summary>gRPC <c>DeviceService</c> (F-3.6).</summary>
public sealed class DeviceGrpcService(DeviceManagement devices) : DeviceService.DeviceServiceBase
{
    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<ListDevicesResponse> ListDevices(ListDevicesRequest request, ServerCallContext context)
    {
        var list = await devices.ListAsync(AccessTokenAuthenticationHandler.Claims(context), context.CancellationToken).ConfigureAwait(false);
        var response = new ListDevicesResponse();
        response.Devices.AddRange(list.Select(d => new Device
        {
            DeviceId = Id(d.Id),
            EncName = ByteString.CopyFrom(d.EncName),
            Platform = (DevicePlatform)d.Platform,
            X25519Public = ByteString.CopyFrom(d.X25519Public),
            Ed25519Public = ByteString.CopyFrom(d.Ed25519Public),
            CreatedUnixSeconds = d.CreatedAt.ToUnixTimeSeconds(),
            LastSeenUnixSeconds = d.LastSeenAt?.ToUnixTimeSeconds() ?? 0,
            RevokedUnixSeconds = d.RevokedAt?.ToUnixTimeSeconds() ?? 0,
            Current = d.Current,
        }));
        return response;
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<RenameDeviceResponse> RenameDevice(RenameDeviceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        await Guard(() => devices.RenameAsync(AccessTokenAuthenticationHandler.Claims(context), request.DeviceId.ToByteArray(), request.EncName.ToByteArray(), context.CancellationToken)).ConfigureAwait(false);
        return new RenameDeviceResponse();
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<RevokeDeviceResponse> RevokeDevice(RevokeDeviceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        await Guard(() => devices.RevokeAsync(AccessTokenAuthenticationHandler.Claims(context), request.DeviceId.ToByteArray(), context.CancellationToken)).ConfigureAwait(false);
        return new RevokeDeviceResponse();
    }

    /// <inheritdoc />
    public override async Task<RequestDeviceApprovalResponse> RequestDeviceApproval(RequestDeviceApprovalRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var d = request.Device ?? throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid request: device is required."));
        ApprovalRequest r = null!;
        await Guard(async () => r = await devices.RequestApprovalAsync(
            request.Email,
            new DeviceInput(d.DeviceId.ToByteArray(), d.EncName.ToByteArray(), (int)d.Platform, d.X25519Public.ToByteArray(), d.Ed25519Public.ToByteArray(), d.ProofUnixSeconds, d.ProofSignature.ToByteArray()),
            context.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        return new RequestDeviceApprovalResponse { RequestId = Id(r.RequestId), PollToken = r.PollToken, ExpiresUnixSeconds = r.ExpiresAt.ToUnixTimeSeconds() };
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<ListPendingApprovalsResponse> ListPendingApprovals(ListPendingApprovalsRequest request, ServerCallContext context)
    {
        var list = await devices.ListPendingAsync(AccessTokenAuthenticationHandler.Claims(context), context.CancellationToken).ConfigureAwait(false);
        var response = new ListPendingApprovalsResponse();
        response.Requests.AddRange(list.Select(p => new Protocol.Account.V1.PendingApproval
        {
            RequestId = Id(p.RequestId),
            Platform = (DevicePlatform)p.Platform,
            X25519Public = ByteString.CopyFrom(p.X25519Public),
            Ed25519Public = ByteString.CopyFrom(p.Ed25519Public),
            CreatedUnixSeconds = p.CreatedAt.ToUnixTimeSeconds(),
            ExpiresUnixSeconds = p.ExpiresAt.ToUnixTimeSeconds(),
        }));
        return response;
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<ApproveDeviceResponse> ApproveDevice(ApproveDeviceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        await Guard(() => devices.ApproveAsync(AccessTokenAuthenticationHandler.Claims(context), request.RequestId.ToByteArray(), request.SealedAmk.ToByteArray(), request.EncName.ToByteArray(), context.CancellationToken)).ConfigureAwait(false);
        return new ApproveDeviceResponse();
    }

    /// <inheritdoc />
    [Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
    public override async Task<DenyDeviceResponse> DenyDevice(DenyDeviceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        await Guard(() => devices.DenyAsync(AccessTokenAuthenticationHandler.Claims(context), request.RequestId.ToByteArray(), context.CancellationToken)).ConfigureAwait(false);
        return new DenyDeviceResponse();
    }

    /// <inheritdoc />
    public override async Task<GetDeviceApprovalResponse> GetDeviceApproval(GetDeviceApprovalRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        ApprovalPoll poll = null!;
        await Guard(async () => poll = await devices.PollAsync(request.RequestId.ToByteArray(), request.PollToken, request.ProofUnixSeconds, request.ProofSignature.ToByteArray(), context.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        var response = new GetDeviceApprovalResponse { State = (Protocol.Account.V1.ApprovalState)(int)poll.State };
        if (poll.Login is { } login)
        {
            response.Login = AccountGrpcService.ToProto(login);
            response.SealedAmk = ByteString.CopyFrom(poll.SealedAmk);
        }

        return response;
    }

    private static async Task Guard(Func<Task> call)
    {
        try
        {
            await call().ConfigureAwait(false);
        }
        catch (DeviceRejectedException e)
        {
            throw new RpcException(new Status(
                e.Reason switch
                {
                    DeviceRejection.NotFound => StatusCode.NotFound,
                    DeviceRejection.WrongState => StatusCode.FailedPrecondition,
                    DeviceRejection.DeviceIdInUse => StatusCode.AlreadyExists,
                    _ => StatusCode.InvalidArgument,
                },
                e.Message));
        }
        catch (SignInRejectedException e)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, e.Message));
        }
    }

    private static ByteString Id(Guid id)
    {
        var b = new byte[16];
        _ = id.TryWriteBytes(b, bigEndian: true, out _);
        return ByteString.CopyFrom(b);
    }
}

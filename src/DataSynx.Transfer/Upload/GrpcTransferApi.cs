using DataSynx.Protocol.Transfer.V1;
using Grpc.Core;

namespace DataSynx.Transfer.Upload;

/// <summary>The transfer calls over gRPC, with the caller's credentials (an access token) on each call.</summary>
public sealed class GrpcTransferApi(TransferService.TransferServiceClient client, Func<Metadata> headers) : ITransferApi
{
    /// <inheritdoc />
    public async Task<BeginUploadResponse> BeginUploadAsync(BeginUploadRequest request, CancellationToken cancellationToken) =>
        await client.BeginUploadAsync(request, headers(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<PrepareUploadResponse> PrepareUploadAsync(PrepareUploadRequest request, CancellationToken cancellationToken) =>
        await client.PrepareUploadAsync(request, headers(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task ConfirmPackAsync(ConfirmPackRequest request, CancellationToken cancellationToken) =>
        await client.ConfirmPackAsync(request, headers(), cancellationToken: cancellationToken).ConfigureAwait(false);
}

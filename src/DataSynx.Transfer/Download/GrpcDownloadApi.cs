using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Transfer.V1;
using Grpc.Core;

namespace DataSynx.Transfer.Download;

/// <summary>The download calls over gRPC, with the caller's credentials (an access token) on each call.</summary>
public sealed class GrpcDownloadApi(NamespaceService.NamespaceServiceClient namespaces, TransferService.TransferServiceClient transfers, Func<Metadata> headers) : IDownloadApi
{
    /// <inheritdoc />
    public async Task<GetManifestResponse> GetManifestAsync(GetManifestRequest request, CancellationToken cancellationToken) =>
        await namespaces.GetManifestAsync(request, headers(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<GetManifestPageTicketsResponse> GetManifestPageTicketsAsync(GetManifestPageTicketsRequest request, CancellationToken cancellationToken) =>
        await transfers.GetManifestPageTicketsAsync(request, headers(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<GetDownloadTicketsResponse> GetDownloadTicketsAsync(GetDownloadTicketsRequest request, CancellationToken cancellationToken) =>
        await transfers.GetDownloadTicketsAsync(request, headers(), cancellationToken: cancellationToken).ConfigureAwait(false);
}

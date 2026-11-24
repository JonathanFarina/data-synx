using DataSynx.Protocol.Namespace.V1;
using Grpc.Core;

namespace DataSynx.Sync.Remote;

/// <summary>What sync needs from <c>NamespaceService</c>: the tree, its change feed and signals, manifests and commits.</summary>
public interface INamespaceApi
{
    /// <summary>A page of the snapshot.</summary>
    Task<GetSnapshotResponse> GetSnapshotAsync(GetSnapshotRequest request, CancellationToken cancellationToken);

    /// <summary>Changes after a cursor.</summary>
    Task<ListChangesResponse> ListChangesAsync(ListChangesRequest request, CancellationToken cancellationToken);

    /// <summary>A version's sealed root manifest (when it wasn't sent inline).</summary>
    Task<GetManifestResponse> GetManifestAsync(GetManifestRequest request, CancellationToken cancellationToken);

    /// <summary>Applies operations atomically.</summary>
    Task<CommitResponse> CommitAsync(CommitRequest request, CancellationToken cancellationToken);

    /// <summary>A signal each time a watched scope moves past the given cursor, until cancelled.</summary>
    IAsyncEnumerable<ChangeSignal> WatchChangesAsync(WatchChangesRequest request, CancellationToken cancellationToken);
}

/// <summary>What the app's history and trash screens need from <c>NamespaceService</c> (F-8.5).</summary>
public interface IHistoryApi
{
    /// <summary>A file's versions, newest first.</summary>
    Task<GetVersionsResponse> GetVersionsAsync(GetVersionsRequest request, CancellationToken cancellationToken);

    /// <summary>Deleted nodes still in trash.</summary>
    Task<ListTrashResponse> ListTrashAsync(ListTrashRequest request, CancellationToken cancellationToken);

    /// <summary>Removes nodes from trash for good.</summary>
    Task<PurgeFromTrashResponse> PurgeFromTrashAsync(PurgeFromTrashRequest request, CancellationToken cancellationToken);
}

/// <summary><see cref="INamespaceApi"/> over gRPC, with the session's bearer header from <paramref name="auth"/> on every call.</summary>
public sealed class GrpcNamespaceApi(NamespaceService.NamespaceServiceClient client, Func<Metadata> auth) : INamespaceApi, IHistoryApi
{
    /// <inheritdoc />
    public async Task<GetVersionsResponse> GetVersionsAsync(GetVersionsRequest request, CancellationToken cancellationToken) =>
        await client.GetVersionsAsync(request, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<ListTrashResponse> ListTrashAsync(ListTrashRequest request, CancellationToken cancellationToken) =>
        await client.ListTrashAsync(request, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<PurgeFromTrashResponse> PurgeFromTrashAsync(PurgeFromTrashRequest request, CancellationToken cancellationToken) =>
        await client.PurgeFromTrashAsync(request, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<GetSnapshotResponse> GetSnapshotAsync(GetSnapshotRequest request, CancellationToken cancellationToken) =>
        await client.GetSnapshotAsync(request, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<ListChangesResponse> ListChangesAsync(ListChangesRequest request, CancellationToken cancellationToken) =>
        await client.ListChangesAsync(request, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<GetManifestResponse> GetManifestAsync(GetManifestRequest request, CancellationToken cancellationToken) =>
        await client.GetManifestAsync(request, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<CommitResponse> CommitAsync(CommitRequest request, CancellationToken cancellationToken) =>
        await client.CommitAsync(request, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async IAsyncEnumerable<ChangeSignal> WatchChangesAsync(WatchChangesRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var call = client.WatchChanges(request, auth(), cancellationToken: cancellationToken);
        await foreach (var signal in call.ResponseStream.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return signal;
        }
    }
}

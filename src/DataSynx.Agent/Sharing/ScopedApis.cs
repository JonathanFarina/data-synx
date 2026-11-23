using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Transfer.V1;
using DataSynx.Sync.Remote;
using DataSynx.Transfer.Download;
using DataSynx.Transfer.Upload;
using Google.Protobuf;

namespace DataSynx.Agent.Sharing;

/// <summary>
/// The server's APIs as seen through one share (F-6.5): every request carries the share's scope, so an engine syncing a
/// mount reads and writes the owner's subtree without knowing it isn't its own tree.
/// </summary>
public sealed class ScopedNamespaceApi(INamespaceApi inner, Guid shareId) : INamespaceApi
{
    private readonly NamespaceScope _scope = new() { ShareId = ByteString.CopyFrom(shareId.ToByteArray(bigEndian: true)) };

    /// <inheritdoc />
    public Task<GetSnapshotResponse> GetSnapshotAsync(GetSnapshotRequest request, CancellationToken cancellationToken) =>
        inner.GetSnapshotAsync(With(request, r => r.Scope = _scope), cancellationToken);

    /// <inheritdoc />
    public Task<ListChangesResponse> ListChangesAsync(ListChangesRequest request, CancellationToken cancellationToken) =>
        inner.ListChangesAsync(With(request, r => r.Scope = _scope), cancellationToken);

    /// <inheritdoc />
    public Task<GetManifestResponse> GetManifestAsync(GetManifestRequest request, CancellationToken cancellationToken) =>
        inner.GetManifestAsync(With(request, r => r.Scope = _scope), cancellationToken);

    /// <inheritdoc />
    public Task<CommitResponse> CommitAsync(CommitRequest request, CancellationToken cancellationToken) =>
        inner.CommitAsync(With(request, r => r.Scope = _scope), cancellationToken);

    /// <inheritdoc />
    public IAsyncEnumerable<ChangeSignal> WatchChangesAsync(WatchChangesRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scoped = request.Clone();
        foreach (var w in scoped.Scopes)
        {
            w.Scope = _scope;
        }

        return inner.WatchChangesAsync(scoped, cancellationToken);
    }

    internal static T With<T>(T request, Action<T> set)
        where T : IMessage<T>
    {
        ArgumentNullException.ThrowIfNull(request);
        var copy = request.Clone();
        set(copy);
        return copy;
    }
}

/// <summary>Uploads through one share (an editor's, F-6.4/F-6.5).</summary>
public sealed class ScopedTransferApi(ITransferApi inner, Guid shareId) : ITransferApi
{
    private readonly NamespaceScope _scope = new() { ShareId = ByteString.CopyFrom(shareId.ToByteArray(bigEndian: true)) };

    /// <inheritdoc />
    public Task<BeginUploadResponse> BeginUploadAsync(BeginUploadRequest request, CancellationToken cancellationToken) =>
        inner.BeginUploadAsync(ScopedNamespaceApi.With(request, r => r.Scope = _scope), cancellationToken);

    /// <inheritdoc />
    public Task<PrepareUploadResponse> PrepareUploadAsync(PrepareUploadRequest request, CancellationToken cancellationToken) => inner.PrepareUploadAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task ConfirmPackAsync(ConfirmPackRequest request, CancellationToken cancellationToken) => inner.ConfirmPackAsync(request, cancellationToken);
}

/// <summary>Downloads through one share.</summary>
public sealed class ScopedDownloadApi(IDownloadApi inner, Guid shareId) : IDownloadApi
{
    private readonly NamespaceScope _scope = new() { ShareId = ByteString.CopyFrom(shareId.ToByteArray(bigEndian: true)) };

    /// <inheritdoc />
    public Task<GetManifestResponse> GetManifestAsync(GetManifestRequest request, CancellationToken cancellationToken) =>
        inner.GetManifestAsync(ScopedNamespaceApi.With(request, r => r.Scope = _scope), cancellationToken);

    /// <inheritdoc />
    public Task<GetManifestPageTicketsResponse> GetManifestPageTicketsAsync(GetManifestPageTicketsRequest request, CancellationToken cancellationToken) =>
        inner.GetManifestPageTicketsAsync(ScopedNamespaceApi.With(request, r => r.Scope = _scope), cancellationToken);

    /// <inheritdoc />
    public Task<GetDownloadTicketsResponse> GetDownloadTicketsAsync(GetDownloadTicketsRequest request, CancellationToken cancellationToken) =>
        inner.GetDownloadTicketsAsync(ScopedNamespaceApi.With(request, r => r.Scope = _scope), cancellationToken);
}

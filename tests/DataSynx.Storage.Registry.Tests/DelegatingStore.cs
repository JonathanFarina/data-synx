using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;

namespace DataSynx.Storage.Registry.Tests;

/// <summary>Passes every call to a real store; tests override what they need to observe or break.</summary>
internal class DelegatingStore(IBlobStore inner) : IBlobStore
{
    protected IBlobStore Inner => inner;

    public StoreId Id => inner.Id;

    public BlobStoreCapabilities Capabilities => inner.Capabilities;

    public virtual Task<TransferTicket> CreateUploadTicketAsync(BlobKey key, long length, BlobChecksum checksum, TimeSpan ttl, CancellationToken cancellationToken) => inner.CreateUploadTicketAsync(key, length, checksum, ttl, cancellationToken);

    public virtual Task<TransferTicket> CreateDownloadTicketAsync(BlobKey key, ByteRange? range, TimeSpan ttl, CancellationToken cancellationToken) => inner.CreateDownloadTicketAsync(key, range, ttl, cancellationToken);

    public virtual Task<BlobInfo?> HeadAsync(BlobKey key, CancellationToken cancellationToken) => inner.HeadAsync(key, cancellationToken);

    public virtual Task<Stream> OpenReadAsync(BlobKey key, ByteRange? range, CancellationToken cancellationToken) => inner.OpenReadAsync(key, range, cancellationToken);

    public virtual Task WriteAsync(BlobKey key, Stream content, long length, BlobChecksum checksum, CancellationToken cancellationToken) => inner.WriteAsync(key, content, length, checksum, cancellationToken);

    public virtual Task DeleteAsync(BlobKey key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);

    public virtual IAsyncEnumerable<BlobInfo> ListAsync(string prefix, CancellationToken cancellationToken) => inner.ListAsync(prefix, cancellationToken);
}

using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;

namespace DataSynx.Storage.Azure;

/// <summary>Settings for one Azure Blob store.</summary>
public sealed class AzureBlobStoreOptions
{
    /// <summary>Store ID (e.g. <c>azure-uks-primary</c>).</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>The account's blob endpoint, e.g. <c>https://acct.blob.core.windows.net</c> (or Azurite's <c>http://127.0.0.1:10000/devstoreaccount1</c>).</summary>
    public Uri? ServiceUrl { get; set; }

    /// <summary>Storage account name.</summary>
    public string AccountName { get; set; } = string.Empty;

    /// <summary>Storage account key (a secret: user secrets, environment or the store registry only). Signs SAS tickets.</summary>
    public string AccountKey { get; set; } = string.Empty;

    /// <summary>Container name.</summary>
    public string Container { get; set; } = string.Empty;

    /// <summary>Optional prefix for every key, e.g. <c>datasynx/</c>.</summary>
    public string KeyPrefix { get; set; } = string.Empty;

    /// <summary>Longest ticket lifetime (default 12 hours).</summary>
    public TimeSpan MaxTicketTtl { get; set; } = TimeSpan.FromHours(12);

    /// <summary>Page size for listings (default 1000; Azure's maximum is 5000).</summary>
    public int ListPageSize { get; set; } = 1000;

    /// <summary>Block size for server-side writes (default 8 MiB).</summary>
    public int BlockBytes { get; set; } = 8 * 1024 * 1024;
}

/// <summary>
/// <see cref="IBlobStore"/> for Azure Blob Storage. Tickets are service SAS URLs, so clients talk to
/// Azure directly; upload tickets carry <c>Content-MD5</c>, which Azure verifies against the body.
/// Server-side writes stage blocks (each MD5-verified by Azure) and commit the block list only after
/// the whole object's length and checksums match, so a rejected write leaves nothing visible.
/// </summary>
public sealed class AzureBlobStore : IBlobStore
{
    /// <summary>Largest single Put Blob (what an upload ticket can create).</summary>
    public const long MaxPutBlobBytes = 5000L * 1024 * 1024;

    private readonly BlobContainerClient _container;
    private readonly string _prefix;
    private readonly int _pageSize;
    private readonly int _blockBytes;
    private readonly SasProtocol _protocol;

    /// <summary>Creates the store.</summary>
    /// <exception cref="ArgumentException">Invalid options.</exception>
    public AzureBlobStore(AzureBlobStoreOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Id = new StoreId(options.Id);
        if (options.ServiceUrl is not { IsAbsoluteUri: true } url || url.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("ServiceUrl must be an absolute http(s) URL.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.AccountName) || string.IsNullOrWhiteSpace(options.AccountKey) || string.IsNullOrWhiteSpace(options.Container))
        {
            throw new ArgumentException("AccountName, AccountKey and Container are required.", nameof(options));
        }

        if (options.KeyPrefix.Length > 0 && !BlobKey.IsValidPrefix(options.KeyPrefix))
        {
            throw new ArgumentException("KeyPrefix must use blob-key characters.", nameof(options));
        }

        if (options.MaxTicketTtl <= TimeSpan.Zero)
        {
            throw new ArgumentException("MaxTicketTtl must be positive.", nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(options.ListPageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.ListPageSize, 5000);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BlockBytes, 64 * 1024);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.BlockBytes, 100 * 1024 * 1024);

        StorageSharedKeyCredential credential;
        try
        {
            credential = new StorageSharedKeyCredential(options.AccountName, options.AccountKey);
        }
        catch (FormatException e)
        {
            throw new ArgumentException("AccountKey must be base64.", nameof(options), e);
        }

        _container = new BlobServiceClient(url, credential).GetBlobContainerClient(options.Container);
        _prefix = options.KeyPrefix;
        _pageSize = options.ListPageSize;
        _blockBytes = options.BlockBytes;
        _protocol = url.Scheme == "https" ? SasProtocol.Https : SasProtocol.HttpsAndHttp;
        Time = timeProvider ?? TimeProvider.System;
        Capabilities = new BlobStoreCapabilities(MaxPutBlobBytes, options.MaxTicketTtl);
    }

    /// <inheritdoc />
    public StoreId Id { get; }

    /// <inheritdoc />
    public BlobStoreCapabilities Capabilities { get; }

    private TimeProvider Time { get; }

    /// <inheritdoc />
    public Task<TransferTicket> CreateUploadTicketAsync(BlobKey key, long length, BlobChecksum checksum, TimeSpan ttl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checksum);
        checksum.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Capabilities.MaxSingleUploadBytes);
        var expires = Expiry(ttl);
        var url = Sas(key, BlobSasPermissions.Create | BlobSasPermissions.Write, expires);
        return Task.FromResult(new TransferTicket("PUT", url, new Dictionary<string, string>
        {
            ["x-ms-blob-type"] = "BlockBlob",
            ["Content-MD5"] = checksum.Md5Base64,
        }, expires));
    }

    /// <inheritdoc />
    public Task<TransferTicket> CreateDownloadTicketAsync(BlobKey key, ByteRange? range, TimeSpan ttl, CancellationToken cancellationToken)
    {
        var expires = Expiry(ttl);
        var url = Sas(key, BlobSasPermissions.Read, expires);
        var headers = new Dictionary<string, string>();
        if (range is { } r)
        {
            headers["Range"] = r.ToHttpHeaderValue();
        }

        return Task.FromResult(new TransferTicket("GET", url, headers, expires));
    }

    /// <inheritdoc />
    public async Task<BlobInfo?> HeadAsync(BlobKey key, CancellationToken cancellationToken)
    {
        try
        {
            var p = await Blob(key).GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            return new BlobInfo(key, p.Value.ContentLength);
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            return null;
        }
        catch (RequestFailedException e)
        {
            throw Wrap(e, key);
        }
    }

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(BlobKey key, ByteRange? range, CancellationToken cancellationToken)
    {
        var options = new BlobDownloadOptions();
        if (range is { } r)
        {
            options.Range = new HttpRange(r.Offset, r.Length);
        }

        BlobDownloadStreamingResult result;
        try
        {
            result = (await Blob(key).DownloadStreamingAsync(options, cancellationToken).ConfigureAwait(false)).Value;
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            throw new BlobNotFoundException(key);
        }
        catch (RequestFailedException e) when (e.Status == 416)
        {
            throw new BlobRangeException($"Range {range} is outside '{key}'.");
        }
        catch (RequestFailedException e)
        {
            throw Wrap(e, key);
        }

        if (range is { } rr && result.Details.ContentLength != rr.Length)
        {
            result.Dispose();
            throw new BlobRangeException($"Range {rr} is outside '{key}'.");
        }

        return new OwningStream(result.Content, result);
    }

    /// <inheritdoc />
    public async Task WriteAsync(BlobKey key, Stream content, long length, BlobChecksum checksum, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(checksum);
        checksum.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Capabilities.MaxSingleUploadBytes);

        var blob = _container.GetBlockBlobClient(_prefix + key.Value);
        var writeId = Guid.NewGuid().ToString("N");
        var blockIds = new List<string>();
        var buffer = ArrayPool<byte>.Shared.Rent(_blockBytes);
        try
        {
            using var hasher = new BlobChecksumHasher();
            long total = 0;
            while (true)
            {
                var filled = await FillAsync(content, buffer.AsMemory(0, _blockBytes), cancellationToken).ConfigureAwait(false);
                if (filled == 0)
                {
                    break;
                }

                total += filled;
                if (total > length)
                {
                    throw new BlobIntegrityException($"Source for '{key}' is longer than {length} bytes.");
                }

                hasher.Append(buffer.AsSpan(0, filled));
                var blockId = Convert.ToBase64String(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{writeId}-{blockIds.Count:D6}")));
                var blockMd5 = BlobChecksum.Compute(buffer.AsSpan(0, filled)).Md5;
                await blob.StageBlockAsync(
                    blockId,
                    new MemoryStream(buffer, 0, filled, writable: false),
                    new BlockBlobStageBlockOptions { TransferValidation = new UploadTransferValidationOptions { ChecksumAlgorithm = StorageChecksumAlgorithm.MD5, PrecalculatedChecksum = blockMd5 } },
                    cancellationToken).ConfigureAwait(false);
                blockIds.Add(blockId);
                if (filled < _blockBytes)
                {
                    break;
                }
            }

            if (total != length)
            {
                throw new BlobIntegrityException($"Expected {length} bytes for '{key}', got {total}.");
            }

            if (!hasher.Finish().Matches(checksum))
            {
                throw new BlobIntegrityException($"Checksum mismatch for '{key}'.");
            }

            // Only now does the object become visible (atomically, as a whole).
            await blob.CommitBlockListAsync(
                blockIds,
                new CommitBlockListOptions { HttpHeaders = new BlobHttpHeaders { ContentHash = checksum.Md5, ContentType = "application/octet-stream" } },
                cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException e) when (e.Status == 400 && e.ErrorCode is "Md5Mismatch" or "Crc64Mismatch" or "InvalidMd5")
        {
            throw new BlobIntegrityException($"Block checksum rejected for '{key}'.", e);
        }
        catch (RequestFailedException e)
        {
            throw Wrap(e, key);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(BlobKey key, CancellationToken cancellationToken)
    {
        try
        {
            await Blob(key).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException e)
        {
            throw Wrap(e, key);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<BlobInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!BlobKey.IsValidPrefix(prefix))
        {
            throw new ArgumentException("Invalid prefix.", nameof(prefix));
        }

        string? last = null;
        var pages = _container.GetBlobsAsync(new GetBlobsOptions { Prefix = _prefix + prefix }, cancellationToken).AsPages(pageSizeHint: _pageSize);
        await using var e = pages.GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            try
            {
                if (!await e.MoveNextAsync().ConfigureAwait(false))
                {
                    yield break;
                }
            }
            catch (RequestFailedException ex)
            {
                throw Wrap(ex, null);
            }

            foreach (var item in e.Current.Values)
            {
                var key = item.Name[_prefix.Length..];
                if (!BlobKey.IsValid(key) || (last is not null && string.CompareOrdinal(key, last) <= 0))
                {
                    continue;
                }

                last = key;
                yield return new BlobInfo(new BlobKey(key), item.Properties.ContentLength ?? 0);
            }
        }
    }

    private static async Task<int> FillAsync(Stream s, Memory<byte> buffer, CancellationToken ct)
    {
        var filled = 0;
        while (filled < buffer.Length)
        {
            var n = await s.ReadAsync(buffer[filled..], ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            filled += n;
        }

        return filled;
    }

    private static BlobStoreException Wrap(RequestFailedException e, BlobKey? key) =>
        new($"Azure request{(key is { } k ? $" for '{k}'" : string.Empty)} failed: {e.Status} {e.ErrorCode}.", e);

    private BlobClient Blob(BlobKey key) => _container.GetBlobClient(_prefix + key.Value);

    private Uri Sas(BlobKey key, BlobSasPermissions permissions, DateTimeOffset expires)
    {
        var blob = Blob(key);
        var builder = new BlobSasBuilder(permissions, expires)
        {
            BlobContainerName = _container.Name,
            BlobName = blob.Name,
            Resource = "b",
            Protocol = _protocol,
        };
        return blob.GenerateSasUri(builder);
    }

    private DateTimeOffset Expiry(TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero || ttl > Capabilities.MaxTicketTtl)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "Ticket lifetime must be positive and within the store's maximum.");
        }

        return Time.GetUtcNow() + ttl;
    }

    /// <summary>A response stream that disposes its response.</summary>
    private sealed class OwningStream(Stream inner, IDisposable owner) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                owner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

using System.Net;
using System.Runtime.CompilerServices;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;
using ByteRange = DataSynx.Core.Transfer.ByteRange;

namespace DataSynx.Storage.S3;

/// <summary>Settings for one S3 or S3-compatible store.</summary>
public sealed class S3StoreOptions
{
    /// <summary>Store ID (e.g. <c>aws-euw2-primary</c>).</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Bucket name.</summary>
    public string Bucket { get; set; } = string.Empty;

    /// <summary>AWS region (e.g. <c>eu-west-2</c>). For S3-compatible stores, the region they expect in signatures.</summary>
    public string Region { get; set; } = "us-east-1";

    /// <summary>Endpoint for S3-compatible stores (e.g. <c>http://seaweedfs:8333</c>). Null means AWS.</summary>
    public Uri? ServiceUrl { get; set; }

    /// <summary>Path-style addressing (<c>host/bucket/key</c>). Default: on for custom endpoints, off for AWS.</summary>
    public bool? ForcePathStyle { get; set; }

    /// <summary>Optional prefix for every key (lets several stores share a bucket), e.g. <c>datasynx/</c>.</summary>
    public string KeyPrefix { get; set; } = string.Empty;

    /// <summary>Access key ID. Leave null to use the host's credential chain (IAM role, workload identity).</summary>
    public string? AccessKeyId { get; set; }

    /// <summary>Secret access key (a secret: user secrets, environment or the store registry only).</summary>
    public string? SecretAccessKey { get; set; }

    /// <summary>
    /// Also sign and send <c>x-amz-checksum-sha256</c> on uploads (MD5 is always used). Default: on for AWS,
    /// off for S3-compatible stores unless their support is confirmed (the F-2.7 probe discovers it).
    /// </summary>
    public bool? UseSha256Checksum { get; set; }

    /// <summary>Longest ticket lifetime (default 12 hours; SigV4 allows at most 7 days).</summary>
    public TimeSpan MaxTicketTtl { get; set; } = TimeSpan.FromHours(12);

    /// <summary>Page size for listings (default 1000, the S3 maximum).</summary>
    public int ListPageSize { get; set; } = 1000;
}

/// <summary>
/// <see cref="IBlobStore"/> for AWS S3 and S3-compatible stores (SeaweedFS, Ceph RGW, Garage, R2, B2…).
/// Tickets are SigV4 pre-signed URLs, so clients talk to the store directly. <c>Content-MD5</c> is signed into
/// every upload ticket, so the store itself rejects a body that differs in content or length.
/// </summary>
public sealed class S3BlobStore : IBlobStore, IDisposable
{
    /// <summary>SigV4's limit on pre-signed URL lifetime.</summary>
    public static readonly TimeSpan SigV4MaxTtl = TimeSpan.FromDays(7);

    private readonly AmazonS3Client _s3;
    private readonly string _bucket;
    private readonly string _prefix;
    private readonly bool _sha256;
    private readonly int _pageSize;
    private readonly Protocol _protocol;

    /// <summary>Creates the store.</summary>
    /// <exception cref="ArgumentException">Invalid options.</exception>
    public S3BlobStore(S3StoreOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Id = new StoreId(options.Id);
        if (string.IsNullOrWhiteSpace(options.Bucket))
        {
            throw new ArgumentException("Bucket is required.", nameof(options));
        }

        if (options.KeyPrefix.Length > 0 && !BlobKey.IsValidPrefix(options.KeyPrefix))
        {
            throw new ArgumentException("KeyPrefix must use blob-key characters.", nameof(options));
        }

        if (options.ServiceUrl is { } u && (!u.IsAbsoluteUri || u.Scheme is not ("http" or "https")))
        {
            throw new ArgumentException("ServiceUrl must be an absolute http(s) URL.", nameof(options));
        }

        if ((options.AccessKeyId is null) != (options.SecretAccessKey is null))
        {
            throw new ArgumentException("Give both AccessKeyId and SecretAccessKey, or neither (credential chain).", nameof(options));
        }

        if (options.MaxTicketTtl <= TimeSpan.Zero || options.MaxTicketTtl > SigV4MaxTtl)
        {
            throw new ArgumentException("MaxTicketTtl must be positive and at most 7 days (SigV4).", nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(options.ListPageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.ListPageSize, 1000);

        var custom = options.ServiceUrl is not null;
        var config = new AmazonS3Config
        {
            ForcePathStyle = options.ForcePathStyle ?? custom,

            // Many S3-compatible stores don't support the SDK's default trailing CRC checksums (aws-chunked).
            // Integrity comes from Content-MD5 (and optionally SHA-256), which every store verifies.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        if (custom)
        {
            config.ServiceURL = options.ServiceUrl!.AbsoluteUri;
            config.AuthenticationRegion = options.Region;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region);
        }

        _s3 = options.AccessKeyId is not null
            ? new AmazonS3Client(new BasicAWSCredentials(options.AccessKeyId, options.SecretAccessKey), config)
            : new AmazonS3Client(config);
        _bucket = options.Bucket;
        _prefix = options.KeyPrefix;
        _sha256 = options.UseSha256Checksum ?? !custom;
        _pageSize = options.ListPageSize;
        _protocol = options.ServiceUrl?.Scheme == "http" ? Protocol.HTTP : Protocol.HTTPS;
        Time = timeProvider ?? TimeProvider.System;
        Capabilities = new BlobStoreCapabilities(5L * 1024 * 1024 * 1024, options.MaxTicketTtl);
    }

    /// <inheritdoc />
    public StoreId Id { get; }

    /// <inheritdoc />
    public BlobStoreCapabilities Capabilities { get; }

    private TimeProvider Time { get; }

    /// <inheritdoc />
    public async Task<TransferTicket> CreateUploadTicketAsync(BlobKey key, long length, BlobChecksum checksum, TimeSpan ttl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checksum);
        checksum.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Capabilities.MaxSingleUploadBytes);
        var expires = Expiry(ttl);
        var request = new GetPreSignedUrlRequest
        {
            BucketName = _bucket,
            Key = _prefix + key.Value,
            Verb = HttpVerb.PUT,
            Expires = expires.UtcDateTime,
            Protocol = _protocol,
        };
        request.Headers.ContentMD5 = checksum.Md5Base64;
        var headers = new Dictionary<string, string> { ["Content-MD5"] = checksum.Md5Base64 };
        if (_sha256)
        {
            request.Headers["x-amz-checksum-sha256"] = checksum.Sha256Base64;
            headers["x-amz-checksum-sha256"] = checksum.Sha256Base64;
        }

        var url = await Call(() => _s3.GetPreSignedURLAsync(request), key).ConfigureAwait(false);
        return new TransferTicket("PUT", new Uri(url), headers, expires);
    }

    /// <inheritdoc />
    public async Task<TransferTicket> CreateDownloadTicketAsync(BlobKey key, ByteRange? range, TimeSpan ttl, CancellationToken cancellationToken)
    {
        var expires = Expiry(ttl);
        var request = new GetPreSignedUrlRequest
        {
            BucketName = _bucket,
            Key = _prefix + key.Value,
            Verb = HttpVerb.GET,
            Expires = expires.UtcDateTime,
            Protocol = _protocol,
        };
        var url = await Call(() => _s3.GetPreSignedURLAsync(request), key).ConfigureAwait(false);
        var headers = new Dictionary<string, string>();
        if (range is { } r)
        {
            // Not signed: the executor checks Content-Range, and the holder may read the whole object anyway.
            headers["Range"] = r.ToHttpHeaderValue();
        }

        return new TransferTicket("GET", new Uri(url), headers, expires);
    }

    /// <inheritdoc />
    public async Task<BlobInfo?> HeadAsync(BlobKey key, CancellationToken cancellationToken)
    {
        try
        {
            var m = await _s3.GetObjectMetadataAsync(_bucket, _prefix + key.Value, cancellationToken).ConfigureAwait(false);
            return new BlobInfo(key, m.ContentLength);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (AmazonServiceException e)
        {
            throw Wrap(e, key);
        }
    }

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(BlobKey key, ByteRange? range, CancellationToken cancellationToken)
    {
        var request = new GetObjectRequest { BucketName = _bucket, Key = _prefix + key.Value };
        if (range is { } r)
        {
            request.ByteRange = new Amazon.S3.Model.ByteRange(r.Offset, r.Last);
        }

        GetObjectResponse response;
        try
        {
            response = await _s3.GetObjectAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BlobNotFoundException(key);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            throw new BlobRangeException($"Range {range} is outside '{key}'.");
        }
        catch (AmazonServiceException e)
        {
            throw Wrap(e, key);
        }

        // S3 answers a range that straddles the end with the bytes it has; the contract says exact or nothing.
        if (range is { } rr && response.ContentLength != rr.Length)
        {
            response.Dispose();
            throw new BlobRangeException($"Range {rr} is outside '{key}'.");
        }

        return new OwningStream(response.ResponseStream, response);
    }

    /// <inheritdoc />
    public async Task WriteAsync(BlobKey key, Stream content, long length, BlobChecksum checksum, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(checksum);
        checksum.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Capabilities.MaxSingleUploadBytes);
        var body = new ExactLengthStream(content, length);
        var request = new PutObjectRequest
        {
            BucketName = _bucket,
            Key = _prefix + key.Value,
            InputStream = body,
            AutoCloseStream = false,
            AutoResetStreamPosition = false,
            MD5Digest = checksum.Md5Base64,
            UseChunkEncoding = false,
            DisablePayloadSigning = _protocol == Protocol.HTTPS,
        };
        request.Headers.ContentLength = length;
        if (_sha256)
        {
            request.ChecksumSHA256 = checksum.Sha256Base64;
        }

        try
        {
            await _s3.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (ExactLengthStream.LengthMismatchException e)
        {
            throw new BlobIntegrityException($"Source for '{key}' was not exactly {length} bytes.", e);
        }
        catch (Exception e) when (e.InnerException is ExactLengthStream.LengthMismatchException inner)
        {
            throw new BlobIntegrityException($"Source for '{key}' was not exactly {length} bytes.", inner);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.BadRequest && e.ErrorCode is "BadDigest" or "InvalidDigest" or "XAmzContentChecksumMismatch" or "IncompleteBody")
        {
            throw new BlobIntegrityException($"Checksum or length mismatch for '{key}'.", e);
        }
        catch (AmazonServiceException e)
        {
            throw Wrap(e, key);
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(BlobKey key, CancellationToken cancellationToken)
    {
        try
        {
            await _s3.DeleteObjectAsync(_bucket, _prefix + key.Value, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Already absent.
        }
        catch (AmazonServiceException e)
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

        var request = new ListObjectsV2Request { BucketName = _bucket, Prefix = _prefix + prefix, MaxKeys = _pageSize };
        string? last = null;
        while (true)
        {
            ListObjectsV2Response page;
            try
            {
                page = await _s3.ListObjectsV2Async(request, cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonServiceException e)
            {
                throw Wrap(e, null);
            }

            foreach (var o in page.S3Objects ?? [])
            {
                var key = o.Key[_prefix.Length..];

                // Defensive: only well-formed DataSynx keys, strictly increasing (a misbehaving store can't
                // make us yield duplicates or go backwards).
                if (!BlobKey.IsValid(key) || (last is not null && string.CompareOrdinal(key, last) <= 0))
                {
                    continue;
                }

                last = key;
                yield return new BlobInfo(new BlobKey(key), o.Size ?? 0);
            }

            if (page.IsTruncated != true || string.IsNullOrEmpty(page.NextContinuationToken))
            {
                yield break;
            }

            request.ContinuationToken = page.NextContinuationToken;
        }
    }

    /// <inheritdoc />
    public void Dispose() => _s3.Dispose();

    private static BlobStoreException Wrap(AmazonServiceException e, BlobKey? key) =>
        new($"S3 request{(key is { } k ? $" for '{k}'" : string.Empty)} failed: {(int)e.StatusCode} {e.ErrorCode}.", e);

    private static async Task<T> Call<T>(Func<Task<T>> call, BlobKey key)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (AmazonServiceException e)
        {
            throw Wrap(e, key);
        }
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

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Storage.V1;
using GcsObject = Google.Apis.Storage.v1.Data.Object;

namespace DataSynx.Storage.Gcs;

/// <summary>Settings for one Google Cloud Storage store.</summary>
public sealed class GcsBlobStoreOptions
{
    /// <summary>Store ID (e.g. <c>gcp-euw2-primary</c>).</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Bucket name.</summary>
    public string Bucket { get; set; } = string.Empty;

    /// <summary>
    /// Service-account key JSON (a secret: user secrets, environment or the store registry only). It signs
    /// V4 ticket URLs and authenticates server-side calls.
    /// </summary>
    public string ServiceAccountJson { get; set; } = string.Empty;

    /// <summary>Custom endpoint (an emulator such as fake-gcs-server), e.g. <c>http://127.0.0.1:4443</c>. Null means Google.</summary>
    public Uri? Endpoint { get; set; }

    /// <summary>
    /// Emulator only (requires <see cref="Endpoint"/>): make server-side calls without OAuth. The service
    /// account still signs tickets.
    /// </summary>
    public bool UnauthenticatedServerAccess { get; set; }

    /// <summary>Optional prefix for every key, e.g. <c>datasynx/</c>.</summary>
    public string KeyPrefix { get; set; } = string.Empty;

    /// <summary>Longest ticket lifetime (default 12 hours; V4 signing allows at most 7 days).</summary>
    public TimeSpan MaxTicketTtl { get; set; } = TimeSpan.FromHours(12);

    /// <summary>Page size for listings (default 1000).</summary>
    public int ListPageSize { get; set; } = 1000;
}

/// <summary>
/// <see cref="IBlobStore"/> for Google Cloud Storage. Tickets are V4 signed URLs (XML API), so clients talk
/// to GCS directly; upload tickets sign <c>Content-MD5</c> into the URL, and GCS rejects a body that doesn't
/// match. Server-side writes declare the MD5 to GCS and verify length and SHA-256 + MD5 before the final
/// bytes are sent, so a rejected write is never finalised.
/// </summary>
public sealed class GcsBlobStore : IBlobStore, IDisposable
{
    /// <summary>V4 signing's limit on URL lifetime.</summary>
    public static readonly TimeSpan V4MaxTtl = TimeSpan.FromDays(7);

    private readonly StorageClient _client;
    private readonly UrlSigner _signer;
    private readonly UrlSigner.Options _signOptions;
    private readonly string _bucket;
    private readonly string _prefix;
    private readonly int _pageSize;
    private readonly Uri _mediaBase;

    /// <summary>Creates the store.</summary>
    /// <exception cref="ArgumentException">Invalid options.</exception>
    public GcsBlobStore(GcsBlobStoreOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Id = new StoreId(options.Id);
        if (string.IsNullOrWhiteSpace(options.Bucket) || string.IsNullOrWhiteSpace(options.ServiceAccountJson))
        {
            throw new ArgumentException("Bucket and ServiceAccountJson are required.", nameof(options));
        }

        if (options.Endpoint is { } e && (!e.IsAbsoluteUri || e.Scheme is not ("http" or "https")))
        {
            throw new ArgumentException("Endpoint must be an absolute http(s) URL.", nameof(options));
        }

        if (options.UnauthenticatedServerAccess && options.Endpoint is null)
        {
            throw new ArgumentException("UnauthenticatedServerAccess is for emulators only (set Endpoint).", nameof(options));
        }

        if (options.KeyPrefix.Length > 0 && !BlobKey.IsValidPrefix(options.KeyPrefix))
        {
            throw new ArgumentException("KeyPrefix must use blob-key characters.", nameof(options));
        }

        if (options.MaxTicketTtl <= TimeSpan.Zero || options.MaxTicketTtl > V4MaxTtl)
        {
            throw new ArgumentException("MaxTicketTtl must be positive and at most 7 days (V4 signing).", nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(options.ListPageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.ListPageSize, 5000);

        ServiceAccountCredential account;
        try
        {
            account = CredentialFactory.FromJson<ServiceAccountCredential>(options.ServiceAccountJson);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or Newtonsoft.Json.JsonException)
        {
            throw new ArgumentException("ServiceAccountJson is not a valid service-account key.", nameof(options), ex);
        }

        _signer = UrlSigner.FromCredential(account);
        _signOptions = UrlSigner.Options.FromDuration(TimeSpan.FromMinutes(1)).WithSigningVersion(SigningVersion.V4);
        var builder = new StorageClientBuilder();
        if (options.Endpoint is { } endpoint)
        {
            var root = endpoint.GetLeftPart(UriPartial.Authority);
            builder.BaseUri = root + "/storage/v1/";
            _signOptions = _signOptions.WithScheme(endpoint.Scheme).WithHost(endpoint.Host).WithPort(endpoint.Port).WithUrlStyle(UrlSigner.UrlStyle.PathStyle);
        }

        if (options.UnauthenticatedServerAccess)
        {
            builder.UnauthenticatedAccess = true;
        }
        else
        {
            builder.Credential = account.ToGoogleCredential().CreateScoped("https://www.googleapis.com/auth/devstorage.read_write");
        }

        _client = builder.Build();
        _mediaBase = new Uri(_client.Service.BaseUri);
        _bucket = options.Bucket;
        _prefix = options.KeyPrefix;
        _pageSize = options.ListPageSize;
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
        var template = UrlSigner.RequestTemplate.FromBucket(_bucket).WithObjectName(_prefix + key.Value).WithHttpMethod(HttpMethod.Put)
            .WithContentHeaders([new KeyValuePair<string, IEnumerable<string>>("Content-MD5", [checksum.Md5Base64])]);
        var url = await _signer.SignAsync(template, _signOptions.WithExpiration(expires), cancellationToken).ConfigureAwait(false);
        return new TransferTicket("PUT", new Uri(url), new Dictionary<string, string> { ["Content-MD5"] = checksum.Md5Base64 }, expires);
    }

    /// <inheritdoc />
    public async Task<TransferTicket> CreateDownloadTicketAsync(BlobKey key, ByteRange? range, TimeSpan ttl, CancellationToken cancellationToken)
    {
        var expires = Expiry(ttl);
        var template = UrlSigner.RequestTemplate.FromBucket(_bucket).WithObjectName(_prefix + key.Value).WithHttpMethod(HttpMethod.Get);
        var url = await _signer.SignAsync(template, _signOptions.WithExpiration(expires), cancellationToken).ConfigureAwait(false);
        var headers = new Dictionary<string, string>();
        if (range is { } r)
        {
            headers["Range"] = r.ToHttpHeaderValue();
        }

        return new TransferTicket("GET", new Uri(url), headers, expires);
    }

    /// <inheritdoc />
    public async Task<BlobInfo?> HeadAsync(BlobKey key, CancellationToken cancellationToken)
    {
        try
        {
            var o = await _client.GetObjectAsync(_bucket, _prefix + key.Value, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new BlobInfo(key, (long)(o.Size ?? 0));
        }
        catch (GoogleApiException e) when (e.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (GoogleApiException e)
        {
            throw Wrap(e, key);
        }
    }

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(BlobKey key, ByteRange? range, CancellationToken cancellationToken)
    {
        // Stream through the authenticated JSON media endpoint (the SDK's download API only writes to a destination).
        var url = new Uri(_mediaBase, string.Create(CultureInfo.InvariantCulture, $"b/{Uri.EscapeDataString(_bucket)}/o/{Uri.EscapeDataString(_prefix + key.Value)}?alt=media"));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (range is { } r)
        {
            request.Headers.Range = new RangeHeaderValue(r.Offset, r.Last);
        }

        var response = await _client.Service.HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        try
        {
            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound:
                    throw new BlobNotFoundException(key);
                case HttpStatusCode.RequestedRangeNotSatisfiable:
                    throw new BlobRangeException($"Range {range} is outside '{key}'.");
                case HttpStatusCode.OK when range is null:
                    break;
                case HttpStatusCode.PartialContent when range is { } rr && response.Content.Headers.ContentLength == rr.Length:
                    break;
                case HttpStatusCode.OK or HttpStatusCode.PartialContent when range is { } rr2:
                    // A whole-object 200 is only right if the range was the whole object; a short 206 straddled the end.
                    if (response.StatusCode == HttpStatusCode.OK && rr2.Offset == 0 && response.Content.Headers.ContentLength == rr2.Length)
                    {
                        break;
                    }

                    throw new BlobRangeException($"Range {rr2} is outside '{key}'.");
                default:
                    throw new BlobStoreException($"GCS read of '{key}' failed: {(int)response.StatusCode}.");
            }

            var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new OwningStream(body, response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task WriteAsync(BlobKey key, Stream content, long length, BlobChecksum checksum, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(checksum);
        checksum.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Capabilities.MaxSingleUploadBytes);
        using var body = new VerifyingReadStream(content, length, checksum);
        var obj = new GcsObject
        {
            Bucket = _bucket,
            Name = _prefix + key.Value,
            ContentType = "application/octet-stream",
            Md5Hash = checksum.Md5Base64, // GCS verifies a declared MD5 before finalising the upload
        };
        try
        {
            await _client.UploadObjectAsync(obj, body, new UploadObjectOptions { UploadValidationMode = UploadValidationMode.None }, cancellationToken).ConfigureAwait(false);
        }
        catch (BlobIntegrityException)
        {
            throw;
        }
        catch (Exception e) when (e.InnerException is BlobIntegrityException inner)
        {
            throw new BlobIntegrityException($"'{key}': {inner.Message}", inner);
        }
        catch (GoogleApiException e) when (e.HttpStatusCode == HttpStatusCode.BadRequest)
        {
            throw new BlobIntegrityException($"GCS rejected '{key}' (checksum or length).", e);
        }
        catch (GoogleApiException e)
        {
            throw Wrap(e, key);
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(BlobKey key, CancellationToken cancellationToken)
    {
        try
        {
            await _client.DeleteObjectAsync(_bucket, _prefix + key.Value, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleApiException e) when (e.HttpStatusCode == HttpStatusCode.NotFound)
        {
            // Already absent.
        }
        catch (GoogleApiException e)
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
        var pages = _client.ListObjectsAsync(_bucket, _prefix + prefix, new ListObjectsOptions { PageSize = _pageSize }).AsRawResponses();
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
            catch (GoogleApiException ex)
            {
                throw Wrap(ex, null);
            }

            foreach (var o in e.Current.Items ?? [])
            {
                var key = o.Name[_prefix.Length..];
                if (!BlobKey.IsValid(key) || (last is not null && string.CompareOrdinal(key, last) <= 0))
                {
                    continue;
                }

                last = key;
                yield return new BlobInfo(new BlobKey(key), (long)(o.Size ?? 0));
            }
        }
    }

    /// <inheritdoc />
    public void Dispose() => _client.Dispose();

    private static BlobStoreException Wrap(GoogleApiException e, BlobKey? key) =>
        new($"GCS request{(key is { } k ? $" for '{k}'" : string.Empty)} failed: {(int)e.HttpStatusCode}.", e);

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

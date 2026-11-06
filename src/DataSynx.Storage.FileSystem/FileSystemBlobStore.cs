using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;

namespace DataSynx.Storage.FileSystem;

/// <summary>Settings for one file-system store.</summary>
public sealed class FileSystemStoreOptions
{
    /// <summary>Store ID (e.g. <c>local-dev</c>).</summary>
    [Required]
    public string Id { get; set; } = string.Empty;

    /// <summary>Directory that holds the store. Created if missing.</summary>
    [Required]
    public string Root { get; set; } = string.Empty;

    /// <summary>Base URL clients use to reach this API, e.g. <c>https://datasynx.example.com</c>.</summary>
    [Required]
    public Uri? PublicBaseUrl { get; set; }

    /// <summary>
    /// Base64 key (≥ 32 bytes) that signs this store's tickets. A secret: supply it through user secrets,
    /// environment or the store registry (F-2.7), never in a committed file. Every API instance needs the same key.
    /// </summary>
    [Required]
    public string SigningKey { get; set; } = string.Empty;

    /// <summary>Longest ticket lifetime (default 12 hours).</summary>
    public TimeSpan MaxTicketTtl { get; set; } = TimeSpan.FromHours(12);

    /// <summary>Largest single object (default 5 GiB).</summary>
    public long MaxObjectBytes { get; set; } = 5L * 1024 * 1024 * 1024;
}

/// <summary>
/// File-system <see cref="IBlobStore"/> for development, tests and self-hosting. Objects live under
/// <c>&lt;root&gt;/objects</c>; writes go to <c>&lt;root&gt;/tmp</c>, are checked and flushed, then renamed
/// into place, so readers never see a partial or rejected object. Tickets point at the API's
/// <c>/blob/fs/{storeId}</c> endpoint (<see cref="FileSystemBlobEndpoints"/>) and carry a stateless signed token
/// in an <c>Authorization</c> header, never in the URL, because request URLs (query included) are written
/// to server logs by ASP.NET Core's hosting diagnostics.
/// </summary>
public sealed class FileSystemBlobStore : IBlobStore, IDisposable
{
    private const int CopyBuffer = 1 << 20;

    private readonly string _objects;
    private readonly string _tmp;
    private readonly Uri _endpoint;
    private readonly SecretBytes _signingKey;

    /// <summary>Creates the store (and its directories).</summary>
    /// <exception cref="ArgumentException">Invalid options.</exception>
    public FileSystemBlobStore(FileSystemStoreOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Id = new StoreId(options.Id);
        if (string.IsNullOrWhiteSpace(options.Root))
        {
            throw new ArgumentException("Root is required.", nameof(options));
        }

        if (options.PublicBaseUrl is not { IsAbsoluteUri: true } baseUrl || baseUrl.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("PublicBaseUrl must be an absolute http(s) URL.", nameof(options));
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(options.SigningKey);
        }
        catch (FormatException e)
        {
            throw new ArgumentException("SigningKey must be base64.", nameof(options), e);
        }

        if (key.Length < 32)
        {
            Array.Clear(key);
            throw new ArgumentException("SigningKey must be at least 32 bytes.", nameof(options));
        }

        _signingKey = SecretBytes.CopyOf(key);
        Array.Clear(key);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.MaxTicketTtl, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxObjectBytes, 1);
        Time = timeProvider ?? TimeProvider.System;
        Capabilities = new BlobStoreCapabilities(options.MaxObjectBytes, options.MaxTicketTtl);
        var root = Path.GetFullPath(options.Root);
        _objects = Path.Combine(root, "objects");
        _tmp = Path.Combine(root, "tmp");
        Directory.CreateDirectory(_objects);
        Directory.CreateDirectory(_tmp);
        SweepTemp(TimeSpan.FromHours(24));
        _endpoint = new Uri($"{baseUrl.GetLeftPart(UriPartial.Path).TrimEnd('/')}/blob/fs/{Id.Value}");
    }

    /// <inheritdoc />
    public StoreId Id { get; }

    /// <inheritdoc />
    public BlobStoreCapabilities Capabilities { get; }

    internal TimeProvider Time { get; }

    /// <inheritdoc />
    public Task<TransferTicket> CreateUploadTicketAsync(BlobKey key, long length, BlobChecksum checksum, TimeSpan ttl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checksum);
        checksum.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Capabilities.MaxSingleUploadBytes);
        var expires = Expiry(ttl);
        var token = FileSystemTicketToken.Create(_signingKey, new TicketGrant(true, Id, key, expires, length, checksum, null));
        return Task.FromResult(new TransferTicket("PUT", _endpoint, new Dictionary<string, string>
        {
            ["Authorization"] = FileSystemBlobEndpoints.AuthorizationScheme + " " + token,
            ["Content-Type"] = "application/octet-stream",
            ["Content-MD5"] = checksum.Md5Base64,
        }, expires));
    }

    /// <inheritdoc />
    public Task<TransferTicket> CreateDownloadTicketAsync(BlobKey key, ByteRange? range, TimeSpan ttl, CancellationToken cancellationToken)
    {
        var expires = Expiry(ttl);
        var token = FileSystemTicketToken.Create(_signingKey, new TicketGrant(false, Id, key, expires, 0, null, range));
        var headers = new Dictionary<string, string> { ["Authorization"] = FileSystemBlobEndpoints.AuthorizationScheme + " " + token };
        if (range is { } r)
        {
            headers["Range"] = r.ToHttpHeaderValue();
        }

        return Task.FromResult(new TransferTicket("GET", _endpoint, headers, expires));
    }

    /// <inheritdoc />
    public Task<BlobInfo?> HeadAsync(BlobKey key, CancellationToken cancellationToken)
    {
        var f = new FileInfo(PathFor(key));
        return Task.FromResult(f.Exists ? new BlobInfo(key, f.Length) : null);
    }

    /// <inheritdoc />
    public Task<Stream> OpenReadAsync(BlobKey key, ByteRange? range, CancellationToken cancellationToken)
    {
        FileStream file;
        try
        {
            file = new FileStream(PathFor(key), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, CopyBuffer, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new BlobNotFoundException(key);
        }

        if (range is not { } r)
        {
            return Task.FromResult<Stream>(file);
        }

        var size = file.Length;
        if (r.Offset + r.Length > size)
        {
            file.Dispose();
            throw new BlobRangeException($"Range {r} is outside '{key}' ({size} bytes).");
        }

        file.Position = r.Offset;
        return Task.FromResult<Stream>(new BoundedReadStream(file, r.Length));
    }

    /// <inheritdoc />
    public async Task WriteAsync(BlobKey key, Stream content, long length, BlobChecksum checksum, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(checksum);
        checksum.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Capabilities.MaxSingleUploadBytes);
        if (await StoreAsync(key, content, length, checksum, cancellationToken).ConfigureAwait(false) is { } problem)
        {
            throw new BlobIntegrityException(problem);
        }
    }

    /// <inheritdoc />
    public Task DeleteAsync(BlobKey key, CancellationToken cancellationToken)
    {
        try
        {
            File.Delete(PathFor(key));
        }
        catch (DirectoryNotFoundException)
        {
            // Already absent.
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<BlobInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!BlobKey.IsValidPrefix(prefix))
        {
            throw new ArgumentException("Invalid prefix.", nameof(prefix));
        }

        foreach (var info in Walk(_objects, string.Empty, prefix))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return info;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => _signingKey.Dispose();

    internal TicketGrant? VerifyTicket(string? token)
    {
        var g = FileSystemTicketToken.Verify(_signingKey, token);
        return g is not null && g.Store == Id ? g : null;
    }

    /// <summary>
    /// Streams exactly <paramref name="length"/> bytes into a temp file, checks length and checksum, and
    /// only then renames it into place. Returns null on success or the reason it was rejected.
    /// </summary>
    internal async Task<string?> StoreAsync(BlobKey key, Stream content, long length, BlobChecksum checksum, CancellationToken ct)
    {
        var final = PathFor(key);
        var temp = Path.Combine(_tmp, Guid.NewGuid().ToString("N"));
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(CopyBuffer);
        try
        {
            long total = 0;
            using var hasher = new BlobChecksumHasher();
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBuffer, FileOptions.Asynchronous))
            {
                int n;
                while ((n = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(CopyBuffer, length + 1 - total)), ct).ConfigureAwait(false)) > 0)
                {
                    total += n;
                    if (total > length)
                    {
                        return $"More than the declared {length} bytes for '{key}'.";
                    }

                    hasher.Append(buffer.AsSpan(0, n));
                    await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                }

                if (total != length)
                {
                    return $"Expected {length} bytes for '{key}', got {total}.";
                }

                if (!hasher.Finish().Matches(checksum))
                {
                    return $"Checksum mismatch for '{key}'.";
                }

                await file.FlushAsync(ct).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(final)!);
            await MoveIntoPlaceAsync(temp, final, key, ct).ConfigureAwait(false);
            return null;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            TryDelete(temp);
        }
    }

    /// <summary>
    /// Maps a key to a path. Each segment is wrapped (<c>d_seg_</c> for directories, <c>o_seg_</c> for the
    /// object), so a key and keys under it can coexist, and Windows reserved names (CON, NUL…) and
    /// trailing-dot stripping can't occur.
    /// </summary>
    internal string PathFor(BlobKey key)
    {
        var segments = key.Value.Split('/');
        var parts = new string[segments.Length + 1];
        parts[0] = _objects;
        for (var i = 0; i < segments.Length; i++)
        {
            parts[i + 1] = (i == segments.Length - 1 ? "o_" : "d_") + segments[i] + "_";
        }

        var path = Path.Combine(parts);
        if (!path.StartsWith(_objects + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Key escaped the store root.");
        }

        return path;
    }

    /// <summary>
    /// Renames the checked temp file over the destination. POSIX systems replace atomically even while
    /// the old file is open. Windows refuses to replace a file that is open, so retry briefly and then
    /// report the object as busy (retryable). Nothing has changed in that case.
    /// </summary>
    private static async Task MoveIntoPlaceAsync(string temp, string final, BlobKey key, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, final, overwrite: true);
                return;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException && File.Exists(final) && File.Exists(temp))
            {
                if (attempt >= 10)
                {
                    throw new BlobBusyException($"'{key}' is in use and can't be replaced right now; retry shortly.", e);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort: anything left (e.g. after a crash) is swept when the store next starts.
        }
    }

    /// <summary>Removes temp files older than <paramref name="age"/> (writes interrupted by a crash).</summary>
    private void SweepTemp(TimeSpan age)
    {
        var cutoff = Time.GetUtcNow().UtcDateTime - age;
        foreach (var f in new DirectoryInfo(_tmp).EnumerateFiles())
        {
            if (f.LastWriteTimeUtc < cutoff)
            {
                TryDelete(f.FullName);
            }
        }
    }

    /// <summary>Depth-first walk yielding keys in ordinal order, pruning directories that can't match.</summary>
    private static IEnumerable<BlobInfo> Walk(string dir, string keyPrefix, string prefix)
    {
        DirectoryInfo d = new(dir);
        if (!d.Exists)
        {
            yield break;
        }

        // Sort by the key text each entry contributes: "seg/" for directories, "seg" for objects. That is
        // ordinal key order, because '-' and '.' sort before '/'.
        var entries = new List<(string Sort, FileSystemInfo Info, string Segment, bool IsDir)>();
        foreach (var e in d.EnumerateFileSystemInfos())
        {
            var name = e.Name;
            if (name.Length < 3 || name[^1] != '_')
            {
                continue;
            }

            var isDir = e is DirectoryInfo;
            if ((isDir && !name.StartsWith("d_", StringComparison.Ordinal)) || (!isDir && !name.StartsWith("o_", StringComparison.Ordinal)))
            {
                continue;
            }

            var segment = name[2..^1];
            entries.Add((isDir ? segment + "/" : segment, e, segment, isDir));
        }

        entries.Sort((a, b) => string.CompareOrdinal(a.Sort, b.Sort));
        foreach (var (sort, info, _, isDir) in entries)
        {
            var key = keyPrefix + sort;
            if (isDir)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal) || prefix.StartsWith(key, StringComparison.Ordinal))
                {
                    foreach (var child in Walk(info.FullName, key, prefix))
                    {
                        yield return child;
                    }
                }
            }
            else if (key.StartsWith(prefix, StringComparison.Ordinal) && BlobKey.IsValid(key))
            {
                info.Refresh();
                if (info.Exists)
                {
                    yield return new BlobInfo(new BlobKey(key), ((FileInfo)info).Length);
                }
            }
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

    /// <summary>Reads at most <c>length</c> bytes from the inner stream.</summary>
    private sealed class BoundedReadStream(Stream inner, long limit) : Stream
    {
        private readonly long _length = limit;
        private long _remaining = limit;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _length;

        public override long Position
        {
            get => _length - _remaining;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var n = inner.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
            _remaining -= n;
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken).ConfigureAwait(false);
            _remaining -= n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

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
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}

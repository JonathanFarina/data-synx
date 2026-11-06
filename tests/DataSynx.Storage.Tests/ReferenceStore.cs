using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;
using DataSynx.Storage.Conformance;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataSynx.Storage.Tests;

/// <summary>Deliberate contract violations, to prove the conformance suite catches each one.</summary>
[Flags]
public enum Fault
{
    None = 0,
    IgnoreChecksum = 1 << 0,
    IgnoreExpiry = 1 << 1,
    ListDropsPageBoundary = 1 << 2,
    RangeOffByOne = 1 << 3,
    DeleteMissingThrows = 1 << 4,
    NoTtlValidation = 1 << 5,
    HeadReportsWrongLength = 1 << 6,
    AcceptShortWrite = 1 << 7,
    ListUnordered = 1 << 8,
    RangeBeyondEndTruncates = 1 << 9,
    MissingReturnsEmpty = 1 << 10,
    TicketUploadKeepsCorruptBody = 1 << 11,
}

/// <summary>
/// An in-memory store with a real HTTP ticket endpoint: a reference implementation of the contract
/// for testing the conformance suite (and the suite's ability to catch <see cref="Fault"/>s).
/// </summary>
internal sealed class ReferenceStore : IBlobStore, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Grant> _grants = new(StringComparer.Ordinal);
    private readonly WebApplication _app;
    private readonly TimeProvider _time;
    private readonly Fault _faults;
    private readonly int _pageSize;
    private Uri _baseUrl = null!;

    private ReferenceStore(WebApplication app, TimeProvider time, Fault faults, int pageSize)
    {
        _app = app;
        _time = time;
        _faults = faults;
        _pageSize = pageSize;
    }

    public StoreId Id { get; } = new("reference");

    public BlobStoreCapabilities Capabilities { get; } = new(1L << 32, TimeSpan.FromHours(12));

    public static async Task<ReferenceStore> StartAsync(TimeProvider time, Fault faults, int pageSize)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = null);
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var store = new ReferenceStore(app, time, faults, pageSize);
        app.Map("/blob/{token}", store.HandleAsync);
        await app.StartAsync();
        store._baseUrl = new Uri(app.Urls.Single());
        return store;
    }

    public Task<TransferTicket> CreateUploadTicketAsync(BlobKey key, long length, BlobChecksum checksum, TimeSpan ttl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checksum);
        checksum.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Capabilities.MaxSingleUploadBytes);
        ValidateTtl(ttl);
        var (token, expires) = Issue(new Grant("PUT", key, length, checksum, null, _time.GetUtcNow() + ttl));
        return Task.FromResult(new TransferTicket("PUT", Url(token), new Dictionary<string, string>
        {
            ["Content-MD5"] = checksum.Md5Base64,
            ["x-reference-sha256"] = checksum.Sha256Base64,
        }, expires));
    }

    public Task<TransferTicket> CreateDownloadTicketAsync(BlobKey key, ByteRange? range, TimeSpan ttl, CancellationToken cancellationToken)
    {
        ValidateTtl(ttl);
        var (token, expires) = Issue(new Grant("GET", key, null, null, range, _time.GetUtcNow() + ttl));
        var headers = new Dictionary<string, string>();
        if (range is { } r)
        {
            headers["Range"] = r.ToHttpHeaderValue();
        }

        return Task.FromResult(new TransferTicket("GET", Url(token), headers, expires));
    }

    public Task<BlobInfo?> HeadAsync(BlobKey key, CancellationToken cancellationToken) =>
        Task.FromResult(_objects.TryGetValue(key.Value, out var o)
            ? new BlobInfo(key, o.Length + (_faults.HasFlag(Fault.HeadReportsWrongLength) ? 1 : 0))
            : (_faults.HasFlag(Fault.MissingReturnsEmpty) ? new BlobInfo(key, 0) : null));

    public Task<Stream> OpenReadAsync(BlobKey key, ByteRange? range, CancellationToken cancellationToken)
    {
        if (!_objects.TryGetValue(key.Value, out var o))
        {
            if (_faults.HasFlag(Fault.MissingReturnsEmpty))
            {
                return Task.FromResult<Stream>(new MemoryStream());
            }

            throw new BlobNotFoundException(key);
        }

        if (range is not { } r)
        {
            return Task.FromResult<Stream>(new MemoryStream(o, false));
        }

        var (offset, length) = Slice(o.Length, r) ?? throw new BlobRangeException($"Range {r} is outside '{key}'.");
        return Task.FromResult<Stream>(new MemoryStream(o, (int)offset, (int)length, false));
    }

    public async Task WriteAsync(BlobKey key, Stream content, long length, BlobChecksum checksum, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(checksum);
        var data = await ReadUpToAsync(content, length + 1, cancellationToken);
        if (!_faults.HasFlag(Fault.AcceptShortWrite) && data.Length != length)
        {
            throw new BlobIntegrityException($"Expected {length} bytes for '{key}', got {data.Length}.");
        }

        if (!_faults.HasFlag(Fault.IgnoreChecksum) && !BlobChecksum.Compute(data).Matches(checksum))
        {
            throw new BlobIntegrityException($"Checksum mismatch for '{key}'.");
        }

        _objects[key.Value] = data;
    }

    public Task DeleteAsync(BlobKey key, CancellationToken cancellationToken)
    {
        if (!_objects.TryRemove(key.Value, out _) && _faults.HasFlag(Fault.DeleteMissingThrows))
        {
            throw new BlobNotFoundException(key);
        }

        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<BlobInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!BlobKey.IsValidPrefix(prefix))
        {
            throw new ArgumentException("Invalid prefix.", nameof(prefix));
        }

        // Page through like a cloud listing: each page starts after the last key of the previous one.
        string? after = null;
        while (true)
        {
            await Task.Yield();
            var page = _objects.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && (after is null || string.CompareOrdinal(k, after) > 0))
                .Order(StringComparer.Ordinal)
                .Take(_pageSize)
                .ToList();
            if (page.Count == 0)
            {
                yield break;
            }

            if (_faults.HasFlag(Fault.ListUnordered))
            {
                page.Reverse();
            }

            var skip = _faults.HasFlag(Fault.ListDropsPageBoundary) && after is not null ? 1 : 0;
            foreach (var k in page.Skip(skip))
            {
                if (_objects.TryGetValue(k, out var o))
                {
                    yield return new BlobInfo(new BlobKey(k), o.Length);
                }
            }

            after = page.Max(StringComparer.Ordinal);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private static async Task<byte[]> ReadUpToAsync(Stream s, long max, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[1 << 20];
        while (ms.Length < max)
        {
            var n = await s.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, max - ms.Length)), ct);
            if (n == 0)
            {
                break;
            }

            ms.Write(buffer, 0, n);
        }

        return ms.ToArray();
    }

    private (long Offset, long Length)? Slice(long objectLength, ByteRange r)
    {
        var offset = r.Offset + (_faults.HasFlag(Fault.RangeOffByOne) ? 1 : 0);
        if (offset >= objectLength)
        {
            return null;
        }

        if (r.Offset + r.Length > objectLength)
        {
            return _faults.HasFlag(Fault.RangeBeyondEndTruncates) ? (offset, objectLength - offset) : null;
        }

        return (offset, Math.Min(r.Length, objectLength - offset));
    }

    private void ValidateTtl(TimeSpan ttl)
    {
        if (!_faults.HasFlag(Fault.NoTtlValidation) && (ttl <= TimeSpan.Zero || ttl > Capabilities.MaxTicketTtl))
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "Ticket lifetime out of range.");
        }
    }

    private (string Token, DateTimeOffset Expires) Issue(Grant grant)
    {
        var token = Convert.ToHexStringLower(SecureRandom.GetBytes(24));
        _grants[token] = grant;
        return (token, grant.ExpiresAt);
    }

    private Uri Url(string token) => new(_baseUrl, $"/blob/{token}?sig={Convert.ToHexStringLower(SecureRandom.GetBytes(16))}");

    private async Task HandleAsync(HttpContext c, string token)
    {
        if (!_grants.TryGetValue(token, out var g) || g.Method != c.Request.Method ||
            (!_faults.HasFlag(Fault.IgnoreExpiry) && _time.GetUtcNow() >= g.ExpiresAt))
        {
            c.Response.StatusCode = 403;
            return;
        }

        if (g.Method == "PUT")
        {
            var data = await ReadUpToAsync(c.Request.Body, g.Length!.Value + 1, c.RequestAborted);
            var ok = data.Length == g.Length && BlobChecksum.Compute(data).Matches(g.Checksum!);
            if (!ok && _faults.HasFlag(Fault.TicketUploadKeepsCorruptBody))
            {
                _objects[g.Key.Value] = data;
            }

            if (!ok && !_faults.HasFlag(Fault.IgnoreChecksum))
            {
                c.Response.StatusCode = 400;
                return;
            }

            _objects[g.Key.Value] = data;
            c.Response.StatusCode = 201;
            return;
        }

        if (!_objects.TryGetValue(g.Key.Value, out var o))
        {
            c.Response.StatusCode = 404;
            return;
        }

        if (g.Range is { } r)
        {
            if (Slice(o.Length, r) is not { } s)
            {
                c.Response.StatusCode = 416;
                return;
            }

            c.Response.StatusCode = 206;
            c.Response.Headers.ContentRange = string.Create(CultureInfo.InvariantCulture, $"bytes {r.Offset}-{r.Offset + s.Length - 1}/{o.Length}");
            c.Response.ContentLength = s.Length;
            await c.Response.Body.WriteAsync(o.AsMemory((int)s.Offset, (int)s.Length), c.RequestAborted);
            return;
        }

        c.Response.StatusCode = 200;
        c.Response.ContentLength = o.Length;
        await c.Response.Body.WriteAsync(o, c.RequestAborted);
    }

    private sealed record Grant(string Method, BlobKey Key, long? Length, BlobChecksum? Checksum, ByteRange? Range, DateTimeOffset ExpiresAt);
}

/// <summary>A clock the tests move by hand.</summary>
internal sealed class ManualTime : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => _now;

    public void MoveTo(DateTimeOffset instant)
    {
        if (instant > _now)
        {
            _now = instant;
        }
    }
}

/// <summary>The reference store wrapped for the suite.</summary>
internal sealed class ReferenceStoreUnderTest : IStoreUnderTest
{
    private readonly ReferenceStore _store;
    private readonly ManualTime _time;

    private ReferenceStoreUnderTest(ReferenceStore store, ManualTime time)
    {
        _store = store;
        _time = time;
    }

    public IBlobStore Store => _store;

    public string Prefix { get; } = $"conformance/{Guid.NewGuid():N}/";

    public HttpClient Http { get; } = new(new SocketsHttpHandler { UseProxy = false });

    public TimeProvider Time => _time;

    public int ListPageSize => 50;

    public TimeSpan ShortTicketTtl => TimeSpan.FromSeconds(2);

    public long LargeObjectBytes => 40L * 1024 * 1024;

    public static async Task<ReferenceStoreUnderTest> StartAsync(Fault faults = Fault.None)
    {
        var time = new ManualTime();
        return new ReferenceStoreUnderTest(await ReferenceStore.StartAsync(time, faults, 50), time);
    }

    public Task WaitUntilAsync(DateTimeOffset instant, CancellationToken cancellationToken)
    {
        _time.MoveTo(instant);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await _store.DisposeAsync();
    }
}

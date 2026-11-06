using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;
using DataSynx.Transfer;
using Xunit;

namespace DataSynx.Storage.Conformance;

/// <summary>
/// The storage conformance checks (storage-and-multicloud.md §2.3). Each check is self-contained,
/// works under the instance's prefix, and throws on any deviation from the <see cref="IBlobStore"/> contract.
/// </summary>
public static class BlobStoreChecks
{
    private static readonly TicketExecutorOptions ExecutorOptions = new()
    {
        MaxAttempts = 3,
        InitialBackoff = TimeSpan.FromMilliseconds(50),
        ExpirySafetyMargin = TimeSpan.FromMilliseconds(500),
    };

    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    /// <summary>All checks, by name (for runners and for testing the suite itself).</summary>
    public static IReadOnlyDictionary<string, Func<IStoreUnderTest, CancellationToken, Task>> All { get; } =
        new Dictionary<string, Func<IStoreUnderTest, CancellationToken, Task>>(StringComparer.Ordinal)
        {
            [nameof(WriteThenHeadAndRead)] = WriteThenHeadAndRead,
            [nameof(RangedReadsReturnExactBytes)] = RangedReadsReturnExactBytes,
            [nameof(MissingObjects)] = MissingObjects,
            [nameof(DeleteIsIdempotent)] = DeleteIsIdempotent,
            [nameof(WriteRejectsWrongChecksumOrLength)] = WriteRejectsWrongChecksumOrLength,
            [nameof(UploadAndDownloadTickets)] = UploadAndDownloadTickets,
            [nameof(UploadTicketRejectsCorruptedBody)] = UploadTicketRejectsCorruptedBody,
            [nameof(TicketsExpire)] = TicketsExpire,
            [nameof(TicketLifetimeIsValidated)] = TicketLifetimeIsValidated,
            [nameof(ListingPagesThroughEverything)] = ListingPagesThroughEverything,
            [nameof(LargeObjects)] = LargeObjects,
            [nameof(ConcurrentUploads)] = ConcurrentUploads,
        };

    /// <summary>Written objects can be found by Head and read back exactly (0, 1 and multi-MiB sizes).</summary>
    public static async Task WriteThenHeadAndRead(IStoreUnderTest s, CancellationToken ct)
    {
        foreach (var size in new[] { 0, 1, (5 * 1024 * 1024) + 3 })
        {
            var key = Key(s, $"wr/{size}");
            var data = PatternStream.Bytes((ulong)size, size);
            await s.Store.WriteAsync(key, new MemoryStream(data), data.Length, BlobChecksum.Compute(data), ct);
            var info = await s.Store.HeadAsync(key, ct);
            Assert.NotNull(info);
            Assert.Equal(key, info.Key);
            Assert.Equal(size, info.Length);
            Assert.Equal(data, await ReadAllAsync(s, key, null, ct));
        }
    }

    /// <summary>Ranges return exactly the requested bytes; ranges not inside the object fail.</summary>
    public static async Task RangedReadsReturnExactBytes(IStoreUnderTest s, CancellationToken ct)
    {
        var key = Key(s, "ranges");
        var data = PatternStream.Bytes(7, 100_000);
        await s.Store.WriteAsync(key, new MemoryStream(data), data.Length, BlobChecksum.Compute(data), ct);
        foreach (var r in new[] { new ByteRange(0, 1), new ByteRange(99_999, 1), new ByteRange(1234, 5678), new ByteRange(0, 100_000), new ByteRange(65_535, 2) })
        {
            Assert.Equal(data.AsSpan((int)r.Offset, (int)r.Length).ToArray(), await ReadAllAsync(s, key, r, ct));
        }

        await Assert.ThrowsAsync<BlobRangeException>(() => ReadAllAsync(s, key, new ByteRange(99_990, 20), ct));
        await Assert.ThrowsAsync<BlobRangeException>(() => ReadAllAsync(s, key, new ByteRange(100_000, 1), ct));
        await Assert.ThrowsAsync<BlobRangeException>(() => ReadAllAsync(s, key, new ByteRange(5_000_000, 1), ct));
    }

    /// <summary>Missing objects: Head is null, reads throw <see cref="BlobNotFoundException"/>, download tickets 404.</summary>
    public static async Task MissingObjects(IStoreUnderTest s, CancellationToken ct)
    {
        var key = Key(s, "missing/nothing-here");
        Assert.Null(await s.Store.HeadAsync(key, ct));
        await Assert.ThrowsAsync<BlobNotFoundException>(() => ReadAllAsync(s, key, null, ct));
        await Assert.ThrowsAsync<BlobNotFoundException>(() => ReadAllAsync(s, key, new ByteRange(0, 1), ct));
        var ticket = await s.Store.CreateDownloadTicketAsync(key, null, Ttl, ct);
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor(s).DownloadToAsync(ticket, Stream.Null, ct));
        Assert.Equal(TransferFailure.NotFound, e.Failure);
    }

    /// <summary>Delete removes an object; deleting again (or deleting something never written) succeeds.</summary>
    public static async Task DeleteIsIdempotent(IStoreUnderTest s, CancellationToken ct)
    {
        var key = Key(s, "delete/me");
        await s.Store.WriteAsync(key, new MemoryStream([1, 2, 3]), 3, BlobChecksum.Compute([1, 2, 3]), ct);
        await s.Store.DeleteAsync(key, ct);
        Assert.Null(await s.Store.HeadAsync(key, ct));
        await s.Store.DeleteAsync(key, ct);
        await s.Store.DeleteAsync(Key(s, "delete/never-existed"), ct);
        Assert.Empty(await ListAsync(s, s.Prefix + "delete/", ct));
    }

    /// <summary>Server-side writes with the wrong checksum or length store nothing.</summary>
    public static async Task WriteRejectsWrongChecksumOrLength(IStoreUnderTest s, CancellationToken ct)
    {
        var data = PatternStream.Bytes(11, 4096);
        var other = PatternStream.Bytes(12, 4096);

        var k1 = Key(s, "badwrite/checksum");
        await Assert.ThrowsAsync<BlobIntegrityException>(() => s.Store.WriteAsync(k1, new MemoryStream(other), other.Length, BlobChecksum.Compute(data), ct));
        Assert.Null(await s.Store.HeadAsync(k1, ct));

        // Length checks must stand on their own: the checksums below match the bytes actually sent.
        var k2 = Key(s, "badwrite/short");
        await Assert.ThrowsAsync<BlobIntegrityException>(() => s.Store.WriteAsync(k2, new MemoryStream(data, 0, 4000), data.Length, BlobChecksum.Compute(data.AsSpan(0, 4000)), ct));
        Assert.Null(await s.Store.HeadAsync(k2, ct));

        var k3 = Key(s, "badwrite/long");
        var longer = data.Concat(new byte[] { 0 }).ToArray();
        await Assert.ThrowsAsync<BlobIntegrityException>(() => s.Store.WriteAsync(k3, new MemoryStream(longer), data.Length, BlobChecksum.Compute(data), ct));
        Assert.Null(await s.Store.HeadAsync(k3, ct));
        await Assert.ThrowsAsync<BlobIntegrityException>(() => s.Store.WriteAsync(k3, new MemoryStream(longer), longer.Length - 1, BlobChecksum.Compute(longer), ct));
        Assert.Null(await s.Store.HeadAsync(k3, ct));
    }

    /// <summary>A client can upload with a ticket and download the whole object or a range with tickets.</summary>
    public static async Task UploadAndDownloadTickets(IStoreUnderTest s, CancellationToken ct)
    {
        var key = Key(s, "tickets/obj");
        var data = PatternStream.Bytes(21, 3 * 1024 * 1024);
        var up = await s.Store.CreateUploadTicketAsync(key, data.Length, BlobChecksum.Compute(data), Ttl, ct);
        Assert.Equal("PUT", up.Method);
        await Executor(s).UploadAsync(up, new MemoryStream(data), data.Length, ct);
        Assert.Equal(data.Length, (await s.Store.HeadAsync(key, ct))?.Length);
        Assert.Equal(data, await ReadAllAsync(s, key, null, ct));

        var down = await s.Store.CreateDownloadTicketAsync(key, null, Ttl, ct);
        Assert.Equal("GET", down.Method);
        Assert.Equal(data, await DownloadAsync(s, down, ct));

        var range = new ByteRange(1_000_000, 4321);
        var downRange = await s.Store.CreateDownloadTicketAsync(key, range, Ttl, ct);
        Assert.Equal(data.AsSpan(1_000_000, 4321).ToArray(), await DownloadAsync(s, downRange, ct));

        // Ranges not inside the object never yield data: the store refuses (416, Rejected), or answers with a
        // truncated range that the client's Content-Range check catches (Integrity), as S3 does for a range
        // that straddles the end.
        foreach (var bad in new[] { new ByteRange(data.Length + 10, 5), new ByteRange(data.Length - 5, 10) })
        {
            var outside = await s.Store.CreateDownloadTicketAsync(key, bad, Ttl, ct);
            var e = await Assert.ThrowsAsync<TransferException>(() => DownloadAsync(s, outside, ct));
            Assert.True(e.Failure is TransferFailure.Rejected or TransferFailure.Integrity, $"{bad}: {e.Failure}");
        }
    }

    /// <summary>An upload whose body doesn't match the ticket's checksum or length is refused and stores nothing.</summary>
    public static async Task UploadTicketRejectsCorruptedBody(IStoreUnderTest s, CancellationToken ct)
    {
        var data = PatternStream.Bytes(31, 64 * 1024);
        var corrupted = (byte[])data.Clone();
        corrupted[40_000] ^= 0x01;

        var k1 = Key(s, "corrupt/flipped");
        var t1 = await s.Store.CreateUploadTicketAsync(k1, data.Length, BlobChecksum.Compute(data), Ttl, ct);
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor(s).UploadAsync(t1, new MemoryStream(corrupted), corrupted.Length, ct));
        Assert.Equal(TransferFailure.Rejected, e.Failure);
        Assert.Null(await s.Store.HeadAsync(k1, ct));

        var k2 = Key(s, "corrupt/shorter");
        var t2 = await s.Store.CreateUploadTicketAsync(k2, data.Length, BlobChecksum.Compute(data), Ttl, ct);
        var status = await RawSendAsync(s, t2, data.AsMemory(0, data.Length - 1), ct);
        Assert.False(IsSuccess(status), $"shorter body accepted with {status}");
        Assert.Null(await s.Store.HeadAsync(k2, ct));

        // The ticket still works for the right bytes afterwards.
        await Executor(s).UploadAsync(t1, new MemoryStream(data), data.Length, ct);
        Assert.Equal(data, await ReadAllAsync(s, k1, null, ct));
    }

    /// <summary>Upload and download tickets stop working once expired (checked by the store, not just the client).</summary>
    public static async Task TicketsExpire(IStoreUnderTest s, CancellationToken ct)
    {
        var data = PatternStream.Bytes(41, 1000);
        var existing = Key(s, "expiry/existing");
        await s.Store.WriteAsync(existing, new MemoryStream(data), data.Length, BlobChecksum.Compute(data), ct);
        var fresh = Key(s, "expiry/new");
        var up = await s.Store.CreateUploadTicketAsync(fresh, data.Length, BlobChecksum.Compute(data), s.ShortTicketTtl, ct);
        var down = await s.Store.CreateDownloadTicketAsync(existing, null, s.ShortTicketTtl, ct);
        Assert.InRange(up.ExpiresAt, s.Time.GetUtcNow(), s.Time.GetUtcNow() + s.ShortTicketTtl + TimeSpan.FromSeconds(1));

        await s.WaitUntilAsync(Later(up.ExpiresAt, down.ExpiresAt) + TimeSpan.FromSeconds(1), ct);

        var upStatus = await RawSendAsync(s, up, data, ct);
        Assert.False(IsSuccess(upStatus), $"expired upload ticket accepted with {upStatus}");
        Assert.Null(await s.Store.HeadAsync(fresh, ct));
        var downStatus = await RawSendAsync(s, down, null, ct);
        Assert.False(IsSuccess(downStatus), $"expired download ticket accepted with {downStatus}");
    }

    /// <summary>Non-positive lifetimes and lifetimes beyond the provider's maximum are refused.</summary>
    public static async Task TicketLifetimeIsValidated(IStoreUnderTest s, CancellationToken ct)
    {
        var key = Key(s, "ttl/x");
        var c = BlobChecksum.Compute([1]);
        var tooLong = s.Store.Capabilities.MaxTicketTtl + TimeSpan.FromSeconds(1);
        foreach (var bad in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1), tooLong })
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s.Store.CreateUploadTicketAsync(key, 1, c, bad, ct));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s.Store.CreateDownloadTicketAsync(key, null, bad, ct));
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s.Store.CreateUploadTicketAsync(key, -1, c, Ttl, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s.Store.CreateUploadTicketAsync(key, s.Store.Capabilities.MaxSingleUploadBytes + 1, c, Ttl, ct));
    }

    /// <summary>Listing returns every key under a prefix exactly once, in ordinal order, across several pages.</summary>
    public static async Task ListingPagesThroughEverything(IStoreUnderTest s, CancellationToken ct)
    {
        var count = (s.ListPageSize * 2) + (s.ListPageSize / 2) + 1;
        var expected = new List<BlobKey>();
        await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct }, async (i, c) =>
        {
            var k = Key(s, $"list/a/{i:D5}-{(char)('a' + (i % 26))}");
            var len = (i % 7) + 1;
            await s.Store.WriteAsync(k, new MemoryStream(new byte[len]), len, BlobChecksum.Compute(new byte[len]), c);
            lock (expected)
            {
                expected.Add(k);
            }
        });
        expected.Sort();

        // Neighbours that must not show up under "list/a/".
        await s.Store.WriteAsync(Key(s, "list/a0"), new MemoryStream([1]), 1, BlobChecksum.Compute([1]), ct);
        await s.Store.WriteAsync(Key(s, "list/b/0"), new MemoryStream([1]), 1, BlobChecksum.Compute([1]), ct);

        var listed = await ListAsync(s, s.Prefix + "list/a/", ct);
        Assert.Equal(expected, listed.Select(b => b.Key));
        Assert.All(listed, b => Assert.Equal((int.Parse(b.Key.Value[(s.Prefix.Length + 7)..(s.Prefix.Length + 12)], System.Globalization.CultureInfo.InvariantCulture) % 7) + 1, b.Length));

        // A raw string prefix, not a directory: "list/a" also matches "list/a0".
        Assert.Equal(count + 1, (await ListAsync(s, s.Prefix + "list/a", ct)).Count);
        Assert.Empty(await ListAsync(s, s.Prefix + "list/zzz", ct));
    }

    /// <summary>Objects far larger than a pack stream through both the write path and tickets.</summary>
    public static async Task LargeObjects(IStoreUnderTest s, CancellationToken ct)
    {
        var size = s.LargeObjectBytes;
        var (expected, _) = await BlobChecksum.ComputeAsync(new PatternStream(51, size), ct);

        var k1 = Key(s, "large/write");
        await s.Store.WriteAsync(k1, new PatternStream(51, size, seekable: false), size, expected, ct);
        Assert.Equal(size, (await s.Store.HeadAsync(k1, ct))?.Length);
        await using (var read = await s.Store.OpenReadAsync(k1, null, ct))
        {
            var (actual, length) = await BlobChecksum.ComputeAsync(read, ct);
            Assert.Equal(size, length);
            Assert.True(actual.Matches(expected), "large object read back differs");
        }

        var k2 = Key(s, "large/ticket");
        var up = await s.Store.CreateUploadTicketAsync(k2, size, expected, Ttl, ct);
        await Executor(s).UploadAsync(up, new PatternStream(51, size), size, ct);
        var down = await s.Store.CreateDownloadTicketAsync(k2, null, Ttl, ct);
        await using var download = await Executor(s).OpenDownloadAsync(down, ct);
        var (viaTicket, n) = await BlobChecksum.ComputeAsync(download.Content, ct);
        Assert.Equal(size, n);
        Assert.True(viaTicket.Matches(expected), "large object downloaded via ticket differs");
    }

    /// <summary>Many clients uploading different objects at once all succeed.</summary>
    public static async Task ConcurrentUploads(IStoreUnderTest s, CancellationToken ct)
    {
        await Parallel.ForEachAsync(Enumerable.Range(0, 32), new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct }, async (i, c) =>
        {
            var data = PatternStream.Bytes((ulong)(100 + i), 50_000 + i);
            var key = Key(s, $"concurrent/{i:D2}");
            var t = await s.Store.CreateUploadTicketAsync(key, data.Length, BlobChecksum.Compute(data), Ttl, c);
            await Executor(s).UploadAsync(t, new MemoryStream(data), data.Length, c);
        });
        var listed = await ListAsync(s, s.Prefix + "concurrent/", ct);
        Assert.Equal(32, listed.Count);
        foreach (var b in listed)
        {
            var i = int.Parse(b.Key.Value[^2..], System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(PatternStream.Bytes((ulong)(100 + i), 50_000 + i), await ReadAllAsync(s, b.Key, null, ct));
        }
    }

    // ---- helpers ----

    private static BlobKey Key(IStoreUnderTest s, string name) => new(s.Prefix + name);

    private static TicketExecutor Executor(IStoreUnderTest s) => new(s.Http, s.Time, ExecutorOptions);

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static bool IsSuccess(int status) => status is >= 200 and < 300;

    private static async Task<byte[]> ReadAllAsync(IStoreUnderTest s, BlobKey key, ByteRange? range, CancellationToken ct)
    {
        await using var stream = await s.Store.OpenReadAsync(key, range, ct);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    private static async Task<byte[]> DownloadAsync(IStoreUnderTest s, TransferTicket t, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await Executor(s).DownloadToAsync(t, ms, ct);
        return ms.ToArray();
    }

    private static async Task<List<BlobInfo>> ListAsync(IStoreUnderTest s, string prefix, CancellationToken ct)
    {
        var list = new List<BlobInfo>();
        await foreach (var b in s.Store.ListAsync(prefix, ct))
        {
            list.Add(b);
        }

        return list;
    }

    /// <summary>Sends a ticket verbatim, without the executor's client-side checks (expiry, length), and returns the status.</summary>
    private static async Task<int> RawSendAsync(IStoreUnderTest s, TransferTicket t, ReadOnlyMemory<byte>? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(new HttpMethod(t.Method), t.Url);
        if (body is { } b)
        {
            request.Content = new ReadOnlyMemoryContent(b);
        }

        foreach (var (name, value) in t.Headers)
        {
            if (!request.Headers.TryAddWithoutValidation(name, value))
            {
                (request.Content ??= new ByteArrayContent([])).Headers.TryAddWithoutValidation(name, value);
            }
        }

        try
        {
            using var response = await s.Http.SendAsync(request, ct);
            return (int)response.StatusCode;
        }
        catch (HttpRequestException)
        {
            return -1; // connection refused/reset: not accepted
        }
    }
}

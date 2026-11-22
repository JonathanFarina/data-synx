using System.Collections.Concurrent;
using System.Net;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Protocol.Transfer.V1;
using DataSynx.Transfer.Upload;
using Google.Protobuf;

namespace DataSynx.Transfer.Tests;

/// <summary>
/// The server side of uploads, in memory: which chunks the account has, tickets to an in-process store that checks each
/// PUT's checksum, and pack confirmation that reads the stored pack's index back (as TransferService does).
/// </summary>
internal sealed partial class FakeTransferService : HttpMessageHandler, ITransferApi
{
    private readonly ConcurrentDictionary<string, byte[]> _objects = new();
    private readonly ConcurrentDictionary<string, BlobChecksum> _expected = new();
    private readonly ConcurrentDictionary<Hash256, (string Pack, Core.Formats.PackEntry Entry)> _chunks = new();
    private long _putBytes;
    private int _puts;
    private int _confirmedEntries;

    /// <summary>The largest pack the "store" accepts.</summary>
    public ulong MaxPackBytes { get; init; } = 5UL * 1024 * 1024 * 1024;

    /// <summary>Keep nothing but checksums (for the memory test: nothing accumulates).</summary>
    public bool Discard { get; init; }

    /// <summary>Pretend every chunk got stored by someone else just before pack tickets are asked for.</summary>
    public bool ChunksArriveBeforeTickets { get; init; }

    /// <summary>After this many more successful PUTs, every PUT fails (the network goes away).</summary>
    public int? PutsBeforeOutage { get; set; }

    /// <summary>After this many more successful GETs, every GET fails.</summary>
    public int? GetsBeforeOutage { get; set; }

    /// <summary>The next this-many tickets handed out have already expired.</summary>
    public int ExpiredTickets { get; set; }

    /// <summary>Tickets handed out (PUT and GET).</summary>
    public int TicketsIssued => Volatile.Read(ref _ticketsIssued);

    private int _ticketsIssued;

    /// <summary>Whether this request falls in an outage (and counts it towards one if not).</summary>
    private bool Outage(bool get)
    {
        lock (_expected)
        {
            var left = get ? GetsBeforeOutage : PutsBeforeOutage;
            if (left is null)
            {
                return false;
            }

            if (left <= 0)
            {
                return true;
            }

            if (get)
            {
                GetsBeforeOutage = left - 1;
            }
            else
            {
                PutsBeforeOutage = left - 1;
            }

            return false;
        }
    }

    /// <summary>A ticket's expiry: already past for the next <see cref="ExpiredTickets"/> tickets.</summary>
    internal long Expiry()
    {
        Interlocked.Increment(ref _ticketsIssued);
        lock (_expected)
        {
            if (ExpiredTickets > 0)
            {
                ExpiredTickets--;
                return DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds();
            }
        }

        return DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
    }

    /// <summary>Fail every PUT with this status.</summary>
    public HttpStatusCode? FailPuts { get; set; }

    public long PutBytes => Interlocked.Read(ref _putBytes);

    public int Puts => Volatile.Read(ref _puts);

    public int Chunks => _chunks.Count;

    /// <summary>Chunk entries in every pack confirmed (a chunk the server already had counts if it was sent again).</summary>
    public int ConfirmedEntries => Volatile.Read(ref _confirmedEntries);

    public Task<BeginUploadResponse> BeginUploadAsync(BeginUploadRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new BeginUploadResponse { UploadId = ByteString.CopyFrom(Guid.NewGuid().ToByteArray()), MaxPackBytes = MaxPackBytes, ExpiresUnixSeconds = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() });

    public Task<PrepareUploadResponse> PrepareUploadAsync(PrepareUploadRequest request, CancellationToken cancellationToken)
    {
        var response = new PrepareUploadResponse();
        response.MissingChunkIds.AddRange(request.ChunkIds.Where(id => !_chunks.ContainsKey(new Hash256(id.Span))));
        foreach (var pack in request.Packs)
        {
            if (ChunksArriveBeforeTickets)
            {
                continue;
            }

            if (pack.ChunkIds.Any(id => !_chunks.ContainsKey(new Hash256(id.Span))))
            {
                var key = "packs/" + Convert.ToHexString(pack.PackId.Span);
                _expected[key] = new BlobChecksum(pack.Checksum.Sha256.ToByteArray(), pack.Checksum.Md5.ToByteArray());
                response.PackTickets.Add(new PackTicket { PackId = pack.PackId, Ticket = Ticket(key) });
            }
        }

        foreach (var page in request.ManifestPages)
        {
            var key = $"pages/{Convert.ToHexString(request.UploadId.Span)}/{page.Index}";
            _expected[key] = new BlobChecksum(page.Checksum.Sha256.ToByteArray(), page.Checksum.Md5.ToByteArray());
            response.ManifestPageTickets.Add(new ManifestPageTicket { Index = page.Index, Ticket = Ticket(key) });
        }

        return Task.FromResult(response);
    }

    public async Task ConfirmPackAsync(ConfirmPackRequest request, CancellationToken cancellationToken)
    {
        var key = "packs/" + Convert.ToHexString(request.PackId.Span);
        if (Discard)
        {
            foreach (var e in request.Entries)
            {
                _chunks[new Hash256(e.ChunkId.Span)] = (key, default);
            }

            return;
        }

        var bytes = _objects.TryGetValue(key, out var b) ? b : throw new InvalidOperationException("Confirmed a pack that isn't stored.");
        var index = await PackReader.ReadIndexAsync(new MemoryRangeReader(bytes), cancellationToken);
        Assert.Equal(request.Entries.Select(e => (Convert.ToHexString(e.ChunkId.Span), (long)e.Offset, (int)e.Length)),
            index.Entries.Select(e => (Convert.ToHexString(e.ChunkId.AsSpan()), e.Offset, e.Length)));
        Assert.Equal(bytes.AsSpan(bytes.Length - PackFormat.TrailerSize + 4, 32).ToArray(), request.IndexHash.ToByteArray());
        Interlocked.Add(ref _confirmedEntries, index.Entries.Count);
        foreach (var e in index.Entries)
        {
            _chunks[e.ChunkId] = (key, e);
        }
    }

    /// <summary>A chunk's sealed envelope, from the pack it was stored in.</summary>
    public byte[] Envelope(Hash256 id)
    {
        var (pack, entry) = _chunks[id];
        return _objects[pack].AsSpan((int)entry.Offset, entry.Length).ToArray();
    }

    public byte[] Page(byte[] uploadId, int index) => _objects[$"pages/{Convert.ToHexString(uploadId)}/{index}"];

    private Ticket Ticket(string key)
    {
        var t = new Ticket { Method = "PUT", Url = "https://store.test/" + key, ExpiresUnixSeconds = Expiry() };
        return t;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var key = request.RequestUri!.AbsolutePath.TrimStart('/');
        if (request.Method == HttpMethod.Get)
        {
            return Outage(get: true) ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Serve(request, key);
        }

        if (Outage(get: false))
        {
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }

        if (FailPuts is { } status)
        {
            return new HttpResponseMessage(status);
        }


        // Streamed through like a socket would (ReadAsStreamAsync would buffer the whole body first).
        using var hasher = new BlobChecksumHasher();
        using var body = new MemoryStream();
        await using (var sink = new Sink(hasher, Discard ? null : body, n => Interlocked.Add(ref _putBytes, n)))
        {
            await request.Content!.CopyToAsync(sink, cancellationToken);
        }

        var checksum = hasher.Finish();
        if (key.StartsWith("packs/", StringComparison.Ordinal) && (ulong)request.Content.Headers.ContentLength!.Value > MaxPackBytes)
        {
            return new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge); // as a real store refuses an oversized object
        }

        if (!_expected.TryGetValue(key, out var expected) || !checksum.Sha256.AsSpan().SequenceEqual(expected.Sha256))
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }

        if (!Discard)
        {
            _objects[key] = body.ToArray();
        }

        Interlocked.Increment(ref _puts);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    /// <summary>Hashes (and optionally keeps) what's written to it.</summary>
    private sealed class Sink(BlobChecksumHasher hasher, MemoryStream? keep, Action<int> counted) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            hasher.Append(buffer);
            keep?.Write(buffer);
            counted(buffer.Length);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

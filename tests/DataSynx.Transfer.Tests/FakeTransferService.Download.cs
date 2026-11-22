using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using DataSynx.Core.Crypto;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Transfer.V1;
using DataSynx.Transfer.Download;
using DataSynx.Transfer.Upload;
using Google.Protobuf;

namespace DataSynx.Transfer.Tests;

/// <summary>The download side: manifests of committed versions, page tickets, and coalesced range tickets (as TransferService gives them).</summary>
internal sealed partial class FakeTransferService : IDownloadApi
{
    private readonly ConcurrentDictionary<Guid, (byte[] Root, byte[] UploadId)> _versions = new();
    private long _getBytes;

    /// <summary>Bytes served to GETs.</summary>
    public long GetBytes => Interlocked.Read(ref _getBytes);

    /// <summary>Corrupt one byte of every range served (to prove verification).</summary>
    public bool CorruptDownloads { get; set; }

    /// <summary>Leave this chunk out of download tickets (a misbehaving server).</summary>
    public Hash256? OmitFromTickets { get; set; }

    /// <summary>Replace a stored chunk's envelope (a lying author, or a swap in the store).</summary>
    public void ReplaceEnvelope(Hash256 id, byte[] envelope)
    {
        var (pack, entry) = _chunks[id];
        Assert.Equal(entry.Length, envelope.Length);
        envelope.CopyTo(_objects[pack].AsSpan((int)entry.Offset));
    }

    /// <summary>Record a version with a manifest root of the caller's making.</summary>
    public void Commit(Guid versionId, byte[] root, byte[] uploadId) => _versions[versionId] = (root, uploadId);

    /// <summary>Record a version as committed, so it can be downloaded.</summary>
    public void Commit(UploadedVersion version) => _versions[version.VersionId] = (version.SealedRoot, version.UploadId);

    public Task<GetManifestResponse> GetManifestAsync(GetManifestRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new GetManifestResponse { ManifestRoot = ByteString.CopyFrom(_versions[Id(request.VersionId)].Root) });

    public Task<GetManifestPageTicketsResponse> GetManifestPageTicketsAsync(GetManifestPageTicketsRequest request, CancellationToken cancellationToken)
    {
        var upload = Convert.ToHexString(_versions[Id(request.VersionId)].UploadId);
        var response = new GetManifestPageTicketsResponse();
        response.Tickets.AddRange(request.Indexes.Select(i => new ManifestPageTicket { Index = i, Ticket = Get($"pages/{upload}/{i}", null) }));
        return Task.FromResult(response);
    }

    public Task<GetDownloadTicketsResponse> GetDownloadTicketsAsync(GetDownloadTicketsRequest request, CancellationToken cancellationToken)
    {
        var response = new GetDownloadTicketsResponse();
        var wanted = request.ChunkIds.Select(c => new Hash256(c.Span)).Distinct().Where(id => id != OmitFromTickets).Select(id => (Id: id, Where: _chunks[id])).ToList();
        foreach (var pack in wanted.GroupBy(w => w.Where.Pack))
        {
            // Neighbouring chunks share one range, across gaps of up to 64 KiB (TransferCoordinator.CoalesceGapBytes).
            var sorted = pack.OrderBy(w => w.Where.Entry.Offset).ToList();
            var start = 0;
            for (var i = 1; i <= sorted.Count; i++)
            {
                if (i < sorted.Count && sorted[i].Where.Entry.Offset - (sorted[i - 1].Where.Entry.Offset + sorted[i - 1].Where.Entry.Length) <= 64 * 1024)
                {
                    continue;
                }

                var first = sorted[start].Where.Entry.Offset;
                var last = sorted[i - 1].Where.Entry.Offset + sorted[i - 1].Where.Entry.Length;
                var range = new DownloadRange { VersionId = request.VersionId, Length = (ulong)(last - first), Ticket = Get(pack.Key, (first, last - 1)) };
                range.Chunks.AddRange(sorted.Skip(start).Take(i - start).Select(w => new RangeChunk { ChunkId = ByteString.CopyFrom(w.Id.AsSpan()), Offset = (ulong)(w.Where.Entry.Offset - first), Length = (uint)w.Where.Entry.Length }));
                response.Ranges.Add(range);
                start = i;
            }
        }

        return Task.FromResult(response);
    }

    private static Ticket Get(string key, (long From, long To)? range)
    {
        var t = new Ticket { Method = "GET", Url = "https://store.test/" + key, ExpiresUnixSeconds = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() };
        if (range is { } r)
        {
            t.Headers["Range"] = $"bytes={r.From}-{r.To}";
        }

        return t;
    }

    private static Guid Id(ByteString bytes) => new(bytes.Span, bigEndian: true);

    private HttpResponseMessage Serve(HttpRequestMessage request, string key)
    {
        if (!_objects.TryGetValue(key, out var bytes))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        var (from, to) = (0L, bytes.LongLength - 1);
        var asked = request.Headers.Range?.Ranges.SingleOrDefault();
        var partial = asked is { From: not null, To: not null };
        if (partial)
        {
            (from, to) = (asked!.From!.Value, asked.To!.Value);
        }

        var body = bytes.AsSpan((int)from, (int)(to - from + 1)).ToArray();
        if (CorruptDownloads && body.Length > 0)
        {
            body[body.Length / 2] ^= 0x01;
        }

        Interlocked.Add(ref _getBytes, body.Length);
        var response = new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        if (partial)
        {
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, bytes.LongLength);
        }

        return response;
    }
}

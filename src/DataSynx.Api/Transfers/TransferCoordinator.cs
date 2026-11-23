using System.Buffers.Binary;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Core.Transfer;
using DataSynx.Data.Transfers;
using DataSynx.Data.Usage;
using DataSynx.Storage;
using DataSynx.Storage.Registry;
using Google.Protobuf;
using Npgsql;
using ProtoTicket = DataSynx.Protocol.Transfer.V1.Ticket;

namespace DataSynx.Api.Transfers;

/// <summary>
/// What the transfer and namespace services share (F-4.4): finding a pack's store, issuing tickets, reading and checking a
/// pack's index from its store, confirming manifest pages, and planning download ranges. Clients never learn which
/// provider holds their bytes (GUARDRAILS G3.2): they only ever see tickets.
/// </summary>
public sealed class TransferCoordinator(NpgsqlDataSource db, StoreRegistry registry, UsageMeter meter, TimeProvider time)
{
    /// <summary>How long a ticket is valid (capped by the store's own maximum).</summary>
    public static readonly TimeSpan TicketTtl = TimeSpan.FromHours(1);

    /// <summary>The most entries a pack may have (bounds what the server reads to check one).</summary>
    public const int MaxPackEntries = 65_536;

    /// <summary>Neighbouring chunks in one pack closer than this share a download range.</summary>
    public const long CoalesceGapBytes = 64 * 1024;

    /// <summary>The largest single download range.</summary>
    public const long MaxRangeBytes = 64L * 1024 * 1024;

    /// <summary>The account's write store now.</summary>
    public Task<IBlobStore> WriteStoreAsync(Guid accountId, CancellationToken cancellationToken) => registry.ResolveWriteStoreAsync(accountId, cancellationToken);

    /// <summary>A store by ID (for reading, or writing a pack planned there).</summary>
    public Task<IBlobStore> StoreAsync(string storeId, CancellationToken cancellationToken) => registry.GetAsync(storeId, cancellationToken);

    /// <summary>An upload ticket for an object of exactly this size and checksum.</summary>
    public static async Task<ProtoTicket> UploadTicketAsync(IBlobStore store, string key, long length, BlobChecksum checksum, CancellationToken cancellationToken) =>
        ToProto(await store.CreateUploadTicketAsync(new BlobKey(key), length, checksum, Ttl(store), cancellationToken).ConfigureAwait(false));

    /// <summary>A download ticket for a whole object or one range of it.</summary>
    public static async Task<ProtoTicket> DownloadTicketAsync(IBlobStore store, string key, ByteRange? range, CancellationToken cancellationToken) =>
        ToProto(await store.CreateDownloadTicketAsync(new BlobKey(key), range, Ttl(store), cancellationToken).ConfigureAwait(false));

    private static TimeSpan Ttl(IBlobStore store) => store.Capabilities.MaxTicketTtl < TicketTtl ? store.Capabilities.MaxTicketTtl : TicketTtl;

    /// <summary>
    /// Reads a pack's trailer and index from its store and checks them: the object is there at the planned size, the
    /// trailer's entry count and index hash are the ones the client reported, and the index is well formed (hash,
    /// contiguity, coverage; PackReader). Returns the index as the store has it.
    /// </summary>
    /// <exception cref="TransferRefusedException">Not uploaded (yet), or not the pack the client described.</exception>
    public async Task<PackIndex> ReadPackIndexAsync(PackRecord pack, int reportedEntries, byte[] reportedIndexHash, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var store = await StoreAsync(pack.StoreId, cancellationToken).ConfigureAwait(false);
        var key = new BlobKey(pack.ObjectKey);
        var head = await store.HeadAsync(key, cancellationToken).ConfigureAwait(false);
        if (head is null)
        {
            throw new TransferRefusedException(TransferRefusal.Conflict, "The pack hasn't been uploaded (or the upload didn't complete).");
        }

        if (head.Length != pack.Length)
        {
            throw new TransferRefusedException(TransferRefusal.Invalid, "The uploaded pack isn't the planned size.");
        }

        if (reportedEntries is < 1 or > MaxPackEntries)
        {
            throw new TransferRefusedException(TransferRefusal.Invalid, $"A pack has 1–{MaxPackEntries} chunks.");
        }

        var reader = new StoreRangeReader(store, key, head.Length);
        var trailer = new byte[PackFormat.TrailerSize];
        if (head.Length < PackFormat.TrailerSize)
        {
            throw new TransferRefusedException(TransferRefusal.Invalid, "The uploaded object isn't a pack.");
        }

        await reader.ReadAsync(head.Length - PackFormat.TrailerSize, trailer, cancellationToken).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32LittleEndian(trailer) != reportedEntries || !trailer.AsSpan(4, Hash256.Size).SequenceEqual(reportedIndexHash))
        {
            throw new TransferRefusedException(TransferRefusal.Invalid, "The pack's index isn't the one reported.");
        }

        try
        {
            return await PackReader.ReadIndexAsync(reader, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException e)
        {
            throw new TransferRefusedException(TransferRefusal.Invalid, "The uploaded pack is malformed: " + e.Message);
        }
    }

    /// <summary>Confirms with the store that a version's manifest pages are uploaded at their planned sizes.</summary>
    /// <returns>Whether every page is there.</returns>
    public async Task<bool> VerifyPagesAsync(Guid accountId, Guid versionId, CancellationToken cancellationToken)
    {
        var pages = await TransferLedger.PagesAsync(db, accountId, versionId, null, cancellationToken).ConfigureAwait(false);
        var confirmed = new List<int>();
        foreach (var page in pages.Where(p => !p.Verified))
        {
            var store = await StoreAsync(page.StoreId, cancellationToken).ConfigureAwait(false);
            if (await store.HeadAsync(new BlobKey(page.ObjectKey), cancellationToken).ConfigureAwait(false) is not { } head || head.Length != page.Length)
            {
                return false;
            }

            confirmed.Add(page.Index);
        }

        if (confirmed.Count > 0)
        {
            await TransferLedger.MarkPagesVerifiedAsync(db, accountId, versionId, confirmed, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Download ranges for chunks of a version: neighbouring chunks in one pack share a range, each range gets a ticket
    /// for exactly its bytes, and the bytes are metered as downloads.
    /// </summary>
    public async Task<IReadOnlyList<Protocol.Transfer.V1.DownloadRange>> PlanDownloadsAsync(Guid accountId, Guid versionId, IReadOnlyList<byte[]> chunkIds, CancellationToken cancellationToken, bool throughLink = false)
    {
        var locations = await TransferLedger.LocateAsync(db, accountId, versionId, chunkIds, cancellationToken).ConfigureAwait(false);
        var versionBytes = Id(versionId);
        var ranges = new List<Protocol.Transfer.V1.DownloadRange>();
        long total = 0;
        foreach (var pack in locations.GroupBy(l => (l.PackId, l.StoreId, l.ObjectKey)))
        {
            var store = await StoreAsync(pack.Key.StoreId, cancellationToken).ConfigureAwait(false);
            var group = new List<ChunkLocation>();
            foreach (var chunk in pack.OrderBy(l => l.Offset))
            {
                if (group.Count > 0)
                {
                    var start = group[0].Offset;
                    var end = group[^1].Offset + group[^1].Length;
                    if (chunk.Offset - end > CoalesceGapBytes || chunk.Offset + chunk.Length - start > MaxRangeBytes)
                    {
                        ranges.Add(await RangeAsync(store, pack.Key.ObjectKey, versionBytes, group, cancellationToken).ConfigureAwait(false));
                        total += (long)ranges[^1].Length;
                        group.Clear();
                    }
                }

                group.Add(chunk);
            }

            ranges.Add(await RangeAsync(store, pack.Key.ObjectKey, versionBytes, group, cancellationToken).ConfigureAwait(false));
            total += (long)ranges[^1].Length;
        }

        if (total > 0)
        {
            await meter.RecordTransferAsync(accountId, 0, throughLink ? 0 : total, throughLink ? total : 0, cancellationToken).ConfigureAwait(false);
        }

        return ranges;
    }

    /// <summary>Meters uploaded bytes.</summary>
    public Task RecordUploadAsync(Guid accountId, long bytes, CancellationToken cancellationToken) => meter.RecordTransferAsync(accountId, bytes, 0, 0, cancellationToken);

    private static async Task<Protocol.Transfer.V1.DownloadRange> RangeAsync(IBlobStore store, string key, ByteString versionId, List<ChunkLocation> group, CancellationToken ct)
    {
        var start = group[0].Offset;
        var length = group[^1].Offset + group[^1].Length - start;
        var range = new Protocol.Transfer.V1.DownloadRange
        {
            VersionId = versionId,
            Ticket = await DownloadTicketAsync(store, key, new ByteRange(start, length), ct).ConfigureAwait(false),
            Length = (ulong)length,
        };
        range.Chunks.AddRange(group.Select(c => new Protocol.Transfer.V1.RangeChunk { ChunkId = ByteString.CopyFrom(c.ChunkId), Offset = (ulong)(c.Offset - start), Length = (uint)c.Length }));
        return range;
    }

    /// <summary>The wire form of a ticket.</summary>
    public static ProtoTicket ToProto(TransferTicket t)
    {
        ArgumentNullException.ThrowIfNull(t);
        var ticket = new ProtoTicket { Method = t.Method, Url = t.Url.AbsoluteUri, ExpiresUnixSeconds = t.ExpiresAt.ToUnixTimeSeconds() };
        foreach (var (k, v) in t.Headers)
        {
            ticket.Headers[k] = v;
        }

        return ticket;
    }

    private static ByteString Id(Guid g)
    {
        Span<byte> b = stackalloc byte[16];
        _ = g.TryWriteBytes(b, bigEndian: true, out _);
        return ByteString.CopyFrom(b);
    }

    /// <summary>Random access to a stored object through ranged reads.</summary>
    private sealed class StoreRangeReader(IBlobStore store, BlobKey key, long length) : IRangeReader
    {
        public long Length => length;

        public async ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (destination.Length == 0)
            {
                return;
            }

            await using var s = await store.OpenReadAsync(key, new ByteRange(offset, destination.Length), cancellationToken).ConfigureAwait(false);
            await s.ReadExactlyAsync(destination, cancellationToken).ConfigureAwait(false);
        }
    }
}

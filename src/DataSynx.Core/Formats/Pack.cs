using System.Buffers.Binary;
using DataSynx.Core.Crypto;

namespace DataSynx.Core.Formats;

/// <summary>Location of one chunk envelope inside a pack.</summary>
/// <param name="ChunkId">Chunk ID.</param>
/// <param name="Offset">Byte offset of the envelope within the pack.</param>
/// <param name="Length">Envelope length in bytes.</param>
public readonly record struct PackEntry(Hash256 ChunkId, long Offset, int Length);

/// <summary>A validated pack index.</summary>
public sealed class PackIndex
{
    private readonly Dictionary<Hash256, PackEntry> _byId;

    internal PackIndex(IReadOnlyList<PackEntry> entries)
    {
        Entries = entries;
        _byId = entries.ToDictionary(e => e.ChunkId);
    }

    /// <summary>Entries in offset order.</summary>
    public IReadOnlyList<PackEntry> Entries { get; }

    /// <summary>Total bytes of envelopes (the data region).</summary>
    public long DataLength => Entries.Count == 0 ? 0 : Entries[^1].Offset + Entries[^1].Length;

    /// <summary>Finds a chunk's entry.</summary>
    public bool TryFind(Hash256 chunkId, out PackEntry entry) => _byId.TryGetValue(chunkId, out entry);
}

/// <summary>
/// Pack format v1 (docs/architecture/encryption.md §4.2): chunk envelopes, then a plaintext index, then
/// a fixed trailer. Chunk IDs are already opaque keyed hashes, so the index reveals nothing new, and
/// packs can be compacted and re-indexed without keys.
/// <code>
/// pack    = envelope_0 ‖ … ‖ envelope_{n-1} ‖ index ‖ trailer
/// index   = n × ( chunkId(32) ‖ offset(u64 LE) ‖ length(u32 LE) )        in offset order
/// trailer = entryCount(u32 LE) ‖ BLAKE3(index)(32) ‖ version(1) = 1 ‖ "DSXP"
/// </code>
/// </summary>
public static class PackFormat
{
    /// <summary>Format version.</summary>
    public const byte Version = 1;

    /// <summary>Index entry size.</summary>
    public const int EntrySize = Hash256.Size + 8 + 4;

    /// <summary>Trailer size.</summary>
    public const int TrailerSize = 4 + Hash256.Size + 1 + 4;

    /// <summary>Largest envelope a pack may hold (max chunk + envelope overhead).</summary>
    public const int MaxEnvelopeLength = (64 * 1024 * 1024) + ChunkEnvelope.Overhead;

    internal static ReadOnlySpan<byte> Magic => "DSXP"u8;
}

/// <summary>Writes a pack to a stream: envelopes first, then index and trailer on <see cref="FinishAsync"/>.</summary>
public sealed class PackWriter(Stream output)
{
    private readonly List<PackEntry> _entries = [];
    private readonly HashSet<Hash256> _ids = [];
    private long _offset;
    private bool _finished;

    /// <summary>Number of envelopes added.</summary>
    public int Count => _entries.Count;

    /// <summary>Bytes of envelopes written so far (used to decide when a pack is full).</summary>
    public long DataLength => _offset;

    /// <summary>Appends a chunk envelope.</summary>
    /// <exception cref="ArgumentException">Duplicate chunk ID, or not a valid envelope.</exception>
    public async ValueTask AddAsync(Hash256 chunkId, ReadOnlyMemory<byte> envelope, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        if (envelope.Length > PackFormat.MaxEnvelopeLength)
        {
            throw new ArgumentException("Envelope is too large for a pack.", nameof(envelope));
        }

        ChunkEnvelope.ReadHeader(envelope.Span); // structural validation
        if (!_ids.Add(chunkId))
        {
            throw new ArgumentException($"Chunk {chunkId} is already in this pack.", nameof(chunkId));
        }

        await output.WriteAsync(envelope, cancellationToken).ConfigureAwait(false);
        _entries.Add(new PackEntry(chunkId, _offset, envelope.Length));
        _offset += envelope.Length;
    }

    /// <summary>Writes the index and trailer. The pack is complete after this.</summary>
    public async ValueTask<PackIndex> FinishAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        if (_entries.Count == 0)
        {
            throw new InvalidOperationException("A pack must contain at least one chunk.");
        }

        var index = new byte[_entries.Count * PackFormat.EntrySize];
        for (var i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            var slot = index.AsSpan(i * PackFormat.EntrySize, PackFormat.EntrySize);
            e.ChunkId.CopyTo(slot);
            BinaryPrimitives.WriteUInt64LittleEndian(slot[32..], (ulong)e.Offset);
            BinaryPrimitives.WriteUInt32LittleEndian(slot[40..], (uint)e.Length);
        }

        var trailer = new byte[PackFormat.TrailerSize];
        BinaryPrimitives.WriteUInt32LittleEndian(trailer, (uint)_entries.Count);
        Blake3Hashing.Hash(index).CopyTo(trailer.AsSpan(4));
        trailer[36] = PackFormat.Version;
        PackFormat.Magic.CopyTo(trailer.AsSpan(37));

        await output.WriteAsync(index, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(trailer, cancellationToken).ConfigureAwait(false);
        _finished = true;
        return new PackIndex(_entries.ToArray());
    }
}

/// <summary>Reads packs using range reads only (two to get the index, one per envelope).</summary>
public static class PackReader
{
    /// <summary>Reads and fully validates a pack's index.</summary>
    /// <exception cref="InvalidDataException">Truncated, corrupt or inconsistent pack.</exception>
    public static async ValueTask<PackIndex> ReadIndexAsync(IRangeReader pack, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (pack.Length < PackFormat.TrailerSize + PackFormat.EntrySize + ChunkEnvelope.Overhead)
        {
            throw new InvalidDataException("Pack is too short.");
        }

        var trailer = new byte[PackFormat.TrailerSize];
        await pack.ReadAsync(pack.Length - PackFormat.TrailerSize, trailer, cancellationToken).ConfigureAwait(false);
        if (!trailer.AsSpan(37).SequenceEqual(PackFormat.Magic))
        {
            throw new InvalidDataException("Not a pack (bad trailer magic).");
        }

        if (trailer[36] != PackFormat.Version)
        {
            throw new InvalidDataException($"Unsupported pack version {trailer[36]}.");
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(trailer);
        var indexLength = (long)count * PackFormat.EntrySize;
        if (count == 0 || indexLength > pack.Length - PackFormat.TrailerSize)
        {
            throw new InvalidDataException("Pack index size is inconsistent with the pack length.");
        }

        var index = new byte[indexLength];
        var indexStart = pack.Length - PackFormat.TrailerSize - indexLength;
        await pack.ReadAsync(indexStart, index, cancellationToken).ConfigureAwait(false);
        if (Blake3Hashing.Hash(index) != new Hash256(trailer.AsSpan(4, Hash256.Size)))
        {
            throw new InvalidDataException("Pack index is corrupt (hash mismatch).");
        }

        var entries = new PackEntry[count];
        var ids = new HashSet<Hash256>();
        long expectedOffset = 0;
        for (var i = 0; i < count; i++)
        {
            var slot = index.AsSpan(i * PackFormat.EntrySize, PackFormat.EntrySize);
            var id = new Hash256(slot[..32]);
            var offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(slot[32..]);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(slot[40..]);
            if (offset != expectedOffset)
            {
                throw new InvalidDataException($"Pack entry {i} is not contiguous.");
            }

            if (length < ChunkEnvelope.Overhead || length > PackFormat.MaxEnvelopeLength)
            {
                throw new InvalidDataException($"Pack entry {i} has an invalid length.");
            }

            if (!ids.Add(id))
            {
                throw new InvalidDataException($"Pack entry {i} duplicates a chunk ID.");
            }

            entries[i] = new PackEntry(id, offset, (int)length);
            expectedOffset += length;
        }

        if (expectedOffset != indexStart)
        {
            throw new InvalidDataException("Pack data region doesn't match its index.");
        }

        return new PackIndex(entries);
    }

    /// <summary>Reads one envelope (a single range read) and checks it is structurally an envelope.</summary>
    public static async ValueTask<byte[]> ReadEnvelopeAsync(IRangeReader pack, PackEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var envelope = new byte[entry.Length];
        await pack.ReadAsync(entry.Offset, envelope, cancellationToken).ConfigureAwait(false);
        ChunkEnvelope.ReadHeader(envelope);
        return envelope;
    }
}

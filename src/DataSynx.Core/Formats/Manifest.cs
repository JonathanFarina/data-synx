using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using DataSynx.Core.Crypto;

namespace DataSynx.Core.Formats;

/// <summary>One chunk of a file, in file order.</summary>
public readonly record struct ManifestChunk(Hash256 ChunkId, int Length);

/// <summary>File metadata carried in the (encrypted) manifest.</summary>
/// <param name="Modified">Last-modified time (stored to the millisecond, UTC).</param>
/// <param name="Attributes">POSIX mode bits or Windows file attributes.</param>
/// <param name="ExtendedAttributes">Selected extended attributes (name → value).</param>
public sealed record ManifestMetadata(DateTimeOffset Modified, uint Attributes, IReadOnlyDictionary<string, byte[]> ExtendedAttributes)
{
    /// <summary>Metadata with no extended attributes.</summary>
    public ManifestMetadata(DateTimeOffset modified, uint attributes)
        : this(modified, attributes, new Dictionary<string, byte[]>(StringComparer.Ordinal))
    {
    }
}

/// <summary>Output of <see cref="ManifestWriter.FinishAsync"/>.</summary>
/// <param name="SealedRoot">The encrypted root manifest (stored with the version).</param>
/// <param name="PageCount">Number of sealed pages emitted to the page sink (0 if inline).</param>
public sealed record SealedManifest(byte[] SealedRoot, int PageCount);

/// <summary>A decrypted, validated root manifest.</summary>
public sealed class ManifestRoot
{
    internal ManifestRoot(long fileSize, Hash256 fileHash, ManifestMetadata metadata, long chunkCount, IReadOnlyList<ManifestChunk>? inline, IReadOnlyList<(int Count, Hash256 SealedHash)>? pages)
    {
        FileSize = fileSize;
        FileHash = fileHash;
        Metadata = metadata;
        ChunkCount = chunkCount;
        InlineChunks = inline;
        Pages = pages;
    }

    /// <summary>File size in bytes.</summary>
    public long FileSize { get; }

    /// <summary>Whole-file BLAKE3 hash of the plaintext (verified after download).</summary>
    public Hash256 FileHash { get; }

    /// <summary>File metadata.</summary>
    public ManifestMetadata Metadata { get; }

    /// <summary>Number of chunks.</summary>
    public long ChunkCount { get; }

    /// <summary>Whether chunks are listed in separate pages.</summary>
    public bool IsPaged => Pages is not null;

    /// <summary>Number of pages (0 if inline).</summary>
    public int PageCount => Pages?.Count ?? 0;

    internal IReadOnlyList<ManifestChunk>? InlineChunks { get; }

    internal IReadOnlyList<(int Count, Hash256 SealedHash)>? Pages { get; }
}

/// <summary>
/// File manifest v1 (docs/architecture/encryption.md §4.3), encrypted with the file's manifest key.
/// Small files list their chunks inline. Larger files list them in separately stored pages, so
/// memory stays bounded at about one page for files of any size.
/// </summary>
public static class ManifestFormat
{
    /// <summary>Format version.</summary>
    public const byte Version = 1;

    /// <summary>Bytes per chunk entry.</summary>
    public const int EntrySize = Hash256.Size + 4;

    /// <summary>Chunks per page, and the largest inline list (~1 MiB).</summary>
    public const int ChunksPerPage = 29_000;

    /// <summary>Largest page a reader accepts (bounds memory against a malicious server).</summary>
    public const int MaxChunksPerPage = 100_000;

    /// <summary>Largest total size of extended attributes.</summary>
    public const int MaxExtendedAttributesBytes = 64 * 1024;

    internal static ReadOnlySpan<byte> Magic => "DSXM"u8;

    internal static byte[] RootAad(Guid nodeId, Guid versionId) =>
        [.. "dsx/manifest/v1\0"u8, .. Id(nodeId), .. Id(versionId)];

    internal static byte[] PageAad(Guid nodeId, Guid versionId, int pageIndex)
    {
        var aad = new byte["dsx/manifest-page/v1\0"u8.Length + 36];
        "dsx/manifest-page/v1\0"u8.CopyTo(aad);
        var p = "dsx/manifest-page/v1\0"u8.Length;
        Id(nodeId).CopyTo(aad, p);
        Id(versionId).CopyTo(aad, p + 16);
        BinaryPrimitives.WriteUInt32LittleEndian(aad.AsSpan(p + 32), (uint)pageIndex);
        return aad;
    }

    internal static byte[] Id(Guid id)
    {
        var b = new byte[16];
        if (!id.TryWriteBytes(b, bigEndian: true, out _))
        {
            throw new InvalidOperationException("Could not encode ID.");
        }

        return b;
    }
}

/// <summary>Writes a manifest, emitting sealed pages to a sink as they fill (bounded memory).</summary>
public sealed class ManifestWriter
{
    private readonly SecretBytes _key;
    private readonly Guid _nodeId;
    private readonly Guid _versionId;
    private readonly ManifestMetadata _metadata;
    private readonly Func<int, ReadOnlyMemory<byte>, CancellationToken, ValueTask> _pageSink;
    private readonly int _chunksPerPage;
    private readonly List<ManifestChunk> _buffer = [];
    private readonly List<(int Count, Hash256 Hash)> _pages = [];
    private long _chunkCount;
    private long _fileSize;
    private bool _finished;

    /// <summary>Creates a writer.</summary>
    /// <param name="manifestKey">The file's manifest key.</param>
    /// <param name="nodeId">File node ID (bound into the encryption context).</param>
    /// <param name="versionId">Version ID (bound into the encryption context).</param>
    /// <param name="metadata">File metadata.</param>
    /// <param name="pageSink">Receives each sealed page (index, bytes) to store as a blob.</param>
    public ManifestWriter(SecretBytes manifestKey, Guid nodeId, Guid versionId, ManifestMetadata metadata, Func<int, ReadOnlyMemory<byte>, CancellationToken, ValueTask> pageSink)
        : this(manifestKey, nodeId, versionId, metadata, pageSink, ManifestFormat.ChunksPerPage)
    {
    }

    /// <summary>Writer with a custom page size: golden vectors and tests only.</summary>
    internal ManifestWriter(SecretBytes manifestKey, Guid nodeId, Guid versionId, ManifestMetadata metadata, Func<int, ReadOnlyMemory<byte>, CancellationToken, ValueTask> pageSink, int chunksPerPage)
    {
        ArgumentNullException.ThrowIfNull(manifestKey);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(pageSink);
        ArgumentOutOfRangeException.ThrowIfLessThan(chunksPerPage, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(chunksPerPage, ManifestFormat.MaxChunksPerPage);
        ValidateMetadata(metadata);
        _key = manifestKey;
        _nodeId = nodeId;
        _versionId = versionId;
        _metadata = metadata;
        _pageSink = pageSink;
        _chunksPerPage = chunksPerPage;
    }

    /// <summary>Appends the next chunk in file order.</summary>
    public async ValueTask AddChunkAsync(Hash256 chunkId, int length, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 1);
        _buffer.Add(new ManifestChunk(chunkId, length));
        _chunkCount++;
        _fileSize += length;

        // Once the list can't be inline, emit every full page immediately.
        if (_buffer.Count > _chunksPerPage || (_pages.Count > 0 && _buffer.Count == _chunksPerPage))
        {
            await EmitPageAsync(_chunksPerPage, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Seals the root manifest (emitting the final page if paged).</summary>
    /// <param name="fileHash">Whole-file BLAKE3 hash of the plaintext.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async ValueTask<SealedManifest> FinishAsync(Hash256 fileHash, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        if (_pages.Count > 0 && _buffer.Count > 0)
        {
            await EmitPageAsync(_buffer.Count, cancellationToken).ConfigureAwait(false);
        }

        var body = new MemoryStream();
        body.Write(ManifestFormat.Magic);
        body.WriteByte(ManifestFormat.Version);
        WriteU64(body, (ulong)_fileSize);
        body.Write(fileHash.AsSpan());
        WriteI64(body, _metadata.Modified.ToUnixTimeMilliseconds());
        WriteU32(body, _metadata.Attributes);
        WriteU64(body, (ulong)_chunkCount);
        var xattrs = _metadata.ExtendedAttributes.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
        WriteU16(body, (ushort)xattrs.Count);
        foreach (var (name, value) in xattrs)
        {
            var n = Encoding.UTF8.GetBytes(name);
            WriteU16(body, (ushort)n.Length);
            body.Write(n);
            WriteU32(body, (uint)value.Length);
            body.Write(value);
        }

        if (_pages.Count == 0)
        {
            body.WriteByte(0);
            foreach (var c in _buffer)
            {
                WriteEntry(body, c);
            }
        }
        else
        {
            body.WriteByte(1);
            WriteU32(body, (uint)_pages.Count);
            foreach (var (count, hash) in _pages)
            {
                WriteU32(body, (uint)count);
                body.Write(hash.AsSpan());
            }
        }

        var plain = body.ToArray();
        var sealedRoot = new byte[plain.Length + Aes256Gcm.Overhead];
        Aes256Gcm.Seal(_key, plain, ManifestFormat.RootAad(_nodeId, _versionId), sealedRoot);
        _finished = true;
        _buffer.Clear();
        return new SealedManifest(sealedRoot, _pages.Count);
    }

    private async ValueTask EmitPageAsync(int count, CancellationToken cancellationToken)
    {
        var plain = new byte[count * ManifestFormat.EntrySize];
        for (var i = 0; i < count; i++)
        {
            _buffer[i].ChunkId.CopyTo(plain.AsSpan(i * ManifestFormat.EntrySize));
            BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan((i * ManifestFormat.EntrySize) + 32), (uint)_buffer[i].Length);
        }

        var index = _pages.Count;
        var sealedPage = new byte[plain.Length + Aes256Gcm.Overhead];
        Aes256Gcm.Seal(_key, plain, ManifestFormat.PageAad(_nodeId, _versionId, index), sealedPage);
        _pages.Add((count, Blake3Hashing.Hash(sealedPage)));
        _buffer.RemoveRange(0, count);
        await _pageSink(index, sealedPage, cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateMetadata(ManifestMetadata m)
    {
        if (m.ExtendedAttributes.Count > ushort.MaxValue)
        {
            throw new ArgumentException("Too many extended attributes.", nameof(m));
        }

        var total = 0;
        foreach (var (name, value) in m.ExtendedAttributes)
        {
            var nameBytes = Encoding.UTF8.GetByteCount(name);
            if (nameBytes is 0 or > 255)
            {
                throw new ArgumentException("Extended attribute names must be 1–255 UTF-8 bytes.", nameof(m));
            }

            total += nameBytes + value.Length;
        }

        if (total > ManifestFormat.MaxExtendedAttributesBytes)
        {
            throw new ArgumentException("Extended attributes exceed 64 KiB.", nameof(m));
        }
    }

    private static void WriteEntry(Stream s, ManifestChunk c)
    {
        s.Write(c.ChunkId.AsSpan());
        WriteU32(s, (uint)c.Length);
    }

    private static void WriteU16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteU32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteU64(Stream s, ulong v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteI64(Stream s, long v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, v);
        s.Write(b);
    }
}

/// <summary>Reads manifests: the root first, then chunks (fetching pages one at a time).</summary>
public static class ManifestReader
{
    /// <summary>Decrypts and validates the root manifest.</summary>
    /// <exception cref="InvalidDataException">Wrong key or context, tampered, or malformed.</exception>
    public static ManifestRoot OpenRoot(SecretBytes manifestKey, Guid nodeId, Guid versionId, ReadOnlySpan<byte> sealedRoot)
    {
        var plain = new byte[Math.Max(0, sealedRoot.Length - Aes256Gcm.Overhead)];
        if (!Aes256Gcm.TryOpen(manifestKey, sealedRoot, ManifestFormat.RootAad(nodeId, versionId), plain, out _))
        {
            throw new InvalidDataException("Manifest failed authentication (wrong key, file or version, or tampered).");
        }

        var r = new Cursor(plain);
        if (!r.Take(4).SequenceEqual(ManifestFormat.Magic) || r.U8() != ManifestFormat.Version)
        {
            throw new InvalidDataException("Not a v1 manifest.");
        }

        var fileSize = checked((long)r.U64());
        var fileHash = new Hash256(r.Take(32));
        var modified = DateTimeOffset.FromUnixTimeMilliseconds(r.I64());
        var attributes = r.U32();
        var chunkCount = checked((long)r.U64());
        var xattrCount = r.U16();
        var xattrs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var i = 0; i < xattrCount; i++)
        {
            var name = Encoding.UTF8.GetString(r.Take(r.U16()));
            var value = r.Take(checked((int)r.U32())).ToArray();
            if (!xattrs.TryAdd(name, value))
            {
                throw new InvalidDataException("Duplicate extended attribute.");
            }
        }

        var metadata = new ManifestMetadata(modified, attributes, xattrs);
        var layout = r.U8();
        if (layout == 0)
        {
            if (chunkCount > ManifestFormat.MaxChunksPerPage)
            {
                throw new InvalidDataException("Inline manifest is too large.");
            }

            var chunks = new ManifestChunk[chunkCount];
            long total = 0;
            for (var i = 0; i < chunkCount; i++)
            {
                chunks[i] = ReadEntry(ref r);
                total += chunks[i].Length;
            }

            r.End();
            CheckTotals(total, fileSize, chunkCount, chunkCount);
            return new ManifestRoot(fileSize, fileHash, metadata, chunkCount, chunks, null);
        }

        if (layout != 1)
        {
            throw new InvalidDataException("Unknown manifest layout.");
        }

        var pageCount = checked((int)r.U32());
        var pages = new List<(int, Hash256)>(pageCount);
        long listed = 0;
        for (var i = 0; i < pageCount; i++)
        {
            var count = checked((int)r.U32());
            if (count is < 1 or > ManifestFormat.MaxChunksPerPage)
            {
                throw new InvalidDataException("Invalid manifest page size.");
            }

            pages.Add((count, new Hash256(r.Take(32))));
            listed += count;
        }

        r.End();
        if (listed != chunkCount || pageCount == 0)
        {
            throw new InvalidDataException("Manifest page counts don't add up.");
        }

        return new ManifestRoot(fileSize, fileHash, metadata, chunkCount, null, pages);
    }

    /// <summary>
    /// Enumerates every chunk in file order, fetching and verifying one page at a time. After the last
    /// chunk it checks the lengths add up to the file size.
    /// </summary>
    /// <param name="manifestKey">The file's manifest key.</param>
    /// <param name="nodeId">File node ID.</param>
    /// <param name="versionId">Version ID.</param>
    /// <param name="root">The opened root.</param>
    /// <param name="fetchPage">Fetches sealed page <c>i</c> (e.g. from blob storage).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async IAsyncEnumerable<ManifestChunk> ReadChunksAsync(
        SecretBytes manifestKey,
        Guid nodeId,
        Guid versionId,
        ManifestRoot root,
        Func<int, CancellationToken, ValueTask<byte[]>> fetchPage,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(fetchPage);
        if (root.InlineChunks is { } inline)
        {
            foreach (var c in inline)
            {
                yield return c;
            }

            yield break;
        }

        long total = 0;
        for (var i = 0; i < root.Pages!.Count; i++)
        {
            var (count, expectedHash) = root.Pages[i];
            var chunks = await OpenPageAsync(manifestKey, nodeId, versionId, i, count, expectedHash, fetchPage, cancellationToken).ConfigureAwait(false);
            foreach (var c in chunks)
            {
                total += c.Length;
                yield return c;
            }
        }

        CheckTotals(total, root.FileSize, root.ChunkCount, root.ChunkCount);
    }

    private static async ValueTask<ManifestChunk[]> OpenPageAsync(SecretBytes key, Guid nodeId, Guid versionId, int index, int count, Hash256 expectedHash, Func<int, CancellationToken, ValueTask<byte[]>> fetchPage, CancellationToken ct)
    {
        var sealedPage = await fetchPage(index, ct).ConfigureAwait(false);
        if (Blake3Hashing.Hash(sealedPage) != expectedHash)
        {
            throw new InvalidDataException($"Manifest page {index} doesn't match the root (substituted or corrupt).");
        }

        var plain = new byte[count * ManifestFormat.EntrySize];
        if (sealedPage.Length != plain.Length + Aes256Gcm.Overhead ||
            !Aes256Gcm.TryOpen(key, sealedPage, ManifestFormat.PageAad(nodeId, versionId, index), plain, out _))
        {
            throw new InvalidDataException($"Manifest page {index} failed authentication.");
        }

        var r = new Cursor(plain);
        var chunks = new ManifestChunk[count];
        for (var i = 0; i < count; i++)
        {
            chunks[i] = ReadEntry(ref r);
        }

        return chunks;
    }

    private static ManifestChunk ReadEntry(ref Cursor r)
    {
        var id = new Hash256(r.Take(32));
        var length = r.U32();
        if (length is 0 or > int.MaxValue)
        {
            throw new InvalidDataException("Invalid chunk length in manifest.");
        }

        return new ManifestChunk(id, (int)length);
    }

    private static void CheckTotals(long total, long fileSize, long seen, long expected)
    {
        if (total != fileSize || seen != expected)
        {
            throw new InvalidDataException("Manifest chunk lengths don't add up to the file size.");
        }
    }

    private ref struct Cursor(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos;

        public ReadOnlySpan<byte> Take(int n)
        {
            if (n < 0 || _pos + n > _data.Length)
            {
                throw new InvalidDataException("Manifest is truncated.");
            }

            var s = _data.Slice(_pos, n);
            _pos += n;
            return s;
        }

        public byte U8() => Take(1)[0];

        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

        public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

        public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

        public readonly void End()
        {
            if (_pos != _data.Length)
            {
                throw new InvalidDataException("Manifest has trailing data.");
            }
        }
    }
}

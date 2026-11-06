using System.Text.Json;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;

namespace DataSynx.Core.Tests.Formats;

public sealed class ManifestTests
{
    private static readonly JsonElement Golden =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "manifest-v1.json"))).RootElement;

    private static readonly Guid Node = Guid.Parse("018f2c1e-0000-7000-8000-00000000aa01");
    private static readonly Guid Ver = Guid.Parse("018f2c1e-0000-7000-8000-00000000bb01");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> CaseNames()
    {
        var d = new TheoryData<string>();
        foreach (var c in Golden.GetProperty("cases").EnumerateArray())
        {
            d.Add(c.GetProperty("name").GetString()!);
        }

        return d;
    }

    private sealed record GoldenCase(
        byte[] Key, Guid NodeId, Guid VersionId, long FileSize, Hash256 FileHash, long Mtime, uint Attributes,
        Dictionary<string, byte[]> Xattrs, List<ManifestChunk> Chunks, byte[] SealedRoot, List<byte[]> SealedPages, int PageSize);

    private static GoldenCase Case(string name)
    {
        var c = Golden.GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);
        var pages = c.GetProperty("sealedPages").EnumerateArray().Select(p => Convert.FromHexString(p.GetString()!)).ToList();
        return new GoldenCase(
            Convert.FromHexString(c.GetProperty("key").GetString()!),
            Guid.Parse(c.GetProperty("nodeId").GetString()!),
            Guid.Parse(c.GetProperty("versionId").GetString()!),
            c.GetProperty("fileSize").GetInt64(),
            Hash256.Parse(c.GetProperty("fileHash").GetString()!),
            c.GetProperty("mtimeUnixMs").GetInt64(),
            c.GetProperty("attributes").GetUInt32(),
            c.GetProperty("xattrs").EnumerateArray().ToDictionary(
                x => x.GetProperty("name").GetString()!, x => Convert.FromHexString(x.GetProperty("value").GetString()!), StringComparer.Ordinal),
            [.. c.GetProperty("chunks").EnumerateArray().Select(x => new ManifestChunk(Hash256.Parse(x.GetProperty("chunkId").GetString()!), x.GetProperty("length").GetInt32()))],
            Convert.FromHexString(c.GetProperty("sealedRoot").GetString()!),
            pages,
            pages.Count == 0 ? ManifestFormat.ChunksPerPage : (pages[0].Length - Aes256Gcm.Overhead) / ManifestFormat.EntrySize);
    }

    private static async Task<List<ManifestChunk>> ReadAll(SecretBytes key, Guid node, Guid ver, ManifestRoot root, List<byte[]> pages)
    {
        var list = new List<ManifestChunk>();
        await foreach (var c in ManifestReader.ReadChunksAsync(key, node, ver, root, (i, _) => ValueTask.FromResult(pages[i]), Ct))
        {
            list.Add(c);
        }

        return list;
    }

    private static byte[] Open(SecretBytes key, byte[] sealedData, byte[] aad)
    {
        var plain = new byte[sealedData.Length - Aes256Gcm.Overhead];
        Assert.True(Aes256Gcm.TryOpen(key, sealedData, aad, plain, out _));
        return plain;
    }

    private static async Task<(SealedManifest Sealed, List<byte[]> Pages)> Write(
        SecretBytes key, IEnumerable<ManifestChunk> chunks, ManifestMetadata? meta = null, int pageSize = ManifestFormat.ChunksPerPage, Guid? node = null, Guid? ver = null)
    {
        var pages = new List<byte[]>();
        var w = new ManifestWriter(key, node ?? Node, ver ?? Ver, meta ?? new ManifestMetadata(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000), 0x81A4), (i, p, _) =>
        {
            Assert.Equal(pages.Count, i);
            pages.Add(p.ToArray());
            return ValueTask.CompletedTask;
        }, pageSize);
        foreach (var c in chunks)
        {
            await w.AddChunkAsync(c.ChunkId, c.Length, Ct);
        }

        var s = await w.FinishAsync(Hash256.Parse(new string('a', 64)), Ct);
        return (s, pages);
    }

    private static List<ManifestChunk> Chunks(int n, int seed = 1)
    {
        var rng = new Random(seed);
        var list = new List<ManifestChunk>(n);
        var id = new byte[32];
        for (var i = 0; i < n; i++)
        {
            rng.NextBytes(id);
            list.Add(new ManifestChunk(new Hash256(id), rng.Next(512 * 1024, 8 * 1024 * 1024)));
        }

        return list;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task Reader_opens_reference_manifests(string name)
    {
        var g = Case(name);
        using var key = SecretBytes.CopyOf(g.Key);
        var root = ManifestReader.OpenRoot(key, g.NodeId, g.VersionId, g.SealedRoot);

        Assert.Equal(g.FileSize, root.FileSize);
        Assert.Equal(g.FileHash, root.FileHash);
        Assert.Equal(g.Mtime, root.Metadata.Modified.ToUnixTimeMilliseconds());
        Assert.Equal(g.Attributes, root.Metadata.Attributes);
        Assert.Equal(g.Xattrs.Keys.Order(StringComparer.Ordinal), root.Metadata.ExtendedAttributes.Keys.Order(StringComparer.Ordinal));
        foreach (var (k, v) in g.Xattrs)
        {
            Assert.Equal(v, root.Metadata.ExtendedAttributes[k]);
        }

        Assert.Equal(g.Chunks.Count, root.ChunkCount);
        Assert.Equal(g.SealedPages.Count, root.PageCount);
        Assert.Equal(g.Chunks, await ReadAll(key, g.NodeId, g.VersionId, root, g.SealedPages));
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task Writer_produces_the_reference_plaintext(string name)
    {
        // Nonces are random, so compare decrypted bodies: pages byte-for-byte; the root byte-for-byte
        // except the page-hash table (hashes cover ciphertext, which differs by nonce).
        var g = Case(name);
        using var key = SecretBytes.CopyOf(g.Key);
        var meta = new ManifestMetadata(DateTimeOffset.FromUnixTimeMilliseconds(g.Mtime), g.Attributes, g.Xattrs);
        var (s, pages) = await Write(key, g.Chunks, meta, g.PageSize, g.NodeId, g.VersionId);
        Assert.Equal(g.SealedPages.Count, s.PageCount);
        Assert.Equal(g.SealedRoot.Length, s.SealedRoot.Length);
        for (var i = 0; i < pages.Count; i++)
        {
            var aad = ManifestFormat.PageAad(g.NodeId, g.VersionId, i);
            Assert.Equal(Open(key, g.SealedPages[i], aad), Open(key, pages[i], aad));
        }

        var rootAad = ManifestFormat.RootAad(g.NodeId, g.VersionId);
        var expected = Open(key, g.SealedRoot, rootAad);
        var actual = Open(key, s.SealedRoot, rootAad);
        var fh = actual.AsSpan(13, 32);
        fh.CopyTo(expected.AsSpan(13, 32)); // file hash: the test writer uses a fixed one
        if (pages.Count > 0)
        {
            for (var i = 0; i < pages.Count; i++)
            {
                var off = expected.Length - ((pages.Count - i) * 36) + 4;
                Assert.Equal(Blake3Hashing.Hash(pages[i]).AsSpan().ToArray(), actual.AsSpan(off, 32).ToArray());
                actual.AsSpan(off, 32).CopyTo(expected.AsSpan(off, 32));
            }
        }

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(ManifestFormat.ChunksPerPage)]
    public async Task Small_files_are_inline(int n)
    {
        using var key = SecretBytes.Random(32);
        var chunks = Chunks(n);
        var (s, pages) = await Write(key, chunks);
        Assert.Equal(0, s.PageCount);
        Assert.Empty(pages);
        var root = ManifestReader.OpenRoot(key, Node, Ver, s.SealedRoot);
        Assert.False(root.IsPaged);
        Assert.Equal(chunks.Sum(c => (long)c.Length), root.FileSize);
        Assert.Equal(chunks, await ReadAll(key, Node, Ver, root, pages));
    }

    [Theory]
    [InlineData(ManifestFormat.ChunksPerPage + 1, 2)]
    [InlineData(ManifestFormat.ChunksPerPage * 2, 2)]
    [InlineData((ManifestFormat.ChunksPerPage * 3) + 7, 4)]
    public async Task Large_files_are_paged(int n, int expectedPages)
    {
        using var key = SecretBytes.Random(32);
        var chunks = Chunks(n);
        var (s, pages) = await Write(key, chunks);
        Assert.Equal(expectedPages, s.PageCount);
        Assert.All(pages, p => Assert.True(p.Length <= (ManifestFormat.ChunksPerPage * ManifestFormat.EntrySize) + Aes256Gcm.Overhead));
        var root = ManifestReader.OpenRoot(key, Node, Ver, s.SealedRoot);
        Assert.True(root.IsPaged);
        Assert.Equal(chunks, await ReadAll(key, Node, Ver, root, pages));
    }

    [Fact]
    public async Task Million_chunk_manifest_round_trips_in_bounded_memory()
    {
        // ~2 TB file at 2 MiB average. Neither side may hold the whole chunk list.
        const int n = 1_000_000;
        using var key = SecretBytes.Random(32);
        var rng = new Random(7);
        var id = new byte[32];
        var pages = new List<byte[]>();
        var w = new ManifestWriter(key, Node, Ver, new ManifestMetadata(DateTimeOffset.UnixEpoch, 0), (_, p, _) =>
        {
            pages.Add(p.ToArray());
            return ValueTask.CompletedTask;
        });
        long size = 0;
        GC.Collect();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < n; i++)
        {
            rng.NextBytes(id);
            var len = 1 + (i % 4_000_000);
            size += len;
            await w.AddChunkAsync(new Hash256(id), len, Ct);
        }

        var s = await w.FinishAsync(default, Ct);
        var writerAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var pageBytes = pages.Sum(p => (long)p.Length);
        Assert.Equal((n + ManifestFormat.ChunksPerPage - 1) / ManifestFormat.ChunksPerPage, s.PageCount);
        Assert.True(s.SealedRoot.Length < 4096, $"root is {s.SealedRoot.Length} bytes");

        // Writer: page output + per-chunk Hash256 copies + bounded buffer; no O(n) list retained.
        Assert.True(writerAllocated < (pageBytes * 3) + (n * 120L), $"writer allocated {writerAllocated:N0}");

        var root = ManifestReader.OpenRoot(key, Node, Ver, s.SealedRoot);
        Assert.Equal(size, root.FileSize);

        // Reader: pages are fetched lazily (never more than one ahead of the consumer) and a consumed
        // page is not retained. Each fetch hands out a fresh copy we hold only weakly.
        var fetched = new List<WeakReference<byte[]>>();
        long count = 0;
        long total = 0;
        rng = new Random(7);
        await foreach (var c in ManifestReader.ReadChunksAsync(key, Node, Ver, root, (i, _) =>
        {
            var copy = (byte[])pages[i].Clone();
            fetched.Add(new WeakReference<byte[]>(copy));
            return ValueTask.FromResult(copy);
        }, Ct))
        {
            rng.NextBytes(id);
            if (c.ChunkId != new Hash256(id))
            {
                Assert.Fail($"chunk {count} differs");
            }

            count++;
            total += c.Length;
            Assert.Equal((count + ManifestFormat.ChunksPerPage - 1) / ManifestFormat.ChunksPerPage, fetched.Count);
            if (count % (ManifestFormat.ChunksPerPage * 5) == 0)
            {
                CollectFully();
                var alive = fetched.Take(fetched.Count - 1).Count(w => w.TryGetTarget(out _));
                Assert.True(alive == 0, $"{alive} consumed pages still alive at chunk {count}");
            }
        }

        Assert.Equal(n, count);
        Assert.Equal(size, total);
    }

    private static void CollectFully()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    [Fact]
    public async Task Root_is_bound_to_key_node_and_version()
    {
        using var key = SecretBytes.Random(32);
        using var other = SecretBytes.Random(32);
        var (s, _) = await Write(key, Chunks(3));
        Assert.Throws<InvalidDataException>(() => ManifestReader.OpenRoot(other, Node, Ver, s.SealedRoot));
        Assert.Throws<InvalidDataException>(() => ManifestReader.OpenRoot(key, Guid.NewGuid(), Ver, s.SealedRoot));
        Assert.Throws<InvalidDataException>(() => ManifestReader.OpenRoot(key, Node, Guid.NewGuid(), s.SealedRoot));
        var tampered = (byte[])s.SealedRoot.Clone();
        tampered[^20] ^= 1;
        Assert.Throws<InvalidDataException>(() => ManifestReader.OpenRoot(key, Node, Ver, tampered));
        Assert.Throws<InvalidDataException>(() => ManifestReader.OpenRoot(key, Node, Ver, s.SealedRoot.AsSpan(0, 10)));
    }

    public static TheoryData<string> PageAttacks() => ["swap", "reorder", "drop-last", "from-other-version", "duplicate", "flip-bit"];

    [Theory]
    [MemberData(nameof(PageAttacks))]
    public async Task Page_tampering_is_detected(string attack)
    {
        using var key = SecretBytes.Random(32);
        var chunks = Chunks(10);
        var (s, pages) = await Write(key, chunks, pageSize: 3);
        var root = ManifestReader.OpenRoot(key, Node, Ver, s.SealedRoot);
        Assert.Equal(4, pages.Count);

        var otherVer = Guid.NewGuid();
        var (_, otherPages) = await Write(key, chunks, pageSize: 3, ver: otherVer);
        var bad = attack switch
        {
            "swap" => [pages[1], pages[0], pages[2], pages[3]],
            "reorder" => [pages[0], pages[2], pages[1], pages[3]],
            "drop-last" => [pages[0], pages[1], pages[2], pages[2]],
            "from-other-version" => [pages[0], otherPages[1], pages[2], pages[3]],
            "duplicate" => [pages[0], pages[0], pages[2], pages[3]],
            "flip-bit" => pages.Select((p, i) => i == 2 ? Flip(p) : p).ToList(),
            _ => throw new ArgumentOutOfRangeException(nameof(attack)),
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAll(key, Node, Ver, root, bad));
    }

    [Fact]
    public async Task Page_with_a_correct_hash_but_wrong_context_is_rejected()
    {
        // A page from another version with the same chunk list: hash differs (nonce), and even
        // if a root listed its hash, the AAD binds page index and version.
        using var key = SecretBytes.Random(32);
        var chunks = Chunks(6);
        var (s, pages) = await Write(key, chunks, pageSize: 3);
        var root = ManifestReader.OpenRoot(key, Node, Ver, s.SealedRoot);
        var aad = ManifestFormat.PageAad(Node, Ver, 0);
        Assert.False(Aes256Gcm.TryOpen(key, pages[1], aad, new byte[pages[1].Length - Aes256Gcm.Overhead], out _));
        Assert.Equal(chunks, await ReadAll(key, Node, Ver, root, pages));
    }

    [Fact]
    public void Metadata_limits_are_enforced()
    {
        using var key = SecretBytes.Random(32);
        ValueTask Sink(int i, ReadOnlyMemory<byte> p, CancellationToken ct) => ValueTask.CompletedTask;
        var big = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["user.big"] = new byte[(64 * 1024) + 1] };
        Assert.Throws<ArgumentException>(() => new ManifestWriter(key, Node, Ver, new ManifestMetadata(DateTimeOffset.UnixEpoch, 0, big), Sink));
        var longName = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [new string('x', 256)] = [] };
        Assert.Throws<ArgumentException>(() => new ManifestWriter(key, Node, Ver, new ManifestMetadata(DateTimeOffset.UnixEpoch, 0, longName), Sink));
        var empty = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [string.Empty] = [] };
        Assert.Throws<ArgumentException>(() => new ManifestWriter(key, Node, Ver, new ManifestMetadata(DateTimeOffset.UnixEpoch, 0, empty), Sink));
    }

    [Fact]
    public async Task Writer_rejects_bad_input_and_reuse()
    {
        using var key = SecretBytes.Random(32);
        var w = new ManifestWriter(key, Node, Ver, new ManifestMetadata(DateTimeOffset.UnixEpoch, 0), (_, _, _) => ValueTask.CompletedTask);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => w.AddChunkAsync(default, 0, Ct).AsTask());
        await w.FinishAsync(default, Ct);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => w.AddChunkAsync(default, 1, Ct).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => w.FinishAsync(default, Ct).AsTask());
    }

    [Fact]
    public async Task Metadata_round_trips()
    {
        using var key = SecretBytes.Random(32);
        var x = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["user.ü"] = [1, 2, 3], ["a"] = [] };
        var mtime = DateTimeOffset.FromUnixTimeMilliseconds(-1234567); // before 1970
        var (s, _) = await Write(key, Chunks(2), new ManifestMetadata(mtime, 0x20, x));
        var root = ManifestReader.OpenRoot(key, Node, Ver, s.SealedRoot);
        Assert.Equal(mtime, root.Metadata.Modified);
        Assert.Equal(0x20u, root.Metadata.Attributes);
        Assert.Equal([1, 2, 3], root.Metadata.ExtendedAttributes["user.ü"]);
        Assert.Empty(root.Metadata.ExtendedAttributes["a"]);
    }

    private static byte[] Flip(byte[] p)
    {
        var c = (byte[])p.Clone();
        c[c.Length / 2] ^= 0x40;
        return c;
    }
}

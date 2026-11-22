using System.Diagnostics;
using System.Net;
using DataSynx.Core.Chunking;
using DataSynx.Core.Compression;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Transfer.Upload;

namespace DataSynx.Transfer.Tests;

/// <summary>The upload pipeline (F-5.5).</summary>
public sealed class UploadPipelineTests : IDisposable
{
    private static readonly ManifestMetadata Meta = new(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero), 0);
    private readonly NodeKey _node = NodeKey.Create(Guid.CreateVersion7(), NodeKind.File);
    private readonly FileKeys _keys;

    public UploadPipelineTests() => _keys = _node.DeriveFileKeys();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _keys.Dispose();
        _node.Dispose();
    }

    private static (UploadPipeline Pipeline, HttpClient Http) Pipeline(FakeTransferService service, UploadOptions? options = null)
    {
        var http = new HttpClient(service, disposeHandler: false);
        return (new UploadPipeline(service, new TicketExecutor(http), options), http);
    }

    /// <summary>Half random, half text-like: some chunks compress, some don't.</summary>
    private static byte[] Content(int length, int seed)
    {
        var data = new byte[length];
        var random = new Random(seed);
        random.NextBytes(data.AsSpan(0, length / 2));
        for (var i = length / 2; i < length; i++)
        {
            data[i] = (byte)"the quick brown fox jumps over the lazy dog "[(i * 7 + random.Next(3)) % 44];
        }

        return data;
    }

    /// <summary>Reads a version back from the store: manifest, then each chunk's envelope, opened and decompressed.</summary>
    private async Task<byte[]> ReadBackAsync(FakeTransferService service, UploadedVersion version)
    {
        var root = ManifestReader.OpenRoot(_keys.ManifestKey, _node.NodeId, version.VersionId, version.SealedRoot);
        Assert.Equal(version.Size, root.FileSize);
        Assert.Equal(version.FileHash, root.FileHash);
        using var output = new MemoryStream();
        using var decompressor = new ChunkDecompressor();
        await foreach (var chunk in ManifestReader.ReadChunksAsync(_keys.ManifestKey, _node.NodeId, version.VersionId, root, (i, _) => ValueTask.FromResult(service.Page(version.UploadId, i)), Ct))
        {
            var envelope = service.Envelope(chunk.ChunkId);
            using var chunkKey = _keys.DeriveChunkKey(chunk.ChunkId);
            var payload = new byte[envelope.Length];
            Assert.True(ChunkEnvelope.TryOpen(chunkKey, chunk.ChunkId, envelope, payload, out var written, out var header));
            var plain = header.Compressed ? Decompress(decompressor, payload.AsSpan(0, written), chunk.Length) : payload.AsSpan(0, written).ToArray();
            Assert.Equal(chunk.Length, plain.Length);
            Assert.Equal(chunk.ChunkId, _keys.ComputeChunkId(plain));
            output.Write(plain);
        }

        return output.ToArray();
    }

    private static byte[] Decompress(ChunkDecompressor d, ReadOnlySpan<byte> compressed, int length)
    {
        var plain = new byte[length];
        d.Decompress(compressed, plain); // throws unless it fills exactly this many bytes
        return plain;
    }

    [Fact]
    public async Task A_file_goes_up_in_packs_and_reads_back_byte_for_byte()
    {
        var data = Content(24 * 1024 * 1024, 1);
        var service = new FakeTransferService();
        var (pipeline, http) = Pipeline(service, new UploadOptions { PackBytes = 4 * 1024 * 1024, BatchBytes = 3 * 1024 * 1024 });
        using var _ = http;
        using var __ = pipeline;
        var versionId = Guid.CreateVersion7();

        var version = await pipeline.UploadAsync(new MemoryStream(data), _keys, _node.NodeId, versionId, Meta, cancellationToken: Ct);

        Assert.Equal((versionId, (long)data.Length), (version.VersionId, version.Size));
        Assert.Equal(Blake3Hashing.Hash(data), version.FileHash);
        Assert.True(version.PacksUploaded >= 3, $"{version.PacksUploaded} packs");
        Assert.Equal(service.PutBytes, version.BytesUploaded);
        Assert.True(version.BytesUploaded < data.Length, "The text half should have compressed.");
        Assert.Equal(data, await ReadBackAsync(service, version));

        // The chunk set the version declares is exactly its distinct chunks.
        var ids = StreamChunker.ChunkLengths(data).Aggregate((Offset: 0, Ids: new List<Hash256>()), (acc, len) =>
        {
            acc.Ids.Add(_keys.ComputeChunkId(data.AsSpan(acc.Offset, len)));
            return (acc.Offset + len, acc.Ids);
        }).Ids;
        Assert.Equal(ids.Distinct().Count(), version.ChunkCount);
        Assert.Equal(ChunkSet.Digest(ids), version.ChunkSetDigest);
        Assert.Equal(0, version.PageCount);
    }

    [Fact]
    public async Task Chunks_the_server_already_has_are_never_sent_again()
    {
        var data = Content(12 * 1024 * 1024, 2);
        var service = new FakeTransferService();
        var (pipeline, http) = Pipeline(service, new UploadOptions { PackBytes = 4 * 1024 * 1024 });
        using var _ = http;
        using var __ = pipeline;
        await pipeline.UploadAsync(new MemoryStream(data), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct);
        var chunks = service.Chunks;

        // The same content again: nothing goes up.
        var again = await pipeline.UploadAsync(new MemoryStream(data), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct);
        Assert.Equal((0L, 0), (again.BytesUploaded, again.PacksUploaded));
        Assert.Equal(data, await ReadBackAsync(service, again));

        // One byte changed in the middle: only the chunk(s) around it, never the unchanged chunks packed beside them.
        data[data.Length / 2] ^= 0xFF;
        var confirmed = service.ConfirmedEntries;
        var edited = await pipeline.UploadAsync(new MemoryStream(data), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct);
        Assert.InRange(service.Chunks - chunks, 1, 2);
        Assert.Equal(service.Chunks - chunks, service.ConfirmedEntries - confirmed);
        Assert.InRange(edited.BytesUploaded, 1, ChunkerParameters.Default.MaxSize * 2L + 4096);
        Assert.True(edited.BytesUploaded < data.Length / 3, $"{edited.BytesUploaded} bytes sent for a one-byte edit"); // not the packs around it
        Assert.Equal(data, await ReadBackAsync(service, edited));
    }

    [Fact]
    public async Task A_pack_whose_chunks_arrived_meanwhile_isnt_sent()
    {
        // Another device stored the same chunks between "which are missing?" and the pack's ticket.
        var service = new FakeTransferService { ChunksArriveBeforeTickets = true };
        var (pipeline, http) = Pipeline(service);
        using var _ = http;
        using var __ = pipeline;
        var version = await pipeline.UploadAsync(new MemoryStream(Content(3 * 1024 * 1024, 11)), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct);
        Assert.Equal((0L, 0), (version.BytesUploaded, version.PacksUploaded));
        Assert.Equal(0, service.Puts);
    }

    [Fact]
    public async Task A_chunk_repeated_within_a_file_goes_up_once()
    {
        // Content-defined boundaries resynchronise within a chunk or two, so with small chunks the repeats cost almost nothing.
        var block = Content(4 * 1024 * 1024, 3);
        var data = block.Concat(Content(1024 * 1024, 4)).Concat(block).Concat(block).ToArray();
        var service = new FakeTransferService();
        var (pipeline, http) = Pipeline(service, new UploadOptions { Chunker = new ChunkerParameters(16 * 1024, 64 * 1024, 256 * 1024, 2) });
        using var _ = http;
        using var __ = pipeline;

        var version = await pipeline.UploadAsync(new MemoryStream(data), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct);

        Assert.True(version.BytesUploaded < (block.Length * 1.25) + (1024 * 1024), $"{version.BytesUploaded} bytes for a {data.Length}-byte file of repeats");
        Assert.Equal(Blake3Hashing.Hash(data), version.FileHash); // the whole file, repeats included
        Assert.Equal(data.Length, version.Size);
        Assert.Equal(data, await ReadBackAsync(service, version));
    }

    [Fact]
    public async Task An_empty_file_needs_no_packs()
    {
        var service = new FakeTransferService();
        var (pipeline, http) = Pipeline(service);
        using var _ = http;
        using var __ = pipeline;
        var version = await pipeline.UploadAsync(new MemoryStream(), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct);
        Assert.Equal((0L, 0, 0L), (version.Size, version.PacksUploaded, version.ChunkCount));
        Assert.Equal(ChunkSet.Digest(Array.Empty<Hash256>()), version.ChunkSetDigest);
        Assert.Empty(await ReadBackAsync(service, version));
    }

    [Fact]
    public async Task A_file_with_more_chunks_than_one_manifest_holds_gets_a_paged_manifest()
    {
        var data = Content(6 * 1024 * 1024, 5);
        var service = new FakeTransferService();
        var tiny = new ChunkerParameters(64, 128, 256, 2);
        var (pipeline, http) = Pipeline(service, new UploadOptions { Chunker = tiny, PackBytes = 1024 * 1024 });
        using var _ = http;
        using var __ = pipeline;

        var version = await pipeline.UploadAsync(new MemoryStream(data), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct);

        Assert.True(version.PageCount >= 2, $"{version.PageCount} pages for {version.ChunkCount} chunks");
        Assert.Equal(data, await ReadBackAsync(service, version));
    }

    [Fact]
    public async Task Packs_never_exceed_what_the_store_accepts()
    {
        var data = Content(10 * 1024 * 1024, 6);
        var service = new FakeTransferService { MaxPackBytes = 3 * 1024 * 1024 };
        var small = new ChunkerParameters(256 * 1024, 512 * 1024, 1024 * 1024, 2);
        var (pipeline, http) = Pipeline(service, new UploadOptions { PackBytes = 64 * 1024 * 1024, Chunker = small });
        using var _ = http;
        using var __ = pipeline;
        var version = await pipeline.UploadAsync(new MemoryStream(data), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct);
        Assert.True(version.PacksUploaded >= 3, $"{version.PacksUploaded} packs");
        Assert.Equal(data, await ReadBackAsync(service, version));

        // A chunk that can't fit in any pack the store accepts is refused up front.
        var (big, http2) = Pipeline(service, new UploadOptions { PackBytes = 64 * 1024 * 1024 });
        using var ___ = http2;
        using var ____ = big;
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => big.UploadAsync(new MemoryStream(Content(16 * 1024 * 1024, 66)), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct));
        Assert.Contains("doesn't fit", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_store_failure_fails_the_upload_promptly()
    {
        var service = new FakeTransferService { FailPuts = HttpStatusCode.Forbidden };
        var (pipeline, http) = Pipeline(service, new UploadOptions { PackBytes = 1024 * 1024 });
        using var _ = http;
        using var __ = pipeline;
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TransferException>(() => pipeline.UploadAsync(new MemoryStream(Content(16 * 1024 * 1024, 7)), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task An_upload_stops_when_cancelled()
    {
        var service = new FakeTransferService();
        var (pipeline, http) = Pipeline(service);
        using var _ = http;
        using var __ = pipeline;
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.UploadAsync(new MemoryStream(Content(1024 * 1024, 8)), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: cts.Token));
    }

    [Fact]
    public async Task The_new_version_is_sealed_for_its_node_and_author()
    {
        var service = new FakeTransferService();
        var (pipeline, http) = Pipeline(service);
        using var _ = http;
        using var __ = pipeline;
        using var author = Ed25519KeyPair.Generate();
        var account = Guid.CreateVersion7();
        var baseVersion = Guid.CreateVersion7();
        var version = await pipeline.UploadAsync(new MemoryStream(Content(100_000, 9)), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct);

        var proto = version.ToNewVersion(_keys, author, account, _node.NodeId, baseVersion, keyGeneration: 0);

        Assert.Equal(version.UploadId, proto.UploadId.ToByteArray());
        Assert.Equal((ulong)version.Size, proto.SizeBytes);
        Assert.Equal(version.ChunkSetDigest, proto.ChunkSetDigest.ToByteArray());
        var fields = new VersionFields(_node.NodeId, version.VersionId, VersionIntegrity.ManifestHash(proto.ManifestRoot.Span), baseVersion, account);
        VersionIntegrity.Verify(_keys.VersionMacKey, author.PublicKey, fields, new VersionSeal(proto.VersionMac.ToByteArray(), proto.AuthorSig.ToByteArray()));
        Assert.Equal(baseVersion, new Guid(proto.BaseVersionId.Span, bigEndian: true));
    }
}

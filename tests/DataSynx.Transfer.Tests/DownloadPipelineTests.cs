using DataSynx.Core.Chunking;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Transfer.Download;
using DataSynx.Transfer.Upload;

namespace DataSynx.Transfer.Tests;

/// <summary>The download pipeline (F-5.6).</summary>
public sealed class DownloadPipelineTests : IDisposable
{
    private static readonly ManifestMetadata Meta = new(new DateTimeOffset(2026, 11, 22, 12, 30, 0, TimeSpan.Zero), 0);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-download-" + Guid.NewGuid().ToString("N"));
    private readonly NodeKey _node = NodeKey.Create(Guid.CreateVersion7(), NodeKind.File);
    private readonly FileKeys _keys;
    private readonly FakeTransferService _service = new();
    private readonly HttpClient _http;

    public DownloadPipelineTests()
    {
        Directory.CreateDirectory(_dir);
        _keys = _node.DeriveFileKeys();
        _http = new HttpClient(_service, disposeHandler: false);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _http.Dispose();
        _keys.Dispose();
        _node.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private static byte[] Content(int length, int seed)
    {
        var data = new byte[length];
        var random = new Random(seed);
        random.NextBytes(data.AsSpan(0, length / 2));
        for (var i = length / 2; i < length; i++)
        {
            data[i] = (byte)"lorem ipsum dolor sit amet "[(i * 3 + random.Next(2)) % 27];
        }

        return data;
    }

    private async Task<UploadedVersion> UploadAsync(byte[] data, ChunkerParameters? chunker = null)
    {
        using var pipeline = new UploadPipeline(_service, new TicketExecutor(_http), new UploadOptions { PackBytes = 2 * 1024 * 1024, Chunker = chunker });
        var version = await pipeline.UploadAsync(new MemoryStream(data), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct);
        _service.Commit(version);
        return version;
    }

    private DownloadPipeline Downloader() => new(_service, new TicketExecutor(_http));

    private string Temp(string name) => Path.Combine(_dir, name);

    [Fact]
    public async Task A_version_downloads_verified_with_its_metadata()
    {
        var data = Content(11 * 1024 * 1024, 1);
        var version = await UploadAsync(data);

        var got = await Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, Temp(".dsx-download-1"), cancellationToken: Ct);

        Assert.Equal(data, await File.ReadAllBytesAsync(got.Path, Ct));
        Assert.Equal(((long)data.Length, Blake3Hashing.Hash(data), Meta.Modified), (got.Size, got.FileHash, got.Metadata.Modified));
        Assert.Equal(_service.GetBytes, got.BytesDownloaded);
        Assert.True(got.BytesDownloaded <= version.BytesUploaded, "Only the chunks' envelopes are fetched, never whole packs.");
    }

    [Fact]
    public async Task A_chunk_that_repeats_is_fetched_once_and_written_everywhere()
    {
        var block = Content(512 * 1024, 2);
        var data = block.Concat(block).Concat(Content(100_000, 3)).Concat(block).ToArray();
        var version = await UploadAsync(data, new ChunkerParameters(16 * 1024, 64 * 1024, 256 * 1024, 2));

        var got = await Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, Temp("rep"), cancellationToken: Ct);

        Assert.Equal(data, await File.ReadAllBytesAsync(got.Path, Ct));
        Assert.True(got.BytesDownloaded < data.Length * 0.6, $"{got.BytesDownloaded} bytes fetched for {data.Length}");
    }

    [Fact]
    public async Task Chunks_shared_with_another_version_come_from_its_packs_skipping_what_isnt_needed()
    {
        // B keeps every other stretch of A: its chunks sit in A's packs with gaps between them.
        var small = new ChunkerParameters(4 * 1024, 16 * 1024, 64 * 1024, 2);
        var a = Content(2 * 1024 * 1024, 8);
        await UploadAsync(a, small);
        var b = new byte[a.Length];
        a.CopyTo(b, 0);
        for (var i = 0; i < b.Length; i += 128 * 1024)
        {
            Array.Fill(b, (byte)(i / 1024), i, 40 * 1024); // replaced stretches: new chunks; the rest are A's
        }

        var version = await UploadAsync(b, small);
        var got = await Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, Temp("b"), cancellationToken: Ct);
        Assert.Equal(b, await File.ReadAllBytesAsync(got.Path, Ct));
    }

    [Fact]
    public async Task A_paged_manifest_and_an_empty_file_both_download()
    {
        var data = Content(6 * 1024 * 1024, 4);
        var paged = await UploadAsync(data, new ChunkerParameters(64, 128, 256, 2));
        Assert.True(paged.PageCount >= 1);
        var got = await Downloader().DownloadAsync(_keys, _node.NodeId, paged.VersionId, Temp("paged"), cancellationToken: Ct);
        Assert.Equal(data, await File.ReadAllBytesAsync(got.Path, Ct));

        var empty = await UploadAsync([]);
        var none = await Downloader().DownloadAsync(_keys, _node.NodeId, empty.VersionId, Temp("empty"), cancellationToken: Ct);
        Assert.Equal(0, new FileInfo(none.Path).Length);
    }

    [Fact]
    public async Task Tampered_content_is_refused_and_leaves_nothing_behind()
    {
        var version = await UploadAsync(Content(2 * 1024 * 1024, 5));
        var target = Temp("Report.docx");
        await File.WriteAllTextAsync(target, "the user's copy", Ct);
        _service.CorruptDownloads = true;
        var temp = Temp(".dsx-download-2");

        var e = await Assert.ThrowsAsync<DownloadVerificationException>(() => Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, temp, cancellationToken: Ct));

        Assert.Contains("failed authentication", e.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(temp));
        Assert.Equal("the user's copy", await File.ReadAllTextAsync(target, Ct));
    }

    [Fact]
    public async Task A_chunk_whose_content_isnt_what_its_ID_names_is_refused_even_if_it_authenticates()
    {
        // Only someone with the file's keys could seal this (a lying author): the right key and ID, the wrong content.
        var data = Content(300_000, 9);
        var version = await UploadAsync(data);
        var chunk = await FirstChunkAsync(version);
        var wrong = new byte[chunk.Length];
        new Random(10).NextBytes(wrong);
        var envelope = new byte[chunk.Length + ChunkEnvelope.Overhead];
        using (var chunkKey = _keys.DeriveChunkKey(chunk.ChunkId))
        {
            ChunkEnvelope.Seal(chunkKey, chunk.ChunkId, 0, compressed: false, wrong, envelope);
        }

        Assert.SkipWhen(_service.Envelope(chunk.ChunkId).Length != envelope.Length, "The stored chunk was compressed; this case needs an uncompressed one.");
        _service.ReplaceEnvelope(chunk.ChunkId, envelope);

        var e = await Assert.ThrowsAsync<DownloadVerificationException>(() => Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, Temp("lie"), cancellationToken: Ct));
        Assert.Contains("isn't the content its ID names", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_manifest_sealed_over_the_wrong_file_hash_is_refused()
    {
        var data = Content(400_000, 11);
        var version = await UploadAsync(data);
        var chunks = new List<ManifestChunk>();
        var root = ManifestReader.OpenRoot(_keys.ManifestKey, _node.NodeId, version.VersionId, version.SealedRoot);
        await foreach (var c in ManifestReader.ReadChunksAsync(_keys.ManifestKey, _node.NodeId, version.VersionId, root, (_, _) => throw new InvalidOperationException(), Ct))
        {
            chunks.Add(c);
        }

        // Same chunks, sealed with another file hash (a lying author again).
        var forged = Guid.CreateVersion7();
        var writer = new ManifestWriter(_keys.ManifestKey, _node.NodeId, forged, Meta, (_, _, _) => ValueTask.CompletedTask);
        foreach (var c in chunks)
        {
            await writer.AddChunkAsync(c.ChunkId, c.Length, Ct);
        }

        var sealedRoot = await writer.FinishAsync(Blake3Hashing.Hash("something else"u8), Ct);
        _service.Commit(forged, sealedRoot.SealedRoot, version.UploadId);

        var e = await Assert.ThrowsAsync<DownloadVerificationException>(() => Downloader().DownloadAsync(_keys, _node.NodeId, forged, Temp("forged"), cancellationToken: Ct));
        Assert.Contains("file hash", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_chunk_left_out_of_the_tickets_is_noticed()
    {
        var version = await UploadAsync(Content(300_000, 12));
        _service.OmitFromTickets = (await FirstChunkAsync(version)).ChunkId;
        var e = await Assert.ThrowsAsync<DownloadVerificationException>(() => Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, Temp("omit"), cancellationToken: Ct));
        Assert.Contains("didn't give tickets", e.Message, StringComparison.Ordinal);
    }

    private async Task<ManifestChunk> FirstChunkAsync(UploadedVersion version)
    {
        var root = ManifestReader.OpenRoot(_keys.ManifestKey, _node.NodeId, version.VersionId, version.SealedRoot);
        await foreach (var c in ManifestReader.ReadChunksAsync(_keys.ManifestKey, _node.NodeId, version.VersionId, root, (_, _) => throw new InvalidOperationException(), Ct))
        {
            return c;
        }

        throw new InvalidOperationException("No chunks.");
    }

    [Fact]
    public async Task Another_files_keys_dont_open_it()
    {
        var version = await UploadAsync(Content(100_000, 6));
        using var other = NodeKey.Create(Guid.CreateVersion7(), NodeKind.File);
        using var otherKeys = other.DeriveFileKeys();
        await Assert.ThrowsAnyAsync<Exception>(() => Downloader().DownloadAsync(otherKeys, _node.NodeId, version.VersionId, Temp("x"), cancellationToken: Ct));
        Assert.False(File.Exists(Temp("x")));
    }

    [Fact]
    public async Task The_swap_is_atomic_and_only_overwrites_when_asked()
    {
        var data = Content(300_000, 7);
        var version = await UploadAsync(data);
        var target = Temp("doc.txt");
        await File.WriteAllTextAsync(target, "old", Ct);

        var first = await Downloader().DownloadAsync(_keys, _node.NodeId, version.VersionId, Temp(".dsx-download-a"), cancellationToken: Ct);
        Assert.Throws<IOException>(() => DownloadPipeline.ReplaceAtomically(first.Path, target, overwrite: false));
        Assert.Equal("old", await File.ReadAllTextAsync(target, Ct));
        DownloadPipeline.ReplaceAtomically(first.Path, target, overwrite: true);
        Assert.Equal(data, await File.ReadAllBytesAsync(target, Ct));
        Assert.False(File.Exists(first.Path));
    }
}

using DataSynx.Core.Compression;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Transfer.V1;
using DataSynx.Transfer;
using DataSynx.Transfer.Download;
using DataSynx.Transfer.Upload;
using Google.Protobuf;
using static DataSynx.Testing.CommitBuilder;
using CoreEnvelope = DataSynx.Core.Formats.ChunkEnvelope;

namespace DataSynx.Api.Tests;

/// <summary>
/// The agent's upload pipeline (F-5.5) against the real server: gRPC TransferService, tickets to a real store, a commit
/// the server accepts (chunk set, digest and author signature checked), and the content read back and decrypted.
/// </summary>
public sealed partial class SignInTests
{
    [Fact]
    public async Task The_upload_pipeline_commits_a_version_the_server_accepts_and_reads_back()
    {
        var store = await AddFileSystemStoreAsync("fs-pipeline");
        var (a, auth, root, _) = await UploaderAsync("pipeline@example.com", store);
        using var http = new HttpClient(_factory.Server.CreateHandler(), disposeHandler: true);
        using var pipeline = new UploadPipeline(new GrpcTransferApi(Transfer, () => auth), new TicketExecutor(http), new UploadOptions { PackBytes = 2 * 1024 * 1024 });
        using var nodeKey = NodeKey.Create(Guid.CreateVersion7(), Keys.NodeKind.File);
        using var keys = nodeKey.DeriveFileKeys();
        var data = new byte[9 * 1024 * 1024];
        new Random(42).NextBytes(data.AsSpan(0, data.Length / 2)); // half random, half compressible zeros
        var meta = new ManifestMetadata(new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero), 0);

        var first = await pipeline.UploadAsync(new MemoryStream(data), keys, nodeKey.NodeId, Guid.CreateVersion7(), meta, cancellationToken: Ct);
        var create = await Namespace.CommitAsync(Request(new Operation
        {
            CreateFile = new CreateFile
            {
                NodeId = IdOf(nodeKey.NodeId), ParentId = IdOf(root), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()),
                NewVersion = first.ToNewVersion(keys, a.Keys.Keys.IdentitySigning, a.AccountId, nodeKey.NodeId, null, 0),
            },
        }), auth, cancellationToken: Ct);
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, create.OutcomeCase);
        Assert.True(first.PacksUploaded >= 2);
        Assert.Equal(data, await ReadVersionAsync(auth, keys, nodeKey.NodeId, first));

        // A second version with the same content uploads nothing and commits against the first.
        var current = create.Committed.Nodes.Single();
        var second = await pipeline.UploadAsync(new MemoryStream(data), keys, nodeKey.NodeId, Guid.CreateVersion7(), meta, cancellationToken: Ct);
        Assert.Equal((0L, 0), (second.BytesUploaded, second.PacksUploaded));
        var update = await Namespace.CommitAsync(Request(new Operation
        {
            UpdateFile = new UpdateFile
            {
                NodeId = IdOf(nodeKey.NodeId), BaseSeq = current.Seq,
                NewVersion = second.ToNewVersion(keys, a.Keys.Keys.IdentitySigning, a.AccountId, nodeKey.NodeId, first.VersionId, 0),
            },
        }), auth, cancellationToken: Ct);
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, update.OutcomeCase);
        Assert.Equal(data, await ReadVersionAsync(auth, keys, nodeKey.NodeId, second));

        // The download pipeline (F-5.6) brings it back verified, into a temporary file, then swaps it into place.
        var dir = Path.Combine(Path.GetTempPath(), "dsx-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var downloader = new DownloadPipeline(new GrpcDownloadApi(Namespace, Transfer, () => auth), new TicketExecutor(http));
            var got = await downloader.DownloadAsync(keys, nodeKey.NodeId, second.VersionId, Path.Combine(dir, ".dsx-download"), cancellationToken: Ct);
            DownloadPipeline.ReplaceAtomically(got.Path, Path.Combine(dir, "file.bin"), overwrite: false);
            Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(dir, "file.bin"), Ct));
            Assert.Equal(meta.Modified, got.Metadata.Modified);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>Downloads a version's chunks through tickets, opens each envelope and reassembles the file.</summary>
    private async Task<byte[]> ReadVersionAsync(Grpc.Core.Metadata auth, FileKeys keys, Guid node, UploadedVersion version)
    {
        var manifest = await Namespace.GetManifestAsync(new GetManifestRequest { VersionId = IdOf(version.VersionId) }, auth, cancellationToken: Ct);
        var root = ManifestReader.OpenRoot(keys.ManifestKey, node, version.VersionId, manifest.ManifestRoot.Span);
        var chunks = new List<ManifestChunk>();
        await foreach (var c in ManifestReader.ReadChunksAsync(keys.ManifestKey, node, version.VersionId, root, (_, _) => throw new InvalidOperationException("Inline manifest expected."), Ct))
        {
            chunks.Add(c);
        }

        var request = new GetDownloadTicketsRequest { VersionId = IdOf(version.VersionId) };
        request.ChunkIds.AddRange(chunks.Select(c => ByteString.CopyFrom(c.ChunkId.AsSpan())).Distinct());
        var envelopes = await FetchRangesAsync((await Transfer.GetDownloadTicketsAsync(request, auth, cancellationToken: Ct)).Ranges);
        using var output = new MemoryStream();
        using var decompressor = new ChunkDecompressor();
        foreach (var c in chunks)
        {
            var envelope = envelopes[Convert.ToHexString(c.ChunkId.AsSpan())];
            using var chunkKey = keys.DeriveChunkKey(c.ChunkId);
            var payload = new byte[envelope.Length];
            Assert.True(CoreEnvelope.TryOpen(chunkKey, c.ChunkId, envelope, payload, out var written, out var header));
            var plain = new byte[c.Length];
            if (header.Compressed)
            {
                decompressor.Decompress(payload.AsSpan(0, written), plain);
            }
            else
            {
                payload.AsSpan(0, written).CopyTo(plain);
            }

            output.Write(plain);
        }

        return output.ToArray();
    }
}

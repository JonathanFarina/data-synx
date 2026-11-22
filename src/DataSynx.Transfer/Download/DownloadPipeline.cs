using System.Threading.Channels;
using DataSynx.Core.Compression;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Transfer.V1;
using DataSynx.Transfer.Upload;
using Google.Protobuf;
using Microsoft.Win32.SafeHandles;

namespace DataSynx.Transfer.Download;

/// <summary>The calls the download pipeline makes (gRPC, or a fake in tests).</summary>
public interface IDownloadApi
{
    /// <summary><c>NamespaceService.GetManifest</c>.</summary>
    Task<GetManifestResponse> GetManifestAsync(GetManifestRequest request, CancellationToken cancellationToken);

    /// <summary><c>TransferService.GetManifestPageTickets</c>.</summary>
    Task<GetManifestPageTicketsResponse> GetManifestPageTicketsAsync(GetManifestPageTicketsRequest request, CancellationToken cancellationToken);

    /// <summary><c>TransferService.GetDownloadTickets</c>.</summary>
    Task<GetDownloadTicketsResponse> GetDownloadTicketsAsync(GetDownloadTicketsRequest request, CancellationToken cancellationToken);
}

/// <summary>Download pipeline settings.</summary>
public sealed record DownloadOptions
{
    /// <summary>Ranges downloaded at once (with a <see cref="Scheduler"/>, as many as it may allow; it decides how many run).</summary>
    public int Workers { get; init; } = 4;

    /// <summary>The transfer scheduler the GETs take their slots from, if any.</summary>
    public Scheduling.TransferScheduler? Scheduler { get; init; }

    /// <summary>The lane this pipeline's downloads run in.</summary>
    public Scheduling.TransferLane Lane { get; init; } = Scheduling.TransferLane.Bulk;

    /// <summary>The download bandwidth cap, if any.</summary>
    public Scheduling.BandwidthLimiter? Limiter { get; init; }

    /// <summary>Chunk IDs per ticket request (the server takes up to 10,000).</summary>
    public int TicketBatch { get; init; } = 2_000;
}

/// <summary>A downloaded version, verified and on disk.</summary>
/// <param name="Path">Where it was written.</param>
/// <param name="Size">Its size.</param>
/// <param name="FileHash">Its whole-file BLAKE3 hash (checked against the manifest's).</param>
/// <param name="Metadata">The metadata recorded with the version (modification time, attributes).</param>
/// <param name="BytesDownloaded">Bytes fetched from the store.</param>
public sealed record DownloadedVersion(string Path, long Size, Hash256 FileHash, ManifestMetadata Metadata, long BytesDownloaded);

/// <summary>The content of a version failed verification (wrong chunk, wrong file hash): nothing was swapped in.</summary>
public sealed class DownloadVerificationException(string message) : Exception(message);

/// <summary>
/// The download pipeline (sync-and-transfer.md §2.1, mirroring uploads): manifest → coalesced range tickets → ranged GET
/// workers → open each envelope (AES-GCM authenticates it) → decompress → check the chunk ID → positional write into a
/// sparse temporary file on the target's volume (a chunk that repeats is fetched once and written at each of its
/// offsets) → the whole file's BLAKE3 checked against the manifest. Only then is it swapped in atomically, over the old
/// copy if the caller says so (<see cref="ReplaceAtomically"/>): a failed or tampered download never touches the user's file.
/// Memory is fixed: each worker streams its range through one envelope-sized buffer.
/// </summary>
public sealed class DownloadPipeline(IDownloadApi api, TicketExecutor executor, DownloadOptions? options = null)
{
    private readonly DownloadOptions _options = options ?? new DownloadOptions();

    /// <summary>Downloads <paramref name="versionId"/> of <paramref name="nodeId"/> into <paramref name="tempPath"/> (created; deleted on failure).</summary>
    /// <exception cref="DownloadVerificationException">The content didn't verify.</exception>
    public async Task<DownloadedVersion> DownloadAsync(FileKeys keys, Guid nodeId, Guid versionId, string tempPath, NamespaceScope? scope = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentException.ThrowIfNullOrEmpty(tempPath);
        var versionBytes = ByteString.CopyFrom(versionId.ToByteArray(bigEndian: true));
        var manifest = await api.GetManifestAsync(new GetManifestRequest { Scope = scope, VersionId = versionBytes }, cancellationToken).ConfigureAwait(false);
        var root = ManifestReader.OpenRoot(keys.ManifestKey, nodeId, versionId, manifest.ManifestRoot.Span);

        // Where each chunk goes (a chunk can appear more than once).
        var offsets = new Dictionary<Hash256, List<(long Offset, int Length)>>();
        long position = 0;
        await foreach (var chunk in ManifestReader.ReadChunksAsync(keys.ManifestKey, nodeId, versionId, root, (index, ct) => FetchPageAsync(versionBytes, scope, index, ct), cancellationToken).ConfigureAwait(false))
        {
            if (!offsets.TryGetValue(chunk.ChunkId, out var at))
            {
                offsets[chunk.ChunkId] = at = [];
            }

            at.Add((position, chunk.Length));
            position += chunk.Length;
        }

        if (position != root.FileSize)
        {
            throw new DownloadVerificationException("The manifest's chunks don't add up to its file size.");
        }

        long downloaded = 0;
        var progress = DownloadProgress.Open(tempPath, versionId, root.FileSize);
        try
        {
            using (var file = File.OpenHandle(tempPath, progress.Resumed ? FileMode.Open : FileMode.Create, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous))
            {
                RandomAccess.SetLength(file, root.FileSize);
                var todo = offsets.Keys.Where(c => !progress.Done.Contains(c)).ToList();
                var workerCount = _options.Scheduler is { } scheduler ? Math.Max(_options.Workers, scheduler.MaxConcurrency) : Math.Max(1, _options.Workers);
                var ranges = Channel.CreateBounded<DownloadRange>(new BoundedChannelOptions(workerCount) { SingleWriter = true });
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var producer = Stage(() => ProduceRangesAsync(versionBytes, scope, todo, ranges.Writer, cts.Token), cts, e => ranges.Writer.TryComplete(e));
                var workers = Enumerable.Range(0, workerCount)
                    .Select(_ => Stage(() => FetchRangesAsync(keys, versionBytes, scope, ranges.Reader, offsets, file, progress, cts.Token), cts)).ToList();
                await Task.WhenAll([producer, .. workers]).ConfigureAwait(false);
                downloaded = workers.Sum(w => w.Result);
                RandomAccess.FlushToDisk(file);
            }

            // Every chunk checked, now the whole: the hash the author sealed into the manifest.
            var hash = await HashFileAsync(tempPath, cancellationToken).ConfigureAwait(false);
            if (hash != root.FileHash)
            {
                throw new DownloadVerificationException("The downloaded file doesn't match the version's file hash.");
            }

            progress.Delete();
            return new DownloadedVersion(tempPath, root.FileSize, hash, root.Metadata, downloaded);
        }
        catch (DownloadVerificationException)
        {
            // Wrong content: nothing of it is worth keeping.
            progress.Delete();
            TryDelete(tempPath);
            throw;
        }
        catch
        {
            // Interrupted (network, cancellation, a crash to come): keep what's there, so the same call resumes it.
            progress.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Moves a downloaded file into place atomically (a rename on the same volume): over <paramref name="target"/> if
    /// <paramref name="overwrite"/>, else only where nothing is.
    /// </summary>
    public static void ReplaceAtomically(string tempPath, string target, bool overwrite)
    {
        ArgumentException.ThrowIfNullOrEmpty(tempPath);
        ArgumentException.ThrowIfNullOrEmpty(target);
        File.Move(tempPath, target, overwrite);
    }

    private async ValueTask<byte[]> FetchPageAsync(ByteString version, NamespaceScope? scope, int index, CancellationToken ct)
    {
        var request = new GetManifestPageTicketsRequest { Scope = scope, VersionId = version };
        request.Indexes.Add((uint)index);
        var answer = await api.GetManifestPageTicketsAsync(request, ct).ConfigureAwait(false);
        using var page = new MemoryStream();
        await executor.DownloadToAsync(UploadPipeline.ToTicket(answer.Tickets.Single(t => t.Index == (uint)index).Ticket), page, ct).ConfigureAwait(false);
        return page.ToArray();
    }

    private async Task<bool> ProduceRangesAsync(ByteString version, NamespaceScope? scope, List<Hash256> chunks, ChannelWriter<DownloadRange> output, CancellationToken ct)
    {
        // Tickets are asked for in batches as the workers need them, so none expires waiting in a long queue.
        for (var i = 0; i < chunks.Count; i += _options.TicketBatch)
        {
            var request = new GetDownloadTicketsRequest { Scope = scope, VersionId = version };
            request.ChunkIds.AddRange(chunks.Skip(i).Take(_options.TicketBatch).Select(c => ByteString.CopyFrom(c.AsSpan())));
            var answer = await api.GetDownloadTicketsAsync(request, ct).ConfigureAwait(false);
            var covered = answer.Ranges.SelectMany(r => r.Chunks).Select(c => new Hash256(c.ChunkId.Span)).ToHashSet();
            if (request.ChunkIds.Any(c => !covered.Contains(new Hash256(c.Span))))
            {
                throw new DownloadVerificationException("The server didn't give tickets for every chunk of the version.");
            }

            foreach (var range in answer.Ranges)
            {
                await output.WriteAsync(range, ct).ConfigureAwait(false);
            }
        }

        return true;
    }

    private async Task<long> FetchRangesAsync(FileKeys keys, ByteString version, NamespaceScope? scope, ChannelReader<DownloadRange> input, Dictionary<Hash256, List<(long Offset, int Length)>> offsets, SafeFileHandle file, DownloadProgress progress, CancellationToken ct)
    {
        long bytes = 0;
        var buffers = new RangeBuffers();
        using var decompressor = new ChunkDecompressor();
        await foreach (var first in input.ReadAllAsync(ct).ConfigureAwait(false))
        {
            var pending = new Queue<DownloadRange>([first]);
            for (var refreshes = 0; pending.TryDequeue(out var range);)
            {
                try
                {
                    bytes += await FetchRangeAsync(keys, range, offsets, file, buffers, decompressor, ct).ConfigureAwait(false);
                }
                catch (TransferException e) when (e.Failure == TransferFailure.Expired && refreshes++ < 3)
                {
                    // The ticket ran out (a long queue, a paused transfer): ask for fresh ones for the same chunks.
                    var request = new GetDownloadTicketsRequest { Scope = scope, VersionId = version };
                    request.ChunkIds.AddRange(range.Chunks.Select(c => c.ChunkId));
                    foreach (var fresh in (await api.GetDownloadTicketsAsync(request, ct).ConfigureAwait(false)).Ranges)
                    {
                        pending.Enqueue(fresh);
                    }

                    continue;
                }

                // On disk before it's recorded, so a crash never leaves the record ahead of the file.
                RandomAccess.FlushToDisk(file);
                progress.Record(range.Chunks.Select(c => new Hash256(c.ChunkId.Span)).Where(offsets.ContainsKey));
            }
        }

        return bytes;
    }

    private sealed class RangeBuffers
    {
        // Each worker's buffers grow to the largest chunk it meets (chunks are 8 MiB at most by default), no further.
        public byte[] Envelope { get; set; } = new byte[1024 * 1024];

        public byte[] Payload { get; set; } = new byte[1024 * 1024];

        public byte[]? Plain { get; set; }
    }

    private async Task<long> FetchRangeAsync(FileKeys keys, DownloadRange range, Dictionary<Hash256, List<(long Offset, int Length)>> offsets, SafeFileHandle file, RangeBuffers buffers, ChunkDecompressor decompressor, CancellationToken ct)
    {
        using var slot = _options.Scheduler is { } scheduler ? await scheduler.AcquireAsync(_options.Lane, ct).ConfigureAwait(false) : null;
        var download = await executor.OpenDownloadAsync(UploadPipeline.ToTicket(range.Ticket), ct).ConfigureAwait(false);
        await using (download.ConfigureAwait(false))
        await using (var body = new Scheduling.ThrottledStream(download.Content, _options.Limiter, slot is null ? null : slot.Moved, leaveOpen: true))
        {
            long at = 0;
            foreach (var c in range.Chunks.OrderBy(c => c.Offset))
            {
                // Skip to the chunk, then read its envelope.
                await SkipAsync(body, (long)c.Offset - at, buffers.Envelope, ct).ConfigureAwait(false);
                var length = checked((int)c.Length);
                if (length > PackFormat.MaxEnvelopeLength)
                {
                    throw new DownloadVerificationException("A chunk's envelope is longer than any can be.");
                }

                if (buffers.Envelope.Length < length)
                {
                    buffers.Envelope = new byte[length];
                    buffers.Payload = new byte[length];
                }

                await body.ReadExactlyAsync(buffers.Envelope.AsMemory(0, length), ct).ConfigureAwait(false);
                at = (long)c.Offset + length;

                var id = new Hash256(c.ChunkId.Span);
                if (!offsets.TryGetValue(id, out var targets))
                {
                    continue; // a neighbour the range happened to cover
                }

                using var chunkKey = keys.DeriveChunkKey(id);
                if (!ChunkEnvelope.TryOpen(chunkKey, id, buffers.Envelope.AsSpan(0, length), buffers.Payload, out var written, out var header))
                {
                    throw new DownloadVerificationException($"Chunk {id} failed authentication.");
                }

                var plainLength = targets[0].Length;
                ReadOnlyMemory<byte> content;
                if (header.Compressed)
                {
                    if (buffers.Plain is null || buffers.Plain.Length < plainLength)
                    {
                        buffers.Plain = new byte[Math.Max(plainLength, 1024 * 1024)];
                    }

                    decompressor.Decompress(buffers.Payload.AsSpan(0, written), buffers.Plain.AsSpan(0, plainLength));
                    content = buffers.Plain.AsMemory(0, plainLength);
                }
                else
                {
                    content = buffers.Payload.AsMemory(0, written);
                }

                if (content.Length != plainLength || keys.ComputeChunkId(content.Span) != id)
                {
                    throw new DownloadVerificationException($"Chunk {id} isn't the content its ID names.");
                }

                foreach (var (offset, _) in targets)
                {
                    await RandomAccess.WriteAsync(file, content, offset, ct).ConfigureAwait(false);
                }
            }

            return download.Length;
        }
    }

    private static async Task SkipAsync(Stream stream, long count, byte[] buffer, CancellationToken ct)
    {
        while (count > 0)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(count, buffer.Length)), ct).ConfigureAwait(false);
            if (n == 0)
            {
                throw new EndOfStreamException();
            }

            count -= n;
        }
    }

    private static async Task<Hash256> HashFileAsync(string path, CancellationToken ct)
    {
        using var hasher = Blake3Hasher.Create();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[1 << 20];
        int n;
        while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            hasher.Append(buffer.AsSpan(0, n));
        }

        return hasher.GetHash();
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static async Task<T> Stage<T>(Func<Task<T>> run, CancellationTokenSource cts, Action<Exception?>? complete = null)
    {
        try
        {
            var result = await run().ConfigureAwait(false);
            complete?.Invoke(null);
            return result;
        }
        catch (Exception e)
        {
            complete?.Invoke(e);
            await cts.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }
}

using System.Collections.Concurrent;
using System.Threading.Channels;
using DataSynx.Core.Chunking;
using DataSynx.Core.Compression;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Core.Transfer;
using DataSynx.Keys;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Transfer.V1;
using Google.Protobuf;
using ProtoPackEntry = DataSynx.Protocol.Transfer.V1.PackEntry;

namespace DataSynx.Transfer.Upload;

/// <summary>Upload pipeline settings.</summary>
public sealed record UploadOptions
{
    /// <summary>The largest pack built (capped by what the store accepts). Also what's redone after an interruption.</summary>
    public int PackBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>How much chunk data is gathered before asking the server which chunks it's missing.</summary>
    public int BatchBytes { get; init; } = 8 * 1024 * 1024;

    /// <summary>Packs uploaded at once (with a <see cref="Scheduler"/>, as many as it may allow; it decides how many run).</summary>
    public int Workers { get; init; } = 4;

    /// <summary>The transfer scheduler the PUTs take their slots from (concurrency, lanes, pause), if any.</summary>
    public Scheduling.TransferScheduler? Scheduler { get; init; }

    /// <summary>The lane this pipeline's uploads run in.</summary>
    public Scheduling.TransferLane Lane { get; init; } = Scheduling.TransferLane.Bulk;

    /// <summary>The upload bandwidth cap, if any.</summary>
    public Scheduling.BandwidthLimiter? Limiter { get; init; }

    /// <summary>Chunks compressed and encrypted at once.</summary>
    public int CpuWorkers { get; init; } = Math.Max(1, Environment.ProcessorCount);

    /// <summary>Content-defined chunking parameters.</summary>
    public ChunkerParameters? Chunker { get; init; }
}

/// <summary>A version whose content is in the store, ready to commit.</summary>
/// <param name="UploadId">The upload session: its chunk set becomes the version's.</param>
/// <param name="VersionId">The version.</param>
/// <param name="Size">The plaintext size read.</param>
/// <param name="FileHash">BLAKE3 of the plaintext read (the caller checks it's what it meant to upload).</param>
/// <param name="SealedRoot">The sealed root manifest.</param>
/// <param name="PageCount">Manifest pages uploaded (0 for an inline manifest).</param>
/// <param name="ChunkCount">Distinct chunks the version references.</param>
/// <param name="ChunkSetDigest">The digest of its distinct chunk IDs.</param>
/// <param name="BytesUploaded">Pack bytes actually sent (chunks the server already had aren't).</param>
/// <param name="PacksUploaded">Packs sent.</param>
public sealed record UploadedVersion(byte[] UploadId, Guid VersionId, long Size, Hash256 FileHash, byte[] SealedRoot, int PageCount, long ChunkCount, byte[] ChunkSetDigest, long BytesUploaded, int PacksUploaded)
{
    /// <summary>The manifest hash the version is sealed over.</summary>
    public Hash256 ManifestHash => VersionIntegrity.ManifestHash(SealedRoot);

    /// <summary>The commit's <c>NewVersion</c>, sealed (MAC with the file's key, signature with the author's identity key).</summary>
    public NewVersion ToNewVersion(FileKeys keys, Ed25519KeyPair author, Guid authorAccountId, Guid nodeId, Guid? baseVersionId, uint keyGeneration)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(author);
        var seal = VersionIntegrity.Create(keys.VersionMacKey, author, new VersionFields(nodeId, VersionId, ManifestHash, baseVersionId, authorAccountId));
        return new NewVersion
        {
            VersionId = ByteString.CopyFrom(VersionId.ToByteArray(bigEndian: true)),
            BaseVersionId = baseVersionId is { } b ? ByteString.CopyFrom(b.ToByteArray(bigEndian: true)) : ByteString.Empty,
            SizeBytes = (ulong)Size,
            ManifestHash = ByteString.CopyFrom(ManifestHash.AsSpan()),
            ManifestRoot = ByteString.CopyFrom(SealedRoot),
            ManifestPages = (uint)PageCount,
            VersionMac = ByteString.CopyFrom(seal.Mac),
            AuthorSig = ByteString.CopyFrom(seal.Signature),
            KeyGeneration = keyGeneration,
            UploadId = ByteString.CopyFrom(UploadId),
            ChunkCount = (ulong)ChunkCount,
            ChunkSetDigest = ByteString.CopyFrom(ChunkSetDigest),
        };
    }
}

/// <summary>
/// The upload pipeline (sync-and-transfer.md §2.1): read → chunk (FastCDC) → hash → "which are missing?" → compress →
/// encrypt → pack → PUT, as stages joined by bounded channels. Back-pressure from the network stops reading, so memory
/// stays fixed whatever the file's size: about <c>(BatchBytes + max chunk) × 4 + PackBytes × (Workers + 1) + max chunk × CPU workers</c> of buffers (≈ 130 MB by default). Chunks the
/// server already has (from this file, an earlier version, or any file of the account) are never sent. Bytes go straight
/// to the store on tickets (G3.2); plaintext never leaves the process.
/// </summary>
public sealed class UploadPipeline : IDisposable
{
    private readonly ITransferApi _api;
    private readonly TicketExecutor _executor;
    private readonly UploadOptions _options;

    // Every big buffer is allocated once, at its exact size, and reused: three batch buffers, one envelope area per
    // packing upload, Workers + 1 pack buffers, and a compression scratch buffer per CPU worker. That's the whole budget.
    private readonly int _maxChunk;
    private readonly int _batchBufferSize;
    private readonly int _cpuWorkers;
    private readonly int _workers;
    private readonly ConcurrentBag<byte[]> _batches = [];
    private readonly SemaphoreSlim _batchSlots = new(3);
    private readonly ConcurrentBag<byte[]> _envelopeAreas = [];
    private readonly ConcurrentBag<MemoryStream> _packs = [];
    private readonly SemaphoreSlim _packSlots;
    private readonly ConcurrentBag<byte[]> _scratch = [];
    private readonly ConcurrentBag<ChunkCompressor> _compressors = [];

    /// <summary>Creates a pipeline (it can run several uploads, one after another or at once, sharing its buffers).</summary>
    public UploadPipeline(ITransferApi api, TicketExecutor executor, UploadOptions? options = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _options = options ?? new UploadOptions();
        _workers = _options.Scheduler is { } scheduler ? Math.Max(_options.Workers, scheduler.MaxConcurrency) : Math.Max(1, _options.Workers);
        _packSlots = new SemaphoreSlim(_workers + 1);
        _maxChunk = (_options.Chunker ?? ChunkerParameters.Default).MaxSize;
        _batchBufferSize = _options.BatchBytes + _maxChunk;
        _cpuWorkers = Math.Clamp(_options.CpuWorkers, 1, 16);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _packSlots.Dispose();
        _batchSlots.Dispose();
        foreach (var c in _compressors)
        {
            c.Dispose();
        }
    }

    /// <summary>Uploads <paramref name="source"/> (read to the end, not disposed) as <paramref name="versionId"/> of <paramref name="nodeId"/>.</summary>
    public async Task<UploadedVersion> UploadAsync(Stream source, FileKeys keys, Guid nodeId, Guid versionId, ManifestMetadata metadata, NamespaceScope? scope = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(metadata);
        var begun = await _api.BeginUploadAsync(new BeginUploadRequest
        {
            Scope = scope,
            NodeId = ByteString.CopyFrom(nodeId.ToByteArray(bigEndian: true)),
            VersionId = ByteString.CopyFrom(versionId.ToByteArray(bigEndian: true)),
        }, cancellationToken).ConfigureAwait(false);
        var uploadId = begun.UploadId;
        // Packs aim for PackBytes; one big chunk may take a pack past that, but never past what the store accepts.
        var storeLimit = begun.MaxPackBytes > 0 ? (long)Math.Min(begun.MaxPackBytes, int.MaxValue) : int.MaxValue;
        var packLimit = new PackLimit((int)Math.Min(_options.PackBytes, storeLimit), storeLimit);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = cts.Token;
        var batches = Channel.CreateBounded<Batch>(new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
        var packs = Channel.CreateBounded<BuiltPack>(new BoundedChannelOptions(1) { SingleWriter = true });
        var stats = new Stats();
        var manifest = new ManifestWriter(keys.ManifestKey, nodeId, versionId, metadata, (index, page, token) => UploadPageAsync(uploadId, index, page, token));

        var reader = Stage(() => ReadAsync(source, keys, manifest, batches.Writer, ct), cts, e => batches.Writer.TryComplete(e));
        var packer = Stage(() => PackAsync(uploadId, keys, packLimit, batches.Reader, packs.Writer, ct), cts, e => packs.Writer.TryComplete(e));
        var uploaders = Enumerable.Range(0, _workers).Select(_ => Stage(() => UploadPacksAsync(uploadId, packs.Reader, stats, ct), cts)).ToList();
        var stages = new List<Task> { reader, packer };
        stages.AddRange(uploaders);
        try
        {
            // When one stage fails the others are cancelled; WhenAll reports the failure, not the cancellations.
            await Task.WhenAll(stages).ConfigureAwait(false);
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
            Drain(batches.Reader, packs.Reader);
        }

        var read = await reader.ConfigureAwait(false);

        var sealedManifest = await manifest.FinishAsync(read.FileHash, cancellationToken).ConfigureAwait(false);
        return new UploadedVersion(uploadId.ToByteArray(), versionId, read.Size, read.FileHash, sealedManifest.SealedRoot, sealedManifest.PageCount,
            read.Distinct.Count, ChunkSet.Digest(read.Distinct), stats.Bytes, stats.Packs);
    }

    // ---- stage 1: read, chunk, hash ----

    private sealed record Read(long Size, Hash256 FileHash, HashSet<Hash256> Distinct);

    /// <summary>New chunks gathered back to back in one buffer, waiting to hear which the server is missing.</summary>
    private sealed class Batch(byte[] buffer)
    {
        public byte[] Buffer { get; } = buffer;

        public List<(Hash256 Id, int Offset, int Length)> Chunks { get; } = [];

        public int Used { get; set; }
    }

    private async Task<Read> ReadAsync(Stream source, FileKeys keys, ManifestWriter manifest, ChannelWriter<Batch> output, CancellationToken ct)
    {
        using var fileHash = Blake3Hasher.Create();
        var distinct = new HashSet<Hash256>();
        long size = 0;
        Batch? batch = null;
        try
        {
            await foreach (var chunk in StreamChunker.ChunkAsync(source, _options.Chunker, ct).ConfigureAwait(false))
            {
                fileHash.Append(chunk.Data.Span);
                size += chunk.Length;
                var id = keys.ComputeChunkId(chunk.Data.Span);
                if (distinct.Add(id))
                {
                    // Copied now: the chunker reuses its buffer for the next chunk.
                    batch ??= new Batch(await RentBatchAsync(ct).ConfigureAwait(false));
                    chunk.Data.Span.CopyTo(batch.Buffer.AsSpan(batch.Used));
                    batch.Chunks.Add((id, batch.Used, chunk.Length));
                    batch.Used += chunk.Length;
                    if (batch.Used >= _options.BatchBytes || batch.Chunks.Count >= 10_000)
                    {
                        await output.WriteAsync(batch, ct).ConfigureAwait(false);
                        batch = null;
                    }
                }

                await manifest.AddChunkAsync(id, chunk.Length, ct).ConfigureAwait(false);
            }

            if (batch is not null)
            {
                await output.WriteAsync(batch, ct).ConfigureAwait(false);
                batch = null;
            }

            return new Read(size, fileHash.GetHash(), distinct);
        }
        finally
        {
            if (batch is not null)
            {
                ReturnBatch(batch.Buffer);
            }
        }
    }

    // ---- stage 2: ask what's missing, compress, encrypt, pack ----

    private sealed record BuiltPack(Guid PackId, MemoryStream Bytes, PackIndex Index, BlobChecksum Checksum, byte[] IndexHash);

    private sealed class Stats
    {
        private long _bytes;
        private int _packs;

        public long Bytes => Interlocked.Read(ref _bytes);

        public int Packs => Volatile.Read(ref _packs);

        public void Sent(long bytes)
        {
            Interlocked.Add(ref _bytes, bytes);
            Interlocked.Increment(ref _packs);
        }
    }

    private readonly record struct PackLimit(int Target, long Store);

    private async Task<bool> PackAsync(ByteString uploadId, FileKeys keys, PackLimit packLimit, ChannelReader<Batch> input, ChannelWriter<BuiltPack> output, CancellationToken ct)
    {
        // Sealed chunks land side by side here (each at most its plaintext plus the envelope overhead).
        var envelopes = _envelopeAreas.TryTake(out var area) ? area : new byte[_batchBufferSize + (10_000 * ChunkEnvelope.Overhead)];
        MemoryStream? current = null;
        PackWriter? writer = null;
        try
        {
            await foreach (var batch in input.ReadAllAsync(ct).ConfigureAwait(false))
            {
                List<(Hash256 Id, int Offset, int Length)> todo;
                int[] sealedAt, sealedLength;
                try
                {
                    var ask = new PrepareUploadRequest { UploadId = uploadId };
                    ask.ChunkIds.AddRange(batch.Chunks.Select(c => ByteString.CopyFrom(c.Id.AsSpan())));
                    var answer = await _api.PrepareUploadAsync(ask, ct).ConfigureAwait(false);
                    var missing = answer.MissingChunkIds.Select(b => new Hash256(b.Span)).ToHashSet();
                    todo = batch.Chunks.Where(c => missing.Contains(c.Id)).ToList();

                    // Compress and encrypt in parallel; packed in file order.
                    sealedAt = new int[todo.Count];
                    sealedLength = new int[todo.Count];
                    for (int k = 0, at = 0; k < todo.Count; at += todo[k].Length + ChunkEnvelope.Overhead, k++)
                    {
                        sealedAt[k] = at;
                    }

                    await Parallel.ForEachAsync(Enumerable.Range(0, todo.Count), new ParallelOptions { MaxDegreeOfParallelism = _cpuWorkers, CancellationToken = ct }, (k, _) =>
                    {
                        var c = todo[k];
                        sealedLength[k] = Seal(keys, c.Id, batch.Buffer.AsSpan(c.Offset, c.Length), envelopes.AsSpan(sealedAt[k], c.Length + ChunkEnvelope.Overhead));
                        return ValueTask.CompletedTask;
                    }).ConfigureAwait(false);
                }
                finally
                {
                    ReturnBatch(batch.Buffer); // the plaintext isn't needed any more: don't hold it through back-pressure below
                }

                for (var k = 0; k < todo.Count; k++)
                {
                    var length = sealedLength[k];
                    if (length + PackFormat.EntrySize + PackFormat.TrailerSize > packLimit.Store)
                    {
                        throw new InvalidOperationException($"A {length}-byte chunk doesn't fit in the largest pack the store accepts ({packLimit.Store} bytes).");
                    }

                    if (writer is not null && writer.DataLength + length + ((writer.Count + 1) * PackFormat.EntrySize) + PackFormat.TrailerSize > packLimit.Target)
                    {
                        await output.WriteAsync(await FinishPackAsync(current!, writer, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                        (current, writer) = (null, null);
                    }

                    if (writer is null)
                    {
                        current = await RentPackAsync(ct).ConfigureAwait(false);
                        writer = new PackWriter(current);
                    }

                    await writer.AddAsync(todo[k].Id, envelopes.AsMemory(sealedAt[k], length), ct).ConfigureAwait(false);
                }
            }

            // Flush the last pack straight away (a lone small change goes immediately).
            if (writer is not null)
            {
                await output.WriteAsync(await FinishPackAsync(current!, writer, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                (current, writer) = (null, null);
            }
        }
        finally
        {
            if (current is not null)
            {
                ReturnPack(current);
            }

            _envelopeAreas.Add(envelopes);
        }

        return true;
    }

    /// <summary>Compresses (when it pays) and encrypts one chunk into <paramref name="destination"/>; returns the envelope's length.</summary>
    private int Seal(FileKeys keys, Hash256 id, ReadOnlySpan<byte> plaintext, Span<byte> destination)
    {
        var compressor = _compressors.TryTake(out var c) ? c : new ChunkCompressor();
        var scratch = _scratch.TryTake(out var b) && b.Length >= plaintext.Length ? b : new byte[Math.Max(plaintext.Length, _maxChunk)];
        try
        {
            // zstd only when it pays (incompressible data is spotted from a sample and skipped).
            var written = 0;
            var useCompressed = !compressor.LooksIncompressible(plaintext[..Math.Min(plaintext.Length, ChunkCompressor.ProbeSize)])
                && compressor.TryCompress(plaintext, scratch, out written);
            using var chunkKey = keys.DeriveChunkKey(id);
            return ChunkEnvelope.Seal(chunkKey, id, keyGeneration: 0, compressed: useCompressed, useCompressed ? scratch.AsSpan(0, written) : plaintext, destination);
        }
        finally
        {
            _scratch.Add(scratch);
            _compressors.Add(compressor);
        }
    }

    private static async Task<BuiltPack> FinishPackAsync(MemoryStream bytes, PackWriter writer, CancellationToken ct)
    {
        var index = await writer.FinishAsync(ct).ConfigureAwait(false);
        var buffer = bytes.GetBuffer().AsSpan(0, (int)bytes.Length);
        var checksum = BlobChecksum.Compute(buffer);
        var indexHash = buffer.Slice(buffer.Length - PackFormat.TrailerSize + 4, Hash256.Size).ToArray();
        bytes.Position = 0;
        return new BuiltPack(Guid.CreateVersion7(), bytes, index, checksum, indexHash);
    }

    // ---- stage 3: PUT and confirm ----

    private async Task<bool> UploadPacksAsync(ByteString uploadId, ChannelReader<BuiltPack> input, Stats stats, CancellationToken ct)
    {
        await foreach (var pack in input.ReadAllAsync(ct).ConfigureAwait(false))
        {
            using var slot = _options.Scheduler is { } scheduler ? await scheduler.AcquireAsync(_options.Lane, ct).ConfigureAwait(false) : null;
            try
            {
                var plan = new PackPlan
                {
                    PackId = ByteString.CopyFrom(pack.PackId.ToByteArray(bigEndian: true)),
                    Length = (ulong)pack.Bytes.Length,
                    Checksum = new Checksum { Sha256 = ByteString.CopyFrom(pack.Checksum.Sha256), Md5 = ByteString.CopyFrom(pack.Checksum.Md5) },
                };
                plan.ChunkIds.AddRange(pack.Index.Entries.Select(e => ByteString.CopyFrom(e.ChunkId.AsSpan())));
                var ask = new PrepareUploadRequest { UploadId = uploadId };
                ask.Packs.Add(plan);
                var answer = await _api.PrepareUploadAsync(ask, ct).ConfigureAwait(false);
                if (answer.PackTickets.Count == 0)
                {
                    continue; // everything in it arrived meanwhile (another device, or a retry)
                }

                var ticket = answer.PackTickets[0].Ticket;
                for (var refreshes = 0; ; refreshes++)
                {
                    try
                    {
                        pack.Bytes.Position = 0;
                        await using var body = new Scheduling.ThrottledStream(pack.Bytes, _options.Limiter, slot is null ? null : slot.Moved, leaveOpen: true);
                        await _executor.UploadAsync(ToTicket(ticket), body, pack.Bytes.Length, ct).ConfigureAwait(false);
                        break;
                    }
                    catch (TransferException e) when (e.Failure == TransferFailure.Expired && refreshes < 3)
                    {
                        // The ticket ran out while the pack waited (a slow link, a pause): ask again.
                        var again = await _api.PrepareUploadAsync(ask, ct).ConfigureAwait(false);
                        if (again.PackTickets.Count == 0)
                        {
                            ticket = null;
                            break; // its chunks arrived meanwhile
                        }

                        ticket = again.PackTickets[0].Ticket;
                    }
                }

                if (ticket is null)
                {
                    continue;
                }

                var confirm = new ConfirmPackRequest { UploadId = uploadId, PackId = plan.PackId, IndexHash = ByteString.CopyFrom(pack.IndexHash) };
                confirm.Entries.AddRange(pack.Index.Entries.Select(e => new ProtoPackEntry { ChunkId = ByteString.CopyFrom(e.ChunkId.AsSpan()), Offset = (ulong)e.Offset, Length = (uint)e.Length }));
                await _api.ConfirmPackAsync(confirm, ct).ConfigureAwait(false);
                stats.Sent(pack.Bytes.Length);
            }
            finally
            {
                ReturnPack(pack.Bytes);
            }
        }

        return true;
    }

    private async ValueTask UploadPageAsync(ByteString uploadId, int index, ReadOnlyMemory<byte> page, CancellationToken ct)
    {
        var checksum = BlobChecksum.Compute(page.Span);
        var ask = new PrepareUploadRequest { UploadId = uploadId };
        ask.ManifestPages.Add(new ManifestPagePlan
        {
            Index = (uint)index,
            Length = (ulong)page.Length,
            Checksum = new Checksum { Sha256 = ByteString.CopyFrom(checksum.Sha256), Md5 = ByteString.CopyFrom(checksum.Md5) },
        });
        var answer = await _api.PrepareUploadAsync(ask, ct).ConfigureAwait(false);
        var ticket = answer.ManifestPageTickets.Single(t => t.Index == (uint)index).Ticket;
        using var content = new MemoryStream(page.ToArray(), writable: false);
        await _executor.UploadAsync(ToTicket(ticket), content, page.Length, ct).ConfigureAwait(false);
    }

    /// <summary>A ticket as the server sent it, for the executor.</summary>
    public static TransferTicket ToTicket(Ticket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        return new TransferTicket(ticket.Method, new Uri(ticket.Url), ticket.Headers, DateTimeOffset.FromUnixTimeSeconds(ticket.ExpiresUnixSeconds));
    }

    // ---- plumbing ----

    private async Task<byte[]> RentBatchAsync(CancellationToken ct)
    {
        await _batchSlots.WaitAsync(ct).ConfigureAwait(false);
        return _batches.TryTake(out var buffer) ? buffer : new byte[_batchBufferSize];
    }

    private void ReturnBatch(byte[] buffer)
    {
        _batches.Add(buffer);
        _batchSlots.Release();
    }

    /// <summary>A pack buffer: there are only ever <c>Workers + 1</c>, so a pack waits for one rather than allocate.</summary>
    private async Task<MemoryStream> RentPackAsync(CancellationToken ct)
    {
        await _packSlots.WaitAsync(ct).ConfigureAwait(false);
        if (_packs.TryTake(out var stream))
        {
            stream.SetLength(0);
            return stream;
        }

        // Room for the largest pack it can hold (one maximum chunk on its own may exceed the target), so it never grows.
        return new MemoryStream(Math.Max(_options.PackBytes, _maxChunk + ChunkEnvelope.Overhead) + (256 * 1024));
    }

    private void ReturnPack(MemoryStream stream)
    {
        _packs.Add(stream);
        _packSlots.Release();
    }

    /// <summary>Fails the whole pipeline when one stage does, and closes the stage's output either way.</summary>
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

    private void Drain(ChannelReader<Batch> batches, ChannelReader<BuiltPack> packs)
    {
        while (batches.TryRead(out var b))
        {
            ReturnBatch(b.Buffer);
        }

        while (packs.TryRead(out var p))
        {
            ReturnPack(p.Bytes);
        }
    }
}

/// <summary>The transfer calls the pipeline makes (the gRPC <c>TransferService</c>, or a fake in tests).</summary>
public interface ITransferApi
{
    /// <summary><c>TransferService.BeginUpload</c>.</summary>
    Task<BeginUploadResponse> BeginUploadAsync(BeginUploadRequest request, CancellationToken cancellationToken);

    /// <summary><c>TransferService.PrepareUpload</c>.</summary>
    Task<PrepareUploadResponse> PrepareUploadAsync(PrepareUploadRequest request, CancellationToken cancellationToken);

    /// <summary><c>TransferService.ConfirmPack</c>.</summary>
    Task ConfirmPackAsync(ConfirmPackRequest request, CancellationToken cancellationToken);
}

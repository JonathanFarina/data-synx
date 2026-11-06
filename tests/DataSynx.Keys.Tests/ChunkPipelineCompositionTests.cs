using DataSynx.Core.Chunking;
using DataSynx.Core.Compression;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;

namespace DataSynx.Keys.Tests;

/// <summary>
/// End-to-end composition of F-1.1 to F-1.6 as the upload/download pipelines will use them: chunk →
/// keyed chunk ID → compress → per-chunk key → envelope, and back with verification on read (G2.6).
/// </summary>
public sealed class ChunkPipelineCompositionTests
{
    [Fact]
    public async Task File_round_trips_through_chunk_id_compression_and_envelope()
    {
        // Half compressible text, half random: exercises both compressed and stored chunks.
        var text = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("DataSynx keeps your files private. ", 120_000)));
        var random = new byte[3 << 20];
        new Random(4).NextBytes(random);
        byte[] file = [.. text, .. random];

        using var root = NodeKey.Create(Guid.CreateVersion7(), NodeKind.Folder);
        var (fileKey, _) = root.CreateChild(Guid.CreateVersion7(), NodeKind.File);
        using (fileKey)
        using (var keys = fileKey.DeriveFileKeys())
        using (var compressor = new ChunkCompressor())
        using (var decompressor = new ChunkDecompressor())
        {
            var stored = new List<(Hash256 Id, int Length, byte[] Envelope)>();
            var params_ = new ChunkerParameters(64 * 1024, 256 * 1024, 1024 * 1024, 2);
            await foreach (var chunk in StreamChunker.ChunkAsync(new MemoryStream(file), params_, TestContext.Current.CancellationToken))
            {
                var id = keys.ComputeChunkId(chunk.Data.Span);
                var scratch = new byte[chunk.Length];
                var compressed = compressor.TryCompress(chunk.Data.Span, scratch, out var cLen);
                var payload = compressed ? scratch.AsSpan(0, cLen) : chunk.Data.Span;
                using var chunkKey = keys.DeriveChunkKey(id);
                var envelope = new byte[payload.Length + ChunkEnvelope.Overhead];
                ChunkEnvelope.Seal(chunkKey, id, fileKey.Generation, compressed, payload, envelope);
                stored.Add((id, chunk.Length, envelope));
            }

            Assert.Contains(stored, s => ChunkEnvelope.ReadHeader(s.Envelope).Compressed);
            Assert.Contains(stored, s => !ChunkEnvelope.ReadHeader(s.Envelope).Compressed);

            // Download: open, decompress, and verify the chunk ID against the plaintext.
            var restored = new MemoryStream();
            foreach (var (id, length, envelope) in stored)
            {
                using var chunkKey = keys.DeriveChunkKey(id);
                var payload = new byte[envelope.Length - ChunkEnvelope.Overhead];
                Assert.True(ChunkEnvelope.TryOpen(chunkKey, id, envelope, payload, out var n, out var header));
                var plain = new byte[length];
                if (header.Compressed)
                {
                    decompressor.Decompress(payload.AsSpan(0, n), plain);
                }
                else
                {
                    payload.AsSpan(0, n).CopyTo(plain);
                }

                Assert.Equal(id, keys.ComputeChunkId(plain));
                restored.Write(plain);
            }

            Assert.Equal(file, restored.ToArray());
            Assert.True(stored.Sum(s => s.Envelope.Length) < file.Length, "compression should save space on the text half");
        }
    }
}

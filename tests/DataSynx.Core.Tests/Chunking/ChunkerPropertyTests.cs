using System.Security.Cryptography;
using DataSynx.Core.Chunking;

namespace DataSynx.Core.Tests.Chunking;

public sealed class ChunkerPropertyTests
{
    private static readonly ChunkerParameters Small = new(256, 1024, 4096, 2);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(4096)]
    [InlineData(1_000_003)]
    public void Chunks_cover_input_exactly_and_respect_size_bounds(int length)
    {
        var data = TestData.Bytes(99, length);
        var lengths = StreamChunker.ChunkLengths(data, Small);
        Assert.Equal(length, lengths.Sum());
        for (var i = 0; i < lengths.Count; i++)
        {
            Assert.InRange(lengths[i], 1, Small.MaxSize);
            if (i < lengths.Count - 1)
            {
                Assert.True(lengths[i] > Small.MinSize, $"chunk {i} of {lengths[i]} bytes is below min");
            }
        }
    }

    [Fact]
    public async Task Empty_stream_yields_no_chunks()
    {
        var count = 0;
        await foreach (var _ in StreamChunker.ChunkAsync(new MemoryStream(), Small, TestContext.Current.CancellationToken))
        {
            count++;
        }

        Assert.Equal(0, count);
    }

    [Fact]
    public void Constant_data_is_cut_at_max_size()
    {
        // Low-entropy input never matches the mask, so every chunk is forced at max.
        var data = new byte[Small.MaxSize * 3 + 10];
        Assert.Equal([Small.MaxSize, Small.MaxSize, Small.MaxSize, 10], StreamChunker.ChunkLengths(data, Small));
    }

    [Fact]
    public void Average_chunk_size_is_close_to_target()
    {
        var data = TestData.Bytes(5, 16 << 20);
        var lengths = StreamChunker.ChunkLengths(data, Small);
        var mean = lengths.Average();
        // FastCDC with cut-point skipping lands near min + avg; check a sensible band.
        Assert.InRange(mean, Small.AverageSize * 0.9, (Small.MinSize + Small.AverageSize) * 1.25);
    }

    /// <summary>
    /// Content-defined boundaries resynchronise after an edit, so a 1-byte insert or delete re-uploads
    /// only the data around it. FastCDC's normalised chunking occasionally cascades over a few small
    /// chunks, so locality is asserted statistically on the bytes that would be re-uploaded (see
    /// docs/benchmarks/F-1.1-chunker.md for the measured distribution).
    /// </summary>
    [Fact]
    public void One_byte_edits_reupload_little_data()
    {
        var stats = MeasureEdits(TestData.Bytes(11, 2 << 20), Small, trials: 600, seed: 1);
        Assert.True(stats.Median <= 1, $"median chunks changed {stats.Median}");
        Assert.True(stats.P90 <= 2, $"p90 chunks changed {stats.P90}");
        Assert.True(stats.Worst <= 25, $"worst chunks changed {stats.Worst}");
        Assert.True(stats.MeanBytesInAverageChunks <= 1.5, $"mean re-upload {stats.MeanBytesInAverageChunks:F2} x average chunk");
    }

    [Fact]
    public void One_byte_edits_with_default_parameters_reupload_little_data()
    {
        var stats = MeasureEdits(TestData.Bytes(12, 64 << 20), ChunkerParameters.Default, trials: 24, seed: 3);
        Assert.True(stats.Median <= 1, $"median chunks changed {stats.Median}");
        Assert.True(stats.Worst <= 6, $"worst chunks changed {stats.Worst}");
        Assert.True(stats.MeanBytesInAverageChunks <= 1.75, $"mean re-upload {stats.MeanBytesInAverageChunks:F2} x average chunk");
    }

    private sealed record EditStats(int Median, int P90, int Worst, double MeanBytesInAverageChunks);

    private static EditStats MeasureEdits(byte[] original, ChunkerParameters p, int trials, int seed)
    {
        var before = ChunkSet(original, p);
        var averageChunk = (double)original.Length / before.Count;
        var rng = new Random(seed);
        var changedCounts = new List<int>(trials);
        long changedBytes = 0;
        for (var trial = 0; trial < trials; trial++)
        {
            var pos = rng.Next(1, original.Length - 1);
            byte[] edited = trial % 2 == 0
                ? [.. original.AsSpan(0, pos), (byte)rng.Next(256), .. original.AsSpan(pos)]
                : [.. original.AsSpan(0, pos), .. original.AsSpan(pos + 1)];
            var changed = 0;
            var offset = 0;
            foreach (var len in StreamChunker.ChunkLengths(edited, p))
            {
                if (!before.Contains(Convert.ToHexString(SHA256.HashData(edited.AsSpan(offset, len)))))
                {
                    changed++;
                    changedBytes += len;
                }

                offset += len;
            }

            changedCounts.Add(changed);
        }

        changedCounts.Sort();
        return new EditStats(
            changedCounts[trials / 2],
            changedCounts[(int)(trials * 0.9)],
            changedCounts[^1],
            changedBytes / (double)trials / averageChunk);
    }

    private static HashSet<string> ChunkSet(byte[] data, ChunkerParameters p)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var offset = 0;
        foreach (var len in StreamChunker.ChunkLengths(data, p))
        {
            set.Add(Convert.ToHexString(SHA256.HashData(data.AsSpan(offset, len))));
            offset += len;
        }

        return set;
    }
}

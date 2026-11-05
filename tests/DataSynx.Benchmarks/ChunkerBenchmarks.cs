using BenchmarkDotNet.Attributes;
using DataSynx.Core.Chunking;

namespace DataSynx.Benchmarks;

/// <summary>FastCDC throughput (PLAN F-1.1). Reports MB/s via the Throughput column.</summary>
[MemoryDiagnoser]
public class ChunkerBenchmarks
{
    private const int Size = 64 << 20;
    private byte[] _data = [];

    [GlobalSetup]
    public void Setup()
    {
        _data = new byte[Size];
        new Random(42).NextBytes(_data);
    }

    /// <summary>Pure cut-point search over an in-memory buffer (CPU cost of chunking).</summary>
    [Benchmark]
    public int CutPoints_64MiB() => StreamChunker.ChunkLengths(_data).Count;

    /// <summary>Streaming chunker over a memory stream (adds buffering/copy overhead).</summary>
    [Benchmark]
    public async Task<long> Stream_64MiB()
    {
        long total = 0;
        await using var stream = new MemoryStream(_data, writable: false);
        await foreach (var chunk in StreamChunker.ChunkAsync(stream))
        {
            total += chunk.Length;
        }

        return total;
    }
}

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

/// <summary>BLAKE3 throughput (PLAN F-1.2).</summary>
[MemoryDiagnoser]
public class Blake3Benchmarks
{
    private byte[] _data = [];
    private byte[] _key = [];

    [GlobalSetup]
    public void Setup()
    {
        _data = new byte[64 << 20];
        new Random(42).NextBytes(_data);
        _key = new byte[32];
        new Random(7).NextBytes(_key);
    }

    /// <summary>Whole-file hash of 64 MiB (multi-threaded for large inputs).</summary>
    [Benchmark]
    public Core.Crypto.Hash256 Hash_64MiB()
    {
        using var h = Core.Crypto.Blake3Hasher.Create();
        h.Append(_data);
        return h.GetHash();
    }

    /// <summary>Keyed chunk IDs over 64 MiB in 2 MiB chunks (the per-chunk ID path).</summary>
    [Benchmark]
    public int KeyedChunkIds_64MiB_in_2MiB()
    {
        var n = 0;
        for (var off = 0; off < _data.Length; off += 2 << 20)
        {
            n ^= Core.Crypto.Blake3Hashing.KeyedHash(_key, _data.AsSpan(off, 2 << 20)).GetHashCode();
        }

        return n;
    }
}

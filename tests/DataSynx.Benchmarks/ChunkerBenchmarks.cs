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

/// <summary>zstd chunk compression throughput (PLAN F-1.3), per 2 MiB chunk.</summary>
[MemoryDiagnoser]
public class CompressionBenchmarks : IDisposable
{
    private readonly Core.Compression.ChunkCompressor _compressor = new();
    private readonly Core.Compression.ChunkDecompressor _decompressor = new();
    private byte[] _text = [];
    private byte[] _random = [];
    private byte[] _dest = [];
    private byte[] _compressed = [];

    [GlobalSetup]
    public void Setup()
    {
        var words = "sync folder encrypted chunk manifest device share version the a of ".Split(' ');
        var rng = new Random(1);
        var sb = new System.Text.StringBuilder();
        while (sb.Length < (2 << 20))
        {
            sb.Append(words[rng.Next(words.Length)]).Append(' ');
        }

        _text = System.Text.Encoding.UTF8.GetBytes(sb.ToString())[..(2 << 20)];
        _random = new byte[2 << 20];
        rng.NextBytes(_random);
        _dest = new byte[2 << 20];
        _compressor.TryCompress(_text, _dest, out var n);
        _compressed = _dest[..n];
    }

    [Benchmark]
    public bool Compress_text_2MiB() => _compressor.TryCompress(_text, _dest, out _);

    /// <summary>Incompressible chunk: rejected by the probe.</summary>
    [Benchmark]
    public bool Compress_random_2MiB() => _compressor.TryCompress(_random, _dest, out _);

    [Benchmark]
    public void Decompress_text_2MiB() => _decompressor.Decompress(_compressed, _dest);

    [GlobalCleanup]
    public void Dispose()
    {
        _compressor.Dispose();
        _decompressor.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>Crypto throughput and cost (PLAN F-1.4).</summary>
[MemoryDiagnoser]
public class CryptoBenchmarks : IDisposable
{
    private readonly Core.Crypto.SecretBytes _key = Core.Crypto.SecretBytes.Random(32);
    private byte[] _chunk = [];
    private byte[] _sealed = [];
    private byte[] _plain = [];

    [GlobalSetup]
    public void Setup()
    {
        _chunk = new byte[2 << 20];
        new Random(1).NextBytes(_chunk);
        _sealed = new byte[_chunk.Length + Core.Crypto.Aes256Gcm.Overhead];
        _plain = new byte[_chunk.Length];
        Core.Crypto.Aes256Gcm.Seal(_key, _chunk, [], _sealed);
    }

    [Benchmark]
    public int AesGcm_Seal_2MiB() => Core.Crypto.Aes256Gcm.Seal(_key, _chunk, [], _sealed);

    [Benchmark]
    public bool AesGcm_Open_2MiB() => Core.Crypto.Aes256Gcm.TryOpen(_key, _sealed, [], _plain, out _);

    [Benchmark]
    public int Argon2id_Default() { using var k = Core.Crypto.Argon2id.DeriveKey("password", new byte[16], Core.Crypto.Argon2idParameters.Default); return k.Length; }

    [GlobalCleanup]
    public void Dispose()
    {
        _key.Dispose();
        GC.SuppressFinalize(this);
    }
}

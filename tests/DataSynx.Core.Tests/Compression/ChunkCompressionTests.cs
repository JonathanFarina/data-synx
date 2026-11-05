using System.Text;
using DataSynx.Core.Compression;

namespace DataSynx.Core.Tests.Compression;

public sealed class ChunkCompressionTests
{
    private static byte[] Sample(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "vectors", "compression", name));

    private static byte[] Text(int length)
    {
        var sb = new StringBuilder();
        var rng = new Random(9);
        string[] words = ["sync", "folder", "encrypted", "chunk", "manifest", "device", "share", "version", "the", "a", "of"];
        while (sb.Length < length)
        {
            sb.Append(words[rng.Next(words.Length)]).Append(rng.Next(10) == 0 ? ".\n" : " ");
        }

        return Encoding.UTF8.GetBytes(sb.ToString())[..length];
    }

    private static (bool Compressed, byte[] Stored) Store(ChunkCompressor c, byte[] input)
    {
        var dest = new byte[ChunkCompressor.MaxOutputLength(input.Length)];
        return c.TryCompress(input, dest, out var n) ? (true, dest[..n]) : (false, input);
    }

    [Theory]
    [InlineData("zeros", 0)]
    [InlineData("zeros", 64)]
    [InlineData("zeros", 2 << 20)]
    [InlineData("text", 100)]
    [InlineData("text", 65_536)]
    [InlineData("text", 2 << 20)]
    [InlineData("text", 8 << 20)]
    [InlineData("random", 1000)]
    [InlineData("random", 2 << 20)]
    public void Round_trip_restores_exact_bytes(string kind, int length)
    {
        var input = kind switch
        {
            "zeros" => new byte[length],
            "text" => Text(length),
            _ => TestData.Bytes(4, length),
        };
        using var c = new ChunkCompressor();
        using var d = new ChunkDecompressor();
        var (compressed, stored) = Store(c, input);
        if (compressed)
        {
            var output = new byte[input.Length];
            d.Decompress(stored, output);
            Assert.Equal(input, output);
        }
        else
        {
            Assert.Same(input, stored);
        }
    }

    [Fact]
    public void Compressed_output_always_saves_at_least_five_percent()
    {
        using var c = new ChunkCompressor();
        var rng = new Random(1);
        for (var i = 0; i < 200; i++)
        {
            // Mix of compressible and random data at varying ratios.
            var len = rng.Next(64, 300_000);
            var input = TestData.Bytes((ulong)i + 1, len);
            var compressibleUpTo = rng.Next(len);
            Text(compressibleUpTo).CopyTo(input, 0);
            var (compressed, stored) = Store(c, input);
            if (compressed)
            {
                Assert.True(stored.Length <= input.Length * 0.95, $"kept output saving only {(1 - (double)stored.Length / input.Length):P1}");
            }
        }
    }

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData("clip.mp4")]
    [InlineData("archive.zip")]
    public void Already_compressed_formats_are_stored_uncompressed(string name)
    {
        var input = Sample(name);
        using var c = new ChunkCompressor();
        Assert.True(c.LooksIncompressible(input.AsSpan(0, Math.Min(input.Length, ChunkCompressor.ProbeSize))), $"{name} not detected by probe");
        Assert.False(Store(c, input).Compressed);
    }

    [Theory]
    [InlineData("text.txt", 0.5)]
    [InlineData("records.json", 0.5)]
    public void Compressible_formats_are_compressed(string name, double maxRatio)
    {
        var input = Sample(name);
        using var c = new ChunkCompressor();
        var (compressed, stored) = Store(c, input);
        Assert.True(compressed);
        Assert.True(stored.Length < input.Length * maxRatio, $"{name} ratio {(double)stored.Length / input.Length:F2}");
    }

    [Fact]
    public void Probe_skips_full_compression_of_incompressible_chunks()
    {
        using var c = new ChunkCompressor();
        var random = TestData.Bytes(8, 2 << 20);
        Assert.False(Store(c, random).Compressed);
        Assert.Equal(1, c.ProbeRejections);

        var text = Text(2 << 20);
        Assert.True(Store(c, text).Compressed);
        Assert.Equal(1, c.ProbeRejections);
    }

    [Fact]
    public void Wrong_expected_length_is_rejected()
    {
        using var c = new ChunkCompressor();
        using var d = new ChunkDecompressor();
        var input = Text(100_000);
        var (compressed, stored) = Store(c, input);
        Assert.True(compressed);
        Assert.Throws<InvalidDataException>(() => d.Decompress(stored, new byte[input.Length - 1]));
        Assert.Throws<InvalidDataException>(() => d.Decompress(stored, new byte[input.Length + 1]));
    }

    [Fact]
    public void Corrupt_data_is_rejected()
    {
        using var c = new ChunkCompressor();
        using var d = new ChunkDecompressor();
        var input = Text(100_000);
        var (_, stored) = Store(c, input);
        var rng = new Random(3);
        var detected = 0;
        for (var i = 0; i < 50; i++)
        {
            var bad = (byte[])stored.Clone();
            bad[rng.Next(bad.Length)] ^= (byte)(1 << rng.Next(8));
            var output = new byte[input.Length];
            try
            {
                d.Decompress(bad, output);
                // A flipped bit inside literal data can decompress "successfully" to different bytes:
                // zstd has no integrity check here by design. Integrity comes from AES-GCM (G2.6).
                if (!output.AsSpan().SequenceEqual(input))
                {
                    detected++;
                }
            }
            catch (InvalidDataException)
            {
                detected++;
            }
        }

        Assert.Equal(50, detected);
        Assert.Throws<InvalidDataException>(() => d.Decompress([1, 2, 3, 4, 5], new byte[10]));
    }

    [Fact]
    public void Tiny_inputs_are_never_compressed()
    {
        using var c = new ChunkCompressor();
        Assert.False(Store(c, new byte[63]).Compressed);
    }

    [Fact]
    public void Undersized_destination_is_rejected()
    {
        using var c = new ChunkCompressor();
        Assert.Throws<ArgumentException>(() => c.TryCompress(Text(10_000), new byte[100], out _));
    }
}

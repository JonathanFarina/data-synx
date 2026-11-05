using DataSynx.Core.Chunking;

namespace DataSynx.Core.Tests.Chunking;

/// <summary>GUARDRAILS G4.1: memory use must not grow with file size.</summary>
/// <remarks>
/// Runs alone (other tests allocate heavily) and counts allocations on this thread only. The generated
/// stream completes synchronously, so the whole enumeration runs on the calling thread.
/// </remarks>
[Collection(nameof(AllocationSensitive))]
public sealed class ChunkerMemoryTests
{
    [Fact]
    public async Task Chunking_one_gibibyte_allocates_a_bounded_amount()
    {
        const long length = 1L << 30;
        await using var input = new GeneratedStream(seed: 77, length);

        // Warm up so JIT and pool allocations are not counted.
        await foreach (var _ in StreamChunker.ChunkAsync(new GeneratedStream(1, 32 << 20), cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        long total = 0;
        var chunks = 0;
        await foreach (var chunk in StreamChunker.ChunkAsync(input, cancellationToken: TestContext.Current.CancellationToken))
        {
            total += chunk.Length;
            chunks++;
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(length, total);
        Assert.InRange(chunks, 1024 / 8, 1024 / 0.5);
        // One pooled 16 MiB buffer at most, plus small per-chunk overhead: far below the 1 GiB processed.
        Assert.True(allocated < 20L << 20, $"allocated {allocated / (1 << 20)} MiB while chunking 1 GiB");
    }
}

/// <summary>Tests that measure allocations must not run alongside other tests.</summary>
[CollectionDefinition(nameof(AllocationSensitive), DisableParallelization = true)]
public sealed class AllocationSensitive;

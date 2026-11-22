using System.Diagnostics;
using System.Globalization;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Transfer.Upload;

namespace DataSynx.Transfer.Tests;

/// <summary>Runs alone: it measures the whole process's memory.</summary>
[CollectionDefinition(nameof(MemoryMeasured), DisableParallelization = true)]
public sealed class MemoryMeasured;

/// <summary>
/// The F-5.5 criterion: memory stays under 300 MB during a 50 GB upload. Memory doesn't grow with the file's size (that's
/// the design), so CI checks a 2 GiB upload; set <c>DSX_UPLOAD_MEMORY_GB=50</c> for the full-size run (nightly, D-25).
/// </summary>
[Collection(nameof(MemoryMeasured))]
public sealed class UploadMemoryTests
{
    [Fact]
    public async Task Memory_stays_under_300_MB_however_big_the_file()
    {
        var gigabytes = double.TryParse(Environment.GetEnvironmentVariable("DSX_UPLOAD_MEMORY_GB"), CultureInfo.InvariantCulture, out var g) ? g : 2;
        var length = (long)(gigabytes * 1024 * 1024 * 1024);
        using var node = NodeKey.Create(Guid.CreateVersion7(), NodeKind.File);
        using var keys = node.DeriveFileKeys();
        var service = new FakeTransferService { Discard = true };
        using var http = new HttpClient(service, disposeHandler: false);
        using var pipeline = new UploadPipeline(service, new TicketExecutor(http));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var baseline = process.WorkingSet64;
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        long peak = 0, peakHeap = 0, peakCommitted = 0;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                process.Refresh();
                peak = Math.Max(peak, process.WorkingSet64);
                var info = GC.GetGCMemoryInfo();
                peakHeap = Math.Max(peakHeap, GC.GetTotalMemory(false));
                peakCommitted = Math.Max(peakCommitted, info.TotalCommittedBytes);
                await Task.Delay(25, CancellationToken.None);
            }
        }, CancellationToken.None);

        var version = await pipeline.UploadAsync(new GeneratedStream(length), keys, node.NodeId, Guid.CreateVersion7(),
            new ManifestMetadata(DateTimeOffset.UnixEpoch, 0), cancellationToken: TestContext.Current.CancellationToken);
        await stop.CancelAsync();
        await sampler;

        Assert.Equal(length, version.Size);
        Assert.True(version.BytesUploaded >= length, "Incompressible data goes up in full.");
        var growth = (peak - baseline) / (1024.0 * 1024);
        var allocated = (GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore) / (1024 * 1024);
        TestContext.Current.TestOutputHelper?.WriteLine($"Uploading {gigabytes} GB: memory grew {growth:F0} MB (managed heap peak {peakHeap / (1024 * 1024)} MB, {allocated} MB allocated).");
        Assert.True(growth < 300, $"Memory grew by {growth:F0} MB (peak {peak / (1024 * 1024)} MB; managed heap peak {peakHeap / (1024 * 1024)} MB, committed {peakCommitted / (1024 * 1024)} MB; {allocated} MB allocated) uploading {gigabytes} GB.");
    }
}

using System.Diagnostics;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Transfer.Scheduling;
using DataSynx.Transfer.Upload;

namespace DataSynx.Transfer.Tests;

/// <summary>
/// The F-5.7 criteria on a shaped link (<see cref="LinkSimulator"/>): uploads reach at least 90% of the link's
/// throughput, and small files sync as fast during a big transfer as without one. The link is scaled down from 1 Gbps
/// so the run takes seconds, keeping its shape: one connection gets a fraction of the line, so only enough parallel
/// connections fill it.
/// </summary>
[Collection(nameof(MemoryMeasured))] // timing-sensitive: runs alone
public sealed class SchedulerLinkTests : IDisposable
{
    // Slow enough that encrypting and hashing never set the pace, even on a busy shared CI machine running other test
    // assemblies alongside (at 64 MiB/s, macOS runners fell to ~34 MiB/s on the CPU with the scheduler at 9 connections).
    private const long Link = 24L * 1024 * 1024;          // bytes per second
    private const long PerConnection = 3L * 1024 * 1024;  // one connection's share: 8 needed to fill the link
    private static readonly TimeSpan RoundTrip = TimeSpan.FromMilliseconds(20);
    private static readonly ManifestMetadata Meta = new(DateTimeOffset.UnixEpoch, 0);
    private readonly NodeKey _node = NodeKey.Create(Guid.CreateVersion7(), NodeKind.File);
    private readonly FileKeys _keys;

    public SchedulerLinkTests() => _keys = _node.DeriveFileKeys();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _keys.Dispose();
        _node.Dispose();
    }

    private static SchedulerOptions Fast => new() { Interval = TimeSpan.FromMilliseconds(250) };

    [Fact]
    public async Task Uploads_reach_at_least_90_percent_of_the_link()
    {
        var service = new FakeTransferService { Discard = true };
        var link = new LinkSimulator(service, Link, PerConnection, RoundTrip);
        using var http = new HttpClient(link);
        using var scheduler = new TransferScheduler(Fast);
        using var pipeline = new UploadPipeline(service, new TicketExecutor(http), new UploadOptions { Scheduler = scheduler });
        var length = Link * 14; // about 14 seconds of the link

        // Measured once the scheduler has found its level (a few seconds in), as utilisation on a big transfer is.
        var watch = Stopwatch.StartNew();
        var upload = pipeline.UploadAsync(new GeneratedStream(length), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct);
        await Task.WhenAny(upload, Task.Delay(TimeSpan.FromSeconds(4), Ct));
        var (startBytes, startTime) = (link.Bytes, watch.Elapsed);
        await upload;
        var throughput = (link.Bytes - startBytes) / (watch.Elapsed - startTime).TotalSeconds;

        Assert.True(throughput >= 0.9 * Link, $"{throughput / (1024 * 1024):F1} MiB/s of a {Link / (1024 * 1024)} MiB/s link (limit reached {scheduler.Limit}).");
        Assert.True(scheduler.Limit > new SchedulerOptions().InitialConcurrency, $"The limit stayed at {scheduler.Limit}: it should have stepped up to fill the link.");
    }

    [Fact]
    public async Task Small_files_sync_as_fast_during_a_big_transfer()
    {
        var service = new FakeTransferService { Discard = true };
        var link = new LinkSimulator(service, Link, PerConnection, RoundTrip);
        using var http = new HttpClient(link);
        using var scheduler = new TransferScheduler(Fast);
        var executor = new TicketExecutor(http);
        using var small = new UploadPipeline(service, executor, new UploadOptions { Scheduler = scheduler, Lane = TransferLane.Interactive });

        async Task<double> P95Async(int seed)
        {
            var times = new List<double>();
            for (var i = 0; i < 20; i++)
            {
                var data = new byte[8 * 1024];
                new Random(seed + i).NextBytes(data);
                var watch = Stopwatch.StartNew();
                await small.UploadAsync(new MemoryStream(data), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: Ct);
                times.Add(watch.Elapsed.TotalMilliseconds);
            }

            times.Sort();
            return times[18];
        }

        async Task<(double Idle, double Busy)> MeasureAsync(int attempt)
        {
            var idle = await P95Async(1000 + attempt * 100);

            // Now a big upload fills the link (the "20 GB" transfer, scaled to the test's link).
            using var big = new UploadPipeline(service, executor, new UploadOptions { Scheduler = scheduler });
            using var stop = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, Ct);
            var bulk = big.UploadAsync(new GeneratedStream(Link * 1000), _keys, _node.NodeId, Guid.CreateVersion7(), Meta, cancellationToken: linked.Token);
            var saturated = Stopwatch.StartNew();
            while (scheduler.Active.Bulk < 6 && saturated.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(50, Ct);
            }

            var busy = await P95Async(2000 + attempt * 100);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bulk);
            return (idle, busy);
        }

        // Wall-clock timing on a shared machine (CI runs test assemblies in parallel): a scheduler that let bulk traffic
        // delay small files fails every attempt; a busy CPU fails one now and then. So the best of three counts.
        var results = new List<(double Idle, double Busy)>();
        for (var attempt = 0; attempt < 3 && (results.Count == 0 || results[^1].Busy > results[^1].Idle + 100); attempt++)
        {
            results.Add(await MeasureAsync(attempt));
        }

        var (idle, busy) = results.MinBy(r => r.Busy - r.Idle);
        Assert.True(busy <= idle + 100, $"Small-file uploads: p95 {busy:F0} ms during the big transfer, {idle:F0} ms on an idle link (attempts: {string.Join("; ", results.Select(r => $"{r.Busy:F0}/{r.Idle:F0}"))}).");
    }
}

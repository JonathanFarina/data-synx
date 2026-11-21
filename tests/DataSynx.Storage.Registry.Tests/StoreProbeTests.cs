using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;

namespace DataSynx.Storage.Registry.Tests;

/// <summary>The probe notices each way a store can misbehave, and always cleans up (no database needed).</summary>
public sealed class StoreProbeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dsx-probe-" + Guid.NewGuid().ToString("N"));
    private readonly IBlobStore _real;

    public StoreProbeTests() => _real = StoreFactory.Build(
        new StoreSpec("fs-probe", StoreProvider.FileSystem, new JsonObject { ["root"] = _root, ["public_base_url"] = "http://127.0.0.1:9/" }, new JsonObject { ["signing_key"] = RegistryHarness.NewSigningKey() }),
        TimeProvider.System);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        (_real as IDisposable)?.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async Task<int> LeftoversAsync()
    {
        var n = 0;
        await foreach (var _ in _real.ListAsync(StoreProbe.Prefix, Ct))
        {
            n++;
        }

        return n;
    }

    private async Task<ProbeResult> ProbeAsync(Faults faults, TimeSpan? timeout = null) =>
        await StoreProbe.RunAsync(new FaultyStore(_real, faults), Ct, timeout);

    private static (string Name, bool Ok)[] Outcome(ProbeResult r) => [.. r.Steps.Select(s => (s.Name, s.Ok))];

    [Fact]
    public async Task A_healthy_store_passes_every_step_and_is_left_clean()
    {
        var r = await ProbeAsync(new Faults());
        Assert.True(r.Ok);
        Assert.Equal([("write", true), ("head", true), ("read", true), ("list", true), ("tickets", true), ("delete", true)], Outcome(r));
        Assert.All(r.Steps, s => Assert.Null(s.Error));
        Assert.Equal(0, await LeftoversAsync());
    }

    [Fact]
    public async Task A_failed_write_stops_the_probe()
    {
        var r = await ProbeAsync(new Faults { Write = true });
        Assert.Equal([("write", false)], Outcome(r));
        Assert.Equal("write: InvalidOperationException: injected write failure", r.FirstError);
    }

    [Theory]
    [InlineData("head", "the object's size is wrong or it's missing")]
    [InlineData("read", "the bytes read back differ from those written")]
    [InlineData("list", "the object isn't listed")]
    [InlineData("tickets", "InvalidOperationException: injected ticket failure")]
    public async Task A_failing_step_skips_the_rest_but_the_object_is_still_deleted(string step, string error)
    {
        var faults = new Faults { Head = step == "head", Read = step == "read", List = step == "list", Tickets = step == "tickets" };
        var r = await ProbeAsync(faults);

        Assert.False(r.Ok);
        string[] order = ["write", "head", "read", "list", "tickets"];
        var expected = order.TakeWhile(s => s != step).Select(s => (s, true)).Append((step, false)).Append(("delete", true));
        Assert.Equal(expected, Outcome(r));
        Assert.Equal(error, r.Steps.Single(s => !s.Ok).Error);
        Assert.Equal(0, await LeftoversAsync());
    }

    [Fact]
    public async Task A_delete_that_does_nothing_is_caught()
    {
        var r = await ProbeAsync(new Faults { Delete = true });
        Assert.Equal(("delete", false), Outcome(r)[^1]);
        Assert.Equal("the object is still there after deleting it", r.Steps[^1].Error);
        Assert.Equal(1, await LeftoversAsync()); // the bucket's lifecycle rule removes these in production
    }

    [Fact]
    public async Task A_step_that_hangs_times_out_and_the_rest_still_runs()
    {
        var r = await ProbeAsync(new Faults { HangHead = true }, TimeSpan.FromMilliseconds(200));
        var head = r.Steps.Single(s => s.Name == "head");
        Assert.False(head.Ok);
        Assert.Equal("timed out after 0 s", head.Error);
        Assert.True(r.Steps.Single(s => s.Name == "delete").Ok);
        Assert.Equal(0, await LeftoversAsync());
    }

    [Fact]
    public async Task Cancelling_the_probe_cancels_it_rather_than_reporting_a_failure()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var store = new FaultyStore(_real, new Faults { HangHead = true });
        var run = StoreProbe.RunAsync(store, cts.Token, TimeSpan.FromMinutes(1));
        await store.HeadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(0, await LeftoversAsync()); // cleanup still ran
    }

    [Fact]
    public void Failure_descriptions_are_one_trimmed_line()
    {
        var d = StoreProbe.Describe(new AggregateException(new IOException("line one\nline two " + new string('x', 400))));
        Assert.StartsWith("IOException: line one line two x", d, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', d);
        Assert.Equal("IOException: ".Length + 300 + 1, d.Length);
        Assert.EndsWith("…", d, StringComparison.Ordinal);
        Assert.Equal("IOException: short", StoreProbe.Describe(new IOException("short")));
    }

    private sealed class Faults
    {
        public bool Write { get; init; }

        public bool Head { get; init; }

        public bool HangHead { get; init; }

        public bool Read { get; init; }

        public bool List { get; init; }

        public bool Tickets { get; init; }

        public bool Delete { get; init; }
    }

    private sealed class FaultyStore(IBlobStore inner, Faults f) : DelegatingStore(inner)
    {
        private int _heads;

        public TaskCompletionSource HeadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task WriteAsync(BlobKey key, Stream content, long length, BlobChecksum checksum, CancellationToken cancellationToken) =>
            f.Write ? throw new InvalidOperationException("injected write failure") : base.WriteAsync(key, content, length, checksum, cancellationToken);

        public override async Task<BlobInfo?> HeadAsync(BlobKey key, CancellationToken cancellationToken)
        {
            // Only the first head is the probe's "head" step; later ones check the delete.
            if (Interlocked.Increment(ref _heads) == 1)
            {
                if (f.HangHead)
                {
                    HeadStarted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                if (f.Head)
                {
                    return await base.HeadAsync(key, cancellationToken) is { } info ? info with { Length = info.Length + 1 } : null;
                }
            }

            return await base.HeadAsync(key, cancellationToken);
        }

        public override async Task<Stream> OpenReadAsync(BlobKey key, ByteRange? range, CancellationToken cancellationToken)
        {
            if (!f.Read)
            {
                return await base.OpenReadAsync(key, range, cancellationToken);
            }

            await using var s = await base.OpenReadAsync(key, range, cancellationToken);
            using var m = new MemoryStream();
            await s.CopyToAsync(m, cancellationToken);
            var bytes = m.ToArray();
            bytes[^1] ^= 1;
            return new MemoryStream(bytes);
        }

        public override async IAsyncEnumerable<BlobInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var b in base.ListAsync(prefix, cancellationToken))
            {
                // A listing that shows something else, but not the probe's object.
                yield return f.List ? new BlobInfo(new BlobKey(StoreProbe.Prefix + "someone-else"), b.Length) : b;
            }
        }

        public override Task<TransferTicket> CreateDownloadTicketAsync(BlobKey key, ByteRange? range, TimeSpan ttl, CancellationToken cancellationToken) =>
            f.Tickets ? throw new InvalidOperationException("injected ticket failure") : base.CreateDownloadTicketAsync(key, range, ttl, cancellationToken);

        public override Task DeleteAsync(BlobKey key, CancellationToken cancellationToken) =>
            f.Delete ? Task.CompletedTask : base.DeleteAsync(key, cancellationToken);
    }
}

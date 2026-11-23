using System.Diagnostics;
using System.Threading.Channels;
using DataSynx.Protocol.Namespace.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using static DataSynx.Testing.CommitBuilder;

namespace DataSynx.Api.Tests;

/// <summary>NamespaceService.WatchChanges (F-4.5): signals within half a second, across API instances.</summary>
public sealed partial class SignInTests
{
    /// <summary>A watch stream read in the background, so the test can wait for signals with timeouts.</summary>
    private sealed class Watcher : IAsyncDisposable
    {
        private readonly AsyncServerStreamingCall<ChangeSignal> _call;
        private readonly CancellationTokenSource _stop = new();
        private readonly Channel<ChangeSignal> _signals = System.Threading.Channels.Channel.CreateUnbounded<ChangeSignal>();
        private readonly Task _reader;

        public Watcher(NamespaceService.NamespaceServiceClient client, Metadata auth, string cursor)
        {
            var request = new WatchChangesRequest();
            request.Scopes.Add(new WatchedScope { Scope = new NamespaceScope(), Cursor = cursor });
            _call = client.WatchChanges(request, auth, cancellationToken: _stop.Token);
            _reader = Task.Run(async () =>
            {
                try
                {
                    await foreach (var s in _call.ResponseStream.ReadAllAsync(_stop.Token))
                    {
                        await _signals.Writer.WriteAsync(s);
                    }

                    _signals.Writer.TryComplete();
                }
                catch (Exception e)
                {
                    _signals.Writer.TryComplete(e);
                }
            });
        }

        /// <summary>The next signal within <paramref name="timeout"/>, or null if none came.</summary>
        public async Task<ChangeSignal?> NextAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                return await _signals.Reader.ReadAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        /// <summary>How the stream ended (waits up to <paramref name="timeout"/>).</summary>
        public async Task<Exception?> EndAsync(TimeSpan timeout)
        {
            await _reader.WaitAsync(timeout);
            return _signals.Reader.Completion.Exception?.InnerException ?? (_signals.Reader.Completion.IsCompleted ? null : new TimeoutException());
        }

        /// <summary>Drops any signals already received.</summary>
        public void Drain()
        {
            while (_signals.Reader.TryRead(out _))
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try
            {
                await _reader;
            }
            catch (OperationCanceledException)
            {
            }

            _call.Dispose();
            _stop.Dispose();
        }
    }

    private static readonly TimeSpan SignalWait = TimeSpan.FromSeconds(5);

    private static async Task<string> HeadCursorAsync(NamespaceService.NamespaceServiceClient client, Metadata auth) =>
        (await client.GetSnapshotAsync(new GetSnapshotRequest(), auth, cancellationToken: Ct)).Cursor;

    private static async Task NewFolderViaApiAsync(NamespaceService.NamespaceServiceClient client, Metadata auth, Guid parent)
    {
        var r = await client.CommitAsync(Request(Folder(Guid.CreateVersion7(), parent)), auth, cancellationToken: Ct);
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, r.OutcomeCase);
    }

    [Fact]
    public async Task A_watcher_behind_the_head_hears_at_once_and_one_at_the_head_only_when_something_changes()
    {
        var (_, auth, root) = await NamespaceUserAsync("watcher@example.com");
        await NewFolderViaApiAsync(Namespace, auth, root);

        await using (var behind = new Watcher(Namespace, auth, "c1.0"))
        {
            Assert.NotNull(await behind.NextAsync(SignalWait));
        }

        await using (var garbled = new Watcher(Namespace, auth, "not a cursor"))
        {
            Assert.NotNull(await garbled.NextAsync(SignalWait)); // ListChanges will then ask for a reset
        }

        var cursor = await HeadCursorAsync(Namespace, auth);
        await using var current = new Watcher(Namespace, auth, cursor);
        Assert.Null(await current.NextAsync(TimeSpan.FromSeconds(1.5)));
        await NewFolderViaApiAsync(Namespace, auth, root);
        var signal = await current.NextAsync(SignalWait);
        Assert.NotNull(signal);
        Assert.True(signal!.Scope.ShareId.IsEmpty);
        Assert.False(signal.AccessLost);
    }

    /// <summary>
    /// The F-4.5 criterion: a commit on one API instance reaches a device watching through another instance, with a 95th
    /// percentile under 500 ms (measured from the start of the commit call to the signal's arrival).
    /// </summary>
    [Fact]
    public async Task Changes_reach_watchers_on_other_instances_within_half_a_second()
    {
        var (_, auth, root) = await NamespaceUserAsync("fanout@example.com");
        await using var second = Factory();
        using var secondChannel = Channel(second);
        var writer = new NamespaceService.NamespaceServiceClient(secondChannel);

        await using var watcher = new Watcher(Namespace, auth, await HeadCursorAsync(Namespace, auth));

        // Warm up until both instances are listening (the first commits may land before the second instance's listener).
        var warm = Stopwatch.StartNew();
        while (true)
        {
            await NewFolderViaApiAsync(writer, auth, root);
            if (await watcher.NextAsync(TimeSpan.FromMilliseconds(500)) is not null)
            {
                break;
            }

            Assert.True(warm.Elapsed < TimeSpan.FromSeconds(20), "The instances never started passing signals.");
        }

        var latencies = new List<double>();
        for (var i = 0; i < 40; i++)
        {
            watcher.Drain();
            var sw = Stopwatch.StartNew();
            await NewFolderViaApiAsync(writer, auth, root);
            Assert.NotNull(await watcher.NextAsync(SignalWait));
            latencies.Add(sw.Elapsed.TotalMilliseconds);
        }

        latencies.Sort();
        var p95 = latencies[(int)Math.Ceiling(latencies.Count * 0.95) - 1];
        Assert.True(p95 < 500, $"p95 {p95:F0} ms (all: {string.Join(", ", latencies.Select(l => l.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)))})");
    }

    [Fact]
    public async Task Bursts_coalesce_and_other_accounts_changes_stay_silent()
    {
        var (_, auth, root) = await NamespaceUserAsync("burst@example.com");
        var (_, otherAuth, otherRoot) = await NamespaceUserAsync("quiet@example.com");
        var cursor = await HeadCursorAsync(Namespace, auth);
        await using var watcher = new Watcher(Namespace, auth, cursor);

        // Someone else's activity: nothing.
        for (var i = 0; i < 5; i++)
        {
            await NewFolderViaApiAsync(Namespace, otherAuth, otherRoot);
        }

        Assert.Null(await watcher.NextAsync(TimeSpan.FromSeconds(1.5)));

        // Twenty commits in quick succession: at least one signal, and following them up finds every change.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => NewFolderViaApiAsync(Namespace, auth, root)));
        Assert.NotNull(await watcher.NextAsync(SignalWait));
        var changes = await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = cursor }, auth, cancellationToken: Ct);
        Assert.Equal(20, changes.Changes.Count);
    }

    [Fact]
    public async Task A_lost_listener_connection_is_reestablished_and_watchers_are_told_to_check()
    {
        var (_, auth, root) = await NamespaceUserAsync("resilient@example.com");
        await using var watcher = new Watcher(Namespace, auth, await HeadCursorAsync(Namespace, auth));
        await NewFolderViaApiAsync(Namespace, auth, root);
        Assert.NotNull(await watcher.NextAsync(SignalWait)); // listening

        // Kill the instance's listening connection and change something while it may be down: the notification can be
        // lost, but once the connection is back every watcher is checked, so the change still reaches the device.
        watcher.Drain();
        Assert.True(await Count("SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = current_database() AND query = 'LISTEN dsx_namespace_changed'") >= 1);
        await NewFolderViaApiAsync(Namespace, auth, root);
        Assert.NotNull(await watcher.NextAsync(TimeSpan.FromSeconds(10)));

        // And signals keep flowing afterwards.
        watcher.Drain();
        await NewFolderViaApiAsync(Namespace, auth, root);
        Assert.NotNull(await watcher.NextAsync(SignalWait));
    }

    [Fact]
    public async Task Watch_streams_end_with_the_access_token_and_are_limited_and_checked()
    {
        var (_, auth, _) = await NamespaceUserAsync("expiring@example.com");
        var cursor = await HeadCursorAsync(Namespace, auth);

        // When the access token expires, the stream ends: the device refreshes and watches again.
        var watcher = new Watcher(Namespace, auth, cursor);
        _time.Advance(TimeSpan.FromMinutes(16));
        var end = await watcher.EndAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(StatusCode.Unauthenticated, Assert.IsType<RpcException>(end).StatusCode);
        await watcher.DisposeAsync();

        var (streams, fresh, _) = await NamespaceUserAsync("streams@example.com");
        var freshCursor = await HeadCursorAsync(Namespace, fresh);

        // Bad requests and anonymous callers.
        async Task<StatusCode> Refused(WatchChangesRequest r, Metadata? headers)
        {
            // A stream that is (wrongly) allowed would wait for a signal forever: give up after a while.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            using var call = Namespace.WatchChanges(r, headers, cancellationToken: limit.Token);
            var e = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(limit.Token));
            Assert.False(limit.IsCancellationRequested && !Ct.IsCancellationRequested, "The stream was allowed.");
            return e.StatusCode;
        }

        Assert.Equal(StatusCode.InvalidArgument, await Refused(new WatchChangesRequest(), fresh));
        var shared = new WatchChangesRequest();
        shared.Scopes.Add(new WatchedScope { Scope = new NamespaceScope { ShareId = ByteString.CopyFrom(new byte[16]) } });
        Assert.Equal(StatusCode.InvalidArgument, await Refused(shared, fresh));
        var plain = new WatchChangesRequest();
        plain.Scopes.Add(new WatchedScope { Scope = new NamespaceScope(), Cursor = freshCursor });
        Assert.Equal(StatusCode.Unauthenticated, await Refused(plain, null));

        // At most 64 open streams per account per instance.
        var open = new List<Watcher>();
        try
        {
            for (var i = 0; i < 64; i++)
            {
                open.Add(new Watcher(Namespace, fresh, freshCursor));
            }

            // Let them all subscribe (not a fixed delay: a slow machine takes longer).
            var notifierNow = _factory.Services.GetRequiredService<DataSynx.Api.Nodes.ChangeNotifier>();
            var subscribing = Stopwatch.StartNew();
            while (notifierNow.SubscriberCount(streams.AccountId) < 64)
            {
                Assert.True(subscribing.Elapsed < TimeSpan.FromSeconds(30), $"Only {notifierNow.SubscriberCount(streams.AccountId)} of 64 streams subscribed.");
                await Task.Delay(50, Ct);
            }

            Assert.Equal(StatusCode.ResourceExhausted, await Refused(plain, fresh));
        }
        finally
        {
            foreach (var w in open)
            {
                await w.DisposeAsync();
            }
        }

        // Closed streams give their slots back.
        var notifier = _factory.Services.GetRequiredService<DataSynx.Api.Nodes.ChangeNotifier>();
        var account = streams.AccountId;
        var freed = Stopwatch.StartNew();
        while (notifier.SubscriberCount(account) > 0)
        {
            Assert.True(freed.Elapsed < TimeSpan.FromSeconds(10), $"{notifier.SubscriberCount(account)} subscriptions outlived their streams.");
            await Task.Delay(50, Ct);
        }

        await using var again = new Watcher(Namespace, fresh, "stale"); // an unreadable cursor is signalled at once
        Assert.NotNull(await again.NextAsync(SignalWait));
    }
}

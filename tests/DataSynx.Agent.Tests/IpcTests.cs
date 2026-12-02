using DataSynx.Agent.Ipc;
using DataSynx.Protocol.Agent.V1;
using DataSynx.Sync.Local;
using DataSynx.Sync.Planning;
using DataSynx.Sync.Secrets;
using DataSynx.Sync.State;
using DataSynx.Transfer.Scheduling;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Data.Sqlite;

namespace DataSynx.Agent.Tests;

/// <summary>The agent's local API (F-5.12): served only to this user, with the per-boot token, over a socket or pipe.</summary>
public sealed class IpcTests : IAsyncLifetime
{
    // Unix socket paths are limited to about 100 bytes: keep the folder short.
    private readonly string _dir = Path.Combine(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp", "dsx-ipc-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Guid _root = Guid.CreateVersion7();
    private readonly Lock _stateGate = new();
    private SyncStateDb _state = null!;
    private TransferScheduler _scheduler = null!;
    private BandwidthLimiter _up = null!, _down = null!;
    private AgentControl _control = null!;
    private IpcEndpoint _endpoint = null!;
    private AgentService.AgentServiceClient _client = null!;
    private GrpcChannel _channel = null!;

    private string Root => Path.Combine(_dir, "root");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Root);
        _state = SyncStateDb.Open(Path.Combine(_dir, "state.db"), Guid.CreateVersion7());
        _scheduler = new TransferScheduler();
        (_up, _down) = (new BandwidthLimiter(0), new BandwidthLimiter(0));
        _control = new AgentControl(_state, _stateGate, _scheduler, new LocalTrash(Root), _up, _down, _root);
        var address = OperatingSystem.IsWindows() ? new IpcAddress(null, "dsx-test-" + Guid.NewGuid().ToString("N")) { TokenFile = Path.Combine(_dir, "run", "token") } : new IpcAddress(Path.Combine(_dir, "run", "agent.sock"), null);
        _endpoint = await IpcEndpoint.StartAsync(address, _control, Ct);
        (_client, _channel) = IpcEndpoint.Connect(address);
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Dispose();
        await _endpoint.DisposeAsync();
        _scheduler.Dispose();
        _state.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    [Fact]
    public async Task Settings_in_the_environment_never_put_the_local_API_on_a_network_port()
    {
        using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Environment.SetEnvironmentVariable("Kestrel__Endpoints__Leak__Url", $"http://127.0.0.1:{port}");
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", $"http://127.0.0.1:{port}");
        try
        {
            var address = OperatingSystem.IsWindows() ? new IpcAddress(null, "dsx-test-" + Guid.NewGuid().ToString("N")) { TokenFile = Path.Combine(_dir, "run", "token") } : new IpcAddress(Path.Combine(_dir, "env", "agent.sock"), null);
            await using var endpoint = await IpcEndpoint.StartAsync(address, _control, Ct);
            using var tcp = new System.Net.Sockets.TcpClient();
            await Assert.ThrowsAnyAsync<System.Net.Sockets.SocketException>(() => tcp.ConnectAsync(System.Net.IPAddress.Loopback, port, Ct).AsTask());
        }
        finally
        {
            Environment.SetEnvironmentVariable("Kestrel__Endpoints__Leak__Url", null);
            Environment.SetEnvironmentVariable("ASPNETCORE_URLS", null);
        }
    }

    [Fact]
    public async Task A_client_gives_up_quickly_when_no_agent_is_listening()
    {
        var nowhere = OperatingSystem.IsWindows() ? new IpcAddress(null, "dsx-none-" + Guid.NewGuid().ToString("N")) : new IpcAddress(Path.Combine(_dir, "none", "agent.sock"), null);
        var (client, channel) = IpcEndpoint.Connect(nowhere, "token");
        using (channel)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            await Assert.ThrowsAsync<RpcException>(() => client.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct).ResponseAsync);
            Assert.True(started.Elapsed < IpcEndpoint.ConnectTimeout + TimeSpan.FromSeconds(10), started.Elapsed.ToString());
        }
    }

    [Fact]
    public void Each_data_folder_gets_its_own_address()
    {
        var a = IpcAddress.ForCurrentUser(Path.Combine(Path.GetTempPath(), "dsx-a"));
        var b = IpcAddress.ForCurrentUser(Path.Combine(Path.GetTempPath(), "dsx-b"));
        Assert.NotEqual(a, b);
        Assert.Equal(a, IpcAddress.ForCurrentUser(Path.Combine(Path.GetTempPath(), "dsx-a") + Path.DirectorySeparatorChar)); // the same folder, written differently
        if (OperatingSystem.IsWindows())
        {
            Assert.StartsWith("datasynx-agent-S-1-", a.PipeName, StringComparison.Ordinal);
            Assert.Equal(a.PipeName, IpcAddress.ForCurrentUser(Path.Combine(Path.GetTempPath(), "DSX-A")).PipeName); // paths ignore case
        }
        else
        {
            Assert.Equal(Path.Combine(Path.GetTempPath(), "dsx-a", "agent.sock"), a.SocketPath);
        }
    }

    [Fact]
    public async Task Share_calls_wait_for_the_agent_and_check_their_arguments()
    {
        Assert.Equal(StatusCode.Unavailable, (await Assert.ThrowsAsync<RpcException>(() => _client.ListSharesAsync(new ListSharesRequest(), cancellationToken: Ct).ResponseAsync)).StatusCode);
        Assert.Equal(StatusCode.Unavailable, (await Assert.ThrowsAsync<RpcException>(() =>
            _client.AcceptShareAsync(new AcceptShareRequest { ShareId = ByteString.CopyFrom(new byte[16]) }, cancellationToken: Ct).ResponseAsync)).StatusCode);
        foreach (var bad in new[] { ByteString.Empty, ByteString.CopyFrom(new byte[15]) })
        {
            Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(() =>
                _client.DeclineShareAsync(new DeclineShareRequest { ShareId = bad }, cancellationToken: Ct).ResponseAsync)).StatusCode);
        }
    }

    [Fact]
    public async Task Only_calls_with_the_agents_token_are_served()
    {
        Assert.Equal(SyncState.UpToDate, (await _client.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct)).State);

        var (wrong, channel) = IpcEndpoint.Connect(_endpoint.Address, Convert.ToBase64String(new byte[32]));
        using (channel)
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => wrong.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct).ResponseAsync);
            Assert.Equal(StatusCode.Unauthenticated, e.StatusCode);
            var stream = wrong.WatchStatus(new WatchStatusRequest(), cancellationToken: Ct);
            Assert.Equal(StatusCode.Unauthenticated, (await Assert.ThrowsAsync<RpcException>(() => stream.ResponseStream.MoveNext(Ct))).StatusCode);
        }

        // A fresh start makes a fresh token: the old one stops working.
        var old = IpcEndpoint.ReadToken(_endpoint.Address)!;
        await _endpoint.DisposeAsync();
        _endpoint = await IpcEndpoint.StartAsync(_endpoint.Address, _control, Ct);
        var (stale, staleChannel) = IpcEndpoint.Connect(_endpoint.Address, old);
        using (staleChannel)
        {
            Assert.Equal(StatusCode.Unauthenticated, (await Assert.ThrowsAsync<RpcException>(() => stale.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct).ResponseAsync)).StatusCode);
        }

        _channel.Dispose();
        (_client, _channel) = IpcEndpoint.Connect(_endpoint.Address);
        Assert.Equal(SyncState.UpToDate, (await _client.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct)).State);
    }

    [Fact]
    public void The_socket_is_for_this_user_alone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix socket permissions (on Windows the pipe's ACL is checked by connecting with CurrentUserOnly).");
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_endpoint.Address.SocketPath!));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(_endpoint.Address.SocketPath!)!));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_endpoint.Address.TokenPath));
            Assert.Equal(Path.GetDirectoryName(_endpoint.Address.SocketPath), Path.GetDirectoryName(_endpoint.Address.TokenPath));
        }
    }

    [Fact]
    public async Task Recent_activity_is_listed_newest_first_and_only_the_last_hundred_are_kept()
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(1_000_000);
        for (var i = 0; i < AgentControl.ActivityKept + 5; i++)
        {
            _control.RecordActivity(Path.Combine(Root, $"f{i}.txt"), i % 2 == 0 ? ActivityKind.Uploaded : ActivityKind.Downloaded, at.AddSeconds(i));
        }

        var three = (await _client.ListActivityAsync(new ListActivityRequest { Limit = 3 }, cancellationToken: Ct)).Activity;
        Assert.Equal(["f104.txt", "f103.txt", "f102.txt"], three.Select(a => Path.GetFileName(a.Path)));
        Assert.Equal((ActivityKind.Uploaded, at.AddSeconds(104).ToUnixTimeMilliseconds()), (three[0].Kind, three[0].UnixMs));
        var all = (await _client.ListActivityAsync(new ListActivityRequest(), cancellationToken: Ct)).Activity;
        Assert.Equal(AgentControl.ActivityKept, all.Count);
        Assert.Equal("f5.txt", Path.GetFileName(all[^1].Path));
        Assert.Equal(AgentControl.ActivityKept, (await _client.ListActivityAsync(new ListActivityRequest { Limit = 5000 }, cancellationToken: Ct)).Activity.Count);
        Assert.Equal(AgentControl.ActivityKept, _control.RecentActivity(int.MaxValue).Count); // older ones are dropped, not just hidden
    }

    [Fact]
    public async Task The_token_file_goes_when_the_agent_stops()
    {
        Assert.NotNull(IpcEndpoint.ReadToken(_endpoint.Address));
        await _endpoint.DisposeAsync();
        Assert.Null(IpcEndpoint.ReadToken(_endpoint.Address));
        Assert.Throws<InvalidOperationException>(() => IpcEndpoint.Connect(_endpoint.Address));
        _endpoint = await IpcEndpoint.StartAsync(_endpoint.Address, _control, Ct);
    }

    [Fact]
    public async Task Signed_out_the_status_says_so_and_sync_calls_wait_for_a_session()
    {
        var supervisor = new AgentSupervisor();
        var address = OperatingSystem.IsWindows()
            ? new IpcAddress(null, "dsx-test-" + Guid.NewGuid().ToString("N")) { TokenFile = Path.Combine(_dir, "out", "token") }
            : new IpcAddress(Path.Combine(_dir, "out", "agent.sock"), null);
        await using var endpoint = await IpcEndpoint.StartAsync(address, supervisor, Ct);
        var (client, channel) = IpcEndpoint.Connect(address);
        using (channel)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            var stream = client.WatchStatus(new WatchStatusRequest(), cancellationToken: cts.Token);
            Assert.True(await stream.ResponseStream.MoveNext(cts.Token));
            Assert.Equal(SyncState.SignedOut, stream.ResponseStream.Current.State);
            Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(() => client.PauseAsync(new PauseRequest(), cancellationToken: Ct).ResponseAsync)).StatusCode);
            Assert.Equal(StatusCode.Unimplemented, (await Assert.ThrowsAsync<RpcException>(() => client.GetSetupAsync(new GetSetupRequest(), cancellationToken: Ct).ResponseAsync)).StatusCode);

            // The session starts: the same watch follows it, and its calls are served.
            supervisor.Attach(_control);
            Assert.True(await stream.ResponseStream.MoveNext(cts.Token));
            Assert.Equal(SyncState.UpToDate, stream.ResponseStream.Current.State);
            _control.Publish(new AgentStatus { State = SyncState.Syncing, FilesPending = 3 });
            Assert.True(await stream.ResponseStream.MoveNext(cts.Token));
            Assert.Equal(3u, stream.ResponseStream.Current.FilesPending);
            await client.PauseAsync(new PauseRequest(), cancellationToken: Ct);
            Assert.True(_scheduler.IsPaused);
            Assert.True(await stream.ResponseStream.MoveNext(cts.Token));
            Assert.Equal(SyncState.Paused, stream.ResponseStream.Current.State);

            // And back to signed out.
            supervisor.Detach();
            Assert.True(await stream.ResponseStream.MoveNext(cts.Token));
            Assert.Equal(SyncState.SignedOut, stream.ResponseStream.Current.State);
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task Status_is_watched_live_and_pause_and_resume_steer_the_scheduler()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        var stream = _client.WatchStatus(new WatchStatusRequest(), cancellationToken: cts.Token);
        Assert.True(await stream.ResponseStream.MoveNext(cts.Token));
        Assert.Equal(SyncState.UpToDate, stream.ResponseStream.Current.State);

        _control.Publish(new AgentStatus { State = SyncState.Syncing, FilesPending = 12, AccountEmail = "jon@example.com" });
        Assert.True(await stream.ResponseStream.MoveNext(cts.Token));
        Assert.Equal((SyncState.Syncing, 12u), (stream.ResponseStream.Current.State, stream.ResponseStream.Current.FilesPending));

        await _client.PauseAsync(new PauseRequest(), cancellationToken: Ct);
        Assert.True(_scheduler.IsPaused);
        Assert.True(await stream.ResponseStream.MoveNext(cts.Token));
        Assert.Equal(SyncState.Paused, stream.ResponseStream.Current.State);

        await _client.ResumeAsync(new ResumeRequest(), cancellationToken: Ct);
        Assert.False(_scheduler.IsPaused);
        Assert.Equal(SyncState.Syncing, (await _client.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct)).State);
        await cts.CancelAsync();
    }

    [Fact]
    public async Task Conflicts_are_listed_and_can_be_marked_seen_or_dismissed()
    {
        lock (_stateGate)
        {
            using var tx = _state.Begin();
            tx.RecordConflict(new PlannedConflict(Sync.Planning.ConflictKind.Content, "a.txt", "a (Mac conflicted copy 2026-11-22).txt", Guid.CreateVersion7()), DateTimeOffset.FromUnixTimeMilliseconds(1000));
            tx.RecordConflict(new PlannedConflict(Sync.Planning.ConflictKind.Name, "b.txt", "b (Mac conflicted copy 2026-11-22).txt", Guid.CreateVersion7()), DateTimeOffset.FromUnixTimeMilliseconds(2000));
            tx.Commit();
        }

        var list = (await _client.ListConflictsAsync(new ListConflictsRequest(), cancellationToken: Ct)).Conflicts;
        Assert.Equal(["b.txt", "a.txt"], list.Select(c => c.Path));
        Assert.Equal((Protocol.Agent.V1.ConflictKind.Name, 2000L), (list[0].Kind, list[0].DetectedUnixMs));
        Assert.Equal(2u, (await _client.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct)).Conflicts);

        await _client.DismissConflictAsync(new DismissConflictRequest { Id = list[1].Id }, cancellationToken: Ct);
        await _client.DismissConflictAsync(new DismissConflictRequest { Id = list[0].Id, Forget = true }, cancellationToken: Ct);
        var left = Assert.Single((await _client.ListConflictsAsync(new ListConflictsRequest(), cancellationToken: Ct)).Conflicts);
        Assert.True(left.Seen);
        Assert.Equal(0u, (await _client.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct)).Conflicts);
    }

    [Fact]
    public async Task Selective_sync_is_read_and_changed_with_paths_as_the_server_has_them()
    {
        var photos = Guid.CreateVersion7();
        var trip = Guid.CreateVersion7();
        var file = Guid.CreateVersion7();
        lock (_stateGate)
        {
            using var tx = _state.Begin();
            tx.UpsertRemote(new RemoteNode(_root, null, NodeKind.Folder, null, 0, 0, false, null, null, null, null, [], [], []));
            tx.UpsertRemote(new RemoteNode(photos, _root, NodeKind.Folder, "Photos", 1, 0, false, null, null, null, null, [], [], []));
            tx.UpsertRemote(new RemoteNode(trip, photos, NodeKind.Folder, "Trip", 1, 0, false, null, null, null, null, [], [], []));
            tx.UpsertRemote(new RemoteNode(file, photos, NodeKind.File, "a.jpg", 1, 0, false, Guid.CreateVersion7(), 1, [1], null, [], [], []));
            tx.Commit();
        }

        await _client.SetExcludedAsync(new SetExcludedRequest { NodeId = Id(trip), Excluded = true }, cancellationToken: Ct);
        var excluded = Assert.Single((await _client.GetSelectiveSyncAsync(new GetSelectiveSyncRequest(), cancellationToken: Ct)).Excluded);
        Assert.Equal(("Photos/Trip", trip), (excluded.Path, new Guid(excluded.NodeId.Span, bigEndian: true)));

        // Files and unknown nodes can't be excluded; bad IDs are refused.
        Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(() => _client.SetExcludedAsync(new SetExcludedRequest { NodeId = Id(file), Excluded = true }, cancellationToken: Ct).ResponseAsync)).StatusCode);
        Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(() => _client.SetExcludedAsync(new SetExcludedRequest { NodeId = ByteString.CopyFrom(1, 2), Excluded = true }, cancellationToken: Ct).ResponseAsync)).StatusCode);

        await _client.SetExcludedAsync(new SetExcludedRequest { NodeId = Id(trip), Excluded = false }, cancellationToken: Ct);
        Assert.Empty((await _client.GetSelectiveSyncAsync(new GetSelectiveSyncRequest(), cancellationToken: Ct)).Excluded);
    }

    [Fact]
    public async Task The_local_trash_is_listed_and_restored()
    {
        await File.WriteAllTextAsync(Path.Combine(Root, "gone.txt"), "g", Ct);
        new LocalTrash(Root).Trash(Path.Combine(Root, "gone.txt"), "gone.txt");

        var item = Assert.Single((await _client.ListLocalTrashAsync(new ListLocalTrashRequest(), cancellationToken: Ct)).Items);
        Assert.Equal(("gone.txt", false), (item.OriginalPath, item.IsFolder));
        Assert.True((await _client.RestoreLocalTrashAsync(new RestoreLocalTrashRequest { Id = item.Id }, cancellationToken: Ct)).Restored);
        Assert.True(File.Exists(Path.Combine(Root, "gone.txt")));
        Assert.False((await _client.RestoreLocalTrashAsync(new RestoreLocalTrashRequest { Id = item.Id }, cancellationToken: Ct)).Restored);
    }

    [Fact]
    public async Task A_held_mass_delete_waits_for_the_users_answer()
    {
        Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(() => _client.ConfirmMassDeleteAsync(new ConfirmMassDeleteRequest { Proceed = true }, cancellationToken: Ct).ResponseAsync)).StatusCode);

        var ask = _control.AskMassDeleteAsync(1500, 2000, Ct);
        var status = await _client.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct);
        Assert.Equal((SyncState.WaitingForConfirmation, 1500ul, 2000ul), (status.State, status.MassDelete.Files, status.MassDelete.Total));
        Assert.False(ask.IsCompleted);

        await _client.ConfirmMassDeleteAsync(new ConfirmMassDeleteRequest { Proceed = false }, cancellationToken: Ct);
        Assert.False(await ask);
        Assert.Null((await _client.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct)).MassDelete);
    }

    [Fact]
    public async Task Unsyncable_items_and_bandwidth_limits_pass_through()
    {
        _control.SetUnsyncable([new Unsyncable { Path = "CON", Reason = UnsyncableReason.Name }, new Unsyncable { Path = "link", Reason = UnsyncableReason.SpecialFile }]);
        var items = (await _client.ListUnsyncableAsync(new ListUnsyncableRequest(), cancellationToken: Ct)).Items;
        Assert.Equal(["CON", "link"], items.Select(i => i.Path));
        Assert.Equal(2u, (await _client.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct)).Unsyncable);

        await _client.SetBandwidthLimitsAsync(new SetBandwidthLimitsRequest { UploadBytesPerSecond = 1_000_000, DownloadBytesPerSecond = 0 }, cancellationToken: Ct);
        Assert.Equal((1_000_000L, 0L), (_up.BytesPerSecond, _down.BytesPerSecond));
    }

    private static ByteString Id(Guid id) => ByteString.CopyFrom(id.ToByteArray(bigEndian: true));
}

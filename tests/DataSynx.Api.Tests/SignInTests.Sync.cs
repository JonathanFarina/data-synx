extern alias agent;

using System.Security.Cryptography;
using agent::DataSynx.Agent.Engine;
using agent::DataSynx.Agent.Ipc;
using agent::DataSynx.Agent.Sharing;
using DataSynx.Protocol.Account.V1;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Protocol.Transfer.V1;
using DataSynx.Sync.Local;
using DataSynx.Sync.Planning;
using DataSynx.Sync.Remote;
using DataSynx.Sync.Sharing;
using DataSynx.Sync.State;
using DataSynx.Testing;
using DataSynx.Transfer;
using DataSynx.Transfer.Download;
using DataSynx.Transfer.Scheduling;
using DataSynx.Transfer.Upload;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Data.Sqlite;

namespace DataSynx.Api.Tests;

/// <summary>
/// The multi-device suite (F-5.13): real sync engines, each with its own sync folder, state database, session and
/// network, against the real API (gRPC, PostgreSQL, a file-system store), converging through the server only.
/// </summary>
public sealed partial class SignInTests
{
    /// <summary>Cuts a device off the network: every request through it fails as a connection failure would.</summary>
    private sealed class NetworkSwitch(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public volatile bool Offline;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Offline ? throw new HttpRequestException("The network is down (test).") : base.SendAsync(request, cancellationToken);
    }

    /// <summary>One device: a sync folder, a state database, a signed-in session and an engine.</summary>
    private sealed class SyncDevice : IAsyncDisposable
    {
        private readonly GrpcChannel _channel;
        private readonly UploadPipeline _uploads;
        private CancellationTokenSource? _run;
        private Task? _running;

        public SyncDevice(string dir, string name, TestAccount account, Metadata auth, HttpMessageHandler server, Uri baseAddress, TimeProvider? time,
            Func<MassDeleteVerdict, CancellationToken, Task<bool>>? confirm, bool withControl, bool sharing = false)
        {
            Name = name;
            Root = Path.Combine(dir, name, "root");
            Directory.CreateDirectory(Root);
            Net = new NetworkSwitch(server);
            _channel = GrpcChannel.ForAddress(baseAddress, new GrpcChannelOptions { HttpHandler = Net, DisposeHttpClient = false });
            Ns = new NamespaceService.NamespaceServiceClient(_channel);
            var transfer = new TransferService.TransferServiceClient(_channel);
            var tickets = new TicketExecutor(new HttpClient(Net, disposeHandler: false));
            UploadPipeline Uploads(ITransferApi api) => new(api, tickets, new UploadOptions { PackBytes = 1024 * 1024, BatchBytes = 2 * 1024 * 1024 });
            var transferApi = new GrpcTransferApi(transfer, () => auth);
            var downloadApi = new GrpcDownloadApi(Ns, transfer, () => auth);
            _uploads = Uploads(transferApi);
            var downloads = new DownloadPipeline(downloadApi, tickets);
            State = SyncStateDb.Open(Path.Combine(dir, name, "state.db"), account.AccountId);
            Account = account;
            Auth = auth;
            Time = time ?? TimeProvider.System;
            if (withControl)
            {
                var scheduler = new TransferScheduler(new SchedulerOptions());
                Control = new AgentControl(State, Gate, scheduler, new LocalTrash(Root), new BandwidthLimiter(0), new BandwidthLimiter(0), account.Keys.Keys.RootFolder.NodeId);
            }

            Directory_ = new GrpcShareDirectory(new SharingService.SharingServiceClient(_channel), new KeyDirectoryService.KeyDirectoryServiceClient(_channel),
                new LinkService.LinkServiceClient(_channel), () => auth);
            var options = new SyncEngineOptions(Root, name)
            {
                Settle = new SettleOptions { Window = TimeSpan.FromMilliseconds(150) },
                Time = Time,
                ConfirmMassDelete = confirm,
                RetryDelay = TimeSpan.FromMilliseconds(100),
                MaxRetryDelay = TimeSpan.FromMilliseconds(500),
                AccountEmail = account.Email,
            };
            var keys = account.Keys.Keys;
            var ownOptions = !sharing ? options : options with
            {
                AfterRound = () => Mounts?.Wake(),
                Authors = new GrantAuthors(keys.AccountId, keys.Material.IdentitySigningPublicKey, keys.AccountId, async ct =>
                    [.. (await Directory_.OwnedAsync(ct)).Where(s => s.Grant is not null).Select(s => (s.Grant.Grant.ToByteArray(), s.Grant.Signature.ToByteArray()))],
                    Directory_, new IdentityPins(State, Gate, Time), inTree: null, Time) { RefetchAfter = TimeSpan.Zero },
            };
            var namespaces = new GrpcNamespaceApi(Ns, () => auth);
            Engine = new SyncEngine(State, Gate, keys, namespaces, _uploads, downloads, Control, ownOptions with { History = namespaces });
            if (sharing)
            {
                Mounts = new ShareMounts(State, Gate, keys, Directory_, new ShareEngineParts(namespaces, transferApi, downloadApi, Uploads, api => new DownloadPipeline(api, tickets)),
                    Control, options, Path.Combine(dir, name, "data"))
                {
                    Invites = new InviteCompleter(State, Gate, keys, Directory_, new IdentityPins(State, Gate, Time), Time, Control is { } c ? c.AddNotice : null),
                };
                Shares = new ShareActions(keys, Directory_, Engine, Mounts, Time);
            }
        }

        /// <summary>The server's sharing calls, as this device makes them.</summary>
        public GrpcShareDirectory Directory_ { get; }

        /// <summary>With sharing: the engines of the shares placed in this tree.</summary>
        public ShareMounts? Mounts { get; }

        /// <summary>With sharing: list, accept, decline.</summary>
        public ShareActions? Shares { get; }

        public string Name { get; }

        public string Root { get; }

        public NetworkSwitch Net { get; }

        public NamespaceService.NamespaceServiceClient Ns { get; }

        public SyncStateDb State { get; }

        public Lock Gate { get; } = new();

        public TestAccount Account { get; }

        public Metadata Auth { get; }

        public TimeProvider Time { get; }

        public AgentControl? Control { get; }

        public SyncEngine Engine { get; private set; }

        public string Os(string path) => LocalNames.ToOsPath(Root, path);

        public void Write(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Os(path))!);
            File.WriteAllText(Os(path), content);
        }

        public string Read(string path) => File.ReadAllText(Os(path));

        public bool Exists(string path) => File.Exists(Os(path)) || Directory.Exists(Os(path));

        public Task<RoundResult> SyncAsync() => Engine.SyncOnceAsync(Ct);

        /// <summary>Starts the engine's own loop (watcher and server stream).</summary>
        public void Start()
        {
            _run = new CancellationTokenSource();
            var token = _run.Token;
            var engine = Task.Run(() => Engine.RunAsync(token));
            _running = Mounts is null ? engine : Task.WhenAll(engine, Task.Run(() => Mounts.RunAsync(token)));
        }

        public async Task StopAsync()
        {
            if (_run is not null)
            {
                await _run.CancelAsync();
                await _running!;
                _run.Dispose();
                _run = null;
            }
        }

        /// <summary>A new engine on the same folder and state (the agent restarted).</summary>
        public void Restart(SyncEngine engine)
        {
            Engine.Dispose();
            Engine = engine;
        }

        /// <summary>The sync folder: each path (relative, '/') with its content's SHA-256, folders as "/". The local trash is left out.</summary>
        public SortedDictionary<string, string> Tree()
        {
            var tree = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var e in new DirectoryInfo(Root).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            {
                var path = Path.GetRelativePath(Root, e.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (path.StartsWith(LocalTrash.FolderName, StringComparison.Ordinal))
                {
                    continue;
                }

                tree[path] = e is FileInfo f ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.FullName))) : "/";
            }

            return tree;
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            if (Mounts is not null)
            {
                await Mounts.DisposeAsync();
            }

            Engine.Dispose();
            _uploads.Dispose();
            State.Dispose();
            SqliteConnection.ClearAllPools();
            _channel.Dispose();
            Net.Dispose();
        }
    }

    /// <summary>An account with a verified email and a file-system store, ready to sync.</summary>
    private async Task<TestAccount> SyncAccountAsync(string email)
    {
        var store = await AddFileSystemStoreAsync("fs-sync-" + Guid.NewGuid().ToString("N")[..8]);
        var (a, _, _) = await NamespaceUserAsync(email);
        await VerifyEmailAsync(a.AccountId);
        await UseStoreAsync(a.AccountId, store);
        return a;
    }

    /// <summary>Signs a new device in to <paramref name="a"/> and sets up its engine.</summary>
    private async Task<SyncDevice> DeviceAsync(TestAccount a, string name, TimeProvider? time = null,
        Func<MassDeleteVerdict, CancellationToken, Task<bool>>? confirm = null, bool withControl = false, Session? session = null, bool sharing = false)
    {
        var dir = Path.Combine(Path.GetTempPath(), "dsx-sync-" + Guid.NewGuid().ToString("N"));
        _cleanupDirectories.Add(dir);
        session ??= (await LoginAsync(a, NewDevice())).Session;
        var device = new SyncDevice(dir, name, a, Bearer(session.AccessToken), _factory.Server.CreateHandler(), _factory.Server.BaseAddress, time, confirm, withControl, sharing);
        return device;
    }

    /// <summary>Rounds on every device until a whole pass is quiet everywhere; then every folder must match.</summary>
    private static async Task ConvergeAsync(params SyncDevice[] devices)
    {
        for (var pass = 0; pass < 30; pass++)
        {
            var busy = false;
            foreach (var d in devices)
            {
                busy |= (await d.SyncAsync()).Busy;
            }

            if (!busy)
            {
                var first = devices[0].Tree();
                foreach (var d in devices.Skip(1))
                {
                    Assert.Equal(first, d.Tree());
                }

                return;
            }
        }

        Assert.Fail("The devices didn't converge in 30 passes.");
    }

    private static int Conflicts(SyncDevice d)
    {
        lock (d.Gate)
        {
            return d.State.Conflicts().Count;
        }
    }

    // ---- scenarios ----

    [Fact]
    public async Task Two_devices_converge_on_creates_edits_moves_and_deletes_through_the_server()
    {
        var a = await SyncAccountAsync("sync-basic@example.com");
        await using var laptop = await DeviceAsync(a, "laptop");
        await using var desktop = await DeviceAsync(a, "desktop");

        laptop.Write("Docs/report.txt", "draft one");
        laptop.Write("Docs/Notes/todo.md", "- ship it");
        laptop.Write("empty.txt", string.Empty);
        Directory.CreateDirectory(laptop.Os("Empty folder"));
        var big = new byte[5 * 1024 * 1024 + 123];
        new Random(7).NextBytes(big);
        File.WriteAllBytes(laptop.Os("Docs/big.bin"), big);
        File.WriteAllText(laptop.Os("Ünïcödé ✓.txt"), "names are encrypted");
        File.WriteAllText(laptop.Os("Docs/.dsx-download-0123"), "left by a crash"); // never synced; swept once nothing waits for it
        await ConvergeAsync(laptop, desktop);
        Assert.False(laptop.Exists("Docs/.dsx-download-0123"));
        Assert.Equal(big, File.ReadAllBytes(desktop.Os("Docs/big.bin")));
        Assert.Equal("names are encrypted", desktop.Read("Ünïcödé ✓.txt"));

        // The other way: an edit, a folder rename, a move between folders and a delete.
        desktop.Write("Docs/report.txt", "draft two, longer");
        Directory.Move(desktop.Os("Docs/Notes"), desktop.Os("Docs/Ideas"));
        File.Move(desktop.Os("empty.txt"), desktop.Os("Empty folder/empty.txt"));
        File.Delete(desktop.Os("Docs/big.bin"));
        await ConvergeAsync(desktop, laptop);
        Assert.Equal("draft two, longer", laptop.Read("Docs/report.txt"));
        Assert.Equal("- ship it", laptop.Read("Docs/Ideas/todo.md"));
        Assert.True(laptop.Exists("Empty folder/empty.txt"));
        Assert.False(laptop.Exists("Docs/big.bin"));
        Assert.Single(laptop.Engine.Trash.List()); // removed through the local trash, restorable for 7 days
        Assert.Equal(0, Conflicts(laptop) + Conflicts(desktop));

        // A third device signing in later gets everything from a snapshot.
        await using var phone = await DeviceAsync(a, "phone");
        await ConvergeAsync(phone, laptop, desktop);
    }

    [Fact]
    public async Task Concurrent_edits_keep_both_versions_as_a_conflicted_copy()
    {
        var a = await SyncAccountAsync("sync-conflict@example.com");
        await using var one = await DeviceAsync(a, "one");
        await using var two = await DeviceAsync(a, "two");
        one.Write("plan.txt", "v0");
        await ConvergeAsync(one, two);

        one.Write("plan.txt", "edited on one");
        two.Write("plan.txt", "edited on two, too");
        await one.SyncAsync(); // one's edit reaches the server first
        await ConvergeAsync(two, one);

        var tree = one.Tree();
        var copies = tree.Keys.Where(k => k.StartsWith("plan (", StringComparison.Ordinal)).ToList();
        var copy = Assert.Single(copies);
        Assert.Equal("edited on one", one.Read("plan.txt"));
        Assert.Equal("edited on two, too", one.Read(copy));
        Assert.Contains("two", copy, StringComparison.Ordinal); // named for the device that lost the race
        var logged = Assert.Single(two.State.Conflicts());
        Assert.Equal((ConflictKind.Content, "plan.txt", copy), (logged.Kind, logged.Path, logged.CopyPath));

        // Both create the same new name: one item is renamed, nothing is lost.
        one.Write("new.txt", "from one");
        two.Write("new.txt", "from two");
        await one.SyncAsync();
        await ConvergeAsync(two, one);
        Assert.Equal(["from one", "from two"], one.Tree().Keys.Where(k => k.StartsWith("new", StringComparison.Ordinal)).Select(one.Read).Order());
    }

    [Fact]
    public async Task A_user_acting_mid_round_never_loses_work()
    {
        var a = await SyncAccountAsync("sync-midround@example.com");
        await using var one = await DeviceAsync(a, "one");
        await using var two = await DeviceAsync(a, "two");
        one.Write("doomed.txt", "v1");
        one.Write("replaced.txt", "v1");
        await ConvergeAsync(one, two);

        // Two deletes one file and edits the other; one edits both just before its engine acts on them.
        File.Delete(two.Os("doomed.txt"));
        two.Write("replaced.txt", "v2 from two");
        await two.SyncAsync();
        var acted = new List<LocalOp>();
        one.Engine.BeforeLocalOperation = op =>
        {
            acted.Add(op);
            one.Write(op is TrashLocal t ? t.Path : ((DownloadFile)op).Path, "edited on one mid-round");
            return Task.CompletedTask;
        };
        var round = await one.SyncAsync();
        one.Engine.BeforeLocalOperation = null;
        Assert.Equal(2, acted.Count);
        Assert.Equal(2, round.Skipped); // neither the removal nor the overwrite happened
        Assert.Equal("edited on one mid-round", one.Read("doomed.txt"));
        Assert.Equal("edited on one mid-round", one.Read("replaced.txt"));

        await ConvergeAsync(one, two);
        Assert.Equal("edited on one mid-round", two.Read("doomed.txt")); // an edit beats a delete
        var copy = Assert.Single(two.Tree().Keys, k => k.StartsWith("replaced (", StringComparison.Ordinal));
        Assert.Equal(["edited on one mid-round", "v2 from two"], new[] { two.Read("replaced.txt"), two.Read(copy) }.Order());
    }

    [Fact]
    public async Task A_file_that_changed_after_it_was_hashed_is_not_committed_with_the_old_hash()
    {
        var a = await SyncAccountAsync("sync-stale-hash@example.com");
        await using var one = await DeviceAsync(a, "one");
        one.Write("f.txt", "as hashed");
        await ConvergeAsync(one);
        var hash = Blake3(one.Os("f.txt"));
        File.WriteAllText(one.Os("f.txt"), "changed after"); // after the plan, before the upload
        Guid node, parent;
        lock (one.Gate)
        {
            node = one.State.GetLocal("f.txt")!.NodeId!.Value;
            parent = one.State.GetRemote(node)!.ParentId!.Value;
        }

        using var keyring = new RemoteKeyring(a.Keys.Keys.RootFolder);
        var api = new GrpcNamespaceApi(one.Ns, () => one.Auth);
        var fetcher = new RemoteFetcher(one.State, one.Gate, api, keyring, a.AccountId, a.Keys.Keys.Material.IdentitySigningPublicKey);
        var http = new HttpClient(_factory.Server.CreateHandler());
        _disposables.Add(http);
        var transfer = new TransferService.TransferServiceClient(GrpcChannel.ForAddress(_factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = _factory.Server.CreateHandler() }));
        using var uploads = new UploadPipeline(new GrpcTransferApi(transfer, () => one.Auth), new TicketExecutor(http));
        var committer = new RemoteCommitter(one.State, one.Gate, api, keyring, fetcher, uploads, a.Keys.Keys, one.Root);
        long seq;
        lock (one.Gate)
        {
            seq = one.State.GetRemote(node)!.Seq;
        }

        var run = await committer.CommitAsync([new UpdateRemoteFile(node, seq, "f.txt", hash), new CreateRemoteFile(Guid.CreateVersion7(), parent, "copy.txt", "f.txt", hash)], Ct);
        Assert.Equal((0, 2, (ConflictReason?)null), (run.Committed, run.Skipped, run.Conflict));
        await ConvergeAsync(one); // the next round uploads what's there now
        await using var other = await DeviceAsync(a, "other");
        await ConvergeAsync(other);
        Assert.Equal("changed after", other.Read("f.txt"));
        Assert.False(other.Exists("copy.txt"));

        static byte[] Blake3(string path) => DataSynx.Core.Crypto.Blake3Hashing.Hash(File.ReadAllBytes(path)).AsSpan().ToArray();
    }

    /// <summary>Lets the first commit through to the server, then loses its reply.</summary>
    private sealed class LostReply(INamespaceApi inner) : INamespaceApi
    {
        public List<ByteString> Keys { get; } = [];

        public Task<GetSnapshotResponse> GetSnapshotAsync(GetSnapshotRequest request, CancellationToken cancellationToken) => inner.GetSnapshotAsync(request, cancellationToken);

        public Task<ListChangesResponse> ListChangesAsync(ListChangesRequest request, CancellationToken cancellationToken) => inner.ListChangesAsync(request, cancellationToken);

        public Task<GetManifestResponse> GetManifestAsync(GetManifestRequest request, CancellationToken cancellationToken) => inner.GetManifestAsync(request, cancellationToken);

        public IAsyncEnumerable<ChangeSignal> WatchChangesAsync(WatchChangesRequest request, CancellationToken cancellationToken) => inner.WatchChangesAsync(request, cancellationToken);

        public async Task<CommitResponse> CommitAsync(CommitRequest request, CancellationToken cancellationToken)
        {
            Keys.Add(request.IdempotencyKey);
            var response = await inner.CommitAsync(request, cancellationToken);
            return Keys.Count == 1 ? throw new RpcException(new Status(StatusCode.Unavailable, "reply lost (test)")) : response;
        }
    }

    [Fact]
    public async Task A_commit_whose_reply_is_lost_is_retried_and_applied_once()
    {
        var a = await SyncAccountAsync("sync-lost-reply@example.com");
        await using var one = await DeviceAsync(a, "one");
        one.Write("f.txt", "content");
        await ConvergeAsync(one); // the tree and the file's hash are known
        Guid root;
        lock (one.Gate)
        {
            root = one.State.GetLocal("f.txt")!.NodeId is { } n ? one.State.GetRemote(n)!.ParentId!.Value : throw new InvalidOperationException();
        }

        using var keyring = new RemoteKeyring(a.Keys.Keys.RootFolder);
        var api = new LostReply(new GrpcNamespaceApi(one.Ns, () => one.Auth));
        var fetcher = new RemoteFetcher(one.State, one.Gate, api, keyring, a.AccountId, a.Keys.Keys.Material.IdentitySigningPublicKey);
        var committer = new RemoteCommitter(one.State, one.Gate, api, keyring, fetcher, null!, a.Keys.Keys, one.Root) { RetryDelay = TimeSpan.FromMilliseconds(10) };
        var run = await committer.CommitAsync([new CreateRemoteFolder(Guid.CreateVersion7(), root, "made once")], Ct);
        Assert.Equal((1, (ConflictReason?)null), (run.Committed, run.Conflict));
        Assert.Equal(2, api.Keys.Count);
        Assert.Equal(api.Keys[0], api.Keys[1]); // the same idempotency key: the server replays, nothing is applied twice

        await using var other = await DeviceAsync(a, "other");
        await ConvergeAsync(other);
        Assert.Single(other.Tree().Keys, k => k == "made once");
    }

    [Fact]
    public async Task A_rename_storm_from_two_devices_loses_nothing()
    {
        var a = await SyncAccountAsync("sync-storm@example.com");
        await using var one = await DeviceAsync(a, "one");
        await using var two = await DeviceAsync(a, "two");
        var random = new Random(1234);
        for (var i = 0; i < 6; i++)
        {
            one.Write($"F{i}/file{i}.txt", $"content {i}");
        }

        await ConvergeAsync(one, two);
        for (var round = 0; round < 8; round++)
        {
            foreach (var d in new[] { one, two })
            {
                for (var k = 0; k < 4; k++)
                {
                    var folders = Directory.GetDirectories(d.Root, "F*", SearchOption.AllDirectories).Where(f => !f.Contains(LocalTrash.FolderName, StringComparison.Ordinal)).ToList();
                    var from = folders[random.Next(folders.Count)];
                    var target = random.Next(3) == 0 ? d.Root : folders[random.Next(folders.Count)];
                    var to = Path.Combine(target, "F" + random.Next(100));
                    if (to.StartsWith(from + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Directory.Exists(to) || from == to)
                    {
                        continue; // into itself, or a name that's taken
                    }

                    Directory.Move(from, to);
                }
            }

            await one.SyncAsync();
            await two.SyncAsync();
        }

        await ConvergeAsync(one, two);
        var contents = one.Tree().Where(e => e.Value != "/").Select(e => one.Read(e.Key)).Order().ToList();
        Assert.Equal(Enumerable.Range(0, 6).Select(i => $"content {i}").Order(), contents); // every file, once
    }

    [Fact]
    public async Task Deletes_meet_edits_and_the_mass_delete_guard()
    {
        var a = await SyncAccountAsync("sync-delete@example.com");
        var answers = new Queue<bool>([false, true]);
        await using var one = await DeviceAsync(a, "one", confirm: (_, _) => Task.FromResult(answers.Dequeue()));
        await using var two = await DeviceAsync(a, "two");
        one.Write("Shared/keep.txt", "v1");
        one.Write("Shared/other.txt", "x");
        await ConvergeAsync(one, two);

        // A folder deleted on one while two edits inside it: the edit survives, with its folder.
        Directory.Delete(one.Os("Shared"), recursive: true);
        two.Write("Shared/keep.txt", "v2 edited");
        await two.SyncAsync();
        await ConvergeAsync(one, two);
        Assert.Equal("v2 edited", one.Read("Shared/keep.txt"));
        Assert.False(one.Exists("Shared/other.txt"));

        // Deleting most of the tree is held. Refused, the files come back; confirmed, they're deleted everywhere.
        for (var i = 0; i < 60; i++)
        {
            one.Write($"Bulk/f{i:00}.txt", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        await ConvergeAsync(one, two);
        Directory.Delete(one.Os("Bulk"), recursive: true);
        await ConvergeAsync(one, two);
        Assert.Equal(60, Directory.GetFiles(one.Os("Bulk")).Length);
        Assert.Equal(60, Directory.GetFiles(two.Os("Bulk")).Length);

        Directory.Delete(one.Os("Bulk"), recursive: true);
        await ConvergeAsync(one, two);
        Assert.False(two.Exists("Bulk"));
        Assert.Empty(answers);
    }

    [Fact]
    public async Task A_mass_delete_that_arrives_a_few_files_at_a_time_is_still_held()
    {
        var a = await SyncAccountAsync("sync-trickle@example.com");
        var asked = new List<MassDeleteVerdict>();
        await using var one = await DeviceAsync(a, "one", confirm: (v, _) => { asked.Add(v); return Task.FromResult(false); });
        await using var two = await DeviceAsync(a, "two");
        for (var i = 0; i < 80; i++)
        {
            one.Write($"f{i:00}.txt", "x");
        }

        await ConvergeAsync(one, two);

        // 20 deletes: under the 50-file floor, carried to the server.
        foreach (var i in Enumerable.Range(0, 20))
        {
            File.Delete(one.Os($"f{i:00}.txt"));
        }

        await ConvergeAsync(one, two);
        Assert.Empty(asked);
        Assert.Equal(60, Directory.GetFiles(two.Root).Length);

        // 35 more a moment later: 55 together, more than a quarter: held, refused, and the 35 come back.
        foreach (var i in Enumerable.Range(20, 35))
        {
            File.Delete(one.Os($"f{i:00}.txt"));
        }

        await ConvergeAsync(one, two);
        var verdict = Assert.Single(asked);
        Assert.Equal((55L, 80L), (verdict.Files, verdict.Total));
        Assert.Equal(60, Directory.GetFiles(two.Root).Length);
        Assert.Equal(60, Directory.GetFiles(one.Root).Length);
    }

    [Fact]
    public async Task A_running_engine_waits_for_a_bulk_deletion_to_finish_before_weighing_it()
    {
        var a = await SyncAccountAsync("sync-bulk-delete@example.com");
        var asked = new List<MassDeleteVerdict>();
        await using var one = await DeviceAsync(a, "one", confirm: (v, _) => { lock (asked) { asked.Add(v); } return Task.FromResult(false); });
        await using var two = await DeviceAsync(a, "two");
        for (var i = 0; i < 80; i++)
        {
            one.Write($"f{i:00}.txt", "x");
        }

        await ConvergeAsync(one, two);
        one.Start();

        // 60 files go a few at a time over about a second, the way a script or a slow drive would remove them.
        for (var i = 0; i < 60; i++)
        {
            File.Delete(one.Os($"f{i:00}.txt"));
            if (i % 5 == 4)
            {
                await Task.Delay(80, Ct);
            }
        }

        var verdict = await WaitForAsync(() => { lock (asked) { return asked.FirstOrDefault(); } });
        Assert.Equal((60L, 80L), (verdict.Files, verdict.Total)); // weighed whole: no slice reached the server first
        await one.StopAsync();
        await two.SyncAsync();
        Assert.Equal(80, Directory.GetFiles(two.Root).Length);
    }

    [Fact]
    public async Task The_mass_delete_question_goes_to_the_user_through_the_local_API()
    {
        var a = await SyncAccountAsync("sync-ask@example.com");
        await using var one = await DeviceAsync(a, "one", withControl: true);
        for (var i = 0; i < 60; i++)
        {
            one.Write($"f{i:00}.txt", "x");
        }

        await ConvergeAsync(one);
        foreach (var f in Directory.GetFiles(one.Root))
        {
            File.Delete(f);
        }

        var round = one.SyncAsync();
        var status = await WaitForAsync(() => one.Control!.Status is { State: Protocol.Agent.V1.SyncState.WaitingForConfirmation } s ? s : null);
        Assert.Equal((60UL, 60UL), (status.MassDelete.Files, status.MassDelete.Total));
        Assert.True(one.Control!.ConfirmMassDelete(proceed: false));
        await round;
        await ConvergeAsync(one);
        Assert.Equal(60, Directory.GetFiles(one.Root).Length);
        Assert.Equal(Protocol.Agent.V1.SyncState.UpToDate, one.Control.Status.State);
    }

    [Fact]
    public async Task A_device_offline_keeps_working_and_catches_up()
    {
        var a = await SyncAccountAsync("sync-offline@example.com");
        await using var one = await DeviceAsync(a, "one", withControl: true);
        await using var two = await DeviceAsync(a, "two");
        one.Write("a.txt", "a0");
        await ConvergeAsync(one, two);

        one.Net.Offline = true;
        one.Write("a.txt", "a1 offline");
        one.Write("offline/new.txt", "made offline");
        await Assert.ThrowsAnyAsync<Exception>(one.SyncAsync); // a round can't finish without the server
        two.Write("b.txt", "b while one was away");
        await two.SyncAsync();

        // Running, the engine reports being offline and keeps retrying.
        one.Start();
        await WaitForAsync(() => one.Control!.Status.State == Protocol.Agent.V1.SyncState.Offline ? one.Control.Status : null, describe: () => one.Control!.Status.ToString());
        one.Net.Offline = false;
        await WaitForAsync(() => one.Control!.Status.State == Protocol.Agent.V1.SyncState.UpToDate && File.Exists(one.Os("b.txt")) ? one.Control.Status : null);
        await one.StopAsync();
        await ConvergeAsync(one, two);
        Assert.Equal("a1 offline", two.Read("a.txt"));
        Assert.Equal("made offline", two.Read("offline/new.txt"));
    }

    [Fact]
    public async Task Rounds_killed_at_random_points_still_converge_after_a_restart()
    {
        var a = await SyncAccountAsync("sync-crash@example.com");
        await using var one = await DeviceAsync(a, "one");
        await using var two = await DeviceAsync(a, "two");
        var random = new Random(99);
        var payload = new byte[3 * 1024 * 1024];
        for (var i = 0; i < 12; i++)
        {
            var d = i % 2 == 0 ? one : two;
            random.NextBytes(payload);
            File.WriteAllBytes(d.Os($"file{i % 5}.bin"), payload);
            d.Write($"dir{i % 3}/note{i}.txt", $"note {i}");
            using var kill = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            kill.CancelAfter(TimeSpan.FromMilliseconds(random.Next(5, 400)));
            try
            {
                await d.Engine.SyncOnceAsync(kill.Token); // stopped wherever it got to: no cleanup runs
            }
            catch (Exception) when (kill.IsCancellationRequested)
            {
                // killed mid-round
            }

            if (random.Next(3) == 0)
            {
                d.Restart(NewEngine(d)); // the agent restarts with only what's on disk
            }
        }

        one.Restart(NewEngine(one));
        two.Restart(NewEngine(two));
        await ConvergeAsync(one, two);
        await ConvergeAsync(two, one); // a quiet round tidies temporary downloads
        Assert.DoesNotContain(Directory.GetFiles(one.Root, "*", SearchOption.AllDirectories), f => Path.GetFileName(f).StartsWith(".dsx-download-", StringComparison.Ordinal));
        Assert.DoesNotContain(Directory.GetFiles(two.Root, "*", SearchOption.AllDirectories), f => Path.GetFileName(f).StartsWith(".dsx-download-", StringComparison.Ordinal));

        SyncEngine NewEngine(SyncDevice d) => FreshEngine(d, a);
    }

    /// <summary>A new engine for <paramref name="d"/>, as an agent restart makes: only what's on disk and in its state.</summary>
    private SyncEngine FreshEngine(SyncDevice d, TestAccount a)
    {
        var transfer = new TransferService.TransferServiceClient(GrpcChannel.ForAddress(_factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = d.Net, DisposeHttpClient = false }));
        var tickets = new TicketExecutor(new HttpClient(d.Net, disposeHandler: false));
        var uploads = new UploadPipeline(new GrpcTransferApi(transfer, () => d.Auth), tickets, new UploadOptions { PackBytes = 1024 * 1024, BatchBytes = 2 * 1024 * 1024 });
        _disposables.Add(uploads);
        return new SyncEngine(d.State, d.Gate, a.Keys.Keys, new GrpcNamespaceApi(d.Ns, () => d.Auth), uploads, new DownloadPipeline(new GrpcDownloadApi(d.Ns, transfer, () => d.Auth), tickets),
            null, new SyncEngineOptions(d.Root, d.Name) { Settle = new SettleOptions { Window = TimeSpan.FromMilliseconds(150) } });
    }

    [Theory]
    [InlineData(false, false)] // stopped after the move to the temporary name, before it was recorded
    [InlineData(true, false)]  // stopped after it was recorded, before the move into place
    [InlineData(false, true)]  // ... and meanwhile something else took the original place
    public async Task A_local_move_cut_short_by_a_stop_is_put_back_and_nothing_is_lost(bool recorded, bool taken)
    {
        var a = await SyncAccountAsync($"sync-cutmove-{recorded}-{taken}@example.com".ToLowerInvariant());
        await using var one = await DeviceAsync(a, "one");
        await using var two = await DeviceAsync(a, "two");
        one.Write("Plans/a.txt", "plan a");
        one.Write("Plans/deep/b.txt", "plan b");
        await ConvergeAsync(one, two);

        // What a two-step move leaves when the agent stops between its steps (SyncPlanner.TempPrefix + node, in the root).
        var plans = one.State.GetLocal("Plans")!;
        var temp = DataSynx.Sync.Planning.SyncPlanner.TempPrefix + plans.NodeId!.Value.ToString("N");
        Directory.Move(one.Os("Plans"), one.Os(temp));
        if (recorded)
        {
            var moved = new List<LocalEntry>();
            void Collect(string path)
            {
                moved.Add(one.State.GetLocal(path)!);
                foreach (var child in one.State.LocalChildren(path))
                {
                    Collect(child.Path);
                }
            }

            Collect("Plans");
            using var tx = one.State.Begin();
            tx.DeleteLocal("Plans", withDescendants: true);
            foreach (var e in moved)
            {
                tx.UpsertLocal(e with { Path = temp + e.Path["Plans".Length..] });
            }

            tx.Commit();
        }

        if (taken)
        {
            one.Write("Plans/new.txt", "made meanwhile");
        }

        one.Restart(FreshEngine(one, a)); // the agent starts again with only what's on disk
        await ConvergeAsync(one, two);
        await ConvergeAsync(two, one);

        Assert.False(Directory.Exists(one.Os(temp)), "the temporary name is gone");
        var home = taken ? "Plans (recovered)" : "Plans";
        foreach (var d in new[] { one, two })
        {
            Assert.Equal("plan a", d.Read($"{home}/a.txt"));
            Assert.Equal("plan b", d.Read($"{home}/deep/b.txt"));
        }

        if (taken)
        {
            Assert.Equal("made meanwhile", two.Read("Plans/new.txt"));
        }
    }

    [Fact]
    public async Task Skewed_clocks_and_odd_modification_times_dont_decide_what_wins()
    {
        var a = await SyncAccountAsync("sync-skew@example.com");
        var ahead = new ManualTime();
        ahead.Advance(TimeSpan.FromDays(3));
        await using var one = await DeviceAsync(a, "one");
        await using var two = await DeviceAsync(a, "two", time: ahead);
        one.Write("doc.txt", "v1");
        File.SetLastWriteTimeUtc(one.Os("doc.txt"), new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc)); // far future
        await ConvergeAsync(one, two);
        Assert.Equal(new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(two.Os("doc.txt"))); // carried with the version

        // An edit stamped long before the version it replaces still wins: content decides, not clocks.
        two.Write("doc.txt", "v2 from the past");
        File.SetLastWriteTimeUtc(two.Os("doc.txt"), new DateTime(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await ConvergeAsync(two, one);
        Assert.Equal("v2 from the past", one.Read("doc.txt"));

        // A conflict on the device whose clock runs ahead is named with its own date.
        one.Write("doc.txt", "v3 one");
        two.Write("doc.txt", "v3 two");
        await one.SyncAsync();
        await ConvergeAsync(two, one);
        var copy = Assert.Single(one.Tree().Keys, k => k.StartsWith("doc (", StringComparison.Ordinal));
        Assert.Contains(DateOnly.FromDateTime(ahead.GetLocalNow().DateTime).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), copy, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_small_edit_reaches_the_other_running_device_within_the_latency_targets()
    {
        var a = await SyncAccountAsync("sync-latency@example.com");
        await using var one = await DeviceAsync(a, "one");
        await using var two = await DeviceAsync(a, "two");
        one.Write("live.txt", "start");
        await ConvergeAsync(one, two);
        one.Start();
        two.Start();

        var latencies = new List<double>();
        for (var i = 0; i < 20; i++)
        {
            var content = "edit " + i;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            one.Write("live.txt", content);
            await WaitForAsync(() => Same(two, "live.txt", content) ? "ok" : null, TimeSpan.FromSeconds(30));
            latencies.Add(sw.Elapsed.TotalSeconds);
        }

        latencies.Sort();
        var p50 = latencies[latencies.Count / 2];
        var p95 = latencies[(int)Math.Ceiling(latencies.Count * 0.95) - 1];
        TestContext.Current.TestOutputHelper?.WriteLine($"small-edit latency p50 {p50:0.00}s p95 {p95:0.00}s");
        Assert.True(p95 < 5, $"p95 {p95:0.00}s"); // G4.4
        Assert.True(p50 < 2, $"p50 {p50:0.00}s");

        static bool Same(SyncDevice d, string path, string content)
        {
            try
            {
                return File.ReadAllText(d.Os(path)) == content;
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// The large-transfer run (G4.2's 50 GB, nightly): <c>DSX_E2E_LARGE_GB</c> gigabytes of random data written on one device
    /// arrive byte for byte on the other. Without the variable it's skipped (it needs that much disk three times over).
    /// </summary>
    [Fact]
    public async Task A_large_file_syncs_between_devices()
    {
        var gb = double.TryParse(Environment.GetEnvironmentVariable("DSX_E2E_LARGE_GB"), System.Globalization.CultureInfo.InvariantCulture, out var g) ? g : 0;
        Assert.SkipWhen(gb <= 0, "Set DSX_E2E_LARGE_GB to run the large-transfer test.");
        var a = await SyncAccountAsync("sync-large@example.com");
        await using var one = await DeviceAsync(a, "one");
        await using var two = await DeviceAsync(a, "two");
        var size = (long)(gb * 1024 * 1024 * 1024);
        string written;
        await using (var file = File.Create(one.Os("large.bin")))
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = new byte[4 * 1024 * 1024];
            var random = new Random(5);
            for (long left = size; left > 0; left -= buffer.Length)
            {
                random.NextBytes(buffer);
                var n = (int)Math.Min(buffer.Length, left);
                await file.WriteAsync(buffer.AsMemory(0, n), Ct);
                hash.AppendData(buffer, 0, n);
            }

            written = Convert.ToHexString(hash.GetHashAndReset());
        }

        await ConvergeAsync(one, two);
        await using var copy = File.OpenRead(two.Os("large.bin"));
        Assert.Equal(written, Convert.ToHexString(await SHA256.HashDataAsync(copy, Ct)));
    }

    private static async Task<T> WaitForAsync<T>(Func<T?> probe, TimeSpan? timeout = null, Func<string>? describe = null)
        where T : class
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (DateTime.UtcNow < deadline)
        {
            if (probe() is { } value)
            {
                return value;
            }

            await Task.Delay(20, Ct);
        }

        throw new TimeoutException("The condition wasn't met in time. " + describe?.Invoke());
    }
}

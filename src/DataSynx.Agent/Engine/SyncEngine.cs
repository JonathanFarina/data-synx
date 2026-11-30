using System.Diagnostics;
using System.Threading.Channels;
using DataSynx.Agent.Ipc;
using DataSynx.Keys;
using DataSynx.Protocol.Agent.V1;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Sync.Local;
using DataSynx.Sync.Planning;
using DataSynx.Sync.Remote;
using DataSynx.Sync.State;
using DataSynx.Transfer.Download;
using DataSynx.Transfer.Upload;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ActivityKind = DataSynx.Protocol.Agent.V1.ActivityKind;
using AgentSyncState = DataSynx.Protocol.Agent.V1.SyncState;

namespace DataSynx.Agent.Engine;

/// <summary>How the engine behaves.</summary>
/// <param name="Root">The sync folder.</param>
/// <param name="DeviceName">This device's name (in conflicted copies' names).</param>
public sealed record SyncEngineOptions(string Root, string DeviceName)
{
    /// <summary>The settle rules for new and changed files.</summary>
    public SettleOptions Settle { get; init; } = new();

    /// <summary>When a plan's remote deletes need the user's confirmation.</summary>
    public MassDeleteOptions MassDelete { get; init; } = new();

    /// <summary>Names never synced, besides the built-in list (wildcards allowed).</summary>
    public IReadOnlyCollection<string>? Ignored { get; init; }

    /// <summary>The clock (conflicted copies' dates, trash retention).</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// Asks whether a held mass delete may go ahead, when there's no <see cref="AgentControl"/> to ask the user through.
    /// Without either, the deletes are refused (the files come back).
    /// </summary>
    public Func<MassDeleteVerdict, CancellationToken, Task<bool>>? ConfirmMassDelete { get; init; }

    /// <summary>
    /// How often a full scan runs while the agent is running, as a safety net behind the watcher (which drives scans of
    /// the changed paths only). A full scan also runs at start and whenever the watcher lost events.
    /// </summary>
    public TimeSpan FullScanInterval { get; init; } = TimeSpan.FromHours(6);

    /// <summary>
    /// While running, a plan that deletes on the server waits this long for the folder to stop changing; if it changed
    /// meanwhile, the round plans again first. A bulk deletion is then seen (and weighed by the mass-delete guard) whole,
    /// not a slice at a time as the watcher reports it.
    /// </summary>
    public TimeSpan DeleteQuietPeriod { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Files settled (hashed) at once.</summary>
    public int SettleConcurrency { get; init; } = 8;

    /// <summary>The first wait after a failed round; each next one doubles, up to <see cref="MaxRetryDelay"/>.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between failed rounds.</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Version history and the server's trash, for the app (F-8.5). Null: not available.</summary>
    public IHistoryApi? History { get; init; }

    /// <summary>
    /// A viewer's mount (F-6.5): nothing is sent to the server. A local edit is copied into <see cref="CopiesTo"/> (in the
    /// user's own tree, so it syncs as theirs) and the file goes back to what the share holds; files are kept read-only.
    /// </summary>
    public bool ReadOnly { get; init; }

    /// <summary>With <see cref="ReadOnly"/>: the folder local edits are copied into (created when first needed).</summary>
    public string? CopiesTo { get; init; }

    /// <summary>With <see cref="ReadOnly"/>: told about each local edit copied out (the path in the mount, and where the copy went).</summary>
    public Action<string, string>? OnCopiedOut { get; init; }

    /// <summary>The account's email, for the UI.</summary>
    public string AccountEmail { get; init; } = string.Empty;

    /// <summary>Checks versions written by other accounts (editors of this tree, or a shared tree's owner and editors).</summary>
    public Sync.Sharing.IVersionAuthors? Authors { get; init; }

    /// <summary>Called after each round that completed (the agent checks its shares then).</summary>
    public Action? AfterRound { get; init; }
}

/// <summary>What one round did.</summary>
/// <param name="Busy">Something was planned (another round follows at once).</param>
/// <param name="Downloaded">Files downloaded.</param>
/// <param name="Committed">Remote operations the server applied.</param>
/// <param name="Skipped">Local or remote operations left for the next round (what they expected wasn't there any more).</param>
public sealed record RoundResult(bool Busy, int Downloaded, int Committed, int Skipped);

/// <summary>
/// The sync engine (sync-and-transfer.md §1): rounds of scan and settle, fetch, plan, local operations (downloads through
/// the download pipeline, moves, folders, removals into the local trash), plan again, then one commit of the remote
/// operations (uploads through the upload pipeline), with the merge base moved after each operation. <see cref="RunAsync"/>
/// repeats rounds until a plan is quiet, then sleeps until the local watcher or the server's change stream wakes it; there
/// is no polling (G4.5). Failed rounds are retried with backoff and reported as offline or in error.
/// </summary>
/// <remarks>
/// Every local operation checks that the disk still holds what the plan saw before it touches anything, so a user acting
/// mid-round never loses work: the operation is skipped and the next round re-plans. The state database is one connection
/// shared with <see cref="AgentControl"/>; every use holds <c>stateGate</c>, never across an await.
/// </remarks>
public sealed partial class SyncEngine : IDisposable
{
    private readonly SyncStateDb _state;
    private readonly Lock _gate;
    private readonly INamespaceApi _api;
    private readonly Guid _accountId;
    private readonly DownloadPipeline _downloads;
    private readonly AgentControl? _control;
    private readonly SyncEngineOptions _options;
    private readonly ILogger _log;
    private readonly RemoteKeyring _keyring;
    private readonly RemoteFetcher _fetcher;
    private readonly RemoteCommitter _committer;
    private readonly LocalScanner _scanner;
    private readonly FileSettler _settler;
    private readonly LocalTrash _trash;
    private readonly Guid _rootId;
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly SemaphoreSlim _exclusive = new(1, 1); // a round, or placing a mount
    private SyncPlan? _current;
    private readonly List<(DateTimeOffset At, long Files)> _recentDeletes = []; // remote deletes carried within the guard's window
    private LocalWatcher? _watcher; // while RunAsync runs
    private bool _sweepNeeded = true; // temporary downloads may be left over (from before a restart, or a failed download)
    private bool _movesRecovered; // a two-step local move cut short before this engine started is put back once
    private DateTimeOffset _lastPurge = DateTimeOffset.MinValue;
    private readonly Stopwatch _rate = new();
    private long _uploadedBytes;
    private long _downloadedBytes;

    /// <summary>An engine for <paramref name="account"/>'s tree in <see cref="SyncEngineOptions.Root"/>.</summary>
    /// <param name="state">The state database (bound to the account).</param>
    /// <param name="stateGate">Held for every use of <paramref name="state"/> (shared with <paramref name="control"/>).</param>
    /// <param name="account">The unlocked account keys (the root folder key and the identity signing key).</param>
    /// <param name="api">The namespace service.</param>
    /// <param name="uploads">The upload pipeline.</param>
    /// <param name="downloads">The download pipeline.</param>
    /// <param name="control">Where status goes and where the user answers (null: no local API).</param>
    /// <param name="options">Behaviour.</param>
    /// <param name="logger">Structured log.</param>
    /// <param name="root">Through a share (F-6.5): the shared folder's key, from the grant; null for the account's own tree.</param>
    public SyncEngine(SyncStateDb state, Lock stateGate, AccountKeys account, INamespaceApi api, UploadPipeline uploads, DownloadPipeline downloads,
        AgentControl? control, SyncEngineOptions options, ILogger<SyncEngine>? logger = null, NodeKey? root = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _gate = stateGate ?? throw new ArgumentNullException(nameof(stateGate));
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _downloads = downloads ?? throw new ArgumentNullException(nameof(downloads));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _control = control;
        _log = logger ?? (ILogger)NullLogger.Instance;
        _rootId = (root ?? account.RootFolder).NodeId;
        _keyring = new RemoteKeyring(root ?? account.RootFolder);
        _accountId = account.AccountId;
        _fetcher = new RemoteFetcher(state, stateGate, api, _keyring, account.AccountId, account.Material.IdentitySigningPublicKey) { Authors = options.Authors };
        _committer = new RemoteCommitter(state, stateGate, api, _keyring, _fetcher, uploads, account, options.Root)
        {
            Progress = (bytes, _) => Interlocked.Exchange(ref _uploadedBytes, bytes),
            Committed = RecordCommitted,
        };
        _scanner = new LocalScanner(state, options.Root, options.Ignored);
        _settler = new FileSettler(options.Root, options.Settle, options.Time);
        _trash = new LocalTrash(options.Root, options.Time);
    }

    /// <summary>The local trash this engine moves removals into.</summary>
    public LocalTrash Trash => _trash;

    /// <inheritdoc />
    public void Dispose()
    {
        _keyring.Dispose();
        _exclusive.Dispose();
    }

    /// <summary>Asks for a round as soon as the current one (or the wait) ends.</summary>
    public void Wake() => _wake.Writer.TryWrite(true);

    /// <summary>
    /// Runs rounds until cancelled: again at once while plans are busy, then waiting for a local change, a server signal or
    /// <see cref="Wake"/>. Failures are retried with backoff.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var watcher = new LocalWatcher(_options.Root, _options.Ignored);
        _watcher = watcher;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var serverWatch = WatchServerAsync(stop.Token);
        var delay = _options.RetryDelay;
        var nextFullScan = DateTimeOffset.MinValue; // at start
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // This round's scan covers everything seen up to now: the paths the watcher reported, or everything.
                var hints = watcher.Drain();
                var full = hints.FullScanNeeded || _options.Time.GetUtcNow() >= nextFullScan;
                if (!full)
                {
                    lock (_gate)
                    {
                        LocalWatcher.MarkDirty(_state, hints);
                    }
                }

                try
                {
                    var round = await RoundAsync(full, cancellationToken).ConfigureAwait(false);
                    _options.AfterRound?.Invoke();
                    if (full)
                    {
                        nextFullScan = _options.Time.GetUtcNow() + _options.FullScanInterval;
                    }

                    delay = _options.RetryDelay;
                    if (round.Busy)
                    {
                        continue;
                    }
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested && IsTransient(e))
                {
                    if (IsOffline(e))
                    {
                        Publish(AgentSyncState.Offline, "Can't reach DataSynx. Changes will sync when the connection is back.");
                    }
                    else
                    {
                        Publish(AgentSyncState.Error, e is RpcException r ? r.Status.Detail : e.Message);
                    }

                    LogRoundFailed(_log, e);
                    await WaitAsync(watcher, delay, cancellationToken).ConfigureAwait(false);
                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.MaxRetryDelay.Ticks));
                    continue;
                }

                var untilFullScan = nextFullScan - _options.Time.GetUtcNow();
                await WaitAsync(watcher, untilFullScan > TimeSpan.Zero ? untilFullScan : TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Stopping: whatever the interrupted call ended with (a cancellation, or a server-side error from the call
            // being torn down) no longer matters.
        }
        finally
        {
            _watcher = null;
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await serverWatch.ConfigureAwait(false);
            }
            catch (Exception) when (stop.IsCancellationRequested)
            {
                // stopped with the engine
            }
        }
    }

    /// <summary>The server couldn't be reached at all (as opposed to refusing or failing a request).</summary>
    private static bool IsOffline(Exception e) => e switch
    {
        HttpRequestException or System.Net.Sockets.SocketException => true,
        RpcException { StatusCode: StatusCode.Unavailable or StatusCode.DeadlineExceeded } => true,
        RpcException r => r.Status.DebugException is HttpRequestException or System.Net.Sockets.SocketException or IOException,
        _ => false,
    };

    private static bool IsTransient(Exception e) => e is RpcException or HttpRequestException or IOException or TimeoutException or UnauthorizedAccessException or Sync.Sharing.UnauthorizedVersionException;

    /// <summary>Waits for a local change, a server signal or a wake-up, at most <paramref name="timeout"/>.</summary>
    private async Task WaitAsync(LocalWatcher watcher, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var any = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var local = watcher.WaitAsync(any.Token);
        var wake = _wake.Reader.WaitToReadAsync(any.Token).AsTask();
        var timer = timeout == Timeout.InfiniteTimeSpan ? Task.Delay(Timeout.Infinite, any.Token) : Task.Delay(timeout, _options.Time, any.Token);
        await Task.WhenAny(local, wake, timer).ConfigureAwait(false);
        await any.CancelAsync().ConfigureAwait(false);
        _wake.Reader.TryRead(out _);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var t in new[] { local, wake, timer })
        {
            try
            {
                await t.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // the ones that didn't fire
            }
        }
    }

    /// <summary>Keeps a change stream open to the server and turns each signal into a wake-up; reconnects with backoff.</summary>
    private async Task WatchServerAsync(CancellationToken cancellationToken)
    {
        var delay = _options.RetryDelay;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                string cursor;
                lock (_gate)
                {
                    cursor = _state.Cursor ?? string.Empty;
                }

                var request = new WatchChangesRequest();
                request.Scopes.Add(new WatchedScope { Scope = new NamespaceScope(), Cursor = cursor });
                await foreach (var signal in _api.WatchChangesAsync(request, cancellationToken).ConfigureAwait(false))
                {
                    delay = _options.RetryDelay;
                    Wake();
                }
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested && e is RpcException or HttpRequestException or IOException)
            {
                LogWatchFailed(_log, e);
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(delay, _options.Time, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.MaxRetryDelay.Ticks));
                Wake(); // anything missed while disconnected
            }
        }
    }

    /// <summary>One round with a full scan: scan and settle, fetch, plan, local operations, plan again, commit.</summary>
    public Task<RoundResult> SyncOnceAsync(CancellationToken cancellationToken = default) => RoundAsync(fullScan: true, cancellationToken);

    /// <summary>One round; the scan is full, or covers only what the watcher marked dirty.</summary>
    private async Task<RoundResult> RoundAsync(bool fullScan, CancellationToken cancellationToken)
    {
        await _exclusive.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RoundCoreAsync(fullScan, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _exclusive.Release();
        }
    }

    private async Task<RoundResult> RoundCoreAsync(bool fullScan, CancellationToken cancellationToken)
    {
        _rate.Restart();
        Interlocked.Exchange(ref _uploadedBytes, 0);
        Interlocked.Exchange(ref _downloadedBytes, 0);
        if (!_movesRecovered)
        {
            RecoverInterruptedMoves();
            _movesRecovered = true;
        }

        await ScanAsync(fullScan, cancellationToken).ConfigureAwait(false);
        if (_options.ReadOnly)
        {
            RevertLocalChanges();
        }

        if (await _fetcher.FetchAsync(cancellationToken).ConfigureAwait(false) is { Rewound: true } fetched)
        {
            LogServerRewound(_log, fetched.BaseForgotten);
        }

        var plan = PlanAndApply();
        _current = plan;
        var busy = !plan.IsQuiet;
        Report(plan, plan.IsQuiet ? AgentSyncState.UpToDate : AgentSyncState.Syncing);

        int downloaded = 0, skipped = 0;
        foreach (var op in plan.Local)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (await ExecuteAsync(op, cancellationToken).ConfigureAwait(false))
            {
                case true when op is DownloadFile d:
                    downloaded++;
                    RecordActivity(d.Path, ActivityKind.Downloaded);
                    break;
                case true when op is TrashLocal t:
                    RecordActivity(t.Path, ActivityKind.Removed);
                    break;
                case false:
                    skipped++;
                    break;
            }
        }

        var committed = 0;
        if (plan.Local.Count > 0)
        {
            plan = PlanAndApply(); // what the local operations changed, with links applied
        }

        if (plan.Remote.Count > 0 && _options.ReadOnly)
        {
            LogReadOnlyRemoteOps(_log, plan.Remote.Count); // a viewer never writes: whatever this is waits for the next revert
            plan = plan with { Remote = [] };
        }

        if (plan.Remote.Count > 0)
        {
            busy = true;
            Report(plan, AgentSyncState.Syncing);
            if (_watcher is { } watcher && plan.Remote.Any(o => o is DeleteRemote))
            {
                await Task.Delay(_options.DeleteQuietPeriod, _options.Time, cancellationToken).ConfigureAwait(false);
                if (watcher.HasHints)
                {
                    return new RoundResult(true, downloaded, 0, skipped); // still changing: plan again with everything
                }
            }

            var (proceed, deleting) = await MayDeleteAsync(plan, cancellationToken).ConfigureAwait(false);
            if (proceed)
            {
                _activityPaths = ActivityPaths(plan.Remote);
                var run = await _committer.CommitAsync(plan.Remote, cancellationToken).ConfigureAwait(false);
                if (run.Conflict is null && deleting > 0)
                {
                    _recentDeletes.Add((_options.Time.GetUtcNow(), deleting));
                }

                committed = run.Committed;
                skipped += run.Skipped;
                if (run.Conflict is { } reason)
                {
                    LogCommitConflict(_log, reason);
                    if (reason == ConflictReason.QuotaExceeded)
                    {
                        Publish(AgentSyncState.Error, "Your storage is full. Free up space or upgrade to keep syncing.");
                        return new RoundResult(false, downloaded, committed, skipped);
                    }
                }
            }
        }

        if (busy)
        {
            lock (_gate)
            {
                MergeBase.Apply(_state, Plan());
            }
        }
        else
        {
            Tidy();
        }

        if (_options.ReadOnly)
        {
            KeepReadOnly();
        }

        return new RoundResult(busy, downloaded, committed, skipped);
    }

    private SyncPlan Plan() => SyncPlanner.Plan(_state.Snapshot(_rootId),
        new PlannerOptions(_options.DeviceName, DateOnly.FromDateTime(_options.Time.GetLocalNow().DateTime), Guid.CreateVersion7) { CanMaterialize = NameRules.CanMaterialize });

    /// <summary>Plans, moves the merge base by what both sides already agree on, and plans again with that applied.</summary>
    private SyncPlan PlanAndApply()
    {
        lock (_gate)
        {
            MergeBase.Apply(_state, Plan());
            return Plan();
        }
    }

    // ---- local side ----

    private async Task ScanAsync(bool full, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> unhashed;
        lock (_gate)
        {
            if (full)
            {
                _scanner.ScanAll(cancellationToken);
            }
            else
            {
                _scanner.ScanDirty(cancellationToken);
            }

            unhashed = _state.UnhashedFiles();
        }

        await Parallel.ForEachAsync(unhashed, new ParallelOptions { MaxDegreeOfParallelism = _options.SettleConcurrency, CancellationToken = cancellationToken }, async (path, ct) =>
        {
            var settled = await _settler.SettleAsync(path, ct).ConfigureAwait(false);
            if (settled.Outcome == SettleOutcome.Settled)
            {
                lock (_gate)
                {
                    FileSettler.Record(_state, settled);
                }
            }
        }).ConfigureAwait(false);
    }

    private string Os(string path) => LocalNames.ToOsPath(_options.Root, path);

    private static string ParentOf(string path) => path.LastIndexOf('/') is var i and >= 0 ? path[..i] : string.Empty;

    private bool Exists(string path) => File.Exists(Os(path)) || Directory.Exists(Os(path));

    private bool ParentExists(string path) => Directory.Exists(Os(ParentOf(path)));

    /// <summary>Whether the disk still holds exactly what the plan saw at <paramref name="path"/>.</summary>
    private bool Matches(string path, LocalEntry expected)
    {
        var os = Os(path);
        if (expected.Kind == LocalKind.Folder)
        {
            return Directory.Exists(os) && (FileIdentity.Of(os) ?? []).AsSpan().SequenceEqual(expected.FileId ?? []);
        }

        var info = new FileInfo(os);
        return info.Exists && info.Length == expected.Size && LocalScanner.UnixMillis(info.LastWriteTimeUtc) == expected.ModifiedAt
            && (FileIdentity.Of(os) ?? []).AsSpan().SequenceEqual(expected.FileId ?? []);
    }

    /// <summary>Runs just before each local operation (tests: a user acting mid-round).</summary>
    internal Func<LocalOp, Task>? BeforeLocalOperation { get; set; }

    /// <summary>Carries out one local operation. True: done; false: skipped (the disk isn't what the plan saw).</summary>
    private async Task<bool> ExecuteAsync(LocalOp op, CancellationToken cancellationToken)
    {
        if (BeforeLocalOperation is { } hook)
        {
            await hook(op).ConfigureAwait(false);
        }

        try
        {
            switch (op)
            {
                case MoveLocal m:
                    if (!Matches(m.From, m.Expected) || Exists(m.To) || !ParentExists(m.To))
                    {
                        return Skip(op);
                    }

                    if (m.Expected.Kind == LocalKind.Folder)
                    {
                        Directory.Move(Os(m.From), Os(m.To));
                    }
                    else
                    {
                        File.Move(Os(m.From), Os(m.To));
                    }

                    lock (_gate)
                    {
                        Relocate(m.From, m.To, m.Node);
                        MergeBase.Reconcile(_state, _rootId, m.Node);
                        MergeBase.RecordConflict(_state, _current!, m, _options.Time.GetUtcNow());
                    }

                    return true;

                case MakeLocalFolder f:
                    if (Exists(f.Path) || !ParentExists(f.Path))
                    {
                        return Skip(op);
                    }

                    Directory.CreateDirectory(Os(f.Path));
                    lock (_gate)
                    {
                        _scanner.Scan(f.Path, cancellationToken);
                        Link(f.Path, f.Node, null);
                        MergeBase.Reconcile(_state, _rootId, f.Node);
                    }

                    return true;

                case DownloadFile d:
                    return await DownloadAsync(d, cancellationToken).ConfigureAwait(false);

                case TrashLocal t:
                    if (!Matches(t.Path, t.Expected))
                    {
                        return Skip(op);
                    }

                    Guid? node;
                    lock (_gate)
                    {
                        node = _state.GetLocal(t.Path)?.NodeId;
                    }

                    _trash.Trash(Os(t.Path), t.Path);
                    lock (_gate)
                    {
                        using (var tx = _state.Begin())
                        {
                            tx.DeleteLocal(t.Path, withDescendants: true);
                            tx.Commit();
                        }

                        if (node is { } n)
                        {
                            MergeBase.Reconcile(_state, _rootId, n);
                        }
                    }

                    return true;

                default:
                    throw new ArgumentOutOfRangeException(nameof(op), op, "Unknown local operation.");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DownloadVerificationException)
        {
            LogOperationFailed(_log, op, e);
            return false;
        }
    }

    private async Task<bool> DownloadAsync(DownloadFile d, CancellationToken cancellationToken)
    {
        if ((d.Replaces is null ? Exists(d.Path) : !Matches(d.Path, d.Replaces)) || !ParentExists(d.Path))
        {
            return Skip(d);
        }

        NodeKey? key;
        lock (_gate)
        {
            key = _keyring.KeyOf(d.Node, id => _state.GetRemote(id) is { Deleted: false } r ? r : null);
        }

        if (key is null)
        {
            return Skip(d);
        }

        // A fixed temporary name per version, so an interrupted download resumes (F-5.8); ignored by the scanner.
        var temp = Os(LocalNames.Child(ParentOf(d.Path), ".dsx-download-" + d.VersionId.ToString("N")));
        DownloadedVersion got;
        _sweepNeeded = true; // until it's swapped in, or swept when nothing is waiting for it
        using (var fileKeys = key.DeriveFileKeys())
        {
            got = await _downloads.DownloadAsync(fileKeys, d.Node, d.VersionId, temp, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        Interlocked.Add(ref _downloadedBytes, got.BytesDownloaded);
        if (!got.FileHash.AsSpan().SequenceEqual(d.ContentHash))
        {
            File.Delete(got.Path);
            throw new DownloadVerificationException($"Version {d.VersionId} isn't the content the plan expected.");
        }

        File.SetLastWriteTimeUtc(got.Path, got.Metadata.Modified.UtcDateTime);
        if ((d.Replaces is null ? Exists(d.Path) : !Matches(d.Path, d.Replaces)) || !ParentExists(d.Path))
        {
            File.Delete(got.Path); // the user got there first
            return Skip(d);
        }

        DownloadPipeline.ReplaceAtomically(got.Path, Os(d.Path), overwrite: d.Replaces is not null);
        lock (_gate)
        {
            _scanner.Scan(d.Path, cancellationToken);
            Link(d.Path, d.Node, d.ContentHash);
            MergeBase.Reconcile(_state, _rootId, d.Node);
        }

        return true;
    }

    private bool Skip(LocalOp op)
    {
        LogOperationSkipped(_log, op);
        return false;
    }

    private void Link(string path, Guid node, byte[]? hash)
    {
        using var tx = _state.Begin();
        if (_state.GetLocal(path) is { } e)
        {
            tx.UpsertLocal(e with { NodeId = node, ContentHash = hash ?? e.ContentHash });
        }

        tx.Commit();
    }

    /// <summary>Moves a Local entry and everything below it to a new path (what the engine did itself).</summary>
    private void Relocate(string from, string to, Guid node)
    {
        var moved = new List<LocalEntry>();
        Collect(from);
        using var tx = _state.Begin();
        tx.DeleteLocal(from, withDescendants: true);
        foreach (var e in moved)
        {
            tx.UpsertLocal(e with { Path = to + e.Path[from.Length..], NodeId = e.Path == from ? node : e.NodeId });
        }

        tx.Commit();

        void Collect(string path)
        {
            if (_state.GetLocal(path) is { } e)
            {
                moved.Add(e);
                foreach (var child in _state.LocalChildren(path))
                {
                    Collect(child.Path);
                }
            }
        }
    }

    // ---- safety ----

    /// <summary>
    /// The mass-delete guard: a plan deleting too much remotely waits for the user. Refused, the deleted nodes are taken out
    /// of the merge base, so the next round brings them back here instead of deleting them everywhere.
    /// </summary>
    private async Task<(bool Proceed, long Files)> MayDeleteAsync(SyncPlan plan, CancellationToken cancellationToken)
    {
        var now = _options.Time.GetUtcNow();
        _recentDeletes.RemoveAll(d => now - d.At > _options.MassDelete.Window);
        var recent = _recentDeletes.Sum(d => d.Files);
        MassDeleteVerdict verdict;
        lock (_gate)
        {
            verdict = MassDeleteGuard.Check(plan, _state.Snapshot(_rootId), _options.MassDelete, recent);
        }

        var own = Math.Max(0, verdict.Files - recent);
        if (!verdict.NeedsConfirmation)
        {
            return (true, own);
        }

        LogMassDeleteHeld(_log, verdict.Files, verdict.Total);
        var proceed = _control is not null
            ? await _control.AskMassDeleteAsync((ulong)verdict.Files, (ulong)verdict.Total, cancellationToken).ConfigureAwait(false)
            : _options.ConfirmMassDelete is { } ask && await ask(verdict, cancellationToken).ConfigureAwait(false);
        if (proceed)
        {
            _recentDeletes.Clear(); // the user said yes to all of it
            return (true, 0);
        }

        lock (_gate)
        {
            using var tx = _state.Begin();
            foreach (var delete in plan.Remote.OfType<DeleteRemote>())
            {
                Unsync(tx, delete.Node);
            }

            tx.Commit();
        }

        return (false, 0);

        void Unsync(SyncStateTransaction tx, Guid node)
        {
            foreach (var child in _state.SyncedChildren(node))
            {
                Unsync(tx, child.NodeId);
            }

            tx.DeleteSynced(node);
        }
    }

    /// <summary>
    /// Before the first scan (G2.1): puts back what a two-step local move left under a temporary name
    /// (<see cref="SyncPlanner.TempPrefix"/> + node, in the root) because the agent stopped between its steps. The scanner
    /// ignores those names, so without this the content would stay hidden there and its place would read as deleted.
    /// It goes back where the state says the node is (stopped before the move was recorded) or, if the move to the
    /// temporary name was recorded, where the merge base has it; if that place is taken, beside it as
    /// "name (recovered)". Nothing is deleted. The round that follows plans the move again.
    /// </summary>
    private void RecoverInterruptedMoves()
    {
        List<string> temps;
        try
        {
            temps = [.. Directory.EnumerateFileSystemEntries(Os(string.Empty), SyncPlanner.TempPrefix + "*")];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogRecoveryFailed(_log, SyncPlanner.TempPrefix + "*", e);
            return;
        }

        foreach (var full in temps)
        {
            var temp = LocalNames.Normalize(Path.GetFileName(full));
            if (!Guid.TryParseExact(temp[SyncPlanner.TempPrefix.Length..], "N", out var node))
            {
                continue;
            }

            lock (_gate)
            {
                var target = Free(PlaceOf(node, temp));
                try
                {
                    if (Directory.Exists(full))
                    {
                        Directory.Move(full, Os(target));
                    }
                    else
                    {
                        File.Move(full, Os(target));
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    LogRecoveryFailed(_log, temp, e);
                    continue;
                }

                if (_state.GetLocal(temp) is not null)
                {
                    Relocate(temp, target, node); // the move to the temporary name was recorded: record the way back
                }

                LogMoveRecovered(_log, target);
            }
        }

        // Where the node belongs: where the state still has it, else its place in the merge base, else the root.
        string PlaceOf(Guid node, string temp)
        {
            if (_state.LocalByNode(node) is { } local && local.Path != temp)
            {
                return local.Path;
            }

            if (_state.GetSynced(node) is { Name: { Length: > 0 } name } synced)
            {
                var parent = synced.ParentId is not { } p || p == _rootId ? string.Empty : _state.LocalByNode(p)?.Path;
                if (parent is not null)
                {
                    return LocalNames.Child(parent, name);
                }
            }

            return "Recovered " + temp[SyncPlanner.TempPrefix.Length..][..8];
        }

        // That place if it's free (in an existing folder), else "name (recovered)" beside it (or in the root).
        string Free(string path)
        {
            if (!ParentExists(path))
            {
                path = LocalNames.Child(string.Empty, path[(path.LastIndexOf('/') + 1)..]);
            }

            if (!Exists(path))
            {
                return path;
            }

            var parent = ParentOf(path);
            var leaf = path[(path.LastIndexOf('/') + 1)..];
            var dot = leaf.LastIndexOf('.');
            var (stem, ext) = dot > 0 ? (leaf[..dot], leaf[dot..]) : (leaf, string.Empty);
            for (var i = 1; ; i++)
            {
                var candidate = LocalNames.Child(parent, i == 1 ? $"{stem} (recovered){ext}" : $"{stem} (recovered {i}){ext}");
                if (!Exists(candidate))
                {
                    return candidate;
                }
            }
        }
    }

    /// <summary>
    /// On a quiet round: the local trash's retention (hourly), and temporary downloads nothing is waiting for any more (after
    /// a restart or a download that didn't finish; an unfinished one resumes if its version is still wanted).
    /// </summary>
    private void Tidy()
    {
        var now = _options.Time.GetUtcNow();
        if (now - _lastPurge > TimeSpan.FromHours(1))
        {
            _lastPurge = now;
            _trash.Purge();
        }

        if (!_sweepNeeded)
        {
            return;
        }

        _sweepNeeded = false;
        List<string> folders;
        lock (_gate)
        {
            folders = [string.Empty, .. Folders(string.Empty)];
        }

        foreach (var folder in folders)
        {
            try
            {
                foreach (var temp in Directory.EnumerateFiles(Os(folder), ".dsx-download-*"))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                LogTidyFailed(_log, folder, e);
            }
        }

        IEnumerable<string> Folders(string parent)
        {
            foreach (var e in _state.LocalChildren(parent).Where(e => e.Kind == LocalKind.Folder))
            {
                yield return e.Path;
                foreach (var f in Folders(e.Path))
                {
                    yield return f;
                }
            }
        }
    }

    // ---- activity (F-8.3) ----

    private Dictionary<RemoteOp, (string Path, ActivityKind Kind)> _activityPaths = [];

    /// <summary>Where each file operation is on this device, worked out before committing (afterwards, deletes are gone).</summary>
    private Dictionary<RemoteOp, (string Path, ActivityKind Kind)> ActivityPaths(IReadOnlyList<RemoteOp> ops)
    {
        var paths = new Dictionary<RemoteOp, (string, ActivityKind)>(ReferenceEqualityComparer.Instance);
        lock (_gate)
        {
            foreach (var op in ops)
            {
                switch (op)
                {
                    case CreateRemoteFile c:
                        paths[op] = (c.LocalPath, ActivityKind.Uploaded);
                        break;
                    case UpdateRemoteFile u:
                        paths[op] = (u.LocalPath, ActivityKind.Uploaded);
                        break;
                    case DeleteRemote d when SyncedPath(d.Node) is { } path:
                        paths[op] = (path, ActivityKind.Deleted);
                        break;
                    case MoveRemote m when (m.Parent == _rootId ? string.Empty : SyncedPath(m.Parent) ?? _state.LocalByNode(m.Parent)?.Path) is { } parent:
                        paths[op] = (parent.Length == 0 ? m.Name : parent + "/" + m.Name, ActivityKind.Moved);
                        break;
                }
            }
        }

        return paths;
    }

    /// <summary>A node's path as last synced (call holding the gate).</summary>
    private string? SyncedPath(Guid node)
    {
        var names = new List<string>();
        for (Guid? at = node; at is { } id && id != _rootId;)
        {
            if (_state.GetSynced(id) is not { Name: { } name } s)
            {
                return null;
            }

            names.Add(name);
            at = s.ParentId;
        }

        names.Reverse();
        return string.Join('/', names);
    }

    private void RecordCommitted(IReadOnlyList<RemoteOp> ops)
    {
        foreach (var op in ops)
        {
            if (_activityPaths.TryGetValue(op, out var a))
            {
                RecordActivity(a.Path, a.Kind);
            }
        }
    }

    private void RecordActivity(string path, ActivityKind kind) =>
        _control?.RecordActivity(Path.Combine(_options.Root, path.Replace('/', Path.DirectorySeparatorChar)), kind, _options.Time.GetUtcNow());

    // ---- status ----

    private void Report(SyncPlan plan, AgentSyncState state)
    {
        if (_control is null)
        {
            return;
        }

        var pending = plan.Local.Count(o => o is DownloadFile) + plan.Remote.Count(o => o is CreateRemoteFile or UpdateRemoteFile);
        long bytesPending = 0;
        lock (_gate)
        {
            foreach (var op in plan.Local.OfType<DownloadFile>())
            {
                bytesPending += _state.GetRemote(op.Node)?.Size ?? 0;
            }

            foreach (var op in plan.Remote)
            {
                bytesPending += op switch
                {
                    CreateRemoteFile c => _state.GetLocal(c.LocalPath)?.Size ?? 0,
                    UpdateRemoteFile u => _state.GetLocal(u.LocalPath)?.Size ?? 0,
                    _ => 0,
                };
            }
        }

        var seconds = Math.Max(_rate.Elapsed.TotalSeconds, 0.001);
        _control.Publish(new AgentStatus
        {
            State = state,
            FilesPending = (uint)pending,
            BytesPending = (ulong)Math.Max(bytesPending, 0),
            UploadBytesPerSecond = (ulong)(Interlocked.Read(ref _uploadedBytes) / seconds),
            DownloadBytesPerSecond = (ulong)(Interlocked.Read(ref _downloadedBytes) / seconds),
            AccountEmail = _options.AccountEmail,
            SyncRoot = _options.Root,
        });

        var unsyncable = new List<Unsyncable>();
        unsyncable.AddRange(plan.Unmaterializable.Select(p => new Unsyncable { Path = p, Reason = UnsyncableReason.Name }));
        unsyncable.AddRange(plan.Pending.Select(p => new Unsyncable { Path = p, Reason = UnsyncableReason.Pending }));
        lock (_gate)
        {
            unsyncable.AddRange(_state.UnsupportedPaths().Select(p => new Unsyncable { Path = p, Reason = UnsyncableReason.SpecialFile }));
        }

        _control.SetUnsyncable(unsyncable);
        _control.SetPending([.. plan.Local.OfType<DownloadFile>().Select(d => d.Path)
            .Concat(plan.Remote.Select(o => o switch { CreateRemoteFile c => c.LocalPath, UpdateRemoteFile u => u.LocalPath, _ => null }).OfType<string>())
            .Distinct(StringComparer.Ordinal)]);
    }

    private void Publish(AgentSyncState state, string error)
    {
        _control?.Publish(new AgentStatus { State = state, Error = error, AccountEmail = _options.AccountEmail, SyncRoot = _options.Root });
    }

    [LoggerMessage(EventId = 5001, Level = LogLevel.Warning, Message = "Sync round failed; retrying")]
    private static partial void LogRoundFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5002, Level = LogLevel.Information, Message = "Skipped {Operation}: the disk changed since it was planned")]
    private static partial void LogOperationSkipped(ILogger logger, LocalOp operation);

    [LoggerMessage(EventId = 5003, Level = LogLevel.Warning, Message = "{Operation} failed")]
    private static partial void LogOperationFailed(ILogger logger, LocalOp operation, Exception exception);

    [LoggerMessage(EventId = 5007, Level = LogLevel.Warning, Message = "Couldn't tidy temporary downloads in {Folder}")]
    private static partial void LogTidyFailed(ILogger logger, string folder, Exception exception);

    [LoggerMessage(EventId = 5008, Level = LogLevel.Warning, Message = "Put back {Path}: a local move was cut short before the agent stopped")]
    private static partial void LogMoveRecovered(ILogger logger, string path);

    [LoggerMessage(EventId = 5009, Level = LogLevel.Warning, Message = "Couldn't put back {Path} after a local move was cut short")]
    private static partial void LogRecoveryFailed(ILogger logger, string path, Exception exception);

    [LoggerMessage(EventId = 5013, Level = LogLevel.Warning, Message = "The server was restored from a backup and is behind this device: {Count} items will be checked and sent again; nothing here is deleted for it")]
    private static partial void LogServerRewound(ILogger logger, int count);

    [LoggerMessage(EventId = 5004, Level = LogLevel.Information, Message = "Commit refused ({Reason}); re-planning")]
    private static partial void LogCommitConflict(ILogger logger, ConflictReason reason);

    [LoggerMessage(EventId = 5005, Level = LogLevel.Warning, Message = "Holding a plan that deletes {Files} of {Total} files until the user confirms")]
    private static partial void LogMassDeleteHeld(ILogger logger, long files, long total);

    [LoggerMessage(EventId = 5006, Level = LogLevel.Information, Message = "Server change stream dropped; reconnecting")]
    private static partial void LogWatchFailed(ILogger logger, Exception exception);
}

using System.Threading.Channels;
using DataSynx.Protocol.Agent.V1;
using DataSynx.Sync.Local;
using DataSynx.Sync.State;
using DataSynx.Transfer.Scheduling;

namespace DataSynx.Agent.Ipc;

/// <summary>
/// What the local API sees and steers: the agent's status (published by the sync engine), pause and resume, the conflict
/// log, "can't sync" items, selective sync, the local trash, the mass-delete decision and bandwidth caps. One per signed-in
/// account; the gRPC service (<see cref="AgentGrpcService"/>) is a thin layer over it. The state database is one
/// connection: every use of it here holds <paramref name="stateGate"/>, and so must the sync engine's.
/// </summary>
public sealed class AgentControl(SyncStateDb state, Lock stateGate, TransferScheduler scheduler, LocalTrash trash, BandwidthLimiter uploads, BandwidthLimiter downloads, Guid rootId)
{
    private readonly Lock _gate = new();
    private readonly List<Channel<AgentStatus>> _watchers = [];
    private AgentStatus _status = new() { State = SyncState.UpToDate };
    private IReadOnlyList<Unsyncable> _unsyncable = [];
    private IReadOnlyList<string> _pending = [];
    private TaskCompletionSource<bool>? _massDelete;

    /// <summary>The current status.</summary>
    public AgentStatus Status
    {
        get
        {
            uint conflicts;
            lock (stateGate)
            {
                conflicts = (uint)state.Conflicts().Count(c => !c.Seen);
            }

            lock (_gate)
            {
                var status = _status.Clone();
                status.Conflicts = conflicts;
                status.Unsyncable = (uint)_unsyncable.Count;
                if (scheduler.IsPaused && status.State is SyncState.UpToDate or SyncState.Syncing)
                {
                    status.State = SyncState.Paused;
                    status.PausedReason = _userPaused ? string.Empty : _autoPause ?? string.Empty;
                }

                status.Mounts.AddRange(_mounts.Select(m => m.Clone()));
                status.Notices.AddRange(_notices);
                return status;
            }
        }
    }

    /// <summary>Shares given to this account (set by the host once its engines exist; null: not available).</summary>
    public Sharing.ShareActions? Shares { get; set; }

    /// <summary>Public links (set by the host once its engine exists; null: not available).</summary>
    public Sharing.LinkActions? Links { get; set; }

    /// <summary>The engine publishes a new status; watchers get it.</summary>
    public void Publish(AgentStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        lock (_gate)
        {
            _status = status.Clone();
        }

        Notify();
    }

    private List<MountStatus> _mounts = [];
    private readonly List<string> _notices = [];

    /// <summary>The share mounts and how each is doing (F-6.5).</summary>
    public void SetMounts(IReadOnlyList<MountStatus> mounts)
    {
        ArgumentNullException.ThrowIfNull(mounts);
        lock (_gate)
        {
            _mounts = [.. mounts];
        }

        Notify();
    }

    /// <summary>Something the user should know; the latest 20 are kept.</summary>
    public void AddNotice(string notice)
    {
        lock (_gate)
        {
            _notices.Add(notice);
            if (_notices.Count > 20)
            {
                _notices.RemoveAt(0);
            }
        }

        Notify();
    }

    /// <summary>The engine reports what can't sync on this device (from the latest plan and scan).</summary>
    public void SetUnsyncable(IReadOnlyList<Unsyncable> items)
    {
        lock (_gate)
        {
            _unsyncable = [.. items];
        }

        Notify();
    }

    /// <summary>The engine reports the files still to upload or download (relative to the sync root, from the latest plan).</summary>
    public void SetPending(IReadOnlyList<string> paths)
    {
        lock (_gate)
        {
            _pending = [.. paths];
        }

        Notify();
    }

    /// <summary>Files still to upload or download, relative to the sync root (for Finder's badges, F-8.9).</summary>
    public IReadOnlyList<string> Pending
    {
        get
        {
            lock (_gate)
            {
                return _pending;
            }
        }
    }

    /// <summary>Conflict copies the user hasn't looked at yet, relative to the sync root.</summary>
    public IReadOnlyList<string> UnseenConflictCopies()
    {
        lock (stateGate)
        {
            return [.. state.Conflicts().Where(c => !c.Seen).Select(c => c.CopyPath)];
        }
    }

    /// <summary>"Can't sync on this device" items.</summary>
    public IReadOnlyList<Unsyncable> Unsyncable
    {
        get
        {
            lock (_gate)
            {
                return _unsyncable;
            }
        }
    }

    /// <summary>The current status, then each change, until cancelled.</summary>
    public async IAsyncEnumerable<AgentStatus> WatchAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateBounded<AgentStatus>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (_gate)
        {
            _watchers.Add(channel);
        }

        try
        {
            channel.Writer.TryWrite(Status);
            await foreach (var status in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return status;
            }
        }
        finally
        {
            lock (_gate)
            {
                _watchers.Remove(channel);
            }
        }
    }

    private bool _userPaused;
    private string? _autoPause;

    /// <summary>Pauses transfers (running ones finish).</summary>
    public void Pause()
    {
        lock (_gate)
        {
            _userPaused = true;
        }

        ApplyPause();
    }

    /// <summary>Resumes transfers (unless a preference still holds them: on battery, on a metered connection).</summary>
    public void Resume()
    {
        lock (_gate)
        {
            _userPaused = false;
        }

        ApplyPause();
    }

    /// <summary>Holds transfers for a preference (F-8.4), with the reason the user sees; null lets them go.</summary>
    public void SetAutoPause(string? reason)
    {
        lock (_gate)
        {
            if (_autoPause == reason)
            {
                return;
            }

            _autoPause = reason;
        }

        ApplyPause();
    }

    private void ApplyPause()
    {
        bool pause;
        lock (_gate)
        {
            pause = _userPaused || _autoPause is not null;
        }

        if (pause)
        {
            scheduler.Pause();
        }
        else
        {
            scheduler.Resume();
        }

        Notify();
    }

    /// <summary>The bandwidth limits in force, in bytes per second (0: none).</summary>
    public (long Upload, long Download) BandwidthLimits => (uploads.BytesPerSecond, downloads.BytesPerSecond);

    /// <summary>The user's own tree's engine, for history and the account's trash (set by the host; null: not available).</summary>
    public Engine.SyncEngine? Engine { get; set; }

    /// <summary>Password, recovery key, device approvals and contacts (set by the host; null: not available).</summary>
    public Session.SecurityActions? Security { get; set; }

    /// <summary>The account's devices (set by the host once signed in; null: not available).</summary>
    public Session.DeviceActions? Devices { get; set; }

    /// <summary>The conflict log, newest first.</summary>
    public IReadOnlyList<SyncConflict> Conflicts()
    {
        lock (stateGate)
        {
            return state.Conflicts();
        }
    }

    /// <summary>Marks a conflict seen, or forgets it.</summary>
    public void DismissConflict(long id, bool forget)
    {
        lock (stateGate)
        {
            using var tx = state.Begin();
            if (forget)
            {
                tx.ForgetConflict(id);
            }
            else
            {
                tx.MarkConflictSeen(id);
            }

            tx.Commit();
        }

        Notify();
    }

    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Brings this device's copy of the tree up to date (set by the host: the engine's fetch).</summary>
    public Func<CancellationToken, Task>? Refresh { get; set; }

    /// <summary>Completes when sync may start (at once, or after the initial selective sync, F-8.2).</summary>
    public Task Started => _started.Task;

    /// <summary>Lets sync start.</summary>
    public void Start() => _started.TrySetResult();

    /// <summary>
    /// The folders inside <paramref name="parent"/> (null: the top of the tree) as the server has them, for choosing what
    /// this device keeps: fetched first, so it works before the first sync.
    /// </summary>
    public async Task<IReadOnlyList<RemoteFolder>> RemoteFoldersAsync(Guid? parent, CancellationToken cancellationToken)
    {
        if (Refresh is { } refresh)
        {
            await refresh(cancellationToken).ConfigureAwait(false);
        }

        lock (stateGate)
        {
            var excluded = state.Excluded().ToHashSet();
            return [.. state.RemoteChildren(parent ?? rootId)
                .Where(c => c is { Deleted: false, Kind: NodeKind.Folder or NodeKind.Mount } && c.Name is not null)
                .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(c => new RemoteFolder
                {
                    NodeId = Google.Protobuf.ByteString.CopyFrom(c.NodeId.ToByteArray(bigEndian: true)),
                    Name = c.Name!,
                    Excluded = excluded.Contains(c.NodeId),
                    HasFolders = c.Kind == NodeKind.Folder && state.RemoteChildren(c.NodeId).Any(g => g is { Deleted: false, Kind: NodeKind.Folder or NodeKind.Mount }),
                })];
        }
    }

    /// <summary>Excluded folders, with their paths as the server has them.</summary>
    public IReadOnlyList<(Guid Node, string Path)> Excluded()
    {
        var result = new List<(Guid, string)>();
        lock (stateGate)
        {
            foreach (var node in state.Excluded())
            {
                result.Add((node, RemotePath(node) ?? string.Empty));
            }
        }

        return [.. result.OrderBy(e => e.Item2, StringComparer.Ordinal)];
    }

    /// <summary>Excludes a folder from this device, or includes it again.</summary>
    public void SetExcluded(Guid node, bool excluded)
    {
        lock (stateGate)
        {
            SetExcludedLocked(node, excluded);
        }
    }

    private void SetExcludedLocked(Guid node, bool excluded)
    {
        if (excluded && state.GetRemote(node) is not { Kind: NodeKind.Folder or NodeKind.Mount, Deleted: false })
        {
            throw new ArgumentException("Only a folder that exists can be excluded.", nameof(node));
        }

        using var tx = state.Begin();
        if (excluded)
        {
            tx.Exclude(node);
        }
        else
        {
            tx.Include(node);
        }

        tx.Commit();
    }

    /// <summary>The local trash, newest first.</summary>
    public IReadOnlyList<Sync.Local.TrashedItem> LocalTrash() => trash.List();

    /// <summary>Restores something from the local trash, if its place is free.</summary>
    public bool RestoreLocalTrash(string id) => trash.Restore(id);

    /// <summary>
    /// The engine, holding a plan the mass-delete guard stopped: publishes it and waits for the user's answer (true: go
    /// ahead).
    /// </summary>
    public Task<bool> AskMassDeleteAsync(ulong files, ulong total, CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> ask;
        lock (_gate)
        {
            _massDelete ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ask = _massDelete;
            _status = _status.Clone();
            _status.State = SyncState.WaitingForConfirmation;
            _status.MassDelete = new MassDeletePending { Files = files, Total = total };
        }

        Notify();
        return ask.Task.WaitAsync(cancellationToken);
    }

    /// <summary>The user's answer to a held mass delete. Returns false if none was held.</summary>
    public bool ConfirmMassDelete(bool proceed)
    {
        TaskCompletionSource<bool>? ask;
        lock (_gate)
        {
            ask = _massDelete;
            _massDelete = null;
            if (ask is not null)
            {
                _status = _status.Clone();
                _status.State = SyncState.Syncing;
                _status.MassDelete = null;
            }
        }

        if (ask is null)
        {
            return false;
        }

        ask.TrySetResult(proceed);
        Notify();
        return true;
    }

    /// <summary>Sets the bandwidth caps (0: none).</summary>
    public void SetBandwidthLimits(ulong uploadBytesPerSecond, ulong downloadBytesPerSecond)
    {
        uploads.BytesPerSecond = (long)Math.Min(uploadBytesPerSecond, long.MaxValue);
        downloads.BytesPerSecond = (long)Math.Min(downloadBytesPerSecond, long.MaxValue);
    }

    /// <summary>How many recent changes are kept for <see cref="RecentActivity"/>.</summary>
    public const int ActivityKept = 100;

    private readonly LinkedList<Activity> _activity = new();

    /// <summary>Notes a change that synced (the engine, after it's done), for the app's activity list.</summary>
    public void RecordActivity(string fullPath, ActivityKind kind, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrEmpty(fullPath);
        if (kind == ActivityKind.Uploaded)
        {
            Daemon.UsageCounters.Uploaded();
        }
        else if (kind == ActivityKind.Downloaded)
        {
            Daemon.UsageCounters.Downloaded();
        }

        lock (_activity)
        {
            _activity.AddFirst(new Activity { Path = fullPath, Kind = kind, UnixMs = at.ToUnixTimeMilliseconds() });
            while (_activity.Count > ActivityKept)
            {
                _activity.RemoveLast();
            }
        }
    }

    /// <summary>The most recent changes, newest first (<paramref name="limit"/> 0: all kept).</summary>
    public IReadOnlyList<Activity> RecentActivity(int limit)
    {
        lock (_activity)
        {
            return [.. _activity.Take(limit > 0 ? limit : ActivityKept).Select(a => a.Clone())];
        }
    }

    private string? RemotePath(Guid node)
    {
        var names = new List<string>();
        for (Guid? at = node; at is { } id && id != rootId;)
        {
            if (state.GetRemote(id) is not { } r)
            {
                return null;
            }

            names.Add(r.Name ?? string.Empty);
            at = r.ParentId;
        }

        names.Reverse();
        return string.Join('/', names);
    }

    private void Notify()
    {
        var status = Status;
        lock (_gate)
        {
            foreach (var w in _watchers)
            {
                w.Writer.TryWrite(status);
            }
        }
    }
}

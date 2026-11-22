using DataSynx.Sync.State;

namespace DataSynx.Sync.Local;

/// <summary>What a watcher saw since it was last drained.</summary>
/// <param name="Paths">Relative paths something happened at (both ends of a rename), deduplicated, in order.</param>
/// <param name="FullScanNeeded">The OS dropped events (its buffer overflowed, or the watch broke): only a full scan is safe.</param>
public sealed record WatchHints(IReadOnlyList<string> Paths, bool FullScanNeeded);

/// <summary>
/// The watcher (sync-and-transfer.md §1.5): FSEvents on macOS and ReadDirectoryChangesW on Windows, through
/// <see cref="FileSystemWatcher"/>. Watchers are hints, scans are truth: it only collects the paths something happened
/// at, and <see cref="MarkDirty"/> records them in the state database for the scanner to confirm. If the OS drops events
/// (the buffer overflowed, the watched folder went away), it asks for a full scan instead. Events arrive on OS threads,
/// so hints are queued here and handed over with <see cref="Drain"/>; the database is only touched by its owner.
/// </summary>
public sealed class LocalWatcher : IDisposable
{
    private readonly string _root;
    private readonly IReadOnlyCollection<string>? _ignored;
    private readonly FileSystemWatcher _watcher;
    private readonly Lock _gate = new();
    private readonly List<string> _paths = [];
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private bool _fullScan;
    private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Starts watching <paramref name="root"/> and everything below it.</summary>
    public LocalWatcher(string root, IReadOnlyCollection<string>? ignored = null)
    {
        _root = Path.GetFullPath(root);
        _ignored = ignored;
        _watcher = new FileSystemWatcher(_root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.Attributes | NotifyFilters.CreationTime,
            InternalBufferSize = 64 * 1024, // the most ReadDirectoryChangesW allows over the network; overflow means a full scan
        };
        _watcher.Created += (_, e) => Hint(e.FullPath);
        _watcher.Changed += (_, e) => Hint(e.FullPath);
        _watcher.Deleted += (_, e) => Hint(e.FullPath);
        _watcher.Renamed += (_, e) =>
        {
            Hint(e.OldFullPath);
            Hint(e.FullPath);
        };
        _watcher.Error += (_, _) => Overflow();
        _watcher.EnableRaisingEvents = true;
    }

    /// <summary>Whether anything is waiting to be drained.</summary>
    public bool HasHints
    {
        get
        {
            lock (_gate)
            {
                return _fullScan || _paths.Count > 0;
            }
        }
    }

    /// <summary>Completes when there's something to drain (or straight away if there already is).</summary>
    public Task WaitAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return (_fullScan || _paths.Count > 0 ? Task.CompletedTask : _signal.Task).WaitAsync(cancellationToken);
        }
    }

    /// <summary>Takes everything seen so far.</summary>
    public WatchHints Drain()
    {
        lock (_gate)
        {
            var hints = new WatchHints([.. _paths], _fullScan);
            _paths.Clear();
            _seen.Clear();
            _fullScan = false;
            if (_signal.Task.IsCompleted)
            {
                _signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return hints;
        }
    }

    /// <summary>
    /// Records hints in the state database (one transaction): each path is marked dirty for the scanner. Returns
    /// whether a full scan is needed instead.
    /// </summary>
    public static bool MarkDirty(SyncStateDb state, WatchHints hints)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(hints);
        using var tx = state.Begin();
        foreach (var path in hints.Paths)
        {
            tx.MarkDirty(path);
        }

        tx.Commit();
        return hints.FullScanNeeded;
    }

    /// <inheritdoc />
    public void Dispose() => _watcher.Dispose();

    /// <summary>The relative path of an OS path under the root (null for the root itself or anything outside it).</summary>
    internal string? Relative(string fullPath)
    {
        // FSEvents reports real paths: /var/folders/… (the temp folder) arrives as /private/var/folders/….
        if (OperatingSystem.IsMacOS() && fullPath.StartsWith("/private/", StringComparison.Ordinal) && !_root.StartsWith("/private/", StringComparison.Ordinal))
        {
            fullPath = fullPath["/private".Length..];
        }

        var relative = Path.GetRelativePath(_root, fullPath);
        if (relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            return null;
        }

        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = LocalNames.Normalize(parts[i]);
            if (LocalNames.IsIgnored(parts[i], _ignored))
            {
                // Something inside an ignored folder, or an ignored file: nothing to sync. (An ignored name's parent
                // still changed, but only by an entry the scanner skips.)
                return null;
            }
        }

        return string.Join('/', parts);
    }

    private void Hint(string fullPath)
    {
        if (Relative(fullPath) is not { } path)
        {
            return;
        }

        lock (_gate)
        {
            if (_seen.Add(path))
            {
                _paths.Add(path);
            }

            _signal.TrySetResult();
        }
    }

    internal void Overflow()
    {
        lock (_gate)
        {
            _fullScan = true;
            _signal.TrySetResult();
        }
    }
}

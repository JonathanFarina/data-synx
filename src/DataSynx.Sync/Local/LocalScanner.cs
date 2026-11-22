using DataSynx.Sync.State;

namespace DataSynx.Sync.Local;

/// <summary>The sync root itself is missing (an unmounted drive, a moved or deleted folder): sync must stop, not delete.</summary>
public sealed class SyncRootMissingException(string message) : Exception(message);

/// <summary>What a scan found.</summary>
/// <param name="Folders">Folders visited.</param>
/// <param name="Added">Entries new to the Local tree.</param>
/// <param name="Changed">Entries whose (size, mtime, file identity) or kind changed (their content hash is cleared).</param>
/// <param name="Removed">Entries gone from disk (with everything below them).</param>
public sealed record ScanResult(int Folders, int Added, int Changed, int Removed);

/// <summary>
/// The scanner: the truth about what's on disk (sync-and-transfer.md §1.5). It walks the sync root, or a subtree a
/// watcher marked dirty, and brings the Local tree in line: new entries are added, entries whose size, modification
/// time, file identity or kind changed lose their content hash (so they're hashed again before any upload), entries
/// that vanished are removed with everything below them, and dirty marks under the scanned subtree are cleared.
/// Unchanged files keep their hash, so rescanning millions of files is cheap. Symbolic links and other special files
/// are recorded as unsupported and never followed; ignored names aren't recorded at all. Each folder is one transaction.
/// </summary>
public sealed class LocalScanner(SyncStateDb state, string root, IReadOnlyCollection<string>? ignored = null)
{
    /// <summary>Scans the whole sync root.</summary>
    public ScanResult ScanAll(CancellationToken cancellationToken = default) => Scan(string.Empty, cancellationToken);

    /// <summary>
    /// Scans <paramref name="relativePath"/> and everything below it. If it no longer exists, it's removed from the Local
    /// tree; if it's a file, just that file is checked.
    /// </summary>
    public ScanResult Scan(string relativePath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        if (!Directory.Exists(root))
        {
            // An unmounted drive or a moved folder is not "everything was deleted".
            throw new SyncRootMissingException($"The sync folder isn't there: {root}");
        }

        var totals = new int[4];
        var osPath = LocalNames.Resolve(root, relativePath);
        var observed = Observe(osPath, relativePath);
        using (var tx = state.Begin())
        {
            if (observed is null)
            {
                // Gone (or ignored): drop it and its subtree.
                if (state.GetLocal(relativePath) is not null)
                {
                    tx.DeleteLocal(relativePath, withDescendants: true);
                    totals[3]++;
                }

                ClearDirtyBelow(tx, relativePath);
                tx.Commit();
                return new ScanResult(0, 0, 0, totals[3]);
            }

            Record(tx, observed, totals);
            tx.ClearDirty(relativePath);
            tx.Commit();
        }

        if (observed.Kind == LocalKind.Folder)
        {
            // Folders are walked by their spelling on disk (which may not be NFC), recorded by their NFC paths.
            var pending = new Stack<(string Path, string OsPath)>();
            pending.Push((relativePath, osPath));
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (folder, folderOsPath) = pending.Pop();
                foreach (var sub in ScanFolder(folder, folderOsPath, totals))
                {
                    pending.Push(sub);
                }
            }
        }

        return new ScanResult(totals[0], totals[1], totals[2], totals[3]);
    }

    /// <summary>
    /// Scans what watchers marked dirty: each dirty path's subtree once (a path under another dirty path is covered by
    /// it), starting from its nearest ancestor the Local tree already knows (so a new folder whose own event was lost
    /// is picked up with its contents).
    /// </summary>
    public ScanResult ScanDirty(CancellationToken cancellationToken = default)
    {
        var targets = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var dirty in state.DirtyPaths())
        {
            targets.Add(KnownAncestor(dirty));
        }

        int folders = 0, added = 0, changed = 0, removed = 0;
        foreach (var target in targets)
        {
            if (Covered(target, targets))
            {
                continue; // scanned with an ancestor's subtree
            }

            cancellationToken.ThrowIfCancellationRequested();
            var result = Scan(target, cancellationToken);
            (folders, added, changed, removed) = (folders + result.Folders, added + result.Added, changed + result.Changed, removed + result.Removed);
        }

        return new ScanResult(folders, added, changed, removed);
    }

    /// <summary>The path itself if its parent is known, else its nearest ancestor whose parent is ("" at the top).</summary>
    private string KnownAncestor(string path)
    {
        var current = path;
        while (current.Length > 0)
        {
            var parent = current.LastIndexOf('/') is var i and >= 0 ? current[..i] : string.Empty;
            if (parent.Length == 0 || state.GetLocal(parent) is { } known && !IsPlaceholder(known))
            {
                return current;
            }

            current = parent;
        }

        return current;
    }

    private static bool Covered(string path, SortedSet<string> targets)
    {
        if (path.Length == 0)
        {
            return false;
        }

        for (var i = path.LastIndexOf('/'); ; i = path.LastIndexOf('/', i - 1))
        {
            if (targets.Contains(i < 0 ? string.Empty : path[..i]))
            {
                return true;
            }

            if (i <= 0)
            {
                return false;
            }
        }
    }

    private static bool IsPlaceholder(LocalEntry entry) => entry.Kind == LocalKind.Unsupported && entry.Dirty && entry.FileId is null;

    /// <summary>Reconciles one folder's direct children; returns the subfolders to visit.</summary>
    private List<(string Path, string OsPath)> ScanFolder(string folder, string folderOsPath, int[] totals)
    {
        totals[0]++;
        var children = new Dictionary<string, LocalEntry>(StringComparer.Ordinal);
        var osPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var info in new DirectoryInfo(folderOsPath).EnumerateFileSystemInfos())
            {
                var path = LocalNames.Child(folder, LocalNames.Normalize(info.Name));
                if (Observe(info.FullName, path) is { } entry) // null for ignored names
                {
                    children[path] = entry;
                    osPaths[path] = info.FullName;
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
            // Vanished while we looked: the next scan of its parent removes it.
        }

        var subfolders = new List<(string Path, string OsPath)>();
        using var tx = state.Begin();
        foreach (var known in state.LocalChildren(folder))
        {
            if (!children.ContainsKey(known.Path))
            {
                tx.DeleteLocal(known.Path, withDescendants: true);
                totals[3]++;
            }
        }

        foreach (var entry in children.Values)
        {
            Record(tx, entry, totals);
            tx.ClearDirty(entry.Path);
            if (entry.Kind == LocalKind.Folder)
            {
                subfolders.Add((entry.Path, osPaths[entry.Path]));
            }
        }

        tx.Commit();
        return subfolders;
    }

    private void Record(SyncStateTransaction tx, LocalEntry observed, int[] totals)
    {
        var known = state.GetLocal(observed.Path);
        if (known is null || IsPlaceholder(known))
        {
            // New (or only a watcher's placeholder so far).
            tx.UpsertLocal(observed);
            totals[1]++;
            return;
        }

        var same = known.Kind == observed.Kind && known.Size == observed.Size && known.ModifiedAt == observed.ModifiedAt
            && (known.FileId ?? []).AsSpan().SequenceEqual(observed.FileId ?? []);
        if (same)
        {
            return; // keeps its content hash and node link
        }

        // Changed: what we knew about its content no longer holds; the node link stays (the planner decides what it means).
        tx.UpsertLocal(observed with { NodeId = known.NodeId, ContentHash = null });
        totals[2]++;
    }

    private void ClearDirtyBelow(SyncStateTransaction tx, string path)
    {
        foreach (var dirty in state.DirtyPaths())
        {
            if (dirty == path || path.Length == 0 || dirty.StartsWith(path + "/", StringComparison.Ordinal))
            {
                tx.ClearDirty(dirty);
            }
        }
    }

    /// <summary>A UTC time as milliseconds since the Unix epoch (how modification times are kept).</summary>
    internal static long UnixMillis(DateTime utc) => (utc.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond;

    /// <summary>What's at a path now, or null if nothing (or something ignored) is there.</summary>
    private LocalEntry? Observe(string osPath, string relativePath)
    {
        if (relativePath.Length > 0 && LocalNames.IsIgnored(relativePath[(relativePath.LastIndexOf('/') + 1)..], ignored))
        {
            return null;
        }

        FileSystemInfo info = new FileInfo(osPath);
        if (!info.Exists)
        {
            info = new DirectoryInfo(osPath);
            if (!info.Exists)
            {
                return null;
            }
        }

        byte[]? id;
        try
        {
            id = FileIdentity.Of(osPath);
        }
        catch (IOException)
        {
            id = null; // e.g. no access: recorded without an identity, so it's not taken for a move
        }

        if (id is null && !info.Exists)
        {
            return null;
        }

        var mtime = UnixMillis(info.LastWriteTimeUtc);
        var kind = info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0
            ? LocalKind.Unsupported
            : info is DirectoryInfo ? LocalKind.Folder : LocalKind.File;
        // Folders carry no size or time: a folder's modification time moves whenever its contents do, which isn't a
        // change of the folder itself.
        return kind == LocalKind.File
            ? new LocalEntry(relativePath, kind, id, ((FileInfo)info).Length, mtime, null, null)
            : new LocalEntry(relativePath, kind, id, null, null, null, null);
    }
}

using DataSynx.Sync.State;
using Microsoft.Extensions.Logging;

namespace DataSynx.Agent.Engine;

/// <summary>A viewer's mount (F-6.5): what the share holds wins on disk, and the user's own edits are kept as copies.</summary>
public sealed partial class SyncEngine
{
    /// <summary>
    /// Undoes local changes before planning, so the plan only ever brings the share's state down:
    /// <list type="bullet">
    /// <item>a new or edited file is copied into <see cref="SyncEngineOptions.CopiesTo"/> (the user's own tree) at the same
    /// relative path, then removed, so the share's version comes back down;</item>
    /// <item>a file or folder moved or renamed is removed at its new place and comes back at its old one;</item>
    /// <item>something deleted simply comes back.</item>
    /// </list>
    /// Entries the watcher hasn't confirmed yet wait for the next round.
    /// </summary>
    private void RevertLocalChanges()
    {
        List<LocalEntry> local;
        Dictionary<Guid, SyncedNode> synced;
        lock (_gate)
        {
            var snapshot = _state.Snapshot(_rootId);
            local = [.. snapshot.Local.Where(e => e.Path.Length > 0)];
            synced = snapshot.Synced.ToDictionary(n => n.NodeId);
        }

        string? SyncedPath(Guid id)
        {
            var parts = new List<string>();
            for (Guid? at = id; at is { } n && n != _rootId; at = synced.TryGetValue(n, out var s) ? s.ParentId : null)
            {
                if (!synced.TryGetValue(n, out var node) || node.Name is null)
                {
                    return null;
                }

                parts.Add(node.Name);
            }

            parts.Reverse();
            return string.Join('/', parts);
        }

        var forgetLocal = new List<string>();
        var forgetSynced = new HashSet<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var e in local.Where(e => !e.Dirty).OrderByDescending(e => e.Path.Count(c => c == '/')))
        {
            var known = e.NodeId is { } id && synced.TryGetValue(id, out var s) ? s : null;
            if (known is not null)
            {
                seen.Add(known.NodeId);
            }

            var samePlace = known is not null && SyncedPath(known.NodeId) == e.Path;
            if (e.Kind == LocalKind.File)
            {
                var sameContent = known is not null && e.Size == known.Size && e.ModifiedAt == known.ModifiedAt;
                if (samePlace && sameContent)
                {
                    continue;
                }

                if (!sameContent)
                {
                    CopyOut(e.Path); // new or edited: the user's work is kept, in their own space
                }

                TryDelete(e.Path, folder: false);
                forgetLocal.Add(e.Path);
                if (known is not null)
                {
                    forgetSynced.Add(known.NodeId);
                }
            }
            else if (e.Kind == LocalKind.Folder && !samePlace)
            {
                // A folder that's new here, or moved: its files were handled above; what's left goes, and comes back from the share.
                TryDelete(e.Path, folder: true);
                forgetLocal.Add(e.Path);
                if (known is not null)
                {
                    forgetSynced.Add(known.NodeId);
                }
            }
        }

        // Deleted here: forgetting the merge base makes it a plain download again.
        foreach (var n in synced.Values.Where(n => n.NodeId != _rootId && !seen.Contains(n.NodeId)))
        {
            forgetSynced.Add(n.NodeId);
        }

        if (forgetLocal.Count == 0 && forgetSynced.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            using var tx = _state.Begin();
            foreach (var path in forgetLocal)
            {
                tx.DeleteLocal(path, withDescendants: true);
            }

            foreach (var id in forgetSynced)
            {
                tx.DeleteSynced(id);
            }

            tx.Commit();
        }
    }

    private void CopyOut(string relativePath)
    {
        if (_options.CopiesTo is not { } copies)
        {
            return;
        }

        var from = Path.Combine(_options.Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var to = Path.Combine(copies, relativePath.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            if (File.Exists(to))
            {
                var stem = Path.Combine(Path.GetDirectoryName(to)!, Path.GetFileNameWithoutExtension(to));
                var ext = Path.GetExtension(to);
                for (var i = 2; File.Exists(to); i++)
                {
                    to = $"{stem} ({i}){ext}";
                }
            }

            File.Copy(from, to);
            Writable(to, true); // the copy is the user's own file
            LogCopiedOut(_log, relativePath, to);
            _options.OnCopiedOut?.Invoke(relativePath, to);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogCopyOutFailed(_log, relativePath, e);
            throw; // keep the edit where it is: nothing is reverted until it's safe
        }
    }

    private void TryDelete(string relativePath, bool folder)
    {
        var full = Path.Combine(_options.Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            if (folder && Directory.Exists(full))
            {
                foreach (var f in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                {
                    Writable(f, true);
                }

                Directory.Delete(full, recursive: true);
            }
            else if (!folder && File.Exists(full))
            {
                Writable(full, true);
                File.Delete(full);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogCopyOutFailed(_log, relativePath, e);
        }
    }

    /// <summary>Keeps a viewer's files read-only on disk, so edits are a deliberate act (the revert keeps them anyway).</summary>
    private void KeepReadOnly()
    {
        List<string> files;
        lock (_gate)
        {
            files = [.. _state.Snapshot(_rootId).Local.Where(e => e.Kind == LocalKind.File && e.NodeId is not null).Select(e => e.Path)];
        }

        foreach (var path in files)
        {
            var full = Path.Combine(_options.Root, path.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                Writable(full, false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // gone or locked: the next round sees it
            }
        }
    }

    /// <summary>Sets or clears write permission (Unix mode bits; the read-only attribute on Windows).</summary>
    internal static void Writable(string path, bool writable)
    {
        if (OperatingSystem.IsWindows())
        {
            var a = File.GetAttributes(path);
            File.SetAttributes(path, writable ? a & ~FileAttributes.ReadOnly : a | FileAttributes.ReadOnly);
            return;
        }

        const UnixFileMode write = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        var mode = File.GetUnixFileMode(path);
        var wanted = writable ? mode | UnixFileMode.UserWrite : mode & ~write;
        if (wanted != mode)
        {
            File.SetUnixFileMode(path, wanted);
        }
    }

    [LoggerMessage(EventId = 5010, Level = LogLevel.Warning, Message = "Viewer mount: {Count} server operations held back (a viewer can't change the share)")]
    private static partial void LogReadOnlyRemoteOps(ILogger logger, int count);

    [LoggerMessage(EventId = 5011, Level = LogLevel.Information, Message = "Viewer mount: kept a local edit of {Path} as {Copy}")]
    private static partial void LogCopiedOut(ILogger logger, string path, string copy);

    [LoggerMessage(EventId = 5012, Level = LogLevel.Warning, Message = "Viewer mount: couldn't set aside {Path}")]
    private static partial void LogCopyOutFailed(ILogger logger, string path, Exception exception);
}

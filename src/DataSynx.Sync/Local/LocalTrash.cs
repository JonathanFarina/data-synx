using System.Globalization;
using System.Text.Json;

namespace DataSynx.Sync.Local;

/// <summary>Something sync moved to the local trash.</summary>
/// <param name="Id">Its entry in the trash.</param>
/// <param name="OriginalPath">Where it was (relative to the sync root).</param>
/// <param name="TrashedAt">When.</param>
/// <param name="IsFolder">Whether it's a folder (with everything that was in it).</param>
public sealed record TrashedItem(string Id, string OriginalPath, DateTimeOffset TrashedAt, bool IsFolder);

/// <summary>
/// The local trash (sync-and-transfer.md §1.7): files and folders sync removes from disk (because they were deleted or
/// replaced elsewhere) are moved here, never deleted outright, and kept for 7 days. It lives in <c>.dsx-trash</c> at the
/// top of the sync root, so moving in is a rename on the same volume, and the scanner never syncs it (names starting
/// <c>.dsx-</c> are ignored).
/// </summary>
public sealed class LocalTrash(string root, TimeProvider? time = null)
{
    /// <summary>The trash folder's name at the top of the sync root.</summary>
    public const string FolderName = ".dsx-trash";

    /// <summary>How long things are kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private string Folder => Path.Combine(root, FolderName);

    /// <summary>Moves what's at <paramref name="relativePath"/> (at <paramref name="osPath"/>) into the trash.</summary>
    public TrashedItem Trash(string osPath, string relativePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(osPath);
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        var now = _time.GetUtcNow();
        var id = now.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..12];
        var slot = Path.Combine(Folder, id);
        Directory.CreateDirectory(slot);
        var isFolder = Directory.Exists(osPath) && !File.Exists(osPath);
        var name = Path.GetFileName(osPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var item = new TrashedItem(id, relativePath, now, isFolder);
        File.WriteAllBytes(Path.Combine(slot, ".dsx-item.json"), JsonSerializer.SerializeToUtf8Bytes(item, Json));
        try
        {
            if (isFolder)
            {
                Directory.Move(osPath, Path.Combine(slot, name));
            }
            else
            {
                File.Move(osPath, Path.Combine(slot, name));
            }
        }
        catch
        {
            Directory.Delete(slot, recursive: true);
            throw;
        }

        return item;
    }

    /// <summary>What's in the trash, newest first.</summary>
    public IReadOnlyList<TrashedItem> List()
    {
        if (!Directory.Exists(Folder))
        {
            return [];
        }

        var items = new List<TrashedItem>();
        foreach (var slot in Directory.EnumerateDirectories(Folder))
        {
            try
            {
                if (JsonSerializer.Deserialize<TrashedItem>(File.ReadAllBytes(Path.Combine(slot, ".dsx-item.json")), Json) is { } item)
                {
                    items.Add(item);
                }
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
                // half-written by a crash: purged when it's old enough
            }
        }

        return [.. items.OrderByDescending(i => i.TrashedAt).ThenBy(i => i.Id, StringComparer.Ordinal)];
    }

    /// <summary>Puts an item back where it was; returns false if something is there now (or the item is gone).</summary>
    public bool Restore(string id)
    {
        var item = List().FirstOrDefault(i => i.Id == id);
        if (item is null)
        {
            return false;
        }

        var slot = Path.Combine(Folder, id);
        var content = Directory.EnumerateFileSystemEntries(slot).FirstOrDefault(e => Path.GetFileName(e) != ".dsx-item.json");
        var target = LocalNames.ToOsPath(root, item.OriginalPath);
        if (content is null || File.Exists(target) || Directory.Exists(target) || !Directory.Exists(Path.GetDirectoryName(target)))
        {
            return false;
        }

        if (item.IsFolder)
        {
            Directory.Move(content, target);
        }
        else
        {
            File.Move(content, target);
        }

        ForceDelete(slot);
        return true;
    }

    /// <summary>Deletes a folder even if something in it is read-only (Windows refuses otherwise).</summary>
    private static void ForceDelete(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(folder, recursive: true);
    }

    /// <summary>Deletes what's been in the trash longer than <see cref="Retention"/>. Returns how many items went.</summary>
    public int Purge()
    {
        if (!Directory.Exists(Folder))
        {
            return 0;
        }

        var cutoff = _time.GetUtcNow() - Retention;
        var purged = 0;
        foreach (var slot in Directory.EnumerateDirectories(Folder))
        {
            // The slot's name starts with when it was trashed (the record inside may be missing after a crash).
            var stamp = Path.GetFileName(slot).Split('-')[0];
            if (DateTimeOffset.TryParseExact(stamp, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at < cutoff)
            {
                ForceDelete(slot);
                purged++;
            }
        }

        return purged;
    }
}

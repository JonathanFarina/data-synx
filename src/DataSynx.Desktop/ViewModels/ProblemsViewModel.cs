using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;

namespace DataSynx.Desktop.ViewModels;

/// <summary>
/// Problems, version history and trash (F-8.5): conflicts and "can't sync" items with what to do about them, a mass
/// delete waiting for a decision, a file's versions with restore (in place or as a copy), and what was deleted (from the
/// account: restore or delete for good; from this computer because it was deleted elsewhere: restore).
/// </summary>
public sealed partial class ProblemsViewModel : ViewModelBase
{
    private readonly AgentService.AgentServiceClient _agent;
    private readonly IFilePicker _files;

    /// <summary>The page, through <paramref name="agent"/>.</summary>
    /// <param name="agent">The background agent's local API.</param>
    /// <param name="files">Picks a file in the sync folder (for its history).</param>
    public ProblemsViewModel(AgentService.AgentServiceClient agent, IFilePicker files)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(files);
        _agent = agent;
        _files = files;
    }


    /// <summary>The clock ("2 hours ago").</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Opens a folder in the file manager.</summary>
    public Action<string> OpenPath { get; init; } = StatusViewModel.PlatformOpen;

    /// <summary>Opens the folder holding <paramref name="relative"/> (a path in the sync folder).</summary>
    internal void ShowInFolder(string relative)
    {
        if (SyncRoot.Length == 0)
        {
            return;
        }

        var full = System.IO.Path.Combine(SyncRoot, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
        OpenPath(System.IO.Path.GetDirectoryName(full) ?? SyncRoot);
    }

    /// <summary>The sync folder (to turn picked files into paths inside it).</summary>
    [ObservableProperty]
    public partial string SyncRoot { get; set; } = string.Empty;

    /// <summary>Conflicts, newest first.</summary>
    public ObservableCollection<ConflictItem> Conflicts { get; } = [];

    /// <summary>What can't sync here, and why.</summary>
    public ObservableCollection<UnsyncableItem> Unsyncable { get; } = [];

    /// <summary>A mass delete is waiting for the user: how many files.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MassDeleteWaiting))]
    public partial string MassDelete { get; set; } = string.Empty;

    /// <summary>Whether a mass delete is waiting.</summary>
    public bool MassDeleteWaiting => MassDelete.Length > 0;

    /// <summary>The file whose history is shown (relative to the sync folder).</summary>
    [ObservableProperty]
    public partial string HistoryPath { get; set; } = string.Empty;

    /// <summary>Its versions, newest first.</summary>
    public ObservableCollection<VersionItem> Versions { get; } = [];

    /// <summary>Deleted from the account, still restorable.</summary>
    public ObservableCollection<ServerTrashEntry> ServerTrash { get; } = [];

    /// <summary>Removed from this computer because they were deleted elsewhere (kept 7 days).</summary>
    public ObservableCollection<LocalTrashEntry> LocalTrash { get; } = [];

    /// <summary>The outcome of the last action, in words.</summary>
    [ObservableProperty]
    public partial string Done { get; set; } = string.Empty;

    /// <summary>Loads conflicts, "can't sync" items, the mass-delete question and both trashes.</summary>
    [RelayCommand]
    public async Task LoadAsync()
    {
        await RunAsync(async () =>
        {
            var status = await _agent.GetStatusAsync(new GetStatusRequest());
            SyncRoot = status.SyncRoot;
            MassDelete = status.State == SyncState.WaitingForConfirmation && status.MassDelete is { } m
                ? $"{m.Files:N0} of your {m.Total:N0} files were deleted here at once. Delete them from your account (and every device) too?"
                : string.Empty;
            if (MassDeleteWaiting)
            {
                ProblemsTab = 2; // it's what needs the user most
            }
            var now = Time.GetUtcNow();
            Conflicts.Clear();
            foreach (var c in (await _agent.ListConflictsAsync(new ListConflictsRequest())).Conflicts)
            {
                Conflicts.Add(new ConflictItem(c, now, this));
            }

            Unsyncable.Clear();
            foreach (var u in (await _agent.ListUnsyncableAsync(new ListUnsyncableRequest())).Items)
            {
                Unsyncable.Add(new UnsyncableItem(u, this));
            }

            await LoadTrashAsync(now);
        });
    }

    private async Task LoadTrashAsync(DateTimeOffset now)
    {
        ServerTrash.Clear();
        foreach (var t in (await _agent.ListServerTrashAsync(new ListServerTrashRequest())).Items.OrderByDescending(t => t.DeletedUnixSeconds))
        {
            ServerTrash.Add(new ServerTrashEntry(t, now, this));
        }

        LocalTrash.Clear();
        foreach (var t in (await _agent.ListLocalTrashAsync(new ListLocalTrashRequest())).Items)
        {
            LocalTrash.Add(new LocalTrashEntry(t, now, this));
        }
    }

    /// <summary>Carries the mass delete to the account.</summary>
    [RelayCommand]
    private Task DeleteEverywhereAsync() => DecideMassDeleteAsync(true);

    /// <summary>Keeps the files (they come back here).</summary>
    [RelayCommand]
    private Task KeepFilesAsync() => DecideMassDeleteAsync(false);

    private async Task DecideMassDeleteAsync(bool proceed)
    {
        if (await RunAsync(async () => await _agent.ConfirmMassDeleteAsync(new ConfirmMassDeleteRequest { Proceed = proceed })))
        {
            MassDelete = string.Empty;
            Done = proceed ? "Deleting them from your account." : "Keeping them: they'll come back on this computer.";
        }
    }

    /// <summary>Picks a file in the sync folder and shows its history.</summary>
    [RelayCommand]
    private async Task ChooseFileAsync()
    {
        if (await _files.PickFileAsync(SyncRoot.Length > 0 ? SyncRoot : null) is not { } picked)
        {
            return;
        }

        var relative = Path.GetRelativePath(SyncRoot, picked);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            Error = "Choose a file inside your DataSynx folder.";
            return;
        }

        HistoryPath = relative.Replace(Path.DirectorySeparatorChar, '/');
        Done = string.Empty;
        await LoadVersionsAsync();
    }

    /// <summary>Problems' tab shown (0 conflicts, 1 can't sync, 2 waiting for you).</summary>
    [ObservableProperty]
    public partial int ProblemsTab { get; set; }

    /// <summary>History &amp; trash's tab shown (0 version history, 1 deleted files, 2 removed from this computer).</summary>
    [ObservableProperty]
    public partial int HistoryTab { get; set; }

    /// <summary>Shows the history of <paramref name="path"/> (relative to the sync folder, or full), e.g. from Finder.</summary>
    public async Task ShowHistoryOfAsync(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        HistoryTab = 0;
        var relative = Path.IsPathRooted(path) ? Path.GetRelativePath(SyncRoot, path) : path;
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            Error = "That file isn't in your DataSynx folder.";
            return;
        }

        HistoryPath = relative.Replace(Path.DirectorySeparatorChar, '/');
        await ShowHistoryAsync();
    }

    /// <summary>Shows <see cref="HistoryPath"/>'s versions.</summary>
    [RelayCommand]
    public async Task ShowHistoryAsync()
    {
        Done = string.Empty;
        await LoadVersionsAsync();
    }

    private async Task LoadVersionsAsync()
    {
        Versions.Clear();
        var path = HistoryPath.Trim().Trim('/');
        if (path.Length == 0)
        {
            Error = "Choose a file to see its history.";
            return;
        }

        await RunAsync(async () =>
        {
            var now = Time.GetUtcNow();
            foreach (var v in (await _agent.ListVersionsAsync(new ListVersionsRequest { Path = path })).Versions)
            {
                Versions.Add(new VersionItem(v, now, this));
            }
        });
    }

    internal async Task RestoreVersionAsync(VersionItem version, bool asCopy)
    {
        var path = HistoryPath.Trim().Trim('/');
        if (await RunAsync(async () =>
        {
            var restored = await _agent.RestoreVersionAsync(new RestoreVersionRequest { Path = path, VersionId = version.VersionId, AsCopy = asCopy });
            Done = restored.Path == path ? $"Restored {path} to the version from {version.When}." : $"Restored as {restored.Path}.";
        }))
        {
            await LoadVersionsAsync(); // the restore is the new current version (or the copy a new file)
        }
    }

    internal async Task RestoreServerTrashAsync(ServerTrashEntry entry)
    {
        var request = new RestoreFromServerTrashRequest();
        request.NodeIds.Add(entry.NodeId);
        if (await RunAsync(async () => await _agent.RestoreFromServerTrashAsync(request)))
        {
            Done = $"Restored {entry.Path}.";
            ServerTrash.Remove(entry);
        }
    }

    internal async Task PurgeServerTrashAsync(ServerTrashEntry entry)
    {
        var request = new PurgeFromServerTrashRequest();
        request.NodeIds.Add(entry.NodeId);
        if (await RunAsync(async () => await _agent.PurgeFromServerTrashAsync(request)))
        {
            Done = $"Deleted {entry.Path} for good.";
            ServerTrash.Remove(entry);
        }
    }

    internal async Task RestoreLocalTrashAsync(LocalTrashEntry entry)
    {
        await RunAsync(async () =>
        {
            var restored = (await _agent.RestoreLocalTrashAsync(new RestoreLocalTrashRequest { Id = entry.Id })).Restored;
            Done = restored ? $"Put {entry.Path} back. It syncs again from this computer." : $"{entry.Path} couldn't be put back: something is in its place now.";
            if (restored)
            {
                LocalTrash.Remove(entry);
            }
        });
    }

    internal async Task DismissAsync(ConflictItem conflict)
    {
        if (await RunAsync(async () => await _agent.DismissConflictAsync(new DismissConflictRequest { Id = conflict.Id, Forget = true })))
        {
            Conflicts.Remove(conflict);
        }
    }

}

/// <summary>Picks a file (the OS dialog in the app; a fixed answer in tests).</summary>
public interface IFilePicker
{
    /// <summary>The file chosen, or null if cancelled.</summary>
    Task<string?> PickFileAsync(string? start);
}

/// <summary>A conflict, explained.</summary>
public sealed partial class ConflictItem
{
    private readonly ProblemsViewModel _owner;

    internal ConflictItem(Conflict c, DateTimeOffset now, ProblemsViewModel owner)
    {
        _owner = owner;
        Id = c.Id;
        Path = c.Path;
        CopyPath = c.CopyPath;
        Explanation = c.Kind == ConflictKind.Name
            ? $"Something else took this name, so yours was renamed to {c.CopyPath}."
            : $"It was changed here and on another device at the same time. Both are kept: yours is {c.CopyPath}.";
        When = ActivityItem.Ago(now - DateTimeOffset.FromUnixTimeMilliseconds(c.DetectedUnixMs));
    }

    /// <summary>Its ID.</summary>
    public long Id { get; }

    /// <summary>Where it was.</summary>
    public string Path { get; }

    /// <summary>Where this computer's version is now.</summary>
    public string CopyPath { get; }

    /// <summary>What happened.</summary>
    public string Explanation { get; }

    /// <summary>When.</summary>
    public string When { get; }

    /// <summary>Removes it from the list (the files stay).</summary>
    [RelayCommand]
    private Task DismissAsync() => _owner.DismissAsync(this);

    /// <summary>Opens the folder this device's version is in.</summary>
    [RelayCommand]
    private void ShowInFolder() => _owner.ShowInFolder(CopyPath);
}

/// <summary>Something that can't sync here, explained.</summary>
/// <param name="item">The agent's item.</param>
/// <param name="owner">The page (to open its folder).</param>
public sealed partial class UnsyncableItem(Unsyncable item, ProblemsViewModel owner)
{
    /// <summary>Opens the folder it's in.</summary>
    [RelayCommand]
    private void ShowInFolder() => owner.ShowInFolder(Path);

    /// <summary>Its path.</summary>
    public string Path { get; } = (item ?? throw new ArgumentNullException(nameof(item))).Path;

    /// <summary>Why, and what to do.</summary>
    public string Explanation { get; } = item.Reason switch
    {
        UnsyncableReason.Name => "Its name can't be used on this computer (a character or a name the system doesn't allow, or two names that differ only in case). Rename it on the device that has it.",
        UnsyncableReason.SpecialFile => "It's a shortcut (symbolic link) or another special file, which DataSynx doesn't sync.",
        UnsyncableReason.Pending => "It's still being written, or can't be read yet. It syncs once it's finished and readable.",
        _ => "It can't sync on this computer.",
    };
}

/// <summary>One version of a file.</summary>
public sealed partial class VersionItem
{
    private readonly ProblemsViewModel _owner;

    internal VersionItem(FileVersion v, DateTimeOffset now, ProblemsViewModel owner)
    {
        _owner = owner;
        VersionId = v.VersionId;
        Current = v.Current;
        When = ActivityItem.Ago(now - DateTimeOffset.FromUnixTimeSeconds(v.CreatedUnixSeconds));
        Summary = string.Join(" · ", new[] { When, StatusViewModel.Size(v.Size), v.ByMe ? "by you" : "by someone you share with", v.Current ? "current" : string.Empty }.Where(p => p.Length > 0));
    }

    /// <summary>Its ID.</summary>
    public ByteString VersionId { get; }

    /// <summary>The file's current version.</summary>
    public bool Current { get; }

    /// <summary>An older one (can be restored).</summary>
    public bool Older => !Current;

    /// <summary>"3 days ago".</summary>
    public string When { get; }

    /// <summary>"3 days ago · 12 KB · by you".</summary>
    public string Summary { get; }

    /// <summary>Makes this the file's content again.</summary>
    [RelayCommand]
    private Task RestoreAsync() => _owner.RestoreVersionAsync(this, asCopy: false);

    /// <summary>Puts this version beside the file.</summary>
    [RelayCommand]
    private Task RestoreCopyAsync() => _owner.RestoreVersionAsync(this, asCopy: true);
}

/// <summary>Something deleted from the account.</summary>
public sealed partial class ServerTrashEntry : ObservableObject
{
    private readonly ProblemsViewModel _owner;

    internal ServerTrashEntry(ServerTrashItem t, DateTimeOffset now, ProblemsViewModel owner)
    {
        _owner = owner;
        NodeId = t.NodeId;
        Path = t.Path;
        Summary = string.Join(" · ", new[] { t.Folder ? "Folder" : StatusViewModel.Size(t.Size), "deleted " + ActivityItem.Ago(now - DateTimeOffset.FromUnixTimeSeconds(t.DeletedUnixSeconds)) });
    }

    /// <summary>Its node.</summary>
    public ByteString NodeId { get; }

    /// <summary>Where it was.</summary>
    public string Path { get; }

    /// <summary>"12 KB · deleted 2 days ago".</summary>
    public string Summary { get; }

    /// <summary>Deleting for good was asked once.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PurgeLabel))]
    public partial bool ConfirmingPurge { get; set; }

    /// <summary>"Delete for good…", then a confirmation.</summary>
    public string PurgeLabel => ConfirmingPurge ? "Delete for good: it can't be undone" : "Delete for good…";

    /// <summary>Restores it where it was.</summary>
    [RelayCommand]
    private Task RestoreAsync() => _owner.RestoreServerTrashAsync(this);

    /// <summary>Deletes it for good, on the second press.</summary>
    [RelayCommand]
    private async Task PurgeAsync()
    {
        if (!ConfirmingPurge)
        {
            ConfirmingPurge = true;
            return;
        }

        ConfirmingPurge = false;
        await _owner.PurgeServerTrashAsync(this);
    }
}

/// <summary>Something removed from this computer because it was deleted on another device.</summary>
public sealed partial class LocalTrashEntry
{
    private readonly ProblemsViewModel _owner;

    internal LocalTrashEntry(TrashedItem t, DateTimeOffset now, ProblemsViewModel owner)
    {
        _owner = owner;
        Id = t.Id;
        Path = t.OriginalPath;
        Summary = (t.IsFolder ? "Folder · " : string.Empty) + "removed " + ActivityItem.Ago(now - DateTimeOffset.FromUnixTimeMilliseconds(t.TrashedUnixMs));
    }

    /// <summary>Its ID in the local trash.</summary>
    public string Id { get; }

    /// <summary>Where it was.</summary>
    public string Path { get; }

    /// <summary>"removed 2 hours ago".</summary>
    public string Summary { get; }

    /// <summary>Puts it back (it syncs again, so it comes back everywhere).</summary>
    [RelayCommand]
    private Task RestoreAsync() => _owner.RestoreLocalTrashAsync(this);
}

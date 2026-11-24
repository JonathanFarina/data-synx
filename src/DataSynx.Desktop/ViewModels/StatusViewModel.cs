using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DataSynx.Protocol.Agent.V1;
using Grpc.Core;

namespace DataSynx.Desktop.ViewModels;

/// <summary>
/// The status the app shows (in its window and, F-8.3, the tray): the agent's state followed live over
/// <c>WatchStatus</c>, with pause and resume, and sign-out.
/// </summary>
public sealed partial class StatusViewModel : ViewModelBase
{
    private readonly AgentService.AgentServiceClient _agent;

    /// <summary>The status of <paramref name="agent"/>.</summary>
    public StatusViewModel(AgentService.AgentServiceClient agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        _agent = agent;
    }

    /// <summary>Raised when the agent reports it's signed out (signed out here, or the session ended elsewhere).</summary>
    public event EventHandler? SignedOut;

    /// <summary>The last status.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Headline), nameof(Detail), nameof(IsPaused), nameof(Kind), nameof(Transfers))]
    public partial AgentStatus Status { get; set; } = new();

    /// <summary>Notices from the agent (shares, problems).</summary>
    public ObservableCollection<string> Notices { get; } = [];

    /// <summary>What synced lately, newest first (F-8.3).</summary>
    public ObservableCollection<ActivityItem> Activity { get; } = [];

    /// <summary>The clock (for "2 minutes ago").</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>How many recent changes the app shows.</summary>
    public const int ActivityShown = 10;

    /// <summary>Transfers in progress: speed each way and the time left, or empty when nothing moves.</summary>
    public string Transfers
    {
        get
        {
            if (Status.State != SyncState.Syncing || (Status.UploadBytesPerSecond == 0 && Status.DownloadBytesPerSecond == 0))
            {
                return string.Empty;
            }

            var parts = new List<string>();
            if (Status.UploadBytesPerSecond > 0)
            {
                parts.Add($"↑ {Size(Status.UploadBytesPerSecond)}/s");
            }

            if (Status.DownloadBytesPerSecond > 0)
            {
                parts.Add($"↓ {Size(Status.DownloadBytesPerSecond)}/s");
            }

            var rate = Status.UploadBytesPerSecond + Status.DownloadBytesPerSecond;
            if (Status.BytesPending > 0 && rate > 0)
            {
                parts.Add(TimeLeft(TimeSpan.FromSeconds(Math.Ceiling((double)Status.BytesPending / rate))));
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>A size in words: "1.5 MB".</summary>
    public static string Size(ulong bytes) => bytes switch
    {
        < 1000 => $"{bytes} B",
        < 1000 * 1000 => $"{bytes / 1000.0:0.#} KB",
        < 1000UL * 1000 * 1000 => $"{bytes / 1e6:0.#} MB",
        _ => $"{bytes / 1e9:0.##} GB",
    };

    /// <summary>"About 3 minutes left".</summary>
    public static string TimeLeft(TimeSpan left) => left.TotalSeconds switch
    {
        < 60 => "less than a minute left",
        < 90 => "about a minute left",
        < 3600 => $"about {Math.Round(left.TotalMinutes)} minutes left",
        < 5400 => "about an hour left",
        _ => $"about {Math.Round(left.TotalHours)} hours left",
    };

    /// <summary>Asks the agent for its recent activity.</summary>
    public async Task RefreshActivityAsync(CancellationToken cancellationToken)
    {
        try
        {
            var recent = await _agent.ListActivityAsync(new ListActivityRequest { Limit = ActivityShown }, cancellationToken: cancellationToken).ConfigureAwait(true);
            var now = Time.GetUtcNow();
            Activity.Clear();
            foreach (var a in recent.Activity)
            {
                Activity.Add(new ActivityItem(a, Status.SyncRoot, now));
            }
        }
        catch (RpcException e) when (e.StatusCode is StatusCode.FailedPrecondition or StatusCode.Unavailable or StatusCode.Cancelled)
        {
            // not syncing (yet), or stopping: nothing to list
        }
    }

    /// <summary>Whether syncing is paused.</summary>
    public bool IsPaused => Status.State == SyncState.Paused;

    /// <summary>The state as a word the styles key on: ok, busy, paused, attention, offline.</summary>
    public string Kind => Status.State switch
    {
        SyncState.UpToDate => "ok",
        SyncState.Syncing => "busy",
        SyncState.Paused => "paused",
        SyncState.Offline => "offline",
        _ => "attention",
    };

    /// <summary>One line: what's happening.</summary>
    public string Headline => Status.State switch
    {
        SyncState.UpToDate => "Up to date",
        SyncState.Syncing => Status.FilesPending switch
        {
            0 => "Syncing…",
            1 => "Syncing 1 file…",
            var n => $"Syncing {n:N0} files…",
        },
        SyncState.Paused => Status.PausedReason.Length > 0 ? Status.PausedReason : "Paused",
        SyncState.Offline => "Offline — will sync when the connection is back",
        SyncState.Error => "Can't sync",
        SyncState.WaitingForConfirmation => "Waiting for you: many files would be deleted",
        SyncState.SignedOut => "Signed out",
        _ => "Starting…",
    };

    /// <summary>A second line: the account and folder, or what's wrong.</summary>
    public string Detail
    {
        get
        {
            if (Status.State == SyncState.Error && Status.Error.Length > 0)
            {
                return Status.Error;
            }

            var parts = new List<string>();
            if (Status.AccountEmail.Length > 0)
            {
                parts.Add(Status.AccountEmail);
            }

            if (Status.SyncRoot.Length > 0)
            {
                parts.Add(Status.SyncRoot);
            }

            if (Status.Conflicts > 0)
            {
                parts.Add(Status.Conflicts == 1 ? "1 conflict" : $"{Status.Conflicts} conflicts");
            }

            if (Status.Unsyncable > 0)
            {
                parts.Add(Status.Unsyncable == 1 ? "1 item can't sync" : $"{Status.Unsyncable} items can't sync");
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>Follows the agent's status until cancelled; reconnects if the agent restarts.</summary>
    public async Task WatchAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var call = _agent.WatchStatus(new WatchStatusRequest(), cancellationToken: cancellationToken);
                while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(true))
                {
                    var status = call.ResponseStream.Current;
                    if (status.State == SyncState.SignedOut)
                    {
                        // Signed out, or signed in with the session not started yet (the agent just started).
                        if (!(await _agent.GetSetupAsync(new GetSetupRequest(), cancellationToken: cancellationToken)).SignedIn)
                        {
                            Apply(status);
                            SignedOut?.Invoke(this, EventArgs.Empty);
                            return;
                        }

                        status = new AgentStatus { State = SyncState.Unspecified };
                    }

                    var was = (Status.State, Status.FilesPending);
                    Apply(status);
                    if ((status.State, status.FilesPending) != was || Activity.Count == 0)
                    {
                        await RefreshActivityAsync(cancellationToken).ConfigureAwait(true);
                    }
                }
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled || cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (RpcException e)
            {
                Error = Describe(e);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Shows <paramref name="status"/>.</summary>
    public void Apply(AgentStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        Error = string.Empty;
        Status = status;
        Notices.Clear();
        foreach (var n in status.Notices)
        {
            Notices.Add(n);
        }
    }

    /// <summary>Pauses or resumes.</summary>
    [RelayCommand]
    private async Task TogglePauseAsync()
    {
        if (IsPaused)
        {
            await RunAsync(async () => await _agent.ResumeAsync(new ResumeRequest()));
        }
        else
        {
            await RunAsync(async () => await _agent.PauseAsync(new PauseRequest()));
        }
    }

    /// <summary>Opens a folder in the file manager (the app's: Finder, the desktop's file manager; tests: recorded).</summary>
    public Action<string> OpenPath { get; init; } = PlatformOpen;

    /// <summary>Opens problems, history and trash (set by the window).</summary>
    public Func<Task>? ShowProblems { get; set; }

    /// <summary>Opens problems, history and trash.</summary>
    [RelayCommand]
    private Task OpenProblemsAsync() => ShowProblems?.Invoke() ?? Task.CompletedTask;

    /// <summary>Opens sharing (set by the window).</summary>
    public Func<Task>? ShowSharing { get; set; }

    /// <summary>Opens sharing.</summary>
    [RelayCommand]
    private Task OpenSharingAsync() => ShowSharing?.Invoke() ?? Task.CompletedTask;

    /// <summary>Opens security (set by the window).</summary>
    public Func<Task>? ShowSecurity { get; set; }

    /// <summary>Opens security.</summary>
    [RelayCommand]
    private Task OpenSecurityAsync() => ShowSecurity?.Invoke() ?? Task.CompletedTask;

    /// <summary>Opens preferences (set by the window).</summary>
    public Func<Task>? ShowPreferences { get; set; }

    /// <summary>Opens preferences.</summary>
    [RelayCommand]
    private Task OpenPreferencesAsync() => ShowPreferences?.Invoke() ?? Task.CompletedTask;

    /// <summary>Opens the sync folder.</summary>
    [RelayCommand]
    private void OpenFolder()
    {
        if (Status.SyncRoot.Length > 0)
        {
            OpenPath(Status.SyncRoot);
        }
    }

    /// <summary>Opens a path with the OS: <c>open</c> on macOS, <c>xdg-open</c> elsewhere.</summary>
    public static void PlatformOpen(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var start = new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false };
        start.ArgumentList.Add(path);
        try
        {
            using var _ = System.Diagnostics.Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // no file manager to open it with
        }
    }

    /// <summary>Signs this device out (the files stay in the folder).</summary>
    [RelayCommand]
    private async Task SignOutAsync()
    {
        if (await RunAsync(async () => await _agent.SignOutAsync(new SignOutRequest())))
        {
            Status = new AgentStatus { State = SyncState.SignedOut };
            SignedOut?.Invoke(this, EventArgs.Empty);
        }
    }
}

/// <summary>One change in the activity list.</summary>
public sealed class ActivityItem
{
    /// <summary>The change, shown relative to <paramref name="syncRoot"/> and to <paramref name="now"/>.</summary>
    public ActivityItem(Activity activity, string syncRoot, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(activity);
        FullPath = activity.Path;
        Name = Path.GetFileName(activity.Path);
        var folder = Path.GetDirectoryName(activity.Path) ?? string.Empty;
        Folder = syncRoot.Length > 0 && (folder + Path.DirectorySeparatorChar).StartsWith(syncRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? Path.GetRelativePath(syncRoot, folder) is "." ? string.Empty : Path.GetRelativePath(syncRoot, folder)
            : folder;
        Kind = activity.Kind;
        Verb = activity.Kind switch
        {
            ActivityKind.Uploaded => "Uploaded",
            ActivityKind.Downloaded => "Downloaded",
            ActivityKind.Deleted => "Deleted",
            ActivityKind.Removed => "Removed (deleted on another device)",
            ActivityKind.Moved => "Moved",
            _ => "Changed",
        };
        When = Ago(now - DateTimeOffset.FromUnixTimeMilliseconds(activity.UnixMs));
    }

    /// <summary>The full path on this device.</summary>
    public string FullPath { get; }

    /// <summary>The file's name.</summary>
    public string Name { get; }

    /// <summary>Its folder inside the sync folder ("" at the top).</summary>
    public string Folder { get; }

    /// <summary>What happened.</summary>
    public ActivityKind Kind { get; }

    /// <summary>What happened, in words.</summary>
    public string Verb { get; }

    /// <summary>"just now", "5 minutes ago".</summary>
    public string When { get; }

    /// <summary>"Uploaded · Docs · 5 minutes ago".</summary>
    public string Summary => string.Join(" · ", new[] { Verb, Folder, When }.Where(p => p.Length > 0));

    /// <summary>How long ago, in words.</summary>
    public static string Ago(TimeSpan ago) => ago.TotalSeconds switch
    {
        < 60 => "just now",
        < 120 => "a minute ago",
        < 3600 => $"{(int)ago.TotalMinutes} minutes ago",
        < 7200 => "an hour ago",
        < 86400 => $"{(int)ago.TotalHours} hours ago",
        < 172800 => "yesterday",
        _ => $"{(int)ago.TotalDays} days ago",
    };
}

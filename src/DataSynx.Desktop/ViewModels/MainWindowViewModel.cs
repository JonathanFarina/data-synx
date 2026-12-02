using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DataSynx.Protocol.Agent.V1;

namespace DataSynx.Desktop.ViewModels;

/// <summary>
/// The app's window: connecting to the background agent, then onboarding until syncing has started, then the sections
/// (<see cref="ShellViewModel"/>, F-8.20). Settings open in a window of their own. Signing out (anywhere) goes back to
/// onboarding.
/// </summary>
public sealed partial class MainWindowViewModel : ViewModelBase, IDisposable
{
    private readonly AgentService.AgentServiceClient _agent;
    private readonly IFolderPicker _picker;
    private readonly Func<CancellationToken, Task<bool>> _ensureAgent;
    private readonly Func<int, int, IReadOnlyList<int>>? _positions;
    private CancellationTokenSource? _watch;

    /// <summary>The window for <paramref name="agent"/>.</summary>
    /// <param name="agent">The background agent's local API.</param>
    /// <param name="picker">The folder dialog.</param>
    /// <param name="ensureAgent">Starts the agent if needed; whether it answers.</param>
    /// <param name="positions">Which recovery-key words onboarding checks (tests). Null: at random.</param>
    public MainWindowViewModel(AgentService.AgentServiceClient agent, IFolderPicker picker, Func<CancellationToken, Task<bool>> ensureAgent, Func<int, int, IReadOnlyList<int>>? positions = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(picker);
        ArgumentNullException.ThrowIfNull(ensureAgent);
        _agent = agent;
        _picker = picker;
        _ensureAgent = ensureAgent;
        _positions = positions;
    }

    /// <summary>The clock the pages use ("5 minutes ago").</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Opens a folder in the file manager.</summary>
    public Action<string> OpenPath { get; init; } = StatusViewModel.PlatformOpen;

    /// <summary>What the window shows: null while connecting, then an <see cref="OnboardingViewModel"/> or the <see cref="ShellViewModel"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Connecting))]
    public partial ViewModelBase? Page { get; set; }

    /// <summary>Still reaching the agent.</summary>
    public bool Connecting => Page is null;

    /// <summary>The last status watch (tests wait on it).</summary>
    public Task Watching { get; private set; } = Task.CompletedTask;

    /// <summary>Reaches the agent (starting it if needed) and shows where setup is.</summary>
    [RelayCommand]
    public async Task StartAsync()
    {
        Busy = true;
        Error = string.Empty;
        try
        {
            if (!await _ensureAgent(CancellationToken.None).ConfigureAwait(true))
            {
                Error = "DataSynx's background service isn't running and couldn't be started. Reinstall DataSynx, or start it with: datasynx-agent serve";
                return;
            }
        }
        finally
        {
            Busy = false;
        }

        await RegisterAsync();
        await ShowOnboardingAsync();
    }

    /// <summary>This app's icon file, for the Linux menu entry (null: a generic icon).</summary>
    public string? IconPath { get; init; }

    /// <summary>Whether to make the app the <c>datasynx:</c> handler (and, on Linux, put it in the desktop's menus); the app sets it on Linux and Windows.</summary>
    public bool RegisterWithDesktop { get; init; }

    /// <summary>Best effort: an agent started with <c>run</c> doesn't serve it, and a read-only home shouldn't stop the app.</summary>
    private async Task RegisterAsync()
    {
        if (!RegisterWithDesktop || AppPath is not { Length: > 0 } app)
        {
            return;
        }

        try
        {
            await _agent.RegisterAppAsync(new RegisterAppRequest { AppPath = app, IconPath = IconPath ?? string.Empty });
        }
        catch (Grpc.Core.RpcException)
        {
            // not registered; the app still works
        }
    }

    private async Task ShowOnboardingAsync(DateTimeOffset? accountDeletedAt = null)
    {
        StopWatching();
        Shell = null;
        Settings = null;
        var onboarding = new OnboardingViewModel(_agent, _picker, _positions) { Time = Clock };
        if (accountDeletedAt is { } at)
        {
            onboarding.AccountDeletedNotice = DeletedNotice(at);
        }

        onboarding.Completed += (_, _) => ShowShell();
        Page = onboarding;
        await onboarding.LoadAsync();
    }

    private void ShowShell()
    {
        StopWatching();
        var files = FilePicker ?? _picker as IFilePicker ?? NoFilePicker.Instance;
        var status = new StatusViewModel(_agent) { Time = Clock, OpenPath = OpenPath };
        var shell = new ShellViewModel(
            status,
            new SharingViewModel(_agent, _picker, files, Copier ?? _picker as ITextCopier) { Time = Clock, OpenPath = OpenPath },
            new ProblemsViewModel(_agent, files) { Time = Clock, OpenPath = OpenPath },
            new SecurityViewModel(_agent) { Time = Clock });
        shell.SettingsRequested += (_, _) => _ = OpenSettingsAsync();
        status.SignedOut += async (_, _) =>
        {
            if (Shell == shell && Page is not OnboardingViewModel)
            {
                await ShowOnboardingAsync();
            }
        };
        Shell = shell;
        Page = shell;
        _watch = new CancellationTokenSource();
        Watching = status.WatchAsync(_watch.Token);
        Badges = shell.RefreshBadgesAsync();
        if (_pendingLink is { } pending)
        {
            _pendingLink = null;
            PendingLinkHandled = OpenLinkAsync(pending);
        }
    }

    /// <summary>The first load of the badges (tests wait on it).</summary>
    public Task Badges { get; private set; } = Task.CompletedTask;

    /// <summary>This app's executable, or its <c>.AppImage</c> file (started at login with the agent; in the menu entry).</summary>
    public string? AppPath { get; init; } = DataSynx.Desktop.Agent.AppImage.Current() ?? Environment.ProcessPath;

    /// <summary>The sections, once set up; null during onboarding.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusPage))]
    public partial ShellViewModel? Shell { get; private set; }

    /// <summary>The status while set up (the tray follows it); null otherwise.</summary>
    public StatusViewModel? StatusPage => Shell?.Status;

    /// <summary>Settings, while open (the app shows them in a window of their own).</summary>
    [ObservableProperty]
    public partial PreferencesViewModel? Settings { get; private set; }

    /// <summary>Raised when Settings open: the app shows a window for <see cref="Settings"/>.</summary>
    public event EventHandler? SettingsOpened;

    /// <summary>Opens Settings (from the sidebar or the tray). Only once set up.</summary>
    public async Task<PreferencesViewModel?> OpenSettingsAsync()
    {
        if (Shell is null)
        {
            return null;
        }

        if (Settings is { } open)
        {
            SettingsOpened?.Invoke(this, EventArgs.Empty);
            return open;
        }

        var settings = new PreferencesViewModel(_agent, _picker, AppPath) { Time = Clock };
        settings.SignedOut += async (_, _) =>
        {
            Settings = null;
            await ShowOnboardingAsync();
        };
        settings.AccountDeleted += async (_, at) =>
        {
            Settings = null;
            if (Page is OnboardingViewModel already)
            {
                already.AccountDeletedNotice = DeletedNotice(at); // the status watch got there first
            }
            else
            {
                await ShowOnboardingAsync(at);
            }
        };
        Settings = settings;
        SettingsOpened?.Invoke(this, EventArgs.Empty);
        await settings.LoadAsync();
        return settings;
    }

    /// <summary>What the welcome screen says after the account was set to be deleted from here (F-3.9).</summary>
    public static string DeletedNotice(DateTimeOffset at) =>
        $"Your account will be deleted on {OnboardingViewModel.LongDay(at)}. DataSynx has signed out on all your devices and emailed you the details. Changed your mind? Sign in before then and choose Keep my account. Your files are still in your DataSynx folder on this computer.";

    /// <summary>Settings' window closed.</summary>
    public void SettingsClosed() => Settings = null;

    /// <summary>Picks a file (for its history). Default: the folder picker, if it picks files too.</summary>
    public IFilePicker? FilePicker { get; init; }

    /// <summary>Copies to the clipboard. Default: the folder picker, if it copies too (the window).</summary>
    public ITextCopier? Copier { get; init; }

    /// <summary>Shows a section (from the tray or a link), once set up.</summary>
    public async Task<ShellViewModel?> ShowSectionAsync(AppSection section)
    {
        if (Shell is not { } shell)
        {
            return null;
        }

        if (section == AppSection.Security && shell.SecurityBadge > 0)
        {
            shell.Security.Tab = 1; // the devices waiting
        }

        await shell.ShowAsync(section);
        return shell;
    }

    /// <summary>The handling of a link that waited for setup (tests wait for it).</summary>
    public Task PendingLinkHandled { get; private set; } = Task.CompletedTask;

    /// <summary>A link that arrived before setup was finished (handled once it is).</summary>
    private string? _pendingLink;

    /// <summary>
    /// Handles a link given to the app (its command line, or the OS on a click): <c>datasynx:</c> links open the section
    /// they name; a public link opens in the web viewer, which decrypts it there. Returns whether it was one of ours.
    /// </summary>
    public async Task<bool> OpenLinkAsync(string link)
    {
        var parsed = AppLink.Parse(link);
        switch (parsed.Kind)
        {
            case AppLinkKind.None:
                return false;
            case AppLinkKind.PublicLink:
                OpenPath(parsed.Value);
                return true;
        }

        if (Shell is not { } shell)
        {
            _pendingLink = link; // after setup or start-up
            return true;
        }

        switch (parsed.Kind)
        {
            case AppLinkKind.Shares:
                shell.Sharing.Tab = SharingTab.WithMe;
                await shell.ShowAsync(AppSection.Sharing);
                break;
            case AppLinkKind.Share:
                await shell.ShowAsync(AppSection.Sharing);
                shell.Sharing.PrepareShare(parsed.Value);
                break;
            case AppLinkKind.Link:
                await shell.ShowAsync(AppSection.Sharing);
                shell.Sharing.PrepareLink(parsed.Value);
                break;
            case AppLinkKind.History:
                await shell.ShowAsync(AppSection.History);
                await shell.Problems.ShowHistoryOfAsync(parsed.Value);
                break;
        }

        return true;
    }

    private void StopWatching()
    {
        _watch?.Cancel();
        _watch?.Dispose();
        _watch = null;
    }

    /// <inheritdoc />
    public void Dispose() => StopWatching();

    /// <summary>For a window that can't pick files: choosing one picks nothing.</summary>
    private sealed class NoFilePicker : IFilePicker
    {
        public static NoFilePicker Instance { get; } = new();

        public Task<string?> PickFileAsync(string? start) => Task.FromResult<string?>(null);
    }
}

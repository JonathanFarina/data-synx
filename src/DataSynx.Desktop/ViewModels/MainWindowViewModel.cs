using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DataSynx.Protocol.Agent.V1;

namespace DataSynx.Desktop.ViewModels;

/// <summary>
/// The app's window: connecting to the background agent, then onboarding until syncing has started, then the status.
/// Signing out (here or elsewhere) goes back to onboarding.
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

    /// <summary>The clock the status page uses ("5 minutes ago").</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Opens a folder in the file manager.</summary>
    public Action<string> OpenPath { get; init; } = StatusViewModel.PlatformOpen;

    /// <summary>What the window shows: null while connecting, then an <see cref="OnboardingViewModel"/> or a <see cref="StatusViewModel"/>.</summary>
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

        await ShowOnboardingAsync();
    }

    private async Task ShowOnboardingAsync()
    {
        StopWatching();
        StatusPage = null;
        var onboarding = new OnboardingViewModel(_agent, _picker, _positions);
        onboarding.Completed += (_, _) => ShowStatus();
        Page = onboarding;
        await onboarding.LoadAsync();
    }

    private void ShowStatus()
    {
        StopWatching();
        var status = new StatusViewModel(_agent) { Time = Clock, OpenPath = OpenPath };
        status.ShowPreferences = OpenPreferencesAsync;
        status.ShowProblems = OpenProblemsAsync;
        status.ShowSecurity = OpenSecurityAsync;
        status.SignedOut += async (_, _) =>
        {
            if (StatusPage == status && Page is not OnboardingViewModel)
            {
                await ShowOnboardingAsync();
            }
        };
        StatusPage = status;
        Page = status;
        _watch = new CancellationTokenSource();
        Watching = status.WatchAsync(_watch.Token);
    }

    /// <summary>This app's executable (started at login with the agent).</summary>
    public string? AppPath { get; init; } = Environment.ProcessPath;

    /// <summary>The status while signed in and syncing (also while preferences are open); null otherwise.</summary>
    [ObservableProperty]
    public partial StatusViewModel? StatusPage { get; private set; }

    /// <summary>Opens preferences (from the status page or the tray).</summary>
    [RelayCommand]
    public async Task OpenPreferencesAsync()
    {
        if (Page is PreferencesViewModel or OnboardingViewModel or null)
        {
            return;
        }

        var preferences = new PreferencesViewModel(_agent, _picker, AppPath) { Time = Clock };
        preferences.Closed += (_, _) =>
        {
            if (Page == preferences)
            {
                Page = StatusPage;
            }
        };
        preferences.SignedOut += async (_, _) => await ShowOnboardingAsync();
        Page = preferences;
        await preferences.LoadAsync();
    }

    /// <summary>Picks a file (for its history). Default: the folder picker, if it picks files too.</summary>
    public IFilePicker? FilePicker { get; init; }

    /// <summary>Opens problems, history and trash (from the status page or the tray).</summary>
    [RelayCommand]
    public async Task OpenProblemsAsync()
    {
        if (Page is ProblemsViewModel or OnboardingViewModel or null)
        {
            return;
        }

        var problems = new ProblemsViewModel(_agent, FilePicker ?? _picker as IFilePicker ?? throw new InvalidOperationException("No file picker.")) { Time = Clock };
        problems.Closed += (_, _) =>
        {
            if (Page == problems)
            {
                Page = StatusPage;
            }
        };
        Page = problems;
        await problems.LoadAsync();
    }

    /// <summary>Opens security: password, recovery key, new devices and contacts (from the status page or the tray).</summary>
    [RelayCommand]
    public async Task OpenSecurityAsync()
    {
        if (Page is SecurityViewModel or OnboardingViewModel or null)
        {
            return;
        }

        var security = new SecurityViewModel(_agent) { Time = Clock };
        security.Closed += (_, _) =>
        {
            if (Page == security)
            {
                Page = StatusPage;
            }
        };
        Page = security;
        await security.LoadAsync();
    }

    private void StopWatching()
    {
        _watch?.Cancel();
        _watch?.Dispose();
        _watch = null;
    }

    /// <inheritdoc />
    public void Dispose() => StopWatching();
}

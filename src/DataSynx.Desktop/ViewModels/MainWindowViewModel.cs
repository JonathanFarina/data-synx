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
        var onboarding = new OnboardingViewModel(_agent, _picker, _positions);
        onboarding.Completed += (_, _) => ShowStatus();
        Page = onboarding;
        await onboarding.LoadAsync();
    }

    private void ShowStatus()
    {
        StopWatching();
        var status = new StatusViewModel(_agent) { Time = Clock, OpenPath = OpenPath };
        status.SignedOut += async (_, _) =>
        {
            if (Page == status)
            {
                await ShowOnboardingAsync();
            }
        };
        Page = status;
        _watch = new CancellationTokenSource();
        Watching = status.WatchAsync(_watch.Token);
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

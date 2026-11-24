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
    [NotifyPropertyChangedFor(nameof(Headline), nameof(Detail), nameof(IsPaused), nameof(Kind))]
    public partial AgentStatus Status { get; set; } = new();

    /// <summary>Notices from the agent (shares, problems).</summary>
    public ObservableCollection<string> Notices { get; } = [];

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
        SyncState.Paused => "Paused",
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

                    Apply(status);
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

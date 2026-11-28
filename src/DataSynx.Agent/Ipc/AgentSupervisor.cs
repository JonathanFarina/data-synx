using System.Runtime.CompilerServices;
using DataSynx.Protocol.Agent.V1;

namespace DataSynx.Agent.Ipc;

/// <summary>
/// What the local API serves at any moment (D-61): the running sync session's <see cref="AgentControl"/>, or nothing
/// while signed out, plus the onboarding calls of the background agent. The API stays up across sign-in and sign-out;
/// status watchers follow from one to the other.
/// </summary>
public sealed class AgentSupervisor
{
    private readonly Lock _gate = new();
    private AgentControl? _control;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A supervisor already serving <paramref name="control"/> (the plain <c>run</c> command, tests).</summary>
    public AgentSupervisor(AgentControl? control = null) => _control = control;

    /// <summary>How the daemon stops when the app asks (F-8.13: an updated app restarts an older agent). Null: it can't.</summary>
    public Action? Shutdown { get; set; }

    /// <summary>This agent's version: the assembly's informational version without its build metadata.</summary>
    public static string Version { get; } = (typeof(AgentSupervisor).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "0.0.0")
        .Split('+')[0];

    /// <summary>The running session's control, or null while signed out.</summary>
    public AgentControl? Control
    {
        get
        {
            lock (_gate)
            {
                return _control;
            }
        }
    }

    /// <summary>The onboarding calls (the background agent only).</summary>
    public Daemon.Onboarding? Onboarding { get; init; }

    /// <summary>The preferences (the background agent only).</summary>
    public Daemon.AgentPreferences? Preferences { get; set; }

    /// <summary>The sync session starts serving.</summary>
    public void Attach(AgentControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        Swap(control);
    }

    /// <summary>The sync session stopped (signed out, or the session ended).</summary>
    public void Detach() => Swap(null);

    /// <summary>Something about setup changed (signed in, folder chosen): status watchers hear it.</summary>
    public void Changed() => Swap(Control);

    private void Swap(AgentControl? control)
    {
        TaskCompletionSource fire;
        lock (_gate)
        {
            _control = control;
            fire = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        fire.TrySetResult();
    }

    /// <summary>Completes at the next <see cref="Attach"/>, <see cref="Detach"/> or <see cref="Changed"/>.</summary>
    public Task NextChangeAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return _changed.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Why the session isn't running though signed in (it couldn't start), or null.</summary>
    public string? Problem { get; set; }

    /// <summary>The status now: the session's; an error if it couldn't start; or signed out.</summary>
    public AgentStatus Status => Control?.Status
        ?? (Problem is { } problem ? new AgentStatus { State = SyncState.Error, Error = problem } : new AgentStatus { State = SyncState.SignedOut });

    /// <summary>The status now, then each change, across sign-in and sign-out, until cancelled.</summary>
    public async IAsyncEnumerable<AgentStatus> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Task change;
            AgentControl? control;
            lock (_gate)
            {
                change = _changed.Task;
                control = _control;
            }

            if (control is null)
            {
                yield return Status;
                try
                {
                    await change.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    yield break;
                }

                continue;
            }

            // Follow the session until it changes (then start over with whatever is current).
            using var follow = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _ = change.ContinueWith(_ =>
            {
                try
                {
                    follow.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // the watcher already moved on
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var statuses = control.WatchAsync(follow.Token).GetAsyncEnumerator(follow.Token);
            try
            {
                while (true)
                {
                    bool more;
                    try
                    {
                        more = await statuses.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        break; // the session changed
                    }
                    catch (OperationCanceledException)
                    {
                        yield break;
                    }

                    if (!more)
                    {
                        break;
                    }

                    yield return statuses.Current;
                }
            }
            finally
            {
                await statuses.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}

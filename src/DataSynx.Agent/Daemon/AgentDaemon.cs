using DataSynx.Agent.Ipc;
using DataSynx.Sync.Local;
using DataSynx.Sync.Secrets;
using Microsoft.Extensions.Logging;

namespace DataSynx.Agent.Daemon;

/// <summary>
/// The background agent (D-61, <c>datasynx-agent serve</c>): one per user and data folder, started at login. Its local
/// API is up the whole time; signed out, it serves the onboarding calls, and once signed in with a folder chosen it runs
/// the sync session (waiting for <c>StartSync</c> while the first selective sync is chosen). Signing out, or the session
/// ending, goes back to waiting.
/// </summary>
public sealed partial class AgentDaemon
{
    private const string LockFileName = "agent.lock";

    private readonly AgentHostOptions _options;
    private readonly ISecretStore _secrets;
    private readonly ILoggerFactory? _logging;
    private readonly ILogger? _log;

    /// <summary>A daemon for <paramref name="options"/>' data folder; the sync folder comes from its settings.</summary>
    public AgentDaemon(AgentHostOptions options, ISecretStore secrets, ILoggerFactory? logging = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(secrets);
        _options = options;
        _secrets = secrets;
        _logging = logging;
        _log = logging?.CreateLogger<AgentDaemon>();
        Sessions = new SessionStore(options.DataDirectory, secrets);
        var host = new AgentHost(options, secrets, logging);
        Onboarding = new Onboarding(options.DataDirectory, Sessions, host.Channel, options.Time);
        Supervisor = new AgentSupervisor { Onboarding = Onboarding };
        Onboarding.Supervisor = Supervisor;
        Preferences = new AgentPreferences(options.DataDirectory, Supervisor, RunWhileStoppedAsync, new OsPowerState(), LoginItems.ForCurrentUser());
        Supervisor.Preferences = Preferences;
        Crashes = new DiagnosticsStore(options.DataDirectory);
        Diagnostics = new DiagnosticsReporter(Crashes, options.DataDirectory, host.Channel, options.Time);
    }

    /// <summary>Crash reports waiting to be sent (F-8.14).</summary>
    public DiagnosticsStore Crashes { get; }

    /// <summary>Sends them, with usage counts, if the user opted in.</summary>
    public DiagnosticsReporter Diagnostics { get; }

    /// <summary>How long after starting the first diagnostics report goes (then every <see cref="DiagnosticsInterval"/>).</summary>
    public TimeSpan DiagnosticsFirstDelay { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How often diagnostics are sent.</summary>
    public TimeSpan DiagnosticsInterval { get; init; } = TimeSpan.FromDays(1);

    /// <summary>Whether a session's failure is worth a crash report: not the network, the disk or the folder being gone.</summary>
    internal static bool IsBug(Exception e) => e is not (SyncRootMissingException or Grpc.Core.RpcException or HttpRequestException
        or System.Net.Sockets.SocketException or IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException);

    private void OnUnhandled(object? sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            try
            {
                Crashes.Save(CrashReports.From(exception, "agent", _options.Time.GetUtcNow()));
            }
            catch (IOException)
            {
                // Dying anyway; nothing more to do.
            }
        }
    }

    private async Task DiagnosticsLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(DiagnosticsFirstDelay, _options.Time, cancellationToken).ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                await Diagnostics.SendAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(DiagnosticsInterval, _options.Time, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>The preferences (F-8.4). Replace before <see cref="RunAsync"/> to use a fake power state or login folder.</summary>
    public AgentPreferences Preferences
    {
        get;
        set
        {
            field = value ?? throw new ArgumentNullException(nameof(value));
            Supervisor.Preferences = value;
        }
    }

    /// <summary>How often the power preferences are checked.</summary>
    public TimeSpan PowerCheckInterval { get; init; } = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly Queue<(Func<Task> Action, TaskCompletionSource Done)> _stopped = new();
    private CancellationTokenSource? _session;

    /// <summary>
    /// Runs <paramref name="action"/> with the sync session stopped (stopping it if it's running), then lets the session
    /// start again with whatever the settings say then.
    /// </summary>
    public Task RunWhileStoppedAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _stopped.Enqueue((action, done));
            _session?.Cancel();
        }

        Supervisor.Changed(); // wakes the loop if it's waiting
        return done.Task;
    }

    private async Task RunStoppedWorkAsync()
    {
        while (true)
        {
            (Func<Task> Action, TaskCompletionSource Done) work;
            lock (_gate)
            {
                if (!_stopped.TryDequeue(out work))
                {
                    return;
                }
            }

            try
            {
                await work.Action().ConfigureAwait(false);
                work.Done.TrySetResult();
            }
            catch (Exception e)
            {
                work.Done.TrySetException(e);
            }
        }
    }

    private async Task PowerLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Preferences.ApplyPowerAsync(cancellationToken).ConfigureAwait(false);
                await Task.WhenAny(Task.Delay(PowerCheckInterval, _options.Time, cancellationToken), Supervisor.NextChangeAsync(cancellationToken)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>The session store.</summary>
    public SessionStore Sessions { get; }

    /// <summary>The onboarding calls.</summary>
    public Onboarding Onboarding { get; }

    /// <summary>What the local API serves.</summary>
    public AgentSupervisor Supervisor { get; }

    /// <summary>How long to wait before trying again after the session couldn't start (offline, say).</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Raised once the local API is up (tests).</summary>
    public event EventHandler<IpcEndpoint>? Listening;

    /// <summary>Serves until cancelled.</summary>
    /// <exception cref="AgentAlreadyRunningException">Another background agent has this data folder.</exception>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // Stopped by the caller (SIGTERM, Ctrl+C) or by the app's Shutdown call (F-8.13), the same way.
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Supervisor.Shutdown = () =>
        {
            try
            {
                run.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already stopped.
            }
        };
        cancellationToken = run.Token;
        Directory.CreateDirectory(_options.DataDirectory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_options.DataDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        using var held = HoldLock();
        await using var ipc = await IpcEndpoint.StartAsync(_options.Ipc ?? IpcAddress.ForCurrentUser(_options.DataDirectory), Supervisor, cancellationToken).ConfigureAwait(false);
        Listening?.Invoke(this, ipc);
        RefreshLoginItems();
        using var power = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var powerLoop = PowerLoopAsync(power.Token);
        var diagnosticsLoop = DiagnosticsLoopAsync(power.Token);
        AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
        try
        {
            await ServeAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
            await power.CancelAsync().ConfigureAwait(false);
            await Quietly(powerLoop).ConfigureAwait(false);
            await Quietly(diagnosticsLoop).ConfigureAwait(false);
            lock (_gate)
            {
                foreach (var (_, done) in _stopped)
                {
                    done.TrySetCanceled(cancellationToken);
                }

                _stopped.Clear();
            }
        }
    }

    /// <summary>Keeps the login items pointing at this agent (its path may have changed with an update).</summary>
    private void RefreshLoginItems()
    {
        var settings = AgentSettings.Load(_options.DataDirectory);
        if (!settings.StartAtLogin || OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            Preferences.LoginItems.Apply(true, Preferences.AgentCommand(), _options.DataDirectory, settings.AppPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (_log is not null)
            {
                LogLoginItems(_log, e);
            }
        }
    }

    private async Task ServeAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var change = Supervisor.NextChangeAsync(cancellationToken);
            await RunStoppedWorkAsync().ConfigureAwait(false);
            var settings = AgentSettings.Load(_options.DataDirectory);
            if (!SignedIn() || settings.Folder is not { } folder)
            {
                await Quietly(change).ConfigureAwait(false);
                continue;
            }

            using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_gate)
            {
                _session = session;
                if (_stopped.Count > 0)
                {
                    _session = null;
                    continue; // work waiting for a stopped session: do it first
                }
            }

            try
            {
                var host = new AgentHost(_options with
                {
                    SyncRoot = folder,
                    Supervisor = Supervisor,
                    WaitForStart = !settings.SelectionDone,
                    Network = NetworkSettings.Of(settings),
                    Ignored = settings.IgnorePatterns,
                    UploadLimit = settings.UploadLimit,
                    DownloadLimit = settings.DownloadLimit,
                }, _secrets, _logging);
                await host.RunAsync(session.Token).ConfigureAwait(false);
                Supervisor.Changed(); // back to signed out, stopped for a change, or stopping
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested)
            {
                Supervisor.Changed(); // stopped for a change: start again
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Couldn't start or stopped with an error (offline at start, the folder gone): say so, and try again later
                // or as soon as something changes.
                if (_log is not null)
                {
                    LogStopped(_log, e);
                }

                UsageCounters.Failed();
                if (IsBug(e))
                {
                    try
                    {
                        Crashes.Save(CrashReports.From(e, "agent", _options.Time.GetUtcNow()));
                    }
                    catch (Exception saving) when (saving is IOException or UnauthorizedAccessException)
                    {
                        // A report that can't be kept isn't a reason to stop retrying the session.
                    }
                }

                Supervisor.Problem = e is SyncRootMissingException ? $"The sync folder {folder} is missing. Reconnect it, or sign out to choose another." : e.Message;
                Supervisor.Changed();
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                await Quietly(Task.WhenAny(Supervisor.NextChangeAsync(wait.Token), Task.Delay(RetryDelay, _options.Time, wait.Token))).ConfigureAwait(false);
                await wait.CancelAsync().ConfigureAwait(false);
                Supervisor.Problem = null;
            }
            finally
            {
                lock (_gate)
                {
                    _session = null;
                }
            }
        }
    }

    private bool SignedIn()
    {
        if (Sessions.Load() is not var (_, secrets))
        {
            return false;
        }

        secrets.Dispose();
        return true;
    }

    private static async Task Quietly(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }

    [LoggerMessage(EventId = 5202, Level = LogLevel.Warning, Message = "The login items couldn't be updated")]
    private static partial void LogLoginItems(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5201, Level = LogLevel.Warning, Message = "The sync session stopped; trying again later")]
    private static partial void LogStopped(ILogger logger, Exception exception);

    /// <summary>One background agent per data folder: an exclusive lock on a file in it, released when the process ends.</summary>
    private FileStream HoldLock()
    {
        try
        {
            return new FileStream(Path.Combine(_options.DataDirectory, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e)
        {
            throw new AgentAlreadyRunningException("DataSynx is already running for this data folder.", e);
        }
    }
}

/// <summary>Another background agent has the data folder.</summary>
public sealed class AgentAlreadyRunningException(string message, Exception? inner = null) : Exception(message, inner);

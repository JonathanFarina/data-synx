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
        Directory.CreateDirectory(_options.DataDirectory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_options.DataDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        using var held = HoldLock();
        await using var ipc = await IpcEndpoint.StartAsync(_options.Ipc ?? IpcAddress.ForCurrentUser(_options.DataDirectory), Supervisor, cancellationToken).ConfigureAwait(false);
        Listening?.Invoke(this, ipc);
        while (!cancellationToken.IsCancellationRequested)
        {
            var change = Supervisor.NextChangeAsync(cancellationToken);
            var settings = AgentSettings.Load(_options.DataDirectory);
            if (!SignedIn() || settings.Folder is not { } folder)
            {
                await Quietly(change).ConfigureAwait(false);
                continue;
            }

            try
            {
                var host = new AgentHost(_options with { SyncRoot = folder, Supervisor = Supervisor, WaitForStart = !settings.SelectionDone }, _secrets, _logging);
                await host.RunAsync(cancellationToken).ConfigureAwait(false);
                Supervisor.Changed(); // back to signed out (or stopping)
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Couldn't start or stopped with an error (offline at start, the folder gone): say so, and try again later
                // or as soon as something changes.
                if (_log is not null)
                {
                    LogStopped(_log, e);
                }

                Supervisor.Problem = e is SyncRootMissingException ? $"The sync folder {folder} is missing. Reconnect it, or sign out to choose another." : e.Message;
                Supervisor.Changed();
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                await Quietly(Task.WhenAny(Supervisor.NextChangeAsync(wait.Token), Task.Delay(RetryDelay, _options.Time, wait.Token))).ConfigureAwait(false);
                await wait.CancelAsync().ConfigureAwait(false);
                Supervisor.Problem = null;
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

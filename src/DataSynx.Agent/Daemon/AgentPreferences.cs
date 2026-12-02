using DataSynx.Agent.Ipc;
using DataSynx.Protocol.Agent.V1;
using Grpc.Core;

namespace DataSynx.Agent.Daemon;

/// <summary>
/// The app's preferences (F-8.4), kept in <see cref="AgentSettings"/> and applied by the background agent: bandwidth
/// limits at once; pausing on battery or a metered connection by <see cref="ApplyPowerAsync"/>; starting at login by
/// writing the login items; ignore patterns and the proxy by restarting the session; moving the folder with syncing
/// stopped.
/// </summary>
public sealed class AgentPreferences
{
    /// <summary>At most this many ignore patterns.</summary>
    public const int MaxIgnorePatterns = 100;

    private readonly string _data;
    private readonly AgentSupervisor _supervisor;
    private readonly Func<Func<Task>, Task> _whileStopped;
    private readonly Lock _writing = new();

    /// <summary>Preferences for the agent with <paramref name="dataDirectory"/>.</summary>
    /// <param name="dataDirectory">The agent's data folder.</param>
    /// <param name="supervisor">What the local API serves (for the running session's control).</param>
    /// <param name="whileStopped">Runs an action with the sync session stopped, then lets it start again.</param>
    /// <param name="power">The device's power and connection.</param>
    /// <param name="loginItems">Where login items go.</param>
    public AgentPreferences(string dataDirectory, AgentSupervisor supervisor, Func<Func<Task>, Task> whileStopped, IPowerState power, LoginItems loginItems)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataDirectory);
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(whileStopped);
        ArgumentNullException.ThrowIfNull(power);
        ArgumentNullException.ThrowIfNull(loginItems);
        _data = dataDirectory;
        _supervisor = supervisor;
        _whileStopped = whileStopped;
        Power = power;
        LoginItems = loginItems;
    }

    /// <summary>The device's power and connection.</summary>
    public IPowerState Power { get; }

    /// <summary>The login items.</summary>
    public LoginItems LoginItems { get; }

    /// <summary>The app's Linux desktop entry and link handler (tests: under a temporary home).</summary>
    public DesktopEntry DesktopEntry { get; init; } = DesktopEntry.ForCurrentUser();

    /// <summary>Where DataSynx appears in Explorer on Windows (tests: scratch keys; null: the user's own).</summary>
    public WindowsExplorer? WindowsExplorer { get; init; }

    /// <summary>
    /// On Windows, points Explorer's navigation-pane entry and right-click items at the app and sync folder saved in
    /// <paramref name="dataDirectory"/> (F-8.11): after the app registers, a folder is chosen, or the folder moves.
    /// Best effort: Explorer integration never stops syncing.
    /// </summary>
    public static void RefreshExplorer(string dataDirectory, WindowsExplorer? explorer = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var settings = AgentSettings.Load(dataDirectory);
        if (settings.AppPath is not { Length: > 0 } app || settings.Folder is not { Length: > 0 } folder)
        {
            return;
        }

        try
        {
            (explorer ?? new WindowsExplorer()).Register(app, folder);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // not in Explorer this time; tried again at the next change
        }
    }

    /// <summary>Where <c>datasynx:</c> links are registered on Windows (tests: a scratch key; null: the user's classes).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public WindowsLinkHandler? WindowsLinkHandler { get; init; }

    /// <summary>Puts the app in the Linux desktop's menus and makes it the <c>datasynx:</c> handler (macOS: the bundle does).</summary>
    public RegisterAppResponse RegisterApp(string appPath, string? iconPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var changed = (WindowsLinkHandler ?? new WindowsLinkHandler()).Register(appPath, iconPath);
                lock (_writing)
                {
                    var settings = AgentSettings.Load(_data);
                    if (settings.AppPath != appPath)
                    {
                        (settings with { AppPath = appPath }).Save(_data); // where Explorer's items point (F-8.11)
                    }
                }

                RefreshExplorer(_data, WindowsExplorer);
                return new RegisterAppResponse { Registered = true, Changed = changed };
            }

            if (!OperatingSystem.IsLinux())
            {
                return new RegisterAppResponse();
            }

            return new RegisterAppResponse { Registered = true, Changed = DesktopEntry.Register(appPath, iconPath) };
        }
        catch (ArgumentException e)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, e.Message));
        }
    }

    /// <summary>How the agent is started at login (tests: a fixed command).</summary>
    public Func<IReadOnlyList<string>> AgentCommand { get; init; } = Daemon.LoginItems.CurrentAgentCommand;

    /// <summary>The preferences as saved.</summary>
    public Preferences Get()
    {
        var s = AgentSettings.Load(_data);
        var p = new Preferences
        {
            UploadLimitBytesPerSecond = (ulong)Math.Max(s.UploadLimit, 0),
            DownloadLimitBytesPerSecond = (ulong)Math.Max(s.DownloadLimit, 0),
            PauseOnBattery = s.PauseOnBattery,
            PauseOnMetered = s.PauseOnMetered,
            StartAtLogin = s.StartAtLogin,
            ShareDiagnostics = s.ShareDiagnostics,
            ProxyMode = s.Proxy switch { "none" => ProxyMode.None, "manual" => ProxyMode.Manual, _ => ProxyMode.System },
            ProxyUrl = s.ProxyUrl ?? string.Empty,
            AppPath = s.AppPath ?? string.Empty,
            BatterySupported = Power.BatterySupported,
            MeteredSupported = Power.MeteredSupported,
        };
        p.IgnorePatterns.AddRange(s.IgnorePatterns);
        return p;
    }

    /// <summary>Checks, saves and applies <paramref name="request"/> (the whole set); returns what's saved.</summary>
    public async Task<Preferences> SetAsync(Preferences request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var patterns = request.IgnorePatterns.Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (patterns.Count > MaxIgnorePatterns)
        {
            throw Invalid($"At most {MaxIgnorePatterns} ignore patterns.");
        }

        if (patterns.FirstOrDefault(p => p.Length > 200 || p.Contains('/', StringComparison.Ordinal) || p.Contains('\\', StringComparison.Ordinal) || p.Trim('*').Length == 0) is { } bad)
        {
            throw Invalid($"\"{bad}\" isn't an ignore pattern. Give a file or folder name, with * for any characters (like *.log), not a path.");
        }

        string? proxyUrl = null;
        if (request.ProxyMode == ProxyMode.Manual)
        {
            try
            {
                proxyUrl = NetworkSettings.ParseProxy(request.ProxyUrl).ToString();
            }
            catch (ArgumentException e)
            {
                throw Invalid(e.Message);
            }
        }

        if (request.AppPath.Length > 0 && !Path.IsPathFullyQualified(request.AppPath))
        {
            throw Invalid("The app's path must be a full path.");
        }

        if (request.UploadLimitBytesPerSecond > long.MaxValue || request.DownloadLimitBytesPerSecond > long.MaxValue)
        {
            throw Invalid("That limit is too large.");
        }

        bool restart;
        AgentSettings saved;
        lock (_writing)
        {
            var before = AgentSettings.Load(_data);
            saved = before with
            {
                UploadLimit = (long)request.UploadLimitBytesPerSecond,
                DownloadLimit = (long)request.DownloadLimitBytesPerSecond,
                PauseOnBattery = request.PauseOnBattery,
                PauseOnMetered = request.PauseOnMetered,
                StartAtLogin = request.StartAtLogin,
                ShareDiagnostics = request.ShareDiagnostics,
                AppPath = request.AppPath.Length > 0 ? request.AppPath : before.AppPath,
                IgnorePatterns = patterns,
                Proxy = request.ProxyMode switch { ProxyMode.None => "none", ProxyMode.Manual => "manual", _ => "system" },
                ProxyUrl = proxyUrl,
            };
            if (saved.StartAtLogin != before.StartAtLogin || saved.AppPath != before.AppPath || saved.StartAtLogin)
            {
                try
                {
                    LoginItems.Apply(saved.StartAtLogin, AgentCommand(), _data, saved.AppPath);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, $"Starting at login couldn't be set up: {e.Message}"));
                }
            }

            saved.Save(_data);
            restart = !before.IgnorePatterns.SequenceEqual(saved.IgnorePatterns, StringComparer.Ordinal)
                || NetworkSettings.Of(before) != NetworkSettings.Of(saved);
        }

        _supervisor.Control?.SetBandwidthLimits((ulong)saved.UploadLimit, (ulong)saved.DownloadLimit);
        await ApplyPowerAsync(cancellationToken).ConfigureAwait(false);
        if (restart)
        {
            await _whileStopped(() => Task.CompletedTask).ConfigureAwait(false); // the session picks the new settings up as it starts
        }

        return Get();
    }

    /// <summary>
    /// Holds or lets go the running session's transfers for the power preferences: on battery (when asked to pause on
    /// battery), on a metered connection (likewise).
    /// </summary>
    public async Task ApplyPowerAsync(CancellationToken cancellationToken)
    {
        if (_supervisor.Control is not { } control)
        {
            return;
        }

        var settings = AgentSettings.Load(_data);
        string? reason = null;
        if (settings.PauseOnBattery || settings.PauseOnMetered)
        {
            var reading = await Power.ReadAsync(cancellationToken).ConfigureAwait(false);
            reason = settings.PauseOnBattery && reading.OnBattery == true ? "Paused while on battery power"
                : settings.PauseOnMetered && reading.Metered == true ? "Paused while on a metered connection"
                : null;
        }

        control.SetAutoPause(reason);
    }

    /// <summary>Moves the sync folder: syncing stops, the folder is moved (on the same disk), and syncing restarts there.</summary>
    public async Task<string> MoveFolderAsync(string target, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(target) || !Path.IsPathFullyQualified(target))
        {
            throw Invalid("Choose where to move the folder by its full path.");
        }

        var to = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        var from = AgentSettings.Load(_data).Folder ?? throw new RpcException(new Status(StatusCode.FailedPrecondition, "There's no sync folder yet."));
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_data));
        if (Inside(to, from) || Inside(to, data) || Inside(data, to))
        {
            throw Invalid("The folder can't move into itself or into DataSynx's own files.");
        }

        if (Directory.Exists(to) || File.Exists(to))
        {
            throw Invalid("Something is already there. Choose a new name or place.");
        }

        if (Path.GetDirectoryName(to) is not { } parent || !Directory.Exists(parent))
        {
            throw Invalid("The folder it would go into doesn't exist.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        Exception? failed = null;
        await _whileStopped(() =>
        {
            try
            {
                Directory.Move(from, to);
                (AgentSettings.Load(_data) with { Folder = to }).Save(_data);
                RefreshExplorer(_data, WindowsExplorer);
            }
            catch (IOException e)
            {
                failed = e;
            }
            catch (UnauthorizedAccessException e)
            {
                failed = e;
            }

            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return failed is null ? to
            : throw new RpcException(new Status(StatusCode.FailedPrecondition, $"The folder couldn't be moved there ({failed.Message}). Moving to another disk isn't supported: move it within the same disk."));
    }

    private static bool Inside(string path, string folder) =>
        path.Equals(folder, StringComparison.Ordinal) || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));
}

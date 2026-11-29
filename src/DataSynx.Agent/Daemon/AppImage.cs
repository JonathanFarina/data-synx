namespace DataSynx.Agent.Daemon;

/// <summary>
/// Running from the Linux AppImage (F-8.17). An AppImage mounts itself at a new temporary folder each time it starts
/// (<c>$APPDIR</c>) and unmounts it when its process exits, so nothing that outlives this run (a login item, a menu entry)
/// may point inside it: they point at the <c>.AppImage</c> file (<c>$APPIMAGE</c>), whose <c>AppRun</c> starts the agent
/// when the first argument is <see cref="AgentArgument"/>.
/// </summary>
public static class AppImage
{
    /// <summary>The first argument that makes the AppImage start the agent instead of the app (<c>packaging/linux/AppRun</c>).</summary>
    public const string AgentArgument = "agent";

    /// <summary>
    /// The <c>.AppImage</c> file this process runs from, or null when it doesn't: <paramref name="appImage"/> only counts
    /// when it's an absolute path and <paramref name="baseDirectory"/> is inside <paramref name="appDir"/> (a process
    /// started from an AppImage's terminal inherits both variables without running from it).
    /// </summary>
    public static string? Of(string? appImage, string? appDir, string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(baseDirectory);
        if (appImage is not { Length: > 0 } || appDir is not { Length: > 0 } || !Path.IsPathFullyQualified(appImage) || !Path.IsPathFullyQualified(appDir))
        {
            return null;
        }

        var mount = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDir)) + Path.DirectorySeparatorChar;
        var here = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)) + Path.DirectorySeparatorChar;
        return here.StartsWith(mount, StringComparison.Ordinal) ? appImage : null;
    }

    /// <summary>For this process (Linux only).</summary>
    public static string? Current() => OperatingSystem.IsLinux()
        ? Of(Environment.GetEnvironmentVariable("APPIMAGE"), Environment.GetEnvironmentVariable("APPDIR"), AppContext.BaseDirectory)
        : null;
}

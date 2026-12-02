using System.Runtime.Versioning;
using Microsoft.Win32;

namespace DataSynx.Agent.Daemon;

/// <summary>
/// The app as the handler of <c>datasynx:</c> links on Windows (F-8.10), for the current user only:
/// <c>HKEY_CURRENT_USER\Software\Classes\datasynx</c>, with <c>shell\open\command</c> running the app with the link.
/// Rewritten whenever the app starts from somewhere else, so a moved or updated app keeps opening links.
/// </summary>
/// <param name="classesKey">The key under HKEY_CURRENT_USER that holds the user's classes (tests: a scratch key).</param>
public sealed class WindowsLinkHandler(string classesKey = WindowsLinkHandler.UserClasses)
{
    /// <summary>The current user's classes.</summary>
    public const string UserClasses = @"Software\Classes";

    /// <summary>The scheme.</summary>
    public const string Scheme = "datasynx";

    /// <summary>The command Windows runs for a link: the app, then the link (<c>%1</c>).</summary>
    public static string CommandFor(string appPath) => WindowsCommandLine.Join([appPath, "%1"]);

    /// <summary>The registered command, or null.</summary>
    [SupportedOSPlatform("windows")]
    public string? Command
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"{classesKey}\{Scheme}\shell\open\command");
            return key?.GetValue(null) as string;
        }
    }

    /// <summary>Makes the app at <paramref name="appPath"/> the handler. Returns whether anything changed.</summary>
    [SupportedOSPlatform("windows")]
    public bool Register(string appPath, string? iconPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(appPath);
        if (!Path.IsPathFullyQualified(appPath))
        {
            throw new ArgumentException("The app's path must be a full path.", nameof(appPath));
        }

        var command = CommandFor(appPath);
        var icon = iconPath is { Length: > 0 } && Path.IsPathFullyQualified(iconPath) && iconPath.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)
            ? WindowsCommandLine.Quote(iconPath)
            : WindowsCommandLine.Quote(appPath) + ",0"; // the icon inside the app's .exe
        using var scheme = Registry.CurrentUser.CreateSubKey($@"{classesKey}\{Scheme}", writable: true);
        var changed = Set(scheme, null, "URL:DataSynx link") | Set(scheme, "URL Protocol", string.Empty);
        using (var defaultIcon = scheme.CreateSubKey("DefaultIcon", writable: true))
        {
            changed |= Set(defaultIcon, null, icon);
        }

        using (var open = scheme.CreateSubKey(@"shell\open\command", writable: true))
        {
            changed |= Set(open, null, command);
        }

        return changed;
    }

    /// <summary>Removes the handler (if it's there).</summary>
    [SupportedOSPlatform("windows")]
    public void Unregister() => Registry.CurrentUser.DeleteSubKeyTree($@"{classesKey}\{Scheme}", throwOnMissingSubKey: false);

    [SupportedOSPlatform("windows")]
    private static bool Set(RegistryKey key, string? name, string value)
    {
        if (key.GetValue(name) as string == value)
        {
            return false;
        }

        key.SetValue(name, value, RegistryValueKind.String);
        return true;
    }
}

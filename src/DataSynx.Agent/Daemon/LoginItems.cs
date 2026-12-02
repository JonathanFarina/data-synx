using System.Runtime.Versioning;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace DataSynx.Agent.Daemon;

/// <summary>
/// Starting at login (F-8.4, F-8.10): a LaunchAgent on macOS (<c>~/Library/LaunchAgents</c>), an XDG autostart entry on
/// Linux (<c>~/.config/autostart</c>), and a value under the current user's <c>Run</c> key on Windows; one for the agent
/// (<c>serve</c>) and, when the app's path is known, one for the app (<c>--background</c>: just the menu-bar / tray icon).
/// </summary>
/// <param name="home">The user's home folder (tests: a temporary one).</param>
/// <param name="windowsRunKey">The key under HKEY_CURRENT_USER that Windows starts programs from (tests: a scratch key).</param>
public sealed class LoginItems(string home, string windowsRunKey = LoginItems.WindowsRunKey)
{
    /// <summary>Where Windows looks for the current user's programs to start at login.</summary>
    public const string WindowsRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>The agent's LaunchAgent label / autostart file name.</summary>
    public const string AgentId = "com.datasynx.agent";

    /// <summary>The app's.</summary>
    public const string AppId = "com.datasynx.app";

    /// <summary>For the current user.</summary>
    public static LoginItems ForCurrentUser() => new(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>Where an item's file goes on this platform.</summary>
    public string PathOf(string id) => OperatingSystem.IsMacOS()
        ? Path.Combine(home, "Library", "LaunchAgents", id + ".plist")
        : Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } config && home == Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ? config : Path.Combine(home, ".config"), "autostart", id + ".desktop");

    /// <summary>Writes (or removes) the items.</summary>
    /// <param name="enabled">Start at login.</param>
    /// <param name="agent">The agent's command: the executable, then its arguments before <c>serve</c>.</param>
    /// <param name="dataDirectory">The agent's data folder.</param>
    /// <param name="appPath">The app's executable, if known.</param>
    public void Apply(bool enabled, IReadOnlyList<string> agent, string dataDirectory, string? appPath)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (OperatingSystem.IsWindows())
        {
            WriteRun(AgentId, enabled ? [.. agent, "serve", "--data", dataDirectory] : null);
            WriteRun(AppId, enabled && appPath is { Length: > 0 } ? [appPath, "--background"] : null);
            return;
        }

        Write(AgentId, "DataSynx sync agent", enabled ? [.. agent, "serve", "--data", dataDirectory] : null);
        Write(AppId, "DataSynx", enabled && appPath is { Length: > 0 } ? [appPath, "--background"] : null);
    }

    /// <summary>Whether the agent's item is there.</summary>
    public bool Enabled => OperatingSystem.IsWindows() ? RunCommand(AgentId) is not null : File.Exists(PathOf(AgentId));

    /// <summary>The command line Windows runs at login for an item, or null (Windows only).</summary>
    [SupportedOSPlatform("windows")]
    public string? RunCommand(string id)
    {
        using var key = Registry.CurrentUser.OpenSubKey(windowsRunKey);
        return key?.GetValue(id) as string;
    }

    [SupportedOSPlatform("windows")]
    private void WriteRun(string id, IReadOnlyList<string>? command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(windowsRunKey, writable: true);
        if (command is null)
        {
            key.DeleteValue(id, throwOnMissingValue: false);
        }
        else
        {
            key.SetValue(id, WindowsCommandLine.Join(command), RegistryValueKind.String);
        }
    }

    private void Write(string id, string name, IReadOnlyList<string>? command)
    {
        var path = PathOf(id);
        if (command is null)
        {
            File.Delete(path);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var text = OperatingSystem.IsMacOS() ? Plist(id, command) : Desktop(name, command);
        var temp = path + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>A LaunchAgent: run at load, not kept alive (quitting the app or signing out is respected).</summary>
    public static string Plist(string label, IReadOnlyList<string> command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var args = string.Concat(command.Select(a => $"\n        <string>{SecurityElement.Escape(a)}</string>"));
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>Label</key>
                <string>{SecurityElement.Escape(label)}</string>
                <key>ProgramArguments</key>
                <array>{args}
                </array>
                <key>RunAtLoad</key>
                <true/>
                <key>ProcessType</key>
                <string>Interactive</string>
            </dict>
            </plist>

            """;
    }

    /// <summary>An XDG autostart entry, with each argument quoted as the Desktop Entry spec asks.</summary>
    public static string Desktop(string name, IReadOnlyList<string> command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return $"""
            [Desktop Entry]
            Type=Application
            Name={name}
            Exec={string.Join(' ', command.Select(Quote))}
            Terminal=false
            NoDisplay=true
            X-GNOME-Autostart-enabled=true

            """;
    }

    /// <summary>Quotes an Exec argument: inside double quotes, with <c>"</c>, <c>`</c>, <c>$</c> and <c>\</c> escaped (and <c>%</c> doubled).</summary>
    public static string Quote(string arg)
    {
        ArgumentNullException.ThrowIfNull(arg);
        var escaped = new StringBuilder(arg.Length + 2).Append('"');
        foreach (var c in arg)
        {
            switch (c)
            {
                case '\\':
                    escaped.Append(@"\\\\"); // two backslashes at the Exec level, each written as two in the file
                    break;
                case '"' or '`' or '$':
                    escaped.Append(@"\\").Append(c);
                    break;
                case '%':
                    escaped.Append("%%");
                    break;
                case '\n' or '\r':
                    throw new ArgumentException("An argument can't contain a line break.", nameof(arg));
                default:
                    escaped.Append(c);
                    break;
            }
        }

        return escaped.Append('"').ToString();
    }

    /// <summary>
    /// How this agent was started: the executable (and the assembly, under <c>dotnet</c>); from an AppImage, the
    /// <c>.AppImage</c> file and <see cref="AppImage.AgentArgument"/> (its mount is gone at the next login, F-8.17).
    /// </summary>
    public static IReadOnlyList<string> CurrentAgentCommand() => CommandFor(AppImage.Current());

    internal static IReadOnlyList<string> CommandFor(string? appImage)
    {
        if (appImage is not null)
        {
            return [appImage, AppImage.AgentArgument];
        }

        var process = Environment.ProcessPath ?? throw new InvalidOperationException("The agent's executable isn't known.");
        return Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? [process, typeof(LoginItems).Assembly.Location]
            : [process];
    }
}

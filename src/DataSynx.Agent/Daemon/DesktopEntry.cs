using System.Text;

namespace DataSynx.Agent.Daemon;

/// <summary>
/// The app in a Linux desktop's menus, and as the handler of <c>datasynx:</c> links (F-8.15): a Desktop Entry in
/// <c>$XDG_DATA_HOME/applications</c> and the <c>x-scheme-handler/datasynx</c> default in <c>$XDG_CONFIG_HOME/mimeapps.list</c>.
/// A package that installs its own entry system-wide wins: then only the link default is set (to that entry).
/// </summary>
public sealed class DesktopEntry(string dataHome, string configHome, IReadOnlyList<string> systemDataDirs)
{
    /// <summary>The entry's file name (its desktop file ID).</summary>
    public const string FileName = LoginItems.AppId + ".desktop";

    /// <summary>The largest icon file copied (the app's is under 10 KB).</summary>
    public const int MaxIconBytes = 1 << 20;

    /// <summary>The MIME type desktops use for a URL scheme's handler.</summary>
    public const string SchemeType = "x-scheme-handler/datasynx";

    /// <summary>For the current user, from the XDG variables (and their defaults).</summary>
    public static DesktopEntry ForCurrentUser()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
        return new DesktopEntry(
            Env("XDG_DATA_HOME") ?? Path.Combine(home, ".local", "share"),
            Env("XDG_CONFIG_HOME") ?? Path.Combine(home, ".config"),
            (Env("XDG_DATA_DIRS") ?? "/usr/local/share:/usr/share").Split(':', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>The user's entry.</summary>
    public string EntryPath => Path.Combine(dataHome, "applications", FileName);

    /// <summary>The user's MIME defaults.</summary>
    public string MimeAppsPath => Path.Combine(configHome, "mimeapps.list");

    /// <summary>
    /// The user's copy of the app's icon, which the entry names: the app's own copy may vanish when it quits (an
    /// AppImage's mount, F-8.17) or move with it.
    /// </summary>
    public string IconCopyPath => Path.Combine(dataHome, "icons", "hicolor", "256x256", "apps", LoginItems.AppId + ".png");

    /// <summary>Whether a package installed the entry system-wide.</summary>
    public bool InstalledSystemWide => systemDataDirs.Any(d => File.Exists(Path.Combine(d, "applications", FileName)));

    /// <summary>
    /// Writes the entry for the app at <paramref name="appPath"/> (unless a package installed one), with a copy of the
    /// icon at <paramref name="iconPath"/> (a 256×256 PNG) if it's there, and makes it the <c>datasynx:</c> handler.
    /// Returns whether anything changed.
    /// </summary>
    public bool Register(string appPath, string? iconPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(appPath);
        if (!Path.IsPathRooted(appPath))
        {
            throw new ArgumentException("The app's path must be absolute.", nameof(appPath));
        }

        var changed = false;
        if (!InstalledSystemWide)
        {
            string? icon = null;
            if (iconPath is { Length: > 0 } && Path.IsPathFullyQualified(iconPath) && new FileInfo(iconPath) is { Exists: true, Length: <= MaxIconBytes })
            {
                changed |= WriteIfChanged(IconCopyPath, File.ReadAllBytes(iconPath));
                icon = IconCopyPath;
            }

            changed |= WriteIfChanged(EntryPath, Entry(appPath, icon));
        }

        var mimeApps = File.Exists(MimeAppsPath) ? File.ReadAllText(MimeAppsPath) : string.Empty;
        changed |= WriteIfChanged(MimeAppsPath, WithDefault(mimeApps, SchemeType, FileName));
        return changed;
    }

    /// <summary>The app's Desktop Entry: in the menus, opening <c>datasynx:</c> links (<c>%u</c>).</summary>
    public static string Entry(string appPath, string? iconPath)
    {
        ArgumentNullException.ThrowIfNull(appPath);
        var icon = iconPath is { Length: > 0 } && !iconPath.Contains('\n', StringComparison.Ordinal) ? iconPath : "folder-sync";
        return $"""
            [Desktop Entry]
            Type=Application
            Name=DataSynx
            GenericName=File sync
            Comment=End-to-end encrypted file sync
            Exec={LoginItems.Quote(appPath)} %u
            Icon={icon}
            Terminal=false
            Categories=Network;FileTransfer;
            MimeType={SchemeType};
            StartupWMClass=DataSynx
            Keywords=sync;files;share;encrypted;

            """;
    }

    /// <summary>
    /// <paramref name="mimeApps"/> with <paramref name="type"/>'s default set to <paramref name="desktopId"/> under
    /// <c>[Default Applications]</c> (added if missing); every other line kept as it was.
    /// </summary>
    public static string WithDefault(string mimeApps, string type, string desktopId)
    {
        ArgumentNullException.ThrowIfNull(mimeApps);
        var lines = mimeApps.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var line = $"{type}={desktopId};";
        var section = lines.FindIndex(l => l.Trim() == "[Default Applications]");
        if (section < 0)
        {
            if (lines.Count > 0 && lines[^1].Trim().Length > 0)
            {
                lines.Add(string.Empty);
            }

            lines.Add("[Default Applications]");
            lines.Add(line);
            return string.Join('\n', lines) + "\n";
        }

        var end = lines.FindIndex(section + 1, l => l.TrimStart().StartsWith('['));
        end = end < 0 ? lines.Count : end;
        var existing = lines.FindIndex(section + 1, end - section - 1, l => l.Split('=', 2)[0].Trim() == type);
        if (existing >= 0)
        {
            lines[existing] = line;
        }
        else
        {
            // After the section's last entry, before any blank lines that separate it from the next.
            var at = end;
            while (at > section + 1 && lines[at - 1].Trim().Length == 0)
            {
                at--;
            }

            lines.Insert(at, line);
        }

        return string.Join('\n', lines) + "\n";
    }

    private static bool WriteIfChanged(string path, string text) => WriteIfChanged(path, new UTF8Encoding(false).GetBytes(text));

    private static bool WriteIfChanged(string path, byte[] bytes)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
        return true;
    }
}

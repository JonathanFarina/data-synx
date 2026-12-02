using System.Runtime.Versioning;
using Microsoft.Win32;

namespace DataSynx.Agent.Daemon;

/// <summary>
/// DataSynx in Windows Explorer (F-8.11, D-75), for the current user and without a signed package:
/// <list type="bullet">
///   <item>the sync folder in the navigation pane, like OneDrive's (a shell folder pinned to the namespace tree, whose
///   target is the sync folder);</item>
///   <item>right-click items inside the sync folder: "Share with DataSynx…" (folders), "Copy DataSynx link…" and
///   "DataSynx version history" (files), each running the app with the item's path. On Windows 11 they're under
///   "Show more options": the top-level menu needs a signed package.</item>
/// </list>
/// Everything lives under HKEY_CURRENT_USER and is rewritten whenever the app or the folder moves;
/// <see cref="Unregister"/> (and the uninstaller) removes it.
/// </summary>
/// <param name="classesKey">The user's classes (tests: a scratch key).</param>
/// <param name="explorerKey">Explorer's per-user settings (tests: a scratch key).</param>
public sealed class WindowsExplorer(string classesKey = @"Software\Classes", string explorerKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer")
{
    /// <summary>The navigation-pane entry's class ID: fixed, so every registration replaces the last.</summary>
    public const string NavigationClsid = "{E66EFF5E-930C-47A0-A5FF-D95379A29297}";

    /// <summary>The right-click items: key name, label, where they apply, the app's option.</summary>
    public static readonly IReadOnlyList<(string Key, string Label, string Target, string Option)> Verbs =
    [
        ("DataSynx.Share", "Share with DataSynx…", "Directory", "--share"),
        ("DataSynx.Link", "Copy DataSynx link…", "*", "--link"),
        ("DataSynx.History", "DataSynx version history", "*", "--history"),
    ];

    /// <summary>Explorer's condition for "inside this folder" (Advanced Query Syntax: the item's path starts with it).</summary>
    public static string AppliesTo(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        return $"System.ItemPathDisplay:~<\"{folder.TrimEnd('\\')}\\\"";
    }

    /// <summary>Registers the app at <paramref name="appPath"/> for the sync folder <paramref name="syncFolder"/>.</summary>
    [SupportedOSPlatform("windows")]
    public void Register(string appPath, string syncFolder)
    {
        foreach (var (path, what) in new[] { (appPath, "app"), (syncFolder, "sync folder") })
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || path.Contains('"', StringComparison.Ordinal))
            {
                throw new ArgumentException($"The {what}'s path must be a full path.", what == "app" ? nameof(appPath) : nameof(syncFolder));
            }
        }

        var icon = WindowsCommandLine.Quote(appPath) + ",0";

        // The navigation pane: a shell folder (shell32's delegate folder) whose target is the sync folder.
        using (var clsid = Registry.CurrentUser.CreateSubKey($@"{classesKey}\CLSID\{NavigationClsid}", writable: true))
        {
            clsid.SetValue(null, "DataSynx");
            clsid.SetValue("System.IsPinnedToNameSpaceTree", 1, RegistryValueKind.DWord);
            clsid.SetValue("SortOrderIndex", 0x42, RegistryValueKind.DWord);
            using (var k = clsid.CreateSubKey("DefaultIcon"))
            {
                k.SetValue(null, icon);
            }

            using (var k = clsid.CreateSubKey("InProcServer32"))
            {
                k.SetValue(null, @"%SystemRoot%\system32\shell32.dll", RegistryValueKind.ExpandString);
            }

            using (var k = clsid.CreateSubKey("Instance"))
            {
                k.SetValue("CLSID", "{0E5AAE11-A475-4c5b-AB00-C66DE400274E}"); // the shell's folder-shortcut object
                using var bag = k.CreateSubKey("InitPropertyBag");
                bag.SetValue("Attributes", 0x11, RegistryValueKind.DWord); // FILE_ATTRIBUTE_READONLY | DIRECTORY
                bag.SetValue("TargetFolderPath", syncFolder, RegistryValueKind.ExpandString);
            }

            using (var k = clsid.CreateSubKey("ShellFolder"))
            {
                k.SetValue("FolderValueFlags", 0x28, RegistryValueKind.DWord);
                k.SetValue("Attributes", unchecked((int)0xF080004D), RegistryValueKind.DWord);
            }
        }

        using (var ns = Registry.CurrentUser.CreateSubKey($@"{explorerKey}\Desktop\NameSpace\{NavigationClsid}", writable: true))
        {
            ns.SetValue(null, "DataSynx");
        }

        using (var hide = Registry.CurrentUser.CreateSubKey($@"{explorerKey}\HideDesktopIcons\NewStartPanel", writable: true))
        {
            hide.SetValue(NavigationClsid, 1, RegistryValueKind.DWord); // in the pane, not as a desktop icon
        }

        // The right-click items, only inside the sync folder.
        foreach (var (key, label, target, option) in Verbs)
        {
            using var verb = Registry.CurrentUser.CreateSubKey($@"{classesKey}\{target}\shell\{key}", writable: true);
            verb.SetValue("MUIVerb", label);
            verb.SetValue("Icon", icon);
            verb.SetValue("AppliesTo", AppliesTo(syncFolder));
            using var command = verb.CreateSubKey("command");
            command.SetValue(null, WindowsCommandLine.Join([appPath, option, "%1"]));
        }
    }

    /// <summary>Removes everything <see cref="Register"/> wrote (what isn't there is skipped).</summary>
    [SupportedOSPlatform("windows")]
    public void Unregister()
    {
        Registry.CurrentUser.DeleteSubKeyTree($@"{classesKey}\CLSID\{NavigationClsid}", throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree($@"{explorerKey}\Desktop\NameSpace\{NavigationClsid}", throwOnMissingSubKey: false);
        using (var hide = Registry.CurrentUser.OpenSubKey($@"{explorerKey}\HideDesktopIcons\NewStartPanel", writable: true))
        {
            hide?.DeleteValue(NavigationClsid, throwOnMissingValue: false);
        }

        foreach (var (key, _, target, _) in Verbs)
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"{classesKey}\{target}\shell\{key}", throwOnMissingSubKey: false);
        }
    }

    /// <summary>The registered target folder of the navigation-pane entry, or null.</summary>
    [SupportedOSPlatform("windows")]
    public string? NavigationTarget
    {
        get
        {
            using var bag = Registry.CurrentUser.OpenSubKey($@"{classesKey}\CLSID\{NavigationClsid}\Instance\InitPropertyBag");
            return bag?.GetValue("TargetFolderPath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
    }
}

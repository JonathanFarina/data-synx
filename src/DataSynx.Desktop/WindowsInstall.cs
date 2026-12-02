using System.Runtime.Versioning;
using Microsoft.Win32;

namespace DataSynx.Desktop;

/// <summary>
/// What the Windows installer (Velopack, F-8.16) asks of the app. Uninstalling removes what DataSynx registered for this
/// user, so nothing is left pointing at a deleted program: the login items, the <c>datasynx:</c> link handler, and
/// Explorer's navigation-pane entry and right-click items (F-8.11; the agent writes them: the keys here match its). It
/// never touches the sync folder or the agent's data (GUARDRAILS G2): reinstalling picks up where it left off.
/// </summary>
internal static class WindowsInstall
{
    /// <summary>The values under the current user's Run key the agent writes (LoginItems.AgentId and AppId).</summary>
    internal static readonly string[] RunValues = ["com.datasynx.agent", "com.datasynx.app"];

    /// <summary>Explorer's navigation-pane entry (WindowsExplorer.NavigationClsid in the agent).</summary>
    internal const string NavigationClsid = "{E66EFF5E-930C-47A0-A5FF-D95379A29297}";

    /// <summary>Explorer's right-click items: where each is registered, and its key (WindowsExplorer.Verbs).</summary>
    internal static readonly (string Target, string Key)[] Verbs = [("Directory", "DataSynx.Share"), ("*", "DataSynx.Link"), ("*", "DataSynx.History")];

    /// <summary>Removes the registrations (keys under HKEY_CURRENT_USER: tests pass scratch ones).</summary>
    [SupportedOSPlatform("windows")]
    internal static void RemoveRegistrations(
        string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run",
        string linkKey = @"Software\Classes\datasynx",
        string classesKey = @"Software\Classes",
        string explorerKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer")
    {
        using (var run = Registry.CurrentUser.OpenSubKey(runKey, writable: true))
        {
            foreach (var value in RunValues)
            {
                run?.DeleteValue(value, throwOnMissingValue: false);
            }
        }

        Registry.CurrentUser.DeleteSubKeyTree(linkKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree($@"{classesKey}\CLSID\{NavigationClsid}", throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree($@"{explorerKey}\Desktop\NameSpace\{NavigationClsid}", throwOnMissingSubKey: false);
        using (var hide = Registry.CurrentUser.OpenSubKey($@"{explorerKey}\HideDesktopIcons\NewStartPanel", writable: true))
        {
            hide?.DeleteValue(NavigationClsid, throwOnMissingValue: false);
        }

        foreach (var (target, key) in Verbs)
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"{classesKey}\{target}\shell\{key}", throwOnMissingSubKey: false);
        }
    }
}

using System.Runtime.Versioning;
using Microsoft.Win32;

namespace DataSynx.Desktop;

/// <summary>
/// What the Windows installer (Velopack, F-8.16) asks of the app. Uninstalling removes what DataSynx registered for this
/// user, so nothing is left pointing at a deleted program: the login items and the <c>datasynx:</c> link handler. It
/// never touches the sync folder or the agent's data (GUARDRAILS G2): reinstalling picks up where it left off.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsInstall
{
    /// <summary>The values under the current user's Run key the agent writes (LoginItems.AgentId and AppId).</summary>
    internal static readonly string[] RunValues = ["com.datasynx.agent", "com.datasynx.app"];

    /// <summary>Removes the registrations (keys under HKEY_CURRENT_USER: tests pass scratch ones).</summary>
    internal static void RemoveRegistrations(string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run", string linkKey = @"Software\Classes\datasynx")
    {
        using (var run = Registry.CurrentUser.OpenSubKey(runKey, writable: true))
        {
            foreach (var value in RunValues)
            {
                run?.DeleteValue(value, throwOnMissingValue: false);
            }
        }

        Registry.CurrentUser.DeleteSubKeyTree(linkKey, throwOnMissingSubKey: false);
    }
}

using System.Runtime.Versioning;
using DataSynx.Agent.Daemon;
using Microsoft.Win32;

namespace DataSynx.Agent.Tests;

/// <summary>F-8.11: DataSynx in Explorer's navigation pane and right-click menu. Scratch keys, never the user's own.</summary>
public sealed class WindowsExplorerTests : IDisposable
{
    private readonly string _root = @"Software\DataSynx.Tests\" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _data = Path.Combine(Path.GetTempPath(), "dsx-explorer-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
        }

        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    [Fact]
    public void The_menu_items_apply_only_inside_the_sync_folder() =>
        Assert.Equal("System.ItemPathDisplay:~<\"C:\\Users\\Jo Smith\\DataSynx\\\"", WindowsExplorer.AppliesTo(@"C:\Users\Jo Smith\DataSynx\")); // a prefix ending in "\": not DataSynx2

    [Fact]
    public void The_folder_is_in_the_navigation_pane_and_the_items_run_the_app_and_all_of_it_goes_again()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The Windows registry.");
        if (OperatingSystem.IsWindows())
        {
            Run();
        }
    }

    [SupportedOSPlatform("windows")]
    private void Run()
    {
        var explorer = new WindowsExplorer(_root + @"\Classes", _root + @"\Explorer");
        var app = @"C:\Users\Jo Smith\AppData\Local\DataSynxClient\current\DataSynx.exe";
        explorer.Register(app, @"C:\Users\Jo Smith\DataSynx");
        Assert.Equal(@"C:\Users\Jo Smith\DataSynx", explorer.NavigationTarget);
        using (var clsid = Registry.CurrentUser.OpenSubKey($@"{_root}\Classes\CLSID\{WindowsExplorer.NavigationClsid}")!)
        {
            Assert.Equal(1, clsid.GetValue("System.IsPinnedToNameSpaceTree"));
            Assert.Equal("DataSynx", clsid.GetValue(null));
        }

        Assert.NotNull(Registry.CurrentUser.OpenSubKey($@"{_root}\Explorer\Desktop\NameSpace\{WindowsExplorer.NavigationClsid}"));
        foreach (var (key, label, target, option) in WindowsExplorer.Verbs)
        {
            using var verb = Registry.CurrentUser.OpenSubKey($@"{_root}\Classes\{target}\shell\{key}")!;
            Assert.Equal(label, verb.GetValue("MUIVerb"));
            Assert.Equal(WindowsExplorer.AppliesTo(@"C:\Users\Jo Smith\DataSynx"), verb.GetValue("AppliesTo"));
            using var command = verb.OpenSubKey("command")!;
            Assert.Equal($"\"{app}\" \"{option}\" \"%1\"", command.GetValue(null));
        }

        // The folder moves: everything points at the new place.
        explorer.Register(app, @"D:\Sync\DataSynx");
        Assert.Equal(@"D:\Sync\DataSynx", explorer.NavigationTarget);
        Assert.Throws<ArgumentException>(() => explorer.Register("DataSynx.exe", @"D:\Sync\DataSynx"));
        Assert.Throws<ArgumentException>(() => explorer.Register(app, "DataSynx"));

        explorer.Unregister();
        Assert.Null(explorer.NavigationTarget);
        Assert.Null(Registry.CurrentUser.OpenSubKey($@"{_root}\Explorer\Desktop\NameSpace\{WindowsExplorer.NavigationClsid}"));
        foreach (var (key, _, target, _) in WindowsExplorer.Verbs)
        {
            Assert.Null(Registry.CurrentUser.OpenSubKey($@"{_root}\Classes\{target}\shell\{key}"));
        }
    }

    [Fact]
    public void The_agent_refreshes_explorer_once_it_knows_both_the_app_and_the_folder()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The Windows registry.");
        if (OperatingSystem.IsWindows())
        {
            Refresh();
        }
    }

    [SupportedOSPlatform("windows")]
    private void Refresh()
    {
        Directory.CreateDirectory(_data);
        var explorer = new WindowsExplorer(_root + @"\Classes", _root + @"\Explorer");
        new AgentSettings { Folder = @"C:\Users\Jo\DataSynx" }.Save(_data);
        AgentPreferences.RefreshExplorer(_data, explorer);
        Assert.Null(explorer.NavigationTarget); // no app yet
        (AgentSettings.Load(_data) with { AppPath = @"C:\Apps\DataSynx.exe" }).Save(_data);
        AgentPreferences.RefreshExplorer(_data, explorer);
        Assert.Equal(@"C:\Users\Jo\DataSynx", explorer.NavigationTarget);
    }
}

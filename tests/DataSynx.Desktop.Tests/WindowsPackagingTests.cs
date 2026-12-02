using System.Runtime.Versioning;
using System.Text.Json;
using DataSynx.Desktop.Agent;
using Microsoft.Win32;

namespace DataSynx.Desktop.Tests;

/// <summary>
/// F-8.16 (D-75): the Windows packages keep their properties. packaging/windows/check-windows.ps1 installs, runs and
/// uninstalls them for real on Windows (windows.yml, release.yml); these catch a change that would weaken them first.
/// </summary>
public sealed class WindowsPackagingTests : IDisposable
{
    private readonly string _root = @"Software\DataSynx.Tests\" + Guid.NewGuid().ToString("N")[..8];

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
        }
    }

    private static string Repo()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "DataSynx.slnx")))
            {
                return d.FullName;
            }
        }

        throw new InvalidOperationException("The repository wasn't found above " + AppContext.BaseDirectory);
    }

    private static string Read(params string[] path) => File.ReadAllText(Path.Combine([Repo(), .. path]));

    [Fact]
    public void The_installer_never_installs_into_the_agents_data_folder()
    {
        // The agent keeps its data in %LOCALAPPDATA%\DataSynx, and Velopack installs to %LOCALAPPDATA%\<packId>, deleting
        // that folder on uninstall: the two must differ, or uninstalling would delete the agent's data (G2).
        var script = Read("packaging", "windows", "make-windows.sh");
        Assert.Contains("--packId DataSynxClient ", script, StringComparison.Ordinal);
        Assert.DoesNotContain("--packId DataSynx ", script, StringComparison.Ordinal);
        Assert.Equal("DataSynx", Path.GetFileName(DataSynx.Desktop.Agent.AgentLocation.DefaultDataDirectory()));
        Assert.Contains("DataSynx-Client-$version-windows-$short-Setup.exe", script, StringComparison.Ordinal);
        Assert.Contains("DataSynx-Client-$version-windows-$short.zip", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_packing_tool_matches_the_library_the_app_uses()
    {
        using var tools = JsonDocument.Parse(Read(".config", "dotnet-tools.json"));
        var vpk = tools.RootElement.GetProperty("tools").GetProperty("vpk").GetProperty("version").GetString();
        Assert.Contains($"<PackageVersion Include=\"Velopack\" Version=\"{vpk}\" />", Read("Directory.Packages.props"), StringComparison.Ordinal);
    }

    [Fact]
    public void Releases_carry_both_windows_architectures_installed_and_run_on_their_own_machines()
    {
        var workflow = Read(".github", "workflows", "release.yml");
        Assert.Contains("packaging/windows/make-windows.sh ${{ matrix.rid }}", workflow, StringComparison.Ordinal);
        Assert.Contains("packaging/windows/check-windows.ps1", workflow, StringComparison.Ordinal);
        Assert.Contains("windows-11-arm", workflow, StringComparison.Ordinal);
        Assert.Contains("*.exe *.zip", workflow, StringComparison.Ordinal); // in SHA256SUMS and the draft
        var check = Read("packaging", "windows", "check-windows.ps1");
        Assert.Contains("the agent's data was removed", check, StringComparison.Ordinal);
        Assert.Contains("a login item was left behind", check, StringComparison.Ordinal);
    }

    [Fact]
    public void Uninstalling_removes_only_what_DataSynx_registered()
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
        var run = _root + @"\Run";
        var link = _root + @"\Classes\datasynx";
        using (var key = Registry.CurrentUser.CreateSubKey(run))
        {
            key.SetValue("com.datasynx.agent", "\"C:\\x\\datasynx-agent.exe\" \"serve\"");
            key.SetValue("com.datasynx.app", "\"C:\\x\\DataSynx.exe\" \"--background\"");
            key.SetValue("SomeoneElse", "\"C:\\other\\app.exe\"");
        }

        using (var key = Registry.CurrentUser.CreateSubKey(link + @"\shell\open\command"))
        {
            key.SetValue(null, "\"C:\\x\\DataSynx.exe\" \"%1\"");
        }

        WindowsInstall.RemoveRegistrations(run, link);
        using (var key = Registry.CurrentUser.OpenSubKey(run)!)
        {
            Assert.Null(key.GetValue("com.datasynx.agent"));
            Assert.Null(key.GetValue("com.datasynx.app"));
            Assert.Equal("\"C:\\other\\app.exe\"", key.GetValue("SomeoneElse")); // other programs' entries stay
        }

        Assert.Null(Registry.CurrentUser.OpenSubKey(link));
        WindowsInstall.RemoveRegistrations(run, link); // again: nothing there, no error

        // Explorer's entries, as the agent writes them (F-8.11): all gone, other programs' left alone.
        var classes = _root + @"\Classes";
        var explorerKey = _root + @"\Explorer";
        new DataSynx.Agent.Daemon.WindowsExplorer(classes, explorerKey).Register(@"C:\x\DataSynx.exe", @"C:\Users\Jo\DataSynx");
        using (var other = Registry.CurrentUser.CreateSubKey($@"{classes}\Directory\shell\OtherApp"))
        {
            other.SetValue("MUIVerb", "Other");
        }

        WindowsInstall.RemoveRegistrations(run, link, classes, explorerKey);
        Assert.Null(new DataSynx.Agent.Daemon.WindowsExplorer(classes, explorerKey).NavigationTarget);
        Assert.Null(Registry.CurrentUser.OpenSubKey($@"{explorerKey}\Desktop\NameSpace\{WindowsInstall.NavigationClsid}"));
        foreach (var (target, key) in WindowsInstall.Verbs)
        {
            Assert.Null(Registry.CurrentUser.OpenSubKey($@"{classes}\{target}\shell\{key}"));
        }

        Assert.NotNull(Registry.CurrentUser.OpenSubKey($@"{classes}\Directory\shell\OtherApp"));
    }

    [Fact]
    public void The_uninstaller_removes_the_same_explorer_entries_the_agent_writes()
    {
        Assert.Equal(DataSynx.Agent.Daemon.WindowsExplorer.NavigationClsid, WindowsInstall.NavigationClsid);
        Assert.Equal([.. DataSynx.Agent.Daemon.WindowsExplorer.Verbs.Select(v => (v.Target, v.Key))], WindowsInstall.Verbs);
    }

    [Theory]
    [InlineData("--share", @"C:\Users\Jo Smith\DataSynx\Projects & Plans", "share")]
    [InlineData("--link", @"C:\Users\Jo\DataSynx\notes #1.txt", "link")]
    [InlineData("--history", @"C:\Users\Jo\DataSynx\100% done.docx", "history")]
    public void Explorers_raw_paths_reach_the_app_whole(string option, string path, string action)
    {
        var options = StartupOptions.Parse(["--background", option, path]);
        var only = Assert.Single(options.Links);
        Assert.StartsWith($"datasynx://{action}?path=", only, StringComparison.Ordinal);
        var parsed = DataSynx.Desktop.ViewModels.AppLink.Parse(only);
        Assert.Equal(path, parsed.Value);
        Assert.True(options.Background);
        Assert.Empty(StartupOptions.Parse([option]).Links); // no path: nothing
    }
}

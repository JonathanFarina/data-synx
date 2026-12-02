using System.Runtime.Versioning;
using System.Text.Json;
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
    }
}

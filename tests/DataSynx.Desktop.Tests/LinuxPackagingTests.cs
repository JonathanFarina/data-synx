using System.Diagnostics;
using System.IO.Pipes;
using DataSynx.Desktop.Agent;

namespace DataSynx.Desktop.Tests;

/// <summary>
/// The Linux packages (F-8.17): the app finds and starts the agent the way the packages lay it out, keeps its open files
/// to itself, and the scripts agree with the code. packaging/linux/check-linux.sh runs the built packages for real.
/// </summary>
public sealed class LinuxPackagingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-pkg-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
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

    [Theory]
    [InlineData("/home/me/DataSynx.AppImage", "/tmp/.mount_DataSyX1", "/tmp/.mount_DataSyX1/usr/lib/datasynx/", "/home/me/DataSynx.AppImage")]
    [InlineData("/home/me/DataSynx.AppImage", "/tmp/.mount_DataSyX1", "/home/me/DataSynx/", null)] // inherited, not running from it
    [InlineData("/home/me/DataSynx.AppImage", "/tmp/.mount_Data", "/tmp/.mount_DataSyX1/usr/lib/datasynx/", null)] // a prefix isn't a parent
    [InlineData("DataSynx.AppImage", "/tmp/.mount_DataSyX1", "/tmp/.mount_DataSyX1/usr/lib/datasynx/", null)]
    [InlineData(null, "/tmp/.mount_DataSyX1", "/tmp/.mount_DataSyX1/usr/lib/datasynx/", null)]
    [InlineData("/home/me/DataSynx.AppImage", "", "/tmp/.mount_DataSyX1/usr/lib/datasynx/", null)]
    public void Only_the_app_inside_the_mount_counts_as_running_from_the_AppImage(string? appImage, string? appDir, string baseDirectory, string? expected)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "AppImages are Linux only (and the paths here are Unix ones).");
        Assert.Equal(expected, AppImage.Of(appImage, appDir, baseDirectory));
    }

    [Fact]
    public void The_agent_is_found_as_configured_then_through_the_AppImage_then_beside_the_app_or_in_its_agent_folder()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "agent"));
        Assert.Null(AgentLauncher.AgentCommand(null, null, _dir));
        var exe = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        File.WriteAllText(Path.Combine(_dir, "agent", OperatingSystem.IsWindows() ? "datasynx-agent" : "datasynx-agent.exe"), string.Empty); // another OS's name
        Assert.Null(AgentLauncher.AgentCommand(null, null, _dir));

        var packaged = Path.Combine(_dir, "agent", "datasynx-agent" + exe); // the Linux and Windows packages' layout
        File.WriteAllText(packaged, string.Empty);
        Assert.Equal([packaged], AgentLauncher.AgentCommand(null, null, _dir));

        var beside = Path.Combine(_dir, "datasynx-agent" + exe); // a development build, the macOS bundle
        File.WriteAllText(beside, string.Empty);
        Assert.Equal([beside], AgentLauncher.AgentCommand(null, null, _dir));

        // From the AppImage: through the .AppImage file, so the agent gets a mount of its own that outlives the app's.
        Assert.Equal(["/home/me/DataSynx.AppImage", AppImage.AgentArgument], AgentLauncher.AgentCommand(null, "/home/me/DataSynx.AppImage", _dir));
        Assert.Equal(["/opt/agent"], AgentLauncher.AgentCommand("/opt/agent", "/home/me/DataSynx.AppImage", _dir));
        Assert.Equal(["/home/me/DataSynx.AppImage", AppImage.AgentArgument], AgentLauncher.AgentCommand(string.Empty, "/home/me/DataSynx.AppImage", _dir));
    }

    [Fact]
    public async Task A_program_the_app_starts_doesnt_inherit_its_open_files()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Descriptor inheritance is fixed on Linux, where the Avalonia app ships.");
        // An inheritable pipe, like the AppImage runtime's keep-alive pipe: without the fix the child holds it open.
        using var pipe = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        var fd = pipe.ClientSafePipeHandle.DangerousGetHandle().ToInt32();

        async Task<string> ChildFds(Func<ProcessStartInfo, Process?> start)
        {
            var info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardOutput = true };
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("ls /proc/self/fd");
            using var child = start(info)!;
            var output = await child.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            await child.WaitForExitAsync(TestContext.Current.CancellationToken);
            return output;
        }

        Assert.Contains(fd.ToString(System.Globalization.CultureInfo.InvariantCulture), (await ChildFds(Process.Start)).Split('\n'));
        Assert.DoesNotContain(fd.ToString(System.Globalization.CultureInfo.InvariantCulture), (await ChildFds(ChildProcess.Start)).Split('\n'));
        Assert.Equal(0, ChildProcess.CloseOnExec()); // all marked already

        // The app still uses its own descriptors as before.
        pipe.WriteByte(7);
        using var client = new AnonymousPipeClientStream(PipeDirection.In, pipe.ClientSafePipeHandle);
        Assert.Equal(7, client.ReadByte());
    }

    [Fact]
    public void The_AppImage_starts_the_agent_on_the_argument_the_code_passes_from_where_the_packages_put_it()
    {
        var appRun = Read("packaging", "linux", "AppRun");
        Assert.Equal("agent", AppImage.AgentArgument);
        Assert.Equal(AppImage.AgentArgument, DataSynx.Agent.Daemon.AppImage.AgentArgument);
        Assert.Contains($"if [ \"${{1:-}}\" = {AppImage.AgentArgument} ]; then", appRun, StringComparison.Ordinal);
        Assert.Contains("exec \"$lib/agent/datasynx-agent\" \"$@\"", appRun, StringComparison.Ordinal);
        Assert.Contains("exec \"$lib/datasynx\" \"$@\"", appRun, StringComparison.Ordinal);

        var make = Read("packaging", "linux", "make-linux.sh");
        Assert.Contains("publish DataSynx.Agent \"$app/agent\"", make, StringComparison.Ordinal);
        Assert.Contains("mv \"$app/agent/DataSynx.Agent\" \"$app/agent/datasynx-agent\"", make, StringComparison.Ordinal);
        Assert.Contains("mv \"$app/DataSynx.Desktop\" \"$app/datasynx\"", make, StringComparison.Ordinal);
        Assert.Contains("cp -a \"$app\" \"$appdir/usr/lib/datasynx\"", make, StringComparison.Ordinal);
    }

    [Fact]
    public void The_AppImages_entry_matches_the_one_the_agent_writes()
    {
        var packaged = Read("packaging", "linux", "com.datasynx.app.desktop");
        var written = DataSynx.Agent.Daemon.DesktopEntry.Entry("/x/DataSynx.AppImage", null);
        Assert.Equal(DataSynx.Agent.Daemon.DesktopEntry.FileName, "com.datasynx.app.desktop");
        static IEnumerable<string> Keys(string entry) => entry.Split('\n').Where(l => l.Contains('=', StringComparison.Ordinal) && !l.StartsWith("Exec=", StringComparison.Ordinal) && !l.StartsWith("Icon=", StringComparison.Ordinal));
        Assert.Equal(Keys(written), Keys(packaged));
        Assert.Contains("Exec=datasynx %u\n", packaged, StringComparison.Ordinal);
        Assert.Contains("Icon=datasynx\n", packaged, StringComparison.Ordinal); // datasynx.png at the AppDir's top
    }

    [Fact]
    public void The_packaging_tools_are_pinned_by_version_and_checksum()
    {
        var make = Read("packaging", "linux", "make-linux.sh");
        Assert.Contains("appimagetool_version=1.9.1\n", make, StringComparison.Ordinal);
        Assert.Contains("runtime_version=20251108\n", make, StringComparison.Ordinal);
        var sums = System.Text.RegularExpressions.Regex.Matches(make, @"\[(appimagetool-(x86_64|aarch64)\.AppImage|runtime-(x86_64|aarch64))\]=([0-9a-f]{64})\n");
        Assert.Equal(4, sums.Count);
        Assert.Contains("sha256sum --check", make, StringComparison.Ordinal);
        Assert.DoesNotContain("continuous", make, StringComparison.Ordinal); // never a moving tag
    }

    [Fact]
    public void Releases_carry_the_linux_packages_checked_on_their_own_architecture()
    {
        var workflow = Read(".github", "workflows", "release.yml");
        Assert.Contains("packaging/linux/make-linux.sh \"${{ matrix.rid }}\"", workflow, StringComparison.Ordinal);
        Assert.Contains("packaging/linux/check-linux.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("ubuntu-24.04-arm", workflow, StringComparison.Ordinal);
        Assert.Contains("needs: [macos, linux, windows]", workflow, StringComparison.Ordinal);
        Assert.Contains("*.AppImage *.tar.gz", workflow, StringComparison.Ordinal); // in SHA256SUMS and the draft
        var local = Read("packaging", "macos", "release-local.sh");
        Assert.Contains("packaging/linux/in-docker.sh\" \"$version\" \"$out\"", local, StringComparison.Ordinal);
        Assert.Contains("*.AppImage", local, StringComparison.Ordinal);
    }
}

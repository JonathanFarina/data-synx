using DataSynx.Agent.Daemon;

namespace DataSynx.Agent.Tests;

/// <summary>Running from the Linux AppImage (F-8.17): what outlives the run points at the .AppImage file, not its mount.</summary>
public sealed class AppImageTests
{
    [Theory]
    [InlineData("/home/me/Apps/DataSynx.AppImage", "/tmp/.mount_DataSyAb12", "/tmp/.mount_DataSyAb12/usr/lib/datasynx/agent/", "/home/me/Apps/DataSynx.AppImage")]
    [InlineData("/home/me/Apps/DataSynx.AppImage", "/tmp/.mount_DataSyAb12/", "/tmp/.mount_DataSyAb12/usr/lib/datasynx/agent", "/home/me/Apps/DataSynx.AppImage")]
    [InlineData("/home/me/Apps/DataSynx.AppImage", "/tmp/.mount_DataSyAb12", "/opt/DataSynx/agent/", null)] // inherited from an AppImage's terminal
    [InlineData("/home/me/Apps/DataSynx.AppImage", "/tmp/.mount_Data", "/tmp/.mount_DataSyAb12/usr/lib/datasynx/agent/", null)] // a prefix isn't a parent
    [InlineData("DataSynx.AppImage", "/tmp/.mount_DataSyAb12", "/tmp/.mount_DataSyAb12/usr/lib/datasynx/agent/", null)] // relative
    [InlineData("/home/me/Apps/DataSynx.AppImage", "mount", "/tmp/.mount_DataSyAb12/usr/lib/datasynx/agent/", null)]
    [InlineData("", "/tmp/.mount_DataSyAb12", "/tmp/.mount_DataSyAb12/usr/lib/datasynx/agent/", null)]
    [InlineData(null, "/tmp/.mount_DataSyAb12", "/tmp/.mount_DataSyAb12/usr/lib/datasynx/agent/", null)]
    [InlineData("/home/me/Apps/DataSynx.AppImage", null, "/tmp/.mount_DataSyAb12/usr/lib/datasynx/agent/", null)]
    public void Only_a_process_inside_the_mount_counts_as_running_from_the_AppImage(string? appImage, string? appDir, string baseDirectory, string? expected)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "AppImages are Linux only (and the paths here are Unix ones).");
        Assert.Equal(expected, AppImage.Of(appImage, appDir, baseDirectory));
    }

    [Fact]
    public void From_an_AppImage_the_agent_is_started_at_login_through_the_AppImage_file()
    {
        Assert.Equal(["/home/me/Apps/DataSynx.AppImage", "agent"], LoginItems.CommandFor("/home/me/Apps/DataSynx.AppImage"));
        Assert.Equal(LoginItems.CurrentAgentCommand(), LoginItems.CommandFor(null)); // tests don't run from an AppImage
        Assert.Contains("Exec=\"/home/me/Apps/DataSynx.AppImage\" \"agent\" \"serve\" \"--data\" \"/d\"\n",
            LoginItems.Desktop("DataSynx sync agent", [.. LoginItems.CommandFor("/home/me/Apps/DataSynx.AppImage"), "serve", "--data", "/d"]), StringComparison.Ordinal);
    }
}

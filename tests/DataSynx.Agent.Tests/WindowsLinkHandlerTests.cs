using System.Runtime.Versioning;
using DataSynx.Agent.Daemon;
using Microsoft.Win32;

namespace DataSynx.Agent.Tests;

/// <summary>F-8.10: <c>datasynx:</c> links open the app on Windows, wherever it now is. A scratch key, never the user's classes.</summary>
public sealed class WindowsLinkHandlerTests : IDisposable
{
    private readonly string _root = @"Software\DataSynx.Tests\" + Guid.NewGuid().ToString("N")[..8];

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void The_link_command_runs_the_app_with_the_link() =>
        Assert.Equal("\"C:\\Users\\Jo Smith\\AppData\\Local\\DataSynx\\DataSynx.exe\" \"%1\"", WindowsLinkHandler.CommandFor(@"C:\Users\Jo Smith\AppData\Local\DataSynx\DataSynx.exe"));

    [Fact]
    public void The_app_is_registered_once_and_again_when_it_moves()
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
        var classes = _root + @"\Classes";
        var handler = new WindowsLinkHandler(classes);
        Assert.Null(handler.Command);
        var app = @"C:\Users\Jo Smith\AppData\Local\DataSynx\current\DataSynx.exe";
        Assert.True(handler.Register(app, null));
        Assert.Equal(WindowsLinkHandler.CommandFor(app), handler.Command);
        using (var scheme = Registry.CurrentUser.OpenSubKey($@"{classes}\datasynx")!)
        {
            Assert.Equal(string.Empty, scheme.GetValue("URL Protocol")); // what makes Windows treat it as a URL scheme
            Assert.Equal("URL:DataSynx link", scheme.GetValue(null));
            using var icon = scheme.OpenSubKey("DefaultIcon")!;
            Assert.Equal($"\"{app}\",0", icon.GetValue(null));
        }

        Assert.False(handler.Register(app, null)); // nothing to change
        var moved = @"D:\Apps\DataSynx\DataSynx.exe";
        Assert.True(handler.Register(moved, @"D:\Apps\DataSynx\datasynx.ico"));
        Assert.Equal(WindowsLinkHandler.CommandFor(moved), handler.Command);
        Assert.Throws<ArgumentException>(() => handler.Register(@"DataSynx.exe", null));
        Assert.Throws<ArgumentException>(() => handler.Register(@"\DataSynx.exe", null)); // rooted, but not a full path
        handler.Unregister();
        Assert.Null(handler.Command);
    }
}

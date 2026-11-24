using DataSynx.Agent.Daemon;

namespace DataSynx.Agent.Tests;

/// <summary>The app's Linux desktop entry and <c>datasynx:</c> handler (F-8.15).</summary>
public sealed class DesktopEntryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dsx-xdg-" + Guid.NewGuid().ToString("N")[..8]);

    private DesktopEntry Entry() => new(Path.Combine(_root, "data"), Path.Combine(_root, "config"), [Path.Combine(_root, "usr", "share")]);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void The_entry_opens_links_with_the_app_and_quotes_its_path()
    {
        var text = DesktopEntry.Entry("/opt/Data Synx/$HOME/DataSynx.Desktop", "/opt/Data Synx/datasynx.png");
        Assert.Contains("Exec=\"/opt/Data Synx/\\\\$HOME/DataSynx.Desktop\" %u\n", text, StringComparison.Ordinal);
        Assert.Contains("MimeType=x-scheme-handler/datasynx;\n", text, StringComparison.Ordinal);
        Assert.Contains("Icon=/opt/Data Synx/datasynx.png\n", text, StringComparison.Ordinal);
        Assert.StartsWith("[Desktop Entry]\nType=Application\nName=DataSynx\n", text, StringComparison.Ordinal);
        Assert.Contains("Icon=folder-sync\n", DesktopEntry.Entry("/a", null), StringComparison.Ordinal);
        Assert.Contains("Icon=folder-sync\n", DesktopEntry.Entry("/a", "/x\nExec=evil"), StringComparison.Ordinal); // no injected keys
    }

    [Theory]
    [InlineData("", "[Default Applications]\nx-scheme-handler/datasynx=com.datasynx.app.desktop;\n")]
    [InlineData("[Added Associations]\ntext/plain=gedit.desktop;\n",
        "[Added Associations]\ntext/plain=gedit.desktop;\n\n[Default Applications]\nx-scheme-handler/datasynx=com.datasynx.app.desktop;\n")]
    [InlineData("[Default Applications]\ntext/html=firefox.desktop;\n\n[Added Associations]\nimage/png=eog.desktop;\n",
        "[Default Applications]\ntext/html=firefox.desktop;\nx-scheme-handler/datasynx=com.datasynx.app.desktop;\n\n[Added Associations]\nimage/png=eog.desktop;\n")]
    [InlineData("[Default Applications]\nx-scheme-handler/datasynx=old.desktop;\ntext/html=firefox.desktop;\n",
        "[Default Applications]\nx-scheme-handler/datasynx=com.datasynx.app.desktop;\ntext/html=firefox.desktop;\n")]
    [InlineData("# mine\r\n[Default Applications]\r\ntext/html=firefox.desktop;\r\n",
        "# mine\n[Default Applications]\ntext/html=firefox.desktop;\nx-scheme-handler/datasynx=com.datasynx.app.desktop;\n")]
    public void The_link_default_is_set_and_everything_else_kept(string before, string after) =>
        Assert.Equal(after, DesktopEntry.WithDefault(before, DesktopEntry.SchemeType, DesktopEntry.FileName));

    [Fact]
    public void Registering_writes_the_entry_and_the_default_once_and_follows_the_app_when_it_moves()
    {
        var entry = Entry();
        Directory.CreateDirectory(Path.GetDirectoryName(entry.MimeAppsPath)!);
        File.WriteAllText(entry.MimeAppsPath, "[Default Applications]\ntext/html=firefox.desktop;\n");

        Assert.True(entry.Register("/opt/datasynx/DataSynx.Desktop", null));
        Assert.Contains("Exec=\"/opt/datasynx/DataSynx.Desktop\" %u", File.ReadAllText(entry.EntryPath), StringComparison.Ordinal);
        Assert.Equal("[Default Applications]\ntext/html=firefox.desktop;\nx-scheme-handler/datasynx=com.datasynx.app.desktop;\n", File.ReadAllText(entry.MimeAppsPath));
        Assert.False(entry.Register("/opt/datasynx/DataSynx.Desktop", null)); // nothing to change

        Assert.True(entry.Register("/home/me/apps/DataSynx.Desktop", null));
        Assert.Contains("Exec=\"/home/me/apps/DataSynx.Desktop\" %u", File.ReadAllText(entry.EntryPath), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => entry.Register("DataSynx.Desktop", null));
    }

    [Fact]
    public void A_packages_entry_wins_only_the_link_default_is_set()
    {
        var entry = Entry();
        var system = Path.Combine(_root, "usr", "share", "applications", DesktopEntry.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(system)!);
        File.WriteAllText(system, "[Desktop Entry]\n");
        Assert.True(entry.InstalledSystemWide);
        Assert.True(entry.Register("/usr/bin/datasynx", null));
        Assert.False(File.Exists(entry.EntryPath));
        Assert.Contains("x-scheme-handler/datasynx=com.datasynx.app.desktop;", File.ReadAllText(entry.MimeAppsPath), StringComparison.Ordinal);
    }
}

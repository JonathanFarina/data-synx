using System.Xml.Linq;
using DataSynx.Desktop.ViewModels;

namespace DataSynx.Desktop.Tests;

/// <summary>The macOS bundle's Info.plist (F-8.8) agrees with the app (checked on every OS; the bundle itself is built and checked on macOS in CI).</summary>
public sealed class PackagingTests
{
    // Up from the test's output folder (a CI build maps source paths to /_/, so the caller's file path won't do).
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

    private static Dictionary<string, XElement> Plist()
    {
        var dict = XDocument.Load(Path.Combine(Repo(), "packaging", "macos", "Info.plist")).Root!.Element("dict")!;
        var items = dict.Elements().ToList();
        var map = new Dictionary<string, XElement>();
        for (var i = 0; i < items.Count; i += 2)
        {
            Assert.Equal("key", items[i].Name.LocalName);
            map.Add(items[i].Value, items[i + 1]);
        }

        return map;
    }

    [Fact]
    public void The_bundle_registers_the_apps_link_scheme_and_runs_the_app_from_the_menu_bar()
    {
        var plist = Plist();
        Assert.Equal("datasynx", plist["CFBundleURLTypes"].Descendants("string").Last().Value);
        Assert.Equal(AppLink.Scheme, plist["CFBundleURLTypes"].Descendants("string").Last().Value);
        Assert.Equal(typeof(App).Assembly.GetName().Name, plist["CFBundleExecutable"].Value);
        Assert.Equal("true", plist["LSUIElement"].Name.LocalName);
        Assert.Equal("14.0", plist["LSMinimumSystemVersion"].Value); // D-25
        Assert.Equal("com.datasynx.app", plist["CFBundleIdentifier"].Value);
        Assert.Equal(["@VERSION@", "@BUILD@"], new[] { plist["CFBundleShortVersionString"].Value, plist["CFBundleVersion"].Value });
    }

    [Fact]
    public void The_bundle_puts_the_agent_where_the_app_looks_for_it()
    {
        var script = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "make-app.sh"));
        Assert.Contains("\"$app/Contents/MacOS/datasynx-agent\"", script, StringComparison.Ordinal);
        Assert.Contains("datasynx-agent", File.ReadAllText(Path.Combine(Repo(), "src", "DataSynx.Desktop", "Agent", "AgentConnection.cs")), StringComparison.Ordinal);
    }
}

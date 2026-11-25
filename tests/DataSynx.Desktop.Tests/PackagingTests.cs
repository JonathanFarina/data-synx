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

    [Fact]
    public void The_finder_extension_is_built_as_its_plist_says_and_shares_the_agents_group()
    {
        var plist = XDocument.Load(Path.Combine(Repo(), "native", "macos", "FinderSync", "Info.plist")).Root!.Element("dict")!.Elements().ToList();
        string Value(string key) => plist[plist.FindIndex(e => e.Name.LocalName == "key" && e.Value == key) + 1].Value;
        var script = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "make-app.sh"));
        Assert.Equal("com.apple.FinderSync", plist.Single(e => e.Name.LocalName == "dict").Elements().ElementAt(1).Value);
        Assert.Equal("DataSynxFinder.FinderSync", plist.Single(e => e.Name.LocalName == "dict").Elements().ElementAt(3).Value); // module.class
        Assert.Contains("-module-name DataSynxFinder", script, StringComparison.Ordinal);
        Assert.Contains("_NSExtensionMain", script, StringComparison.Ordinal);
        Assert.Equal("DataSynxFinder", Value("CFBundleExecutable"));
        Assert.Equal("XPC!", Value("CFBundlePackageType"));
        Assert.Equal("@APP_GROUP@", Value("DataSynxAppGroup"));
        Assert.StartsWith("com.datasynx.app.", Value("CFBundleIdentifier"), StringComparison.Ordinal); // inside the app's ID
        Assert.Contains("> \"$app/Contents/Resources/app-group\"", script, StringComparison.Ordinal); // what the agent reads

        var entitlements = File.ReadAllText(Path.Combine(Repo(), "native", "macos", "FinderSync", "DataSynxFinder.entitlements"));
        Assert.Contains("com.apple.security.app-sandbox", entitlements, StringComparison.Ordinal);
        Assert.DoesNotContain("com.apple.security.network", entitlements, StringComparison.Ordinal);
        Assert.DoesNotContain("com.apple.security.files", entitlements, StringComparison.Ordinal);
    }

    [Fact]
    public void Releases_run_under_the_hardened_runtime_with_only_what_dotnet_needs()
    {
        foreach (var name in (string[])["app.entitlements", "agent.entitlements"])
        {
            var text = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", name));
            Assert.Contains("com.apple.security.cs.allow-jit", text, StringComparison.Ordinal);
            Assert.DoesNotContain("<key>com.apple.security.cs.disable-library-validation</key>", text, StringComparison.Ordinal);
            Assert.DoesNotContain("<key>com.apple.security.get-task-allow</key>", text, StringComparison.Ordinal); // not debuggable
        }

        var script = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "make-app.sh"));
        Assert.Contains("--options runtime --timestamp", script, StringComparison.Ordinal);
        Assert.DoesNotContain("--deep --sign", script, StringComparison.Ordinal); // each piece signed inside out instead
    }

    [Fact]
    public void A_tag_only_makes_a_draft_release_and_no_secret_is_printed()
    {
        var workflow = File.ReadAllText(Path.Combine(Repo(), ".github", "workflows", "release.yml"));
        Assert.Contains("gh release create \"$GITHUB_REF_NAME\"", workflow, StringComparison.Ordinal);
        Assert.Contains("--draft", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("gh release edit", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("--draft=false", workflow, StringComparison.Ordinal);
        Assert.Contains("contents: read", workflow, StringComparison.Ordinal); // write only for the draft job
        foreach (var line in workflow.Split('\n').Where(l => l.Contains("echo ", StringComparison.Ordinal)))
        {
            var printed = line[line.IndexOf("echo ", StringComparison.Ordinal)..];
            foreach (var secret in (string[])["$CERT", "$CERT_PASSWORD", "$NOTARY_KEY", "$password", "secrets."])
            {
                Assert.DoesNotContain(secret, printed, StringComparison.Ordinal);
            }
        }

        Assert.Contains("security delete-keychain", workflow, StringComparison.Ordinal);
    }
}

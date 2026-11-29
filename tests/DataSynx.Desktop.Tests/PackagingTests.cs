using System.Xml.Linq;
using DataSynx.Desktop.ViewModels;

namespace DataSynx.Desktop.Tests;

/// <summary>
/// The macOS bundle (F-8.8, F-8.19): the native app's Info.plist, project and signing agree with the agent and the link
/// scheme (checked on every OS; the bundle itself is built and checked on macOS in CI).
/// </summary>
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

    private static string ProjectYml() => File.ReadAllText(Path.Combine(Repo(), "native", "macos", "project.yml"));

    private static Dictionary<string, XElement> Plist()
    {
        var dict = XDocument.Load(Path.Combine(Repo(), "native", "macos", "App", "Info.plist")).Root!.Element("dict")!;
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
        var project = ProjectYml();
        Assert.Equal(AppLink.Scheme, plist["CFBundleURLTypes"].Descendants("string").Last().Value);
        Assert.Contains("public static let scheme = \"datasynx\"", File.ReadAllText(Path.Combine(Repo(), "native", "macos", "DataSynxKit", "Sources", "DataSynxKit", "Support", "AppLink.swift")), StringComparison.Ordinal);
        Assert.Equal("$(EXECUTABLE_NAME)", plist["CFBundleExecutable"].Value);
        Assert.Contains("PRODUCT_NAME: DataSynx\n", project, StringComparison.Ordinal); // check-app.sh expects the executable "DataSynx"
        Assert.Equal("true", plist["LSUIElement"].Name.LocalName);
        Assert.Equal("$(MACOSX_DEPLOYMENT_TARGET)", plist["LSMinimumSystemVersion"].Value);
        Assert.Contains("macOS: \"15.0\"", project, StringComparison.Ordinal); // D-66
        Assert.Contains("PRODUCT_BUNDLE_IDENTIFIER: com.datasynx.app\n", project, StringComparison.Ordinal);
        Assert.Equal(["$(MARKETING_VERSION)", "$(CURRENT_PROJECT_VERSION)"], new[] { plist["CFBundleShortVersionString"].Value, plist["CFBundleVersion"].Value });
        Assert.Contains("MARKETING_VERSION=\"$version\"", File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "make-app.sh")), StringComparison.Ordinal);
    }

    [Fact]
    public void The_bundle_puts_the_agent_where_the_app_looks_for_it()
    {
        var script = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "make-app.sh"));
        Assert.Contains("\"$app/Contents/MacOS/datasynx-agent\"", script, StringComparison.Ordinal);
        Assert.Contains("\"datasynx-agent\"", File.ReadAllText(Path.Combine(Repo(), "native", "macos", "DataSynxKit", "Sources", "DataSynxKit", "Agent", "AgentConnection.swift")), StringComparison.Ordinal);
    }

    [Fact]
    public void The_finder_extension_is_built_as_its_plist_says_and_reads_only_the_agents_badges()
    {
        var plist = XDocument.Load(Path.Combine(Repo(), "native", "macos", "FinderSync", "Info.plist")).Root!.Element("dict")!.Elements().ToList();
        string Value(string key) => plist[plist.FindIndex(e => e.Name.LocalName == "key" && e.Value == key) + 1].Value;
        var script = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "make-app.sh"));
        var project = ProjectYml();
        Assert.Equal("com.apple.FinderSync", plist.Single(e => e.Name.LocalName == "dict").Elements().ElementAt(1).Value);
        Assert.Equal("DataSynxFinder.FinderSync", plist.Single(e => e.Name.LocalName == "dict").Elements().ElementAt(3).Value); // module.class
        Assert.Contains("PRODUCT_MODULE_NAME: DataSynxFinder", project, StringComparison.Ordinal);
        Assert.Contains("type: app-extension", project, StringComparison.Ordinal);
        Assert.Equal("DataSynxFinder", Value("CFBundleExecutable"));
        Assert.Equal("XPC!", Value("CFBundlePackageType"));
        Assert.StartsWith("com.datasynx.app.", Value("CFBundleIdentifier"), StringComparison.Ordinal); // inside the app's ID
        Assert.Contains("DataSynxFinder.entitlements\" \"$stage/finder.entitlements\"", script, StringComparison.Ordinal); // signed with them

        var entitlements = File.ReadAllText(Path.Combine(Repo(), "native", "macos", "FinderSync", "DataSynxFinder.entitlements"));
        Assert.Contains("com.apple.security.app-sandbox", entitlements, StringComparison.Ordinal);
        // One folder, read-only (D-67): the app group's container is refused to the agent on macOS 15+.
        Assert.Contains("<key>com.apple.security.temporary-exception.files.home-relative-path.read-only</key>", entitlements, StringComparison.Ordinal);
        Assert.Contains("<string>/Library/Application Support/DataSynx/Finder/</string>", entitlements, StringComparison.Ordinal);
        Assert.DoesNotContain("read-write", entitlements, StringComparison.Ordinal);
        Assert.DoesNotContain("application-groups", entitlements, StringComparison.Ordinal);
        Assert.DoesNotContain("com.apple.security.network", entitlements, StringComparison.Ordinal);
        Assert.DoesNotContain("com.apple.security.files", entitlements, StringComparison.Ordinal);
    }

    [Fact]
    public void The_share_extension_is_in_finders_share_sheet_and_can_do_nothing_but_open_the_app()
    {
        var plist = File.ReadAllText(Path.Combine(Repo(), "native", "macos", "ShareExtension", "Info.plist"));
        var entitlements = File.ReadAllText(Path.Combine(Repo(), "native", "macos", "ShareExtension", "DataSynxShare.entitlements"));
        var script = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "make-app.sh"));
        var project = ProjectYml();
        Assert.Contains("<string>com.apple.share-services</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<string>DataSynxShare.ShareViewController</string>", plist, StringComparison.Ordinal); // module.class
        Assert.Contains("<string>com.datasynx.app.share</string>", plist, StringComparison.Ordinal); // inside the app's ID
        Assert.Contains("PRODUCT_MODULE_NAME: DataSynxShare", project, StringComparison.Ordinal);
        Assert.Contains("@count == 1).@count == 1", plist, StringComparison.Ordinal); // one item only
        // Sandboxed with nothing else: no files, no network (it passes a path to the app).
        Assert.Contains("com.apple.security.app-sandbox", entitlements, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(entitlements, "<key>"));
        Assert.Contains("--entitlements \"$stage/share.entitlements\" \"$share\"", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Checking_an_intel_build_on_apple_silicon_never_runs_it_under_rosetta()
    {
        // Running the Intel agent under Rosetta made macOS 27 warn Jon that DataSynx won't open in macOS 28.
        var check = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "check-app.sh"));
        Assert.Contains("!= \"$host\" ]]", check, StringComparison.Ordinal);
        Assert.DoesNotContain("arch -x86_64", check, StringComparison.Ordinal);
    }

    [Fact]
    public void Release_builds_look_for_signed_updates_in_this_architectures_feed_and_others_dont()
    {
        // F-8.13, D-68: Sparkle reads the feed on the latest published GitHub release; only release builds have one.
        var plist = File.ReadAllText(Path.Combine(Repo(), "native", "macos", "App", "Info.plist"));
        var project = ProjectYml();
        var make = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "make-app.sh"));
        Assert.Contains("<key>SUFeedURL</key>\n  <string>$(DSX_UPDATE_FEED)</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<key>SUPublicEDKey</key>\n  <string>$(DSX_SPARKLE_PUBLIC_KEY)</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<key>SUVerifyUpdateBeforeExtraction</key>\n  <true/>", plist, StringComparison.Ordinal);
        Assert.Contains("DSX_UPDATE_FEED: \"\"", project, StringComparison.Ordinal); // Xcode and test builds: no updates
        var key = System.Text.RegularExpressions.Regex.Match(project, @"DSX_SPARKLE_PUBLIC_KEY: (\S+)").Groups[1].Value;
        Assert.Equal(32, Convert.FromBase64String(key).Length); // an Ed25519 public key (the private half isn't in the repo)
        Assert.Contains("exactVersion: 2.10.1", project, StringComparison.Ordinal); // pinned
        Assert.Contains("releases/latest/download/appcast-${rid#osx-}.xml", make, StringComparison.Ordinal);
        Assert.Contains("DSX_UPDATE_FEED=\"$feed\"", make, StringComparison.Ordinal);
        // Sparkle signed inside out, before the app; its XPC services (for sandboxed apps) don't ship.
        Assert.True(make.IndexOf("\"$sparkle/Versions/B/Autoupdate\"", StringComparison.Ordinal) < make.IndexOf("\"${sign[@]}\" \"$sparkle\"", StringComparison.Ordinal));
        Assert.True(make.IndexOf("\"${sign[@]}\" \"$sparkle\"", StringComparison.Ordinal) < make.IndexOf("--entitlements \"$stage/app.entitlements\" \"$app\"", StringComparison.Ordinal));
        Assert.Contains("rm -rf \"$app/Contents/Frameworks/Sparkle.framework/Versions/B/XPCServices\"", make, StringComparison.Ordinal);
    }

    [Fact]
    public void Releases_carry_signed_feeds_and_stay_drafts()
    {
        var workflow = File.ReadAllText(Path.Combine(Repo(), ".github", "workflows", "release.yml"));
        var local = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "release-local.sh"));
        var appcast = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "make-appcast.sh"));
        Assert.Contains("secrets.SPARKLE_ED_PRIVATE_KEY", workflow, StringComparison.Ordinal);
        Assert.Contains("packages/appcast-*.xml", workflow, StringComparison.Ordinal);
        Assert.Contains("rm -f \"$DSX_SPARKLE_KEY_FILE\"", workflow, StringComparison.Ordinal); // the key file doesn't outlive the step
        Assert.DoesNotContain("echo \"$SPARKLE_KEY", workflow, StringComparison.Ordinal);
        Assert.Contains("make-appcast.sh", local, StringComparison.Ordinal);
        Assert.Contains("--draft", local, StringComparison.Ordinal); // a local release is a draft too, never published
        Assert.DoesNotContain("--draft=false", local + workflow, StringComparison.Ordinal);
        Assert.Contains("sparkle:edSignature", appcast, StringComparison.Ordinal);
        Assert.Contains("<sparkle:minimumSystemVersion>15.0</sparkle:minimumSystemVersion>", appcast, StringComparison.Ordinal);
        Assert.Contains("releases/download/v$version", appcast, StringComparison.Ordinal);
        // The update window shows the version's notes from CHANGELOG.md, not the whole GitHub page; the release says the same.
        Assert.Contains("<description><![CDATA[$notes]]></description>", appcast, StringComparison.Ordinal);
        Assert.Contains("release-notes.py\" \"$version\" --html", appcast, StringComparison.Ordinal);
        Assert.DoesNotContain("sparkle:releaseNotesLink", appcast, StringComparison.Ordinal);
        Assert.Contains("--notes-file", local, StringComparison.Ordinal);
        Assert.Contains("--notes-file", workflow, StringComparison.Ordinal);
        Assert.Matches(@"(?m)^## \d+\.\d+\.\d+ ", File.ReadAllText(Path.Combine(Repo(), "CHANGELOG.md")));
    }

    [Fact]
    public void Each_bundle_carries_only_its_own_architecture()
    {
        // The Apple Silicon DMG had Intel slices in universal libraries (libsodium, Swift's back-deployment library).
        var make = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "make-app.sh"));
        var check = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "check-app.sh"));
        Assert.Contains("lipo -thin \"$arch\"", make, StringComparison.Ordinal);
        Assert.True(make.IndexOf("lipo -thin", StringComparison.Ordinal) < make.IndexOf("identity=", StringComparison.Ordinal), "Thin before signing.");
        Assert.Contains("the bundle is $arch only", check, StringComparison.Ordinal);
    }

    [Fact]
    public void Releases_run_under_the_hardened_runtime_with_only_what_each_part_needs()
    {
        var app = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "app.entitlements"));
        var agent = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "agent.entitlements"));
        Assert.DoesNotContain("<key>com.apple.security.cs.allow-jit</key>", app, StringComparison.Ordinal); // Swift needs no JIT (D-66)
        Assert.Contains("<key>com.apple.security.cs.allow-jit</key>", agent, StringComparison.Ordinal); // .NET does
        foreach (var text in new[] { app, agent })
        {
            Assert.DoesNotContain("<key>com.apple.security.cs.disable-library-validation</key>", text, StringComparison.Ordinal);
            Assert.DoesNotContain("<key>com.apple.security.get-task-allow</key>", text, StringComparison.Ordinal); // not debuggable
        }

        var script = File.ReadAllText(Path.Combine(Repo(), "packaging", "macos", "make-app.sh"));
        Assert.Contains("--options runtime --timestamp", script, StringComparison.Ordinal);
        Assert.Contains("CODE_SIGNING_ALLOWED=NO", script, StringComparison.Ordinal); // Xcode builds unsigned; the script signs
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

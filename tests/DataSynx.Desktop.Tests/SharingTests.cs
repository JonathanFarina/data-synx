using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using DataSynx.Desktop.ViewModels;
using DataSynx.Desktop.Views;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;

namespace DataSynx.Desktop.Tests;

/// <summary>Sharing in the app (F-8.7), through the real views against a fake agent.</summary>
public sealed class SharingTests
{
    private sealed class Pickers : IFolderPicker, IFilePicker, ITextCopier
    {
        public string? Folder { get; set; }

        public string? File { get; set; }

        public List<string> Copied { get; } = [];

        public Task<string?> PickFolderAsync(string? start) => Task.FromResult(Folder);

        public Task<string?> PickFileAsync(string? start) => Task.FromResult(File);

        public Task CopyAsync(string text)
        {
            Copied.Add(text);
            return Task.CompletedTask;
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-24T15:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\Users\me\DataSynx" : "/home/me/DataSynx";

    private sealed record Opened(MainWindow Window, MainWindowViewModel Vm, FakeAgent Agent, Pickers Pickers, List<string> OpenedPaths);

    private static async Task<Opened> StartAsync(FakeAgent? agent = null)
    {
        agent ??= new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Root, Attached = true, SelectionDone = true };
        agent.Publish(new AgentStatus { State = SyncState.UpToDate, SyncRoot = Root });
        var client = new AgentService.AgentServiceClient(new InProcessInvoker(agent));
        var pickers = new Pickers();
        var opened = new List<string>();
        var window = new MainWindow();
        var vm = new MainWindowViewModel(client, pickers, _ => Task.FromResult(true)) { Clock = new FixedClock(Now), FilePicker = pickers, Copier = pickers, OpenPath = opened.Add };
        window.DataContext = vm;
        window.Show();
        await vm.StartAsync();
        return new Opened(window, vm, agent, pickers, opened);
    }

    private static async Task<(Opened O, SharingViewModel Page)> OpenAsync(FakeAgent? agent = null)
    {
        var o = await StartAsync(agent);
        var shell = await Ui.Section(o.Window, o.Vm, AppSection.Sharing);
        var page = shell.Sharing;
        await Headless.UntilAsync(() => !page.Busy && page.SyncRoot.Length > 0, "the page loaded");
        return (o, page);
    }

    private static FakeAgent WithShares()
    {
        var agent = new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Root, Attached = true, SelectionDone = true };
        agent.Received.Add(new ReceivedShare { ShareId = ByteString.CopyFromUtf8("in-1"), OwnerEmail = "ana@example.com", GranterEmail = "ana@example.com", CanEdit = true, Folder = true, Status = ReceivedShareStatus.Pending, SafetyNumber = "11111 22222 33333 44444" });
        agent.Received.Add(new ReceivedShare { ShareId = ByteString.CopyFromUtf8("in-2"), OwnerEmail = "bo@example.com", GranterEmail = "cy@example.com", Folder = true, Status = ReceivedShareStatus.Pending, KeysChanged = true, SafetyNumber = "55555 66666 77777 88888", ExpiresUnixSeconds = Now.AddDays(7).ToUnixTimeSeconds() });
        agent.Received.Add(new ReceivedShare { ShareId = ByteString.CopyFromUtf8("in-3"), OwnerEmail = "dee@example.com", GranterEmail = "dee@example.com", Folder = true, Status = ReceivedShareStatus.Active, MountPath = "Shared with me/Dee's photos", Verified = true });
        agent.Received.Add(new ReceivedShare { ShareId = ByteString.CopyFromUtf8("in-4"), OwnerEmail = "old@example.com", Status = ReceivedShareStatus.Ended });
        agent.Owned.Add(new OwnedShare { ShareId = ByteString.CopyFromUtf8("out-1"), Path = "Projects", RecipientEmail = "ana@example.com", CanEdit = true, Status = OwnedShareStatus.Active, ByMe = true });
        agent.Owned.Add(new OwnedShare { ShareId = ByteString.CopyFromUtf8("out-2"), Path = "Old", RecipientEmail = "gone@example.com", Status = OwnedShareStatus.Ended, ByMe = true });
        return agent;
    }

    private static T Find<T>(Control root, string name) where T : Control => Ui.Find<T>(root, name);

    private static List<Button> Buttons(Control root, string items, string content) => Ui.Buttons(root, items, content);

    private static Task Click(Button button) => Ui.Click(button);

    private static void Close(Opened o)
    {
        o.Window.Close();
        o.Vm.Dispose();
    }

    [Fact]
    public Task Invitations_are_accepted_or_declined_and_new_keys_trusted_only_after_comparing() => Headless.RunAsync(async () =>
    {
        var (o, page) = await OpenAsync(WithShares());
        Assert.Equal(["ana@example.com shared a folder", "cy@example.com shared a folder of bo@example.com's"], page.Invitations.Select(i => i.Title));
        Assert.Equal(["you can edit · never expires", "you can view · expires 1 Dec 2026"], page.Invitations.Select(i => i.Detail));
        Assert.Equal(["Shared with me/Dee's photos"], page.SharedWithMe.Select(s => s.MountPath));
        Assert.Equal("you can view · never expires · safety number compared", page.SharedWithMe[0].Detail);

        // Changed keys: accepting waits until the user has compared the safety number and trusts the new keys.
        var accept = Buttons(o.Window, "Invitations", "Accept");
        Assert.True(accept[0].IsEffectivelyEnabled);
        Assert.False(accept[1].IsEffectivelyEnabled);
        await Click(Buttons(o.Window, "Invitations", "They match: trust the new keys").Single(b => b.IsEffectivelyVisible));
        Assert.Contains("TrustNewKeys in-2", o.Agent.Calls);
        Assert.Contains("99999 88888 77777 66666", page.Done, StringComparison.Ordinal);

        page.Invitations[0].AcceptName = "Ana's plans";
        await Click(Buttons(o.Window, "Invitations", "Accept")[0]);
        Assert.Contains("AcceptShare in-1 name=Ana's plans", o.Agent.Calls);
        Assert.Equal("Accepted. It's in Shared with me/Ana's plans.", page.Done);
        Assert.Equal(["Shared with me/Ana's plans", "Shared with me/Dee's photos"], page.SharedWithMe.Select(s => s.MountPath));

        await Click(Buttons(o.Window, "Invitations", "Decline")[0]);
        Assert.Contains("DeclineShare in-2", o.Agent.Calls);
        Assert.Empty(page.Invitations);

        await Click(Buttons(o.Window, "SharedWithMe", "Open")[1]);
        Assert.Equal([Path.Combine(Root, "Shared with me/Dee's photos")], o.OpenedPaths);
        await Click(Buttons(o.Window, "SharedWithMe", "Leave")[1]);
        Assert.Contains("DeclineShare in-3", o.Agent.Calls);
        Assert.StartsWith("Left.", page.Done, StringComparison.Ordinal);
        Assert.Equal(["Shared with me/Ana's plans"], page.SharedWithMe.Select(s => s.MountPath));

        Assert.Equal(0, o.Vm.Shell!.SharingBadge); // no invitations left, nothing paused
        Close(o);
    });

    [Fact]
    public Task A_folder_is_shared_by_email_with_a_permission_and_expiry_and_sharing_is_stopped() => Headless.RunAsync(async () =>
    {
        var (o, page) = await OpenAsync(WithShares());
        page.Tab = SharingTab.ByMe;
        Headless.Pump();
        Assert.Equal(["Projects"], page.SharedByMe.Select(s => s.Path)); // ended shares aren't listed
        Assert.Equal("ana@example.com · can edit · never expires", page.SharedByMe[0].Detail);

        Assert.False(Ui.Shown(o.Window, "ShareDialog"));
        await Click(Find<Button>(o.Window, "OpenShareDialog"));
        Assert.True(Ui.Shown(o.Window, "ShareDialog"));
        await Click(Find<Button>(o.Window, "ShareButton"));
        Assert.Equal("Choose a folder and enter the address to share it with.", page.Error);
        Assert.True(Ui.Shown(o.Window, "ShareDialog")); // it stays open to fix

        o.Pickers.Folder = "/somewhere/else";
        await Click(Find<Button>(o.Window, "ChooseShareFolder"));
        Assert.Equal("Choose a folder inside your DataSynx folder.", page.Error);
        o.Pickers.Folder = Path.Combine(Root, "Plans", "2027");
        await Click(Find<Button>(o.Window, "ChooseShareFolder"));
        Assert.Equal("Plans/2027", Find<TextBox>(o.Window, "SharePath").Text);

        Find<TextBox>(o.Window, "ShareEmail").Text = "ana@example.com";
        Find<RadioButton>(o.Window, "ShareCanEdit").IsChecked = true;
        Find<ComboBox>(o.Window, "ShareExpiry").SelectedIndex = 2; // a week
        await Click(Find<Button>(o.Window, "ShareButton"));
        Assert.Contains($"ShareFolder Plans/2027 ana@example.com edit=True reshare=False expires={Now.AddDays(7).ToUnixTimeSeconds()}", o.Agent.Calls);
        Assert.Equal("Shared Plans/2027 with ana@example.com. Compare this safety number with them to be sure it's really them: 12345 67890 12345 67890", page.Done);
        Assert.Equal(string.Empty, page.ShareEmail);
        Assert.False(Ui.Shown(o.Window, "ShareDialog")); // shared: closed
        Assert.Equal(["Plans/2027", "Projects"], page.SharedByMe.Select(s => s.Path));

        await Click(Find<Button>(o.Window, "OpenShareDialog"));
        Assert.Equal(string.Empty, Find<TextBox>(o.Window, "SharePath").Text); // a fresh dialog
        Find<TextBox>(o.Window, "SharePath").Text = "Plans/2027";
        Find<TextBox>(o.Window, "ShareEmail").Text = "newcomer@example.com";
        await Click(Find<Button>(o.Window, "ShareButton"));
        Assert.StartsWith("newcomer@example.com doesn't have an account yet.", page.Done, StringComparison.Ordinal);
        Assert.Contains("invited (no account yet)", page.SharedByMe[0].Detail, StringComparison.Ordinal);

        await Click(Buttons(o.Window, "SharedByMe", "Stop sharing").Last());
        Assert.Contains("RevokeShare out-1", o.Agent.Calls);
        Assert.StartsWith("Stopped sharing with ana@example.com. 1 public link to this folder stopped working", page.Done, StringComparison.Ordinal);
        Assert.DoesNotContain(page.SharedByMe, s => s.Path == "Projects");
        Close(o);
    });

    [Fact]
    public Task A_link_is_made_with_a_password_expiry_and_download_only_copied_changed_and_revoked() => Headless.RunAsync(async () =>
    {
        var agent = WithShares();
        agent.LinkList.Add(new PublicLink { LinkId = ByteString.CopyFromUtf8("old-link"), Path = "Docs/old.pdf", Url = "https://datasynx.test/l/x#y", Opens = 1, Status = LinkStatus.Expired, ExpiresUnixSeconds = Now.AddDays(-1).ToUnixTimeSeconds() });
        agent.LinkList.Add(new PublicLink { LinkId = ByteString.CopyFromUtf8("elsewhere"), Path = "Notes", Folder = true, Status = LinkStatus.Active });
        agent.LinkList.Add(new PublicLink { LinkId = ByteString.CopyFromUtf8("gone"), Path = "Gone", Status = LinkStatus.Revoked });
        agent.AccessLogs["old-link"] = [new LinkAccessEntry { AtUnixSeconds = Now.AddHours(-3).ToUnixTimeSeconds(), IpPrefix = "203.0.113.0/24", Client = "browser", Bytes = 2500 }];
        var (o, page) = await OpenAsync(agent);
        page.Tab = SharingTab.Links;
        Headless.Pump();
        Assert.Equal(["Docs/old.pdf", "Notes"], page.Links.Select(l => l.Name)); // revoked links aren't listed
        Assert.Equal("file · expired · opened once", page.Links[0].Detail);
        Assert.StartsWith("Expired", page.Links[0].Problem, StringComparison.Ordinal);
        Assert.Equal("Made on another device: its address is only there.", page.Links[1].Problem);
        Assert.Single(Buttons(o.Window, "Links", "Copy link"), b => b.IsEffectivelyVisible);

        await Click(Find<Button>(o.Window, "OpenLinkDialog"));
        Assert.True(Ui.Shown(o.Window, "LinkDialog"));
        await Click(Find<Button>(o.Window, "CreateLink"));
        Assert.Equal("Choose a file or folder to link to.", page.Error);
        o.Pickers.File = Path.Combine(Root, "Docs", "report.pdf");
        await Click(Find<Button>(o.Window, "ChooseLinkFile"));
        Assert.Equal("Docs/report.pdf", Find<TextBox>(o.Window, "LinkPath").Text);
        Find<TextBox>(o.Window, "LinkPassword").Text = "short";
        await Click(Find<Button>(o.Window, "CreateLink"));
        Assert.Equal("Choose a password of at least 8 characters, or none.", page.Error);
        Assert.False(Find<StackPanel>(o.Window, "NewLink").IsEffectivelyVisible);

        Find<TextBox>(o.Window, "LinkPassword").Text = "open sesame";
        Find<CheckBox>(o.Window, "LinkDownloadOnly").IsChecked = true;
        Find<ComboBox>(o.Window, "LinkExpiry").SelectedIndex = 3; // 30 days
        await Click(Find<Button>(o.Window, "CreateLink"));
        Assert.Contains($"CreateLink Docs/report.pdf password=True expires={Now.AddDays(30).ToUnixTimeSeconds()} downloadOnly=True", o.Agent.Calls);
        Assert.True(Find<StackPanel>(o.Window, "NewLink").IsEffectivelyVisible);
        var url = Find<SelectableTextBlock>(o.Window, "NewLinkUrl").Text;
        Assert.StartsWith("https://datasynx.test/l/", url, StringComparison.Ordinal);
        Assert.Equal(string.Empty, page.LinkPassword);
        Assert.StartsWith("Link made. Send the password separately", page.Done, StringComparison.Ordinal);
        Assert.Equal("file · password · download only · expires 24 Dec 2026 · opened 0 times", page.Links[0].Detail);

        await Click(Find<Button>(o.Window, "CopyNewLink"));
        Assert.Equal([url!], o.Pickers.Copied);
        Assert.Equal("Link copied.", page.Done);
        Assert.Equal("Done", Find<Button>(o.Window, "CancelLink").Content);
        await Click(Find<Button>(o.Window, "CancelLink"));
        Assert.False(Ui.Shown(o.Window, "LinkDialog"));

        await Click(Buttons(o.Window, "Links", "Allow previews")[0]);
        Assert.Contains($"UpdateLink link-4 expires={Now.AddDays(30).ToUnixTimeSeconds()} downloadOnly=False", o.Agent.Calls);
        Assert.False(page.Links[0].DownloadOnly);

        await Click(Buttons(o.Window, "Links", "Who opened it")[1]);
        Assert.Equal(["3 hours ago · 203.0.113.0/24 · browser · 2.5 KB downloaded"], page.Links[1].Accesses);
        await Click(Buttons(o.Window, "Links", "Who opened it")[2]);
        Assert.Equal(["Nobody has opened it yet."], page.Links[2].Accesses);

        await Click(Buttons(o.Window, "Links", "Revoke")[0]);
        Assert.Contains("RevokeLink link-4", o.Agent.Calls);
        Assert.Equal("The link to Docs/report.pdf no longer works.", page.Done);
        Assert.False(page.HasNewLink);
        Assert.Equal(["Docs/old.pdf", "Notes"], page.Links.Select(l => l.Name));
        Close(o);
    });

    [Theory]
    [InlineData("datasynx://shares", AppLinkKind.Shares, "")]
    [InlineData("datasynx:shares", AppLinkKind.Shares, "")]
    [InlineData("DataSynx://share?path=Projects%2FPlans%20A+B", AppLinkKind.Share, "Projects/Plans A+B")]
    [InlineData("datasynx://link?path=%2Fhome%2Fme%2FDataSynx%2Freport.pdf", AppLinkKind.Link, "/home/me/DataSynx/report.pdf")]
    [InlineData("datasynx://history?path=Docs/a.txt&x=1", AppLinkKind.History, "Docs/a.txt")]
    [InlineData("https://web.example.com/l/0195f0a2-0000-7000-8000-000000000001#AAAA", AppLinkKind.PublicLink, "https://web.example.com/l/0195f0a2-0000-7000-8000-000000000001#AAAA")]
    [InlineData("https://web.example.com/l/0195f0a2-0000-7000-8000-000000000001", AppLinkKind.None, "")] // no secret
    [InlineData("https://web.example.com/elsewhere#x", AppLinkKind.None, "")]
    [InlineData("datasynx://share", AppLinkKind.None, "")] // nothing to share
    [InlineData("datasynx://delete-everything", AppLinkKind.None, "")]
    [InlineData("file:///etc/passwd", AppLinkKind.None, "")]
    [InlineData("not a link", AppLinkKind.None, "")]
    [InlineData("--background", AppLinkKind.None, "")]
    public void Links_given_to_the_app_are_parsed(string text, AppLinkKind kind, string value) =>
        Assert.Equal(new AppLink(kind, value), AppLink.Parse(text));

    [Fact]
    public Task Links_open_the_page_they_name_and_public_links_go_to_the_web_viewer() => Headless.RunAsync(async () =>
    {
        // Before setup: kept, then handled once syncing starts.
        var agent = new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Root, Attached = true, SelectionDone = false };
        var o = await StartAsync(agent);
        Assert.True(await o.Vm.OpenLinkAsync("datasynx://share?path=Projects"));
        await Headless.UntilAsync(() => o.Vm.Page is OnboardingViewModel { Step: OnboardingStep.Selection }, "the first selective sync");
        await Click(Find<Button>(o.Window, "StartSyncButton"));
        await Headless.UntilAsync(() => o.Vm.Page is ShellViewModel, "the sections, after setup");
        await o.Vm.PendingLinkHandled;
        var shell = o.Vm.Shell!;
        var sharing = shell.Sharing;
        Assert.Equal(AppSection.Sharing, shell.Section);
        Assert.Equal((SharingTab.ByMe, "Projects", true), (sharing.Tab, sharing.SharePath, sharing.ShareDialogOpen));
        Assert.True(Ui.Shown(o.Window, "ShareDialog"));
        sharing.CloseDialogCommand.Execute(null);

        // While running: each opens its page (full paths inside the folder are made relative).
        Assert.True(await o.Vm.OpenLinkAsync("datasynx://link?path=" + Uri.EscapeDataString(Path.Combine(Root, "Docs", "a.pdf"))));
        Assert.Equal(AppSection.Sharing, shell.Section);
        Assert.Equal((SharingTab.Links, "Docs/a.pdf", true), (sharing.Tab, sharing.LinkPath, sharing.LinkDialogOpen));
        Assert.Equal("Links", ((TabStripItem)Find<TabStrip>(o.Window, "Tabs").SelectedItem!).Content);
        sharing.CloseDialogCommand.Execute(null);
        Assert.True(await o.Vm.OpenLinkAsync("datasynx://shares"));
        Assert.Equal(SharingTab.WithMe, sharing.Tab);

        o.Agent.VersionsByPath["Docs/a.txt"] = [new FileVersion { VersionId = ByteString.CopyFromUtf8("v1"), Size = 10, CreatedUnixSeconds = Now.AddHours(-1).ToUnixTimeSeconds(), Current = true, ByMe = true }];
        Assert.True(await o.Vm.OpenLinkAsync("datasynx://history?path=Docs/a.txt"));
        var problems = shell.Problems;
        Assert.Equal(AppSection.History, shell.Section);
        await Headless.UntilAsync(() => problems.Versions.Count == 1, "the file's history");
        Assert.Equal((0, "Docs/a.txt"), (problems.HistoryTab, problems.HistoryPath));
        Assert.True(Ui.Shown(o.Window, "VersionsTab"));

        Assert.True(await o.Vm.OpenLinkAsync("https://web.example.com/l/0195f0a2-0000-7000-8000-000000000001#AAAA"));
        Assert.Equal(["https://web.example.com/l/0195f0a2-0000-7000-8000-000000000001#AAAA"], o.OpenedPaths);
        Assert.False(await o.Vm.OpenLinkAsync("https://example.com/"));
        Close(o);
    });

    [Fact]
    public Task The_tray_says_what_needs_the_user_and_opens_it() => Headless.RunAsync(async () =>
    {
        var o = await StartAsync(WithShares());
        await Headless.UntilAsync(() => o.Vm.Page is ShellViewModel, "the sections");
        await o.Vm.Badges;
        var shown = 0;
        using var tray = new TrayMenu(o.Vm, () => shown++, () => { });
        Assert.Equal(2, o.Vm.Shell!.SharingBadge); // two invitations; the accepted share isn't paused
        var item = tray.Menu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "2 invitations need you…");
        item.Command!.Execute(null);
        await Headless.UntilAsync(() => o.Vm.Shell.Section == AppSection.Sharing, "sharing from the tray");
        Assert.Equal(1, shown);
        Close(o);
    });
}

using Avalonia.Controls;
using Avalonia.VisualTree;
using DataSynx.Desktop.ViewModels;
using DataSynx.Desktop.Views;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;

namespace DataSynx.Desktop.Tests;

/// <summary>History and problems in the app (F-8.5), through the real views against a fake agent.</summary>
public sealed class ProblemsTests
{
    private sealed class Pickers(string? file) : IFolderPicker, IFilePicker
    {
        public Task<string?> PickFolderAsync(string? start) => Task.FromResult<string?>(null);

        public Task<string?> PickFileAsync(string? start) => Task.FromResult(file);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-24T15:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\Users\me\DataSynx" : "/home/me/DataSynx";

    private static FileVersion Version(string id, ulong size, int hoursAgo, bool current = false, bool byMe = true) =>
        new() { VersionId = ByteString.CopyFromUtf8(id), Size = size, CreatedUnixSeconds = Now.AddHours(-hoursAgo).ToUnixTimeSeconds(), Current = current, ByMe = byMe };

    private static async Task<(MainWindow Window, MainWindowViewModel Vm, FakeAgent Agent, ProblemsViewModel Page)> OpenAsync(string? pickedFile = null, bool massDelete = false)
    {
        var agent = new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Root, Attached = true, SelectionDone = true };
        agent.ConflictList.Add(new Conflict { Id = 7, Kind = ConflictKind.Content, Path = "Docs/plan.md", CopyPath = "Docs/plan (Mac conflicted copy 2026-11-24).md", DetectedUnixMs = Now.AddMinutes(-5).ToUnixTimeMilliseconds() });
        agent.ConflictList.Add(new Conflict { Id = 8, Kind = ConflictKind.Name, Path = "Notes.txt", CopyPath = "Notes (Mac conflicted copy 2026-11-24).txt", DetectedUnixMs = Now.AddHours(-2).ToUnixTimeMilliseconds() });
        agent.UnsyncableList.Add(new Unsyncable { Path = "link-to-home", Reason = UnsyncableReason.SpecialFile });
        agent.UnsyncableList.Add(new Unsyncable { Path = "aux.txt", Reason = UnsyncableReason.Name });
        agent.VersionsByPath["Docs/report.txt"] = [Version("v3", 1500, 1, current: true), Version("v2", 1200, 26, byMe: false), Version("v1", 800, 72)];
        agent.ServerTrashList.Add(new ServerTrashItem { NodeId = ByteString.CopyFromUtf8("node-old"), Path = "Old", Folder = true, DeletedUnixSeconds = Now.AddDays(-2).ToUnixTimeSeconds() });
        agent.ServerTrashList.Add(new ServerTrashItem { NodeId = ByteString.CopyFromUtf8("node-b"), Path = "Docs/b.txt", Size = 2500, DeletedUnixSeconds = Now.AddHours(-3).ToUnixTimeSeconds() });
        agent.LocalTrashList.Add(new TrashedItem { Id = "t1", OriginalPath = "from-elsewhere.txt", TrashedUnixMs = Now.AddMinutes(-30).ToUnixTimeMilliseconds() });
        agent.LocalTrashList.Add(new TrashedItem { Id = "blocked", OriginalPath = "taken.txt", TrashedUnixMs = Now.AddMinutes(-40).ToUnixTimeMilliseconds() });
        agent.Publish(massDelete
            ? new AgentStatus { State = SyncState.WaitingForConfirmation, SyncRoot = Root, MassDelete = new MassDeletePending { Files = 1200, Total = 1500 } }
            : new AgentStatus { State = SyncState.UpToDate, SyncRoot = Root, Conflicts = 2, Unsyncable = 2 });
        var client = new AgentService.AgentServiceClient(new InProcessInvoker(agent));
        var window = new MainWindow();
        var vm = new MainWindowViewModel(client, new Pickers(pickedFile), _ => Task.FromResult(true)) { Clock = new FixedClock(Now), FilePicker = new Pickers(pickedFile) };
        window.DataContext = vm;
        window.Show();
        await vm.StartAsync();
        await Headless.UntilAsync(() => vm.Page is StatusViewModel, "the status");
        await Click(Find<Button>(window, "ProblemsButton"));
        var page = Assert.IsType<ProblemsViewModel>(vm.Page);
        await Headless.UntilAsync(() => page.LocalTrash.Count == 2, "the page loaded");
        return (window, vm, agent, page);
    }

    private static T Find<T>(Control root, string name) where T : Control
    {
        Headless.Pump();
        root.UpdateLayout();
        Headless.Pump();
        return root.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name) ?? throw new InvalidOperationException($"No {typeof(T).Name} named {name}.");
    }

    private static List<Button> Buttons(Control root, string items, string content) =>
        [.. Find<ItemsControl>(root, items).GetVisualDescendants().OfType<Button>().Where(b => b.Content as string == content)];

    private static void Tab(Window window, string header)
    {
        var tabs = Find<TabControl>(window, "Tabs");
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => (string?)t.Header == header);
        Headless.Pump();
    }

    private static async Task Click(Button button)
    {
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, $"{button.Name ?? button.Content?.ToString()} can't be clicked.");
        button.Command!.Execute(button.CommandParameter);
        if (button.Command is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand { ExecutionTask: { } running })
        {
            await running;
        }

        Headless.Pump();
    }

    [Fact]
    public Task Conflicts_and_what_cant_sync_are_explained_and_conflicts_dismissed() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, page) = await OpenAsync();
        Assert.False(Find<Border>(window, "MassDelete").IsEffectivelyVisible);
        Assert.Equal(["Docs/plan.md", "Notes.txt"], page.Conflicts.Select(c => c.Path));
        Assert.Contains("changed here and on another device", page.Conflicts[0].Explanation, StringComparison.Ordinal);
        Assert.Contains("Docs/plan (Mac conflicted copy 2026-11-24).md", page.Conflicts[0].Explanation, StringComparison.Ordinal);
        Assert.Contains("took this name", page.Conflicts[1].Explanation, StringComparison.Ordinal);
        Assert.Equal(["5 minutes ago", "2 hours ago"], page.Conflicts.Select(c => c.When));
        Assert.Contains("symbolic link", page.Unsyncable[0].Explanation, StringComparison.Ordinal);
        Assert.Contains("can't be used on this computer", page.Unsyncable[1].Explanation, StringComparison.Ordinal);

        await Click(Buttons(window, "Conflicts", "Dismiss")[0]);
        Assert.Contains("DismissConflict 7 forget=True", agent.Calls);
        Assert.Equal(["Notes.txt"], page.Conflicts.Select(c => c.Path));

        await Click(Find<Button>(window, "CloseButton"));
        Assert.IsType<StatusViewModel>(vm.Page);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task A_mass_delete_waits_for_the_users_decision_here() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, page) = await OpenAsync(massDelete: true);
        Assert.True(Find<Border>(window, "MassDelete").IsEffectivelyVisible);
        Assert.StartsWith("1,200 of your 1,500 files", page.MassDelete, StringComparison.Ordinal);
        await Click(Find<Button>(window, "KeepFiles"));
        Assert.Contains("ConfirmMassDelete False", agent.Calls);
        Assert.False(page.MassDeleteWaiting);
        Assert.StartsWith("Keeping them", page.Done, StringComparison.Ordinal);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task A_files_history_is_shown_and_an_old_version_restored_in_place_or_as_a_copy() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, page) = await OpenAsync(pickedFile: Path.Combine(Root, "Docs", "report.txt"));
        Tab(window, "Version history");
        await Click(Find<Button>(window, "ChooseFile"));
        Assert.Equal("Docs/report.txt", Find<TextBox>(window, "HistoryPath").Text);
        Assert.Equal(["an hour ago · 1.5 KB · by you · current", "yesterday · 1.2 KB · by someone you share with", "3 days ago · 800 B · by you"], page.Versions.Select(v => v.Summary));
        Assert.Equal(2, Buttons(window, "Versions", "Restore").Count(b => b.IsEffectivelyVisible)); // not on the current one

        await Click(Buttons(window, "Versions", "Restore as a copy").First(b => b.IsEffectivelyVisible));
        Assert.Contains("RestoreVersion Docs/report.txt v2 copy=True", agent.Calls);
        Assert.Equal("Restored as Docs/report (restored 2026-11-24 1530).txt.", page.Done);

        await Click(Buttons(window, "Versions", "Restore").Last(b => b.IsEffectivelyVisible));
        Assert.Contains("RestoreVersion Docs/report.txt v1 copy=False", agent.Calls);
        Assert.Equal("Restored Docs/report.txt to the version from 3 days ago.", page.Done);
        Assert.Equal(4, page.Versions.Count); // reloaded: the restore is the new current version

        // Typed, and not a synced file: the agent's reason is shown.
        Find<TextBox>(window, "HistoryPath").Text = "nowhere.txt";
        await Click(Find<Button>(window, "ShowHistory"));
        Assert.Contains("isn't a synced file", page.Error, StringComparison.Ordinal);
        Assert.Empty(page.Versions);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task A_file_outside_the_folder_has_no_history_here() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, page) = await OpenAsync(pickedFile: OperatingSystem.IsWindows() ? @"C:\elsewhere\x.txt" : "/tmp/x.txt");
        Tab(window, "Version history");
        await Click(Find<Button>(window, "ChooseFile"));
        Assert.Equal("Choose a file inside your DataSynx folder.", page.Error);
        Assert.DoesNotContain(agent.Calls, c => c.StartsWith("ListVersions", StringComparison.Ordinal));
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task Deleted_files_are_restored_and_deleting_for_good_needs_confirming() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, page) = await OpenAsync();
        Tab(window, "Deleted files");
        Assert.Equal(["Docs/b.txt", "Old"], page.ServerTrash.Select(t => t.Path)); // newest first
        Assert.Equal(["2.5 KB · deleted 3 hours ago", "Folder · deleted 2 days ago"], page.ServerTrash.Select(t => t.Summary));

        await Click(Buttons(window, "ServerTrash", "Restore")[0]);
        Assert.Contains("RestoreFromServerTrash node-b", agent.Calls);
        Assert.Equal("Restored Docs/b.txt.", page.Done);

        var purge = Buttons(window, "ServerTrash", "Delete for good…").Single();
        await Click(purge);
        Assert.DoesNotContain(agent.Calls, c => c.StartsWith("Purge", StringComparison.Ordinal));
        Assert.Equal("Delete for good: it can't be undone", purge.Content);
        await Click(purge);
        Assert.Contains("PurgeFromServerTrash node-old", agent.Calls);
        Assert.Empty(page.ServerTrash);

        // Removed here because deleted elsewhere: put back, or told why not.
        await Click(Buttons(window, "LocalTrash", "Put back")[1]);
        Assert.Contains("something is in its place", page.Done, StringComparison.Ordinal);
        await Click(Buttons(window, "LocalTrash", "Put back")[0]);
        Assert.StartsWith("Put from-elsewhere.txt back", page.Done, StringComparison.Ordinal);
        Assert.Equal(["taken.txt"], page.LocalTrash.Select(t => t.Path));
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task The_tray_opens_the_page_and_counts_the_problems() => Headless.RunAsync(async () =>
    {
        var agent = new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Root, Attached = true, SelectionDone = true };
        agent.Publish(new AgentStatus { State = SyncState.UpToDate, SyncRoot = Root, Conflicts = 0, Unsyncable = 2 });
        var client = new AgentService.AgentServiceClient(new InProcessInvoker(agent));
        using var vm = new MainWindowViewModel(client, new Pickers(null), _ => Task.FromResult(true));
        using var tray = new TrayMenu(vm, () => { }, () => { });
        await vm.StartAsync();
        await Headless.UntilAsync(() => tray.Menu.Items.OfType<NativeMenuItem>().Any(i => i.Header == "Problems (2)…"), "the count in the tray");
        tray.Menu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Problems (2)…").Command!.Execute(null);
        await Headless.UntilAsync(() => vm.Page is ProblemsViewModel, "the page");
    });
}

using Avalonia.Controls;
using DataSynx.Desktop.ViewModels;
using DataSynx.Protocol.Agent.V1;

namespace DataSynx.Desktop.Tests;

/// <summary>The menu-bar / tray menu and the status page's activity and transfers (F-8.3).</summary>
public sealed class TrayTests
{
    private sealed class NoPicker : IFolderPicker
    {
        public Task<string?> PickFolderAsync(string? start) => Task.FromResult<string?>(null);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\Users\me\DataSynx" : "/home/me/DataSynx";

    private static string In(params string[] parts) => Path.Combine([Root, .. parts]);

    private static List<string> Headers(NativeMenu menu) => [.. menu.Items.Select(i => i is NativeMenuItem m and not NativeMenuItemSeparator ? m.Header ?? string.Empty : "—")];

    private static NativeMenuItem ItemOf(NativeMenu menu, string header) => menu.Items.OfType<NativeMenuItem>().Single(i => i.Header == header);

    [Fact]
    public Task The_tray_shows_the_status_transfers_and_recent_activity_and_acts_on_it() => Headless.RunAsync(async () =>
    {
        var now = DateTimeOffset.Parse("2026-11-24T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var agent = new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Root, Attached = true, SelectionDone = true };
        agent.Recent.Add(new Activity { Path = In("Docs", "plan.md"), Kind = ActivityKind.Uploaded, UnixMs = now.AddMinutes(-5).ToUnixTimeMilliseconds() });
        agent.Recent.Add(new Activity { Path = In("photo.jpg"), Kind = ActivityKind.Downloaded, UnixMs = now.AddSeconds(-20).ToUnixTimeMilliseconds() });
        agent.Publish(new AgentStatus { State = SyncState.UpToDate, AccountEmail = "me@example.com", SyncRoot = Root });
        var client = new AgentService.AgentServiceClient(new InProcessInvoker(agent));
        var opened = new List<string>();
        var shown = 0;
        var quit = 0;
        using var vm = new MainWindowViewModel(client, new NoPicker(), _ => Task.FromResult(true))
        {
            Clock = new FixedClock(now),
            OpenPath = opened.Add,
        };
        using var tray = new TrayMenu(vm, () => shown++, () => quit++);
        Assert.Equal(["Starting DataSynx…", "—", "Set up DataSynx…", "—", "Quit DataSynx"], Headers(tray.Menu));
        Assert.Equal("attention", tray.IconKind);

        await vm.StartAsync();
        var status = Assert.IsType<StatusViewModel>(vm.Page);
        await Headless.UntilAsync(() => status.Activity.Count == 2 && tray.IconKind == "ok", "the status and activity");
        Assert.Equal(["Up to date", "—", "Recent activity", "Open DataSynx folder", "Pause syncing", "Open DataSynx…", "History and deleted files…", "Sharing…", "Security…", "Preferences…", "—", "Quit DataSynx"], Headers(tray.Menu));
        Assert.Equal("DataSynx — Up to date", tray.ToolTip);
        Assert.False(ItemOf(tray.Menu, "Up to date").IsEnabled);
        var recent = ItemOf(tray.Menu, "Recent activity").Menu!;
        Assert.Equal(["plan.md — uploaded 5 minutes ago", "photo.jpg — downloaded just now"], Headers(recent));
        Assert.Equal("Uploaded · Docs · 5 minutes ago", status.Activity[0].Summary);
        Assert.Equal("Downloaded · just now", status.Activity[1].Summary);

        // Clicking a recent file opens its folder; the folder item opens the sync folder.
        Click((NativeMenuItem)recent.Items[0]);
        Click(ItemOf(tray.Menu, "Open DataSynx folder"));
        Assert.Equal([In("Docs"), Root], opened);

        // Pause from the tray.
        Click(ItemOf(tray.Menu, "Pause syncing"));
        await Headless.UntilAsync(() => tray.IconKind == "paused", "paused");
        Assert.Contains("Resume syncing", Headers(tray.Menu));
        Click(ItemOf(tray.Menu, "Resume syncing"));
        await Headless.UntilAsync(() => tray.IconKind == "ok", "resumed");

        // Syncing: the transfers line with speed and time left, and the activity refreshed.
        agent.Recent.Insert(0, new Activity { Path = In("new.txt"), Kind = ActivityKind.Uploaded, UnixMs = now.ToUnixTimeMilliseconds() });
        agent.Publish(new AgentStatus { State = SyncState.Syncing, FilesPending = 4, BytesPending = 600_000_000, UploadBytesPerSecond = 2_500_000, DownloadBytesPerSecond = 500_000, SyncRoot = Root });
        await Headless.UntilAsync(() => tray.IconKind == "busy" && status.Activity.Count == 3, "syncing");
        Assert.Equal(["Syncing 4 files…", "↑ 2.5 MB/s · ↓ 500 KB/s · about 3 minutes left", "—"], Headers(tray.Menu)[..3]);

        // An error says why.
        agent.Publish(new AgentStatus { State = SyncState.Error, Error = "The sync folder is missing." });
        await Headless.UntilAsync(() => Headers(tray.Menu)[0] == "Can't sync", "the error");
        Assert.Equal("The sync folder is missing.", Headers(tray.Menu)[1]);
        Assert.Equal("attention", tray.IconKind);

        Click(ItemOf(tray.Menu, "Open DataSynx…"));
        Click(ItemOf(tray.Menu, "Quit DataSynx"));
        Assert.Equal((1, 1), (shown, quit));
    });

    private static void Click(NativeMenuItem item)
    {
        Assert.True(item.IsEnabled, $"{item.Header} is disabled.");
        item.Command!.Execute(item.CommandParameter);
        Headless.Pump();
    }

    [Theory]
    [InlineData(999UL, "999 B")]
    [InlineData(1_500UL, "1.5 KB")]
    [InlineData(2_500_000UL, "2.5 MB")]
    [InlineData(3_250_000_000UL, "3.25 GB")]
    public void Sizes_read_naturally(ulong bytes, string text) => Assert.Equal(text, StatusViewModel.Size(bytes));

    [Theory]
    [InlineData(30, "less than a minute left")]
    [InlineData(75, "about a minute left")]
    [InlineData(600, "about 10 minutes left")]
    [InlineData(4000, "about an hour left")]
    [InlineData(4 * 3600, "about 4 hours left")]
    public void Time_left_reads_naturally(int seconds, string text) => Assert.Equal(text, StatusViewModel.TimeLeft(TimeSpan.FromSeconds(seconds)));

    private static readonly string[] Kinds = ["ok", "busy", "paused", "offline", "attention"];

    [Fact]
    public Task Every_tray_icon_is_bundled() => Headless.RunAsync(() =>
    {
        foreach (var kind in Kinds)
        {
            Assert.NotNull(App.LoadIcon($"tray-{kind}@2x.png"));
        }

        Assert.NotNull(App.LoadIcon("app.png"));
        return Task.CompletedTask;
    });
}

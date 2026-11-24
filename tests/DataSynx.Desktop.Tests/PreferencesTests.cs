using Avalonia.Controls;
using Avalonia.VisualTree;
using DataSynx.Desktop.ViewModels;
using DataSynx.Desktop.Views;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;

namespace DataSynx.Desktop.Tests;

/// <summary>Preferences in the app (F-8.4), through the real views against a fake agent.</summary>
public sealed class PreferencesTests
{
    private sealed class Picker(string? answer) : IFolderPicker
    {
        public Task<string?> PickFolderAsync(string? start) => Task.FromResult(answer);
    }

    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\Users\me\DataSynx" : "/home/me/DataSynx";
    private static readonly string NewParent = OperatingSystem.IsWindows() ? @"D:\Sync" : "/mnt/data";
    private const string AppPath = "/Applications/DataSynx.app/Contents/MacOS/DataSynx";

    private static async Task<(MainWindow Window, MainWindowViewModel Vm, FakeAgent Agent, PreferencesViewModel Prefs)> OpenAsync()
    {
        var agent = new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Root, Attached = true, SelectionDone = true };
        agent.Excluded.Add("Photos");
        agent.Prefs.UploadLimitBytesPerSecond = 250_000;
        agent.Prefs.IgnorePatterns.Add("*.log");
        agent.AccountDevices.Add(new AccountDevice { DeviceId = ByteString.CopyFromUtf8("this-device-0001"), Name = "My Mac", Current = true });
        agent.AccountDevices.Add(new AccountDevice { DeviceId = ByteString.CopyFromUtf8("old-laptop-00001"), Name = "Old laptop", LastSeenUnixSeconds = DateTimeOffset.UtcNow.AddDays(-3).ToUnixTimeSeconds() });
        agent.Publish(new AgentStatus { State = SyncState.UpToDate, AccountEmail = "me@example.com", SyncRoot = Root });
        var client = new AgentService.AgentServiceClient(new InProcessInvoker(agent));
        var window = new MainWindow();
        var vm = new MainWindowViewModel(client, new Picker(NewParent), _ => Task.FromResult(true)) { AppPath = AppPath };
        window.DataContext = vm;
        window.Show();
        await vm.StartAsync();
        await Headless.UntilAsync(() => vm.Page is StatusViewModel, "the status");
        await Click(window, "PreferencesButton");
        var prefs = Assert.IsType<PreferencesViewModel>(vm.Page);
        await Headless.UntilAsync(() => prefs.Devices.Count == 2 && prefs.RemoteFolders.Count == 2, "preferences loaded");
        return (window, vm, agent, prefs);
    }

    private static T Find<T>(Window window, string name) where T : Control
    {
        Headless.Pump();
        window.UpdateLayout();
        Headless.Pump();
        return window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name) ?? throw new InvalidOperationException($"No {typeof(T).Name} named {name}.");
    }

    private static void Tab(Window window, string header)
    {
        var tabs = Find<TabControl>(window, "Tabs");
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => (string?)t.Header == header);
        Headless.Pump();
    }

    private static async Task Click(Window window, string name) => await Run(Find<Button>(window, name));

    private static async Task Run(Button button)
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
    public Task Sending_diagnostics_is_off_until_the_user_turns_it_on() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, prefs) = await OpenAsync();
        var box = Find<CheckBox>(window, "ShareDiagnostics");
        Assert.False(box.IsChecked);
        box.IsChecked = true;
        await Click(window, "SaveGeneral");
        Assert.True(agent.Prefs.ShareDiagnostics);
        Assert.True(prefs.ShareDiagnostics);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public void The_apps_crash_reports_are_sanitized_exactly_as_the_agents()
    {
        Exception e;
        try
        {
            try
            {
                throw new FileNotFoundException("Could not find /home/jon/Secret.docx", "/home/jon/Secret.docx");
            }
            catch (FileNotFoundException inner)
            {
                throw new InvalidOperationException("Opening /home/jon/Secret.docx failed", inner);
            }
        }
        catch (InvalidOperationException outer)
        {
            e = outer;
        }

        var at = DateTimeOffset.FromUnixTimeSeconds(1_790_000_000);
        var app = DataSynx.Desktop.Agent.AppCrashes.Report(e, at);
        var agent = DataSynx.Agent.Daemon.CrashReports.From(e, "app", at);
        Assert.Equal(agent, app);
        Assert.DoesNotContain("Secret", app.ToString(), StringComparison.Ordinal);

        var data = Path.Combine(Path.GetTempPath(), "dsx-appcrash-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            DataSynx.Desktop.Agent.AppCrashes.Save(data, e, at);
            var waiting = Assert.Single(new DataSynx.Agent.Daemon.DiagnosticsStore(data).Pending()); // the agent reads the app's file
            Assert.Equal(app, waiting.Crash);
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public Task General_and_network_settings_are_shown_edited_and_saved_whole() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, prefs) = await OpenAsync();
        Assert.True(Find<CheckBox>(window, "PauseOnBattery").IsEnabled);
        Assert.False(Find<CheckBox>(window, "PauseOnMetered").IsEnabled); // this device can't tell

        Find<CheckBox>(window, "StartAtLogin").IsChecked = true;
        Find<CheckBox>(window, "PauseOnBattery").IsChecked = true;
        Tab(window, "Network");
        Assert.Equal("250", Find<TextBox>(window, "UploadLimit").Text);
        Find<TextBox>(window, "DownloadLimit").Text = "lots";
        await Click(window, "SaveNetwork");
        Assert.Contains("whole numbers", prefs.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(agent.Calls, c => c.StartsWith("SetPreferences", StringComparison.Ordinal));

        Find<TextBox>(window, "DownloadLimit").Text = " 1500 ";
        Find<RadioButton>(window, "ProxyManual").IsChecked = true;
        Headless.Pump();
        Assert.True(Find<TextBox>(window, "ProxyUrl").IsEnabled);
        Find<TextBox>(window, "ProxyUrl").Text = "socks://nope";
        await Click(window, "SaveNetwork");
        Assert.Contains("proxy address", prefs.Error, StringComparison.Ordinal);

        Find<TextBox>(window, "ProxyUrl").Text = "http://proxy.example.com:8080";
        await Click(window, "SaveNetwork");
        Assert.Equal("Saved.", Find<TextBlock>(window, "SavedText").Text);
        Assert.Equal($"SetPreferences up=250000 down=1500000 login=True battery=True proxy=Manual:http://proxy.example.com:8080 ignore=*.log app={AppPath}",
            agent.Calls.Last(c => c.StartsWith("SetPreferences", StringComparison.Ordinal)));

        // Done: back to the status, still watching.
        await Click(window, "CloseButton");
        Assert.IsType<StatusViewModel>(vm.Page);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task Sync_settings_move_the_folder_change_what_syncs_and_what_is_never_synced() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, prefs) = await OpenAsync();
        Tab(window, "Sync");
        Assert.Equal(Root, Find<TextBlock>(window, "FolderPath").Text);
        Assert.Equal([true, false], prefs.RemoteFolders.Select(f => f.Included)); // Docs syncs, Photos doesn't
        Assert.Equal(["Old"], prefs.RemoteFolders[0].Children.Select(f => f.Name));

        // Photos back on this computer.
        window.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content as string == "Photos").IsChecked = true;
        Headless.Pump();
        await prefs.RemoteFolders[1].Pending;
        Assert.Empty(agent.Excluded);

        // The folder moves into the picked place, keeping its name.
        await Click(window, "MoveFolder");
        Assert.Equal($"MoveFolder {Path.Combine(NewParent, "DataSynx")}", agent.Calls.Last());
        Assert.Equal(Path.Combine(NewParent, "DataSynx"), Find<TextBlock>(window, "FolderPath").Text);
        Assert.StartsWith("Moved.", prefs.Saved, StringComparison.Ordinal);

        Find<TextBox>(window, "IgnorePatterns").Text = "*.log\n\n  node_modules  \n*.tmp2";
        await Click(window, "SaveSync");
        Assert.Contains("ignore=*.log,node_modules,*.tmp2", agent.Calls.Last(), StringComparison.Ordinal);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task Devices_are_renamed_and_another_is_revoked_only_after_confirming() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, prefs) = await OpenAsync();
        Tab(window, "Account");
        var cards = Find<ItemsControl>(window, "Devices").GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("card")).ToList();
        Assert.Equal(2, cards.Count);
        Assert.Equal(["This device", "Last seen 3 days ago"], prefs.Devices.Select(d => d.Seen));
        Assert.False(cards[0].GetVisualDescendants().OfType<Button>().Single(b => b.Command == prefs.Devices[0].RevokeCommand).IsEffectivelyVisible); // not this one

        prefs.Devices[1].NewName = "Spare laptop";
        await Run(cards[1].GetVisualDescendants().OfType<Button>().Single(b => (string?)b.Content == "Rename"));
        await Headless.UntilAsync(() => prefs.Devices.Count == 2 && prefs.Devices[1].Name == "Spare laptop", "the new name");

        cards = Find<ItemsControl>(window, "Devices").GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("card")).ToList();
        var revoke = cards[1].GetVisualDescendants().OfType<Button>().Single(b => b.Command == prefs.Devices[1].RevokeCommand);
        await Run(revoke);
        Assert.DoesNotContain("Revoke", agent.Calls);
        Assert.Equal("Revoke it: it stops syncing at once", revoke.Content);
        await Run(revoke);
        Assert.Contains("Revoke", agent.Calls);
        await Headless.UntilAsync(() => prefs.Devices.Count == 1, "the device gone");

        // Signing out from here goes back to the start.
        await Click(window, "PrefsSignOut");
        await Headless.UntilAsync(() => vm.Page is OnboardingViewModel, "onboarding");
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task The_tray_opens_preferences_and_keeps_following_the_status_meanwhile() => Headless.RunAsync(async () =>
    {
        var agent = new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Root, Attached = true, SelectionDone = true };
        agent.Publish(new AgentStatus { State = SyncState.UpToDate, SyncRoot = Root });
        var client = new AgentService.AgentServiceClient(new InProcessInvoker(agent));
        using var vm = new MainWindowViewModel(client, new Picker(null), _ => Task.FromResult(true));
        var shown = 0;
        using var tray = new TrayMenu(vm, () => shown++, () => { });
        await vm.StartAsync();
        await Headless.UntilAsync(() => tray.IconKind == "ok", "the status");
        var item = tray.Menu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Preferences…");
        item.Command!.Execute(null);
        await Headless.UntilAsync(() => vm.Page is PreferencesViewModel, "preferences");
        Assert.Equal(1, shown);

        agent.Publish(new AgentStatus { State = SyncState.Paused, PausedReason = "Paused while on battery power", SyncRoot = Root });
        await Headless.UntilAsync(() => tray.IconKind == "paused", "the tray still following");
        Assert.Equal("Paused while on battery power", tray.Menu.Items.OfType<NativeMenuItem>().First().Header);
    });
}

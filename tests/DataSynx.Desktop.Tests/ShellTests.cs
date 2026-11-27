using Avalonia.Controls;
using DataSynx.Desktop.ViewModels;
using DataSynx.Desktop.Views;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;

namespace DataSynx.Desktop.Tests;

/// <summary>The main window's layout (F-8.20, D-66): the sidebar, one section at a time, badges, and Settings in a window of their own.</summary>
public sealed class ShellTests
{
    private sealed class NoPicker : IFolderPicker
    {
        public Task<string?> PickFolderAsync(string? start) => Task.FromResult<string?>(null);
    }

    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\Users\me\DataSynx" : "/home/me/DataSynx";

    private static readonly string[] Views = ["Overview", "Sharing", "Problems", "History", "Security"];

    private static async Task<(MainWindow Window, MainWindowViewModel Vm, FakeAgent Agent)> OpenAsync(FakeAgent agent)
    {
        var client = new AgentService.AgentServiceClient(new InProcessInvoker(agent));
        var window = new MainWindow();
        var vm = new MainWindowViewModel(client, new NoPicker(), _ => Task.FromResult(true));
        window.DataContext = vm;
        window.Show();
        await vm.StartAsync();
        await Headless.UntilAsync(() => vm.Page is ShellViewModel, "the sections");
        await vm.Badges;
        Headless.Pump();
        return (window, vm, agent);
    }

    private static FakeAgent Agent()
    {
        var agent = new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Root, Attached = true, SelectionDone = true };
        agent.Publish(new AgentStatus { State = SyncState.UpToDate, AccountEmail = "me@example.com", SyncRoot = Root });
        return agent;
    }

    [Fact]
    public Task The_sidebar_shows_one_section_at_a_time_and_loads_it() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent) = await OpenAsync(Agent());
        var shell = vm.Shell!;
        Assert.Equal(AppSection.Overview, shell.Section);
        Assert.Equal(["Overview"], Views.Where(v => Ui.Shown(window, v)));
        Assert.Equal("me@example.com", Ui.Find<TextBlock>(window, "SidebarEmail").Text);
        Assert.Equal("M", shell.Initial);

        // Each section loads afresh when picked: something new at the agent shows up.
        agent.Received.Add(new ReceivedShare { ShareId = ByteString.CopyFromUtf8("in-1"), OwnerEmail = "ana@example.com", Folder = true, Status = ReceivedShareStatus.Pending });
        agent.ConflictList.Add(new Conflict { Id = 1, Kind = ConflictKind.Content, Path = "a.txt", CopyPath = "a (copy).txt" });
        agent.ServerTrashList.Add(new ServerTrashItem { NodeId = ByteString.CopyFromUtf8("n"), Path = "gone.txt", Size = 1 });
        agent.ContactList.Add(new Contact { AccountId = ByteString.CopyFromUtf8("c"), Email = "ana@example.com", SafetyNumber = "1 2 3" });
        var loaded = new Dictionary<AppSection, Func<bool>>
        {
            [AppSection.Sharing] = () => shell.Sharing.Invitations.Count == 1,
            [AppSection.Problems] = () => shell.Problems.Conflicts.Count == 1,
            [AppSection.History] = () => shell.Problems.ServerTrash.Count == 1,
            [AppSection.Security] = () => shell.Security.Contacts.Count == 1,
        };
        foreach (var (section, view) in new[] { (AppSection.Sharing, "Sharing"), (AppSection.Problems, "Problems"), (AppSection.History, "History"), (AppSection.Security, "Security") })
        {
            await Ui.Section(window, vm, section);
            Assert.Equal([view], Views.Where(v => Ui.Shown(window, v)));
            Assert.True(loaded[section](), $"{section} wasn't loaded");
        }

        await Ui.Section(window, vm, AppSection.Overview);
        Assert.Equal(["Overview"], Views.Where(v => Ui.Shown(window, v)));

        // Problems and History are one model, two sections, each with its own tabs.
        Assert.Same(shell.Problems, Ui.Find<HistoryView>(window, "History").DataContext);
        Assert.Equal(["History & trash", "Problems"], new[] { ShellViewModel.TitleOf(AppSection.History), ShellViewModel.TitleOf(AppSection.Problems) });
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task Badges_count_what_needs_the_user_and_hide_at_zero() => Headless.RunAsync(async () =>
    {
        var agent = Agent();
        var (window, vm, _) = await OpenAsync(agent);
        Assert.False(Ui.Shown(window, "ProblemsBadge"));
        Assert.False(Ui.Shown(window, "SharingBadge"));
        Assert.False(Ui.Shown(window, "SecurityBadge"));
        Assert.Equal(string.Empty, vm.Shell!.AttentionSummary);
        window.Close();
        vm.Dispose();

        agent = Agent();
        agent.Publish(new AgentStatus { State = SyncState.UpToDate, AccountEmail = "me@example.com", SyncRoot = Root, Conflicts = 1, Unsyncable = 2 });
        agent.Received.Add(new ReceivedShare { ShareId = ByteString.CopyFromUtf8("in-1"), OwnerEmail = "ana@example.com", Folder = true, Status = ReceivedShareStatus.Pending });
        agent.ApprovalRequests.Add(new DeviceApprovalRequest { RequestId = ByteString.CopyFromUtf8("req-1"), Platform = "Linux", Phrase = "a b c" });
        (window, vm, _) = await OpenAsync(agent);
        var shell = vm.Shell!;
        await Headless.UntilAsync(() => shell.ProblemsBadge == 3, "the problems count");
        Assert.Equal((3, 1, 1), (shell.ProblemsBadge, shell.SharingBadge, shell.SecurityBadge));
        Assert.True(Ui.Shown(window, "ProblemsBadge") && Ui.Shown(window, "SharingBadge") && Ui.Shown(window, "SecurityBadge"));
        Assert.Contains("attention", Ui.Find<Border>(window, "ProblemsBadge").Classes);
        Assert.Equal("3 problems and 1 invitation and 1 device waiting need you", shell.AttentionSummary);
        Assert.Equal(AppSection.Problems, shell.MostUrgent);

        // A held mass delete counts too.
        agent.Publish(new AgentStatus { State = SyncState.WaitingForConfirmation, SyncRoot = Root, MassDelete = new MassDeletePending { Files = 10, Total = 20 } });
        await Headless.UntilAsync(() => shell.ProblemsBadge == 1, "the held delete");
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task Settings_open_once_in_their_own_window_and_only_once_set_up() => Headless.RunAsync(async () =>
    {
        var onboarding = new FakeAgent();
        using (var early = new MainWindowViewModel(new AgentService.AgentServiceClient(new InProcessInvoker(onboarding)), new NoPicker(), _ => Task.FromResult(true)))
        {
            await early.StartAsync();
            Assert.Null(await early.OpenSettingsAsync()); // nothing to set before signing in
        }

        var (window, vm, _) = await OpenAsync(Agent());
        var opened = 0;
        vm.SettingsOpened += (_, _) => opened++;
        await Ui.Click(Ui.Find<Button>(window, "SettingsButton"));
        await Headless.UntilAsync(() => vm.Settings is not null, "settings");
        var first = vm.Settings;
        Assert.Same(first, await vm.OpenSettingsAsync()); // brought forward, not opened twice
        Assert.Equal(2, opened);
        vm.SettingsClosed();
        Assert.Null(vm.Settings);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task Onboarding_shows_how_far_along_it_is() => Headless.RunAsync(async () =>
    {
        var agent = new FakeAgent();
        var client = new AgentService.AgentServiceClient(new InProcessInvoker(agent));
        var window = new MainWindow();
        using var vm = new MainWindowViewModel(client, new NoPicker(), _ => Task.FromResult(true));
        window.DataContext = vm;
        window.Show();
        await vm.StartAsync();
        var page = Assert.IsType<OnboardingViewModel>(vm.Page);
        Assert.True(Ui.Shown(window, "ProgressDots"));
        foreach (var (step, progress) in new[] { (OnboardingStep.Welcome, 0), (OnboardingStep.SignIn, 1), (OnboardingStep.WaitingApproval, 1), (OnboardingStep.RecoveryKey, 2), (OnboardingStep.VerifyEmail, 2), (OnboardingStep.Selection, 3), (OnboardingStep.Finished, 4) })
        {
            page.Step = step;
            Assert.Equal(progress, page.Progress);
        }

        window.Close();
    });

    [Fact]
    public void The_title_row_is_drawn_only_on_Windows() => Assert.Equal(OperatingSystem.IsWindows(), MainWindow.DrawsTitleBar);
}

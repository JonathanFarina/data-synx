using Avalonia.Controls;
using Avalonia.VisualTree;
using DataSynx.Desktop.ViewModels;
using DataSynx.Desktop.Views;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;

namespace DataSynx.Desktop.Tests;

/// <summary>Security in the app (F-8.6), through the real views against a fake agent.</summary>
public sealed class SecurityTests
{
    private sealed class NoPicker : IFolderPicker
    {
        public Task<string?> PickFolderAsync(string? start) => Task.FromResult<string?>(null);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-24T15:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\Users\me\DataSynx" : "/home/me/DataSynx";

    private static async Task<(MainWindow Window, MainWindowViewModel Vm, FakeAgent Agent, SecurityViewModel Page)> OpenAsync()
    {
        var agent = new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Root, Attached = true, SelectionDone = true };
        agent.Security.Events.Add(new AccountSecurityEvent { Description = "Signed in", Device = "Jon's Mac", IpPrefix = "203.0.113.0/24", AtUnixSeconds = Now.AddHours(-2).ToUnixTimeSeconds() });
        agent.Security.Events.Add(new AccountSecurityEvent { Description = "Password changed", AtUnixSeconds = Now.AddDays(-3).ToUnixTimeSeconds() });
        agent.ApprovalRequests.Add(new DeviceApprovalRequest { RequestId = ByteString.CopyFromUtf8("req-1"), Platform = "Linux", Phrase = "orbit maple seven lantern", CreatedUnixSeconds = Now.AddSeconds(-20).ToUnixTimeSeconds() });
        agent.ApprovalRequests.Add(new DeviceApprovalRequest { RequestId = ByteString.CopyFromUtf8("req-2"), Platform = "Mac", Phrase = "copper river nine falcon", CreatedUnixSeconds = Now.AddMinutes(-3).ToUnixTimeSeconds() });
        agent.ContactList.Add(new Contact { AccountId = ByteString.CopyFromUtf8("acct-ana"), Email = "ana@example.com", SafetyNumber = "12345 67890 12345 67890", Verified = false });
        agent.ContactList.Add(new Contact { AccountId = ByteString.CopyFromUtf8("acct-bo"), Email = "bo@example.com", SafetyNumber = "55555 66666 77777 88888", Verified = true });
        agent.Publish(new AgentStatus { State = SyncState.UpToDate, SyncRoot = Root });
        var client = new AgentService.AgentServiceClient(new InProcessInvoker(agent));
        var window = new MainWindow();
        var vm = new MainWindowViewModel(client, new NoPicker(), _ => Task.FromResult(true)) { Clock = new FixedClock(Now) };
        window.DataContext = vm;
        window.Show();
        await vm.StartAsync();
        await Headless.UntilAsync(() => vm.Page is StatusViewModel, "the status");
        await Click(Find<Button>(window, "SecurityButton"));
        var page = Assert.IsType<SecurityViewModel>(vm.Page);
        await Headless.UntilAsync(() => page.Contacts.Count == 2, "the page loaded");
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
    public Task The_account_shows_its_two_step_state_and_recent_events() => Headless.RunAsync(async () =>
    {
        var (window, vm, _, page) = await OpenAsync();
        Assert.Equal("me@example.com", Find<TextBlock>(window, "AccountEmail").Text);
        Assert.Equal("Two-step verification is on (8 backup codes left).", page.Mfa);
        Assert.Equal(["Signed in", "Password changed"], page.Events.Select(e => e.Description));
        Assert.Equal(["Jon's Mac · 203.0.113.0/24 · 2 hours ago", "3 days ago"], page.Events.Select(e => e.Detail));
        await Click(Find<Button>(window, "CloseButton"));
        Assert.IsType<StatusViewModel>(vm.Page);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task The_password_is_changed_only_with_the_current_one_and_matching_new_ones() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, page) = await OpenAsync();
        Find<TextBox>(window, "CurrentPassword").Text = "a good long password";
        Find<TextBox>(window, "NewPassword").Text = "an even better password";
        Find<TextBox>(window, "NewPasswordAgain").Text = "an even better passwork";
        await Click(Find<Button>(window, "ChangePassword"));
        Assert.Equal("The new passwords don't match.", page.Error);
        Assert.DoesNotContain(agent.Calls, c => c.StartsWith("ChangePassword", StringComparison.Ordinal));

        Find<TextBox>(window, "CurrentPassword").Text = "the wrong one";
        Find<TextBox>(window, "NewPasswordAgain").Text = "an even better password";
        await Click(Find<Button>(window, "ChangePassword"));
        Assert.Equal("Your current password isn't right.", page.Error);
        Assert.Equal("a good long password", agent.Password);

        Find<TextBox>(window, "CurrentPassword").Text = "a good long password";
        await Click(Find<Button>(window, "ChangePassword"));
        Assert.Equal("an even better password", agent.Password);
        Assert.False(page.HasError);
        Assert.StartsWith("Password changed. Your other devices were signed out", page.Done, StringComparison.Ordinal);
        Assert.Equal(string.Empty, page.CurrentPassword + page.NewPassword + page.NewPasswordAgain);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task A_new_recovery_key_is_shown_once_until_written_down() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, page) = await OpenAsync();
        Assert.False(Find<Border>(window, "NewRecoveryKeyCard").IsEffectivelyVisible);
        Find<TextBox>(window, "CurrentPassword").Text = "nope";
        await Click(Find<Button>(window, "ReplaceRecoveryKey"));
        Assert.Equal("Your current password isn't right.", page.Error);
        Assert.False(page.HasNewRecoveryKey);

        Find<TextBox>(window, "CurrentPassword").Text = "a good long password";
        await Click(Find<Button>(window, "ReplaceRecoveryKey"));
        Assert.True(Find<Border>(window, "NewRecoveryKeyCard").IsEffectivelyVisible);
        Assert.Equal(agent.NewRecoveryKey, Find<SelectableTextBlock>(window, "NewRecoveryKey").Text);
        Assert.Equal(string.Empty, page.CurrentPassword);
        Assert.Contains("old one no longer works", page.Done, StringComparison.Ordinal);

        await Click(Find<Button>(window, "RecoveryKeyWritten"));
        Assert.False(Find<Border>(window, "NewRecoveryKeyCard").IsEffectivelyVisible);
        Assert.Equal(string.Empty, page.NewRecoveryKey);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task A_waiting_device_shows_its_phrase_and_is_approved_or_refused() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, page) = await OpenAsync();
        Tab(window, "New devices");
        Assert.Equal(["orbit maple seven lantern", "copper river nine falcon"], page.Approvals.Select(a => a.Phrase));
        Assert.Equal(["Linux · asked just now", "Mac · asked 3 minutes ago"], page.Approvals.Select(a => a.Detail));

        await Click(Buttons(window, "Approvals", "They match: approve")[0]);
        Assert.Contains("ApproveDevice req-1", agent.Calls);
        Assert.Equal(["copper river nine falcon"], page.Approvals.Select(a => a.Phrase));
        Assert.StartsWith("Approved.", page.Done, StringComparison.Ordinal);

        await Click(Buttons(window, "Approvals", "Refuse")[0]);
        Assert.Contains("DenyDevice req-2", agent.Calls);
        Assert.Empty(page.Approvals);
        Assert.Equal("Refused.", page.Done);

        agent.ApprovalRequests.Add(new DeviceApprovalRequest { RequestId = ByteString.CopyFromUtf8("req-3"), Platform = "Linux", Phrase = "late new arrival", CreatedUnixSeconds = Now.ToUnixTimeSeconds() });
        await Click(Find<Button>(window, "RefreshApprovals"));
        Assert.Equal(["late new arrival"], page.Approvals.Select(a => a.Phrase));
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task Contacts_show_safety_numbers_and_are_marked_once_compared() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, page) = await OpenAsync();
        Tab(window, "Contacts");
        Assert.Equal(["ana@example.com", "bo@example.com"], page.Contacts.Select(c => c.Email));
        Assert.Equal("12345 67890 12345 67890", page.Contacts[0].SafetyNumber);
        Assert.Single(Buttons(window, "Contacts", "They match"), b => b.IsEffectivelyVisible); // bo is already compared

        await Click(Buttons(window, "Contacts", "They match").Single(b => b.IsEffectivelyVisible));
        Assert.Contains("MarkContactVerified acct-ana", agent.Calls);
        Assert.True(page.Contacts[0].Verified);
        Assert.DoesNotContain(Buttons(window, "Contacts", "They match"), b => b.IsEffectivelyVisible);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task The_tray_opens_security() => Headless.RunAsync(async () =>
    {
        var (window, vm, _, _) = await OpenAsync();
        await Click(Find<Button>(window, "CloseButton"));
        var shown = 0;
        using var tray = new TrayMenu(vm, () => shown++, () => { });
        var item = tray.Menu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Security…");
        item.Command!.Execute(null);
        await Headless.UntilAsync(() => vm.Page is SecurityViewModel, "security from the tray");
        Assert.Equal(1, shown);
        window.Close();
        vm.Dispose();
    });

    private static async Task<(MainWindow Window, MainWindowViewModel Vm, FakeAgent Agent, OnboardingViewModel Page)> SignInPageAsync()
    {
        var agent = new FakeAgent { Email = "me@example.com" };
        var client = new AgentService.AgentServiceClient(new InProcessInvoker(agent));
        var window = new MainWindow();
        var vm = new MainWindowViewModel(client, new NoPicker(), _ => Task.FromResult(true)) { Clock = new FixedClock(Now) };
        window.DataContext = vm;
        window.Show();
        await vm.StartAsync();
        await Headless.UntilAsync(() => vm.Page is OnboardingViewModel { Step: OnboardingStep.Welcome }, "onboarding");
        var page = (OnboardingViewModel)vm.Page!;
        await Click(Find<Button>(window, "GoSignIn"));
        Find<TextBox>(window, "SignInServer").Text = "https://datasynx.test";
        Find<TextBox>(window, "SignInEmail").Text = "me@example.com";
        Find<TextBox>(window, "SignInDeviceName").Text = "Laptop";
        return (window, vm, agent, page);
    }

    [Fact]
    public Task A_new_device_signs_in_by_approval_from_another_device_after_showing_the_phrase() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, page) = await SignInPageAsync();
        await Click(Find<Button>(window, "UseAnotherDevice"));
        Assert.Contains("RequestApproval me@example.com as Laptop", agent.Calls);
        Assert.Equal(OnboardingStep.WaitingApproval, page.Step);
        Assert.True(Find<StackPanel>(window, "WaitingApproval").IsEffectivelyVisible);
        Assert.Equal("orbit maple seven lantern", Find<TextBlock>(window, "ApprovalPhrase").Text);

        agent.AnswerApproval(approved: true);
        await Headless.UntilAsync(() => page.Step == OnboardingStep.Folder, "on to the folder");
        Assert.Equal("me@example.com", page.AccountEmail);
        Assert.Equal(string.Empty, page.ApprovalPhrase);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task A_refused_approval_explains_why_and_waiting_can_be_cancelled() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent, page) = await SignInPageAsync();
        await Click(Find<Button>(window, "UseAnotherDevice"));
        agent.AnswerApproval(approved: false);
        await Headless.UntilAsync(() => page.Step == OnboardingStep.SignIn, "back to sign in");
        Assert.Equal("The request was refused on your other device.", Find<TextBlock>(window, "ErrorText").Text);

        await Click(Find<Button>(window, "UseAnotherDevice"));
        Assert.False(page.HasError);
        await Click(Find<Button>(window, "CancelApproval"));
        Assert.Contains("CancelApproval", agent.Calls);
        Assert.Equal(OnboardingStep.SignIn, page.Step);
        await page.ApprovalWait;
        Assert.Equal(OnboardingStep.SignIn, page.Step);

        page.Email = string.Empty;
        await Click(Find<Button>(window, "UseAnotherDevice"));
        Assert.Equal("Enter your email address.", page.Error);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task Reopening_the_app_while_waiting_picks_the_wait_back_up() => Headless.RunAsync(async () =>
    {
        var agent = new FakeAgent { Email = "me@example.com", ApprovalPhrase = "orbit maple seven lantern" };
        var page = new OnboardingViewModel(new AgentService.AgentServiceClient(new InProcessInvoker(agent)), new NoPicker(), null) { ApprovalPollInterval = TimeSpan.FromMilliseconds(20) };
        await page.LoadAsync();
        Assert.Equal(OnboardingStep.WaitingApproval, page.Step);
        Assert.Equal("orbit maple seven lantern", page.ApprovalPhrase);
        agent.AnswerApproval(approved: true);
        await page.ApprovalWait;
        Assert.Equal(OnboardingStep.Folder, page.Step);
    });
}

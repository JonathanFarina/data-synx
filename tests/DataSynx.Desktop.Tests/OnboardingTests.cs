using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using DataSynx.Desktop.ViewModels;
using DataSynx.Desktop.Views;
using DataSynx.Protocol.Agent.V1;

namespace DataSynx.Desktop.Tests;

/// <summary>First run in the app (F-8.2), through the real views and the real gRPC client, against a fake agent.</summary>
public sealed class OnboardingTests
{
    private sealed class Picker(string? answer) : IFolderPicker
    {
        public Task<string?> PickFolderAsync(string? start) => Task.FromResult(answer);
    }

    private static readonly string Chosen = OperatingSystem.IsWindows() ? @"C:\Users\me\Sync" : "/home/me/Sync";

    private static (MainWindow Window, MainWindowViewModel Vm, FakeAgent Agent) Open(FakeAgent? agent = null, bool agentRuns = true)
    {
        agent ??= new FakeAgent();
        var client = new AgentService.AgentServiceClient(new InProcessInvoker(agent));
        var window = new MainWindow();
        var vm = new MainWindowViewModel(client, new Picker(Chosen), _ => Task.FromResult(agentRuns), (count, of) => [3, 7, 19]);
        window.DataContext = vm;
        window.Show();
        return (window, vm, agent);
    }

    private static void Settle(Window window)
    {
        Headless.Pump();
        window.UpdateLayout();
        Headless.Pump();
    }

    private static T Find<T>(Window window, string name) where T : Control
    {
        Settle(window);
        return window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name) ?? throw new InvalidOperationException($"No {typeof(T).Name} named {name}.");
    }

    private static bool Shown(Window window, string name)
    {
        Settle(window);
        return window.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == name) is { } c && c.IsEffectivelyVisible;
    }

    private static async Task Click(Window window, string name)
    {
        var button = Find<Button>(window, name);
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, $"{name} can't be clicked.");
        button.Command!.Execute(button.CommandParameter);
        if (button.Command is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand async && async.ExecutionTask is { } running)
        {
            await running;
        }

        Headless.Pump();
    }

    private static void Type(Window window, string name, string text)
    {
        var box = Find<TextBox>(window, name);
        Assert.True(box.IsEffectivelyVisible, $"{name} isn't shown.");
        box.Text = text;
        Headless.Pump();
    }

    private static string ErrorShown(Window window) => Shown(window, "ErrorBox") ? Find<TextBlock>(window, "ErrorText").Text ?? string.Empty : string.Empty;

    [Fact]
    public Task A_new_user_creates_an_account_keeps_the_recovery_key_confirms_the_email_and_starts_syncing() => Headless.RunAsync(async () =>
    {
        var (window, vm, agent) = Open();
        await vm.StartAsync();
        Headless.Pump();
        Assert.True(Shown(window, "Welcome"));
        Assert.False(Shown(window, "SignIn"));

        await Click(window, "GoSignUp");
        Assert.True(Shown(window, "SignUp"));
        Type(window, "SignUpServer", "https://sync.example.com");
        Type(window, "SignUpEmail", "New@Example.com");
        Type(window, "SignUpPassword", "a good long password");
        Type(window, "SignUpPasswordAgain", "a different one");
        await Click(window, "SignUpButton");
        Assert.Equal("The passwords don't match.", ErrorShown(window));
        Assert.Empty(agent.Calls);

        Type(window, "SignUpPasswordAgain", "a good long password");
        await Click(window, "SignUpButton");
        Assert.Equal(string.Empty, ErrorShown(window));
        Assert.True(Shown(window, "RecoveryKey"));
        var words = Find<ItemsControl>(window, "RecoveryWords");
        Assert.Equal(24, words.ItemCount);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "actual" && t.IsEffectivelyVisible);
        var page = (OnboardingViewModel)vm.Page!;
        Assert.Equal(FakeAgent.Words, page.RecoveryKeyText);
        Assert.Equal(string.Empty, page.PasswordAgain); // not kept longer than needed

        // Not until it's written down; then three of its words.
        await Click(window, "RecoveryKeyNext");
        Assert.Contains("tick the box", ErrorShown(window), StringComparison.Ordinal);
        Find<CheckBox>(window, "RecoveryKeySaved").IsChecked = true;
        Headless.Pump();
        await Click(window, "RecoveryKeyNext");
        Assert.True(Shown(window, "ConfirmRecoveryKey"));
        Assert.Equal(["Word 3", "Word 7", "Word 19"], page.WordChecks.Select(w => w.Label));
        var boxes = Find<ItemsControl>(window, "WordChecks").GetVisualDescendants().OfType<TextBox>().ToList();
        Assert.Equal(3, boxes.Count);
        boxes[0].Text = "able";
        boxes[1].Text = "absorb";
        boxes[2].Text = "wrong";
        Headless.Pump();
        await Click(window, "ConfirmButton");
        Assert.Contains("don't match", ErrorShown(window), StringComparison.Ordinal);
        Assert.True(Shown(window, "ConfirmRecoveryKey"));
        boxes[2].Text = " ACROSS ";
        Headless.Pump();
        await Click(window, "ConfirmButton");
        Assert.True(Shown(window, "VerifyEmail"));
        Assert.Equal(string.Empty, page.RecoveryKeyText); // forgotten once confirmed
        Assert.Empty(page.RecoveryWords);

        // The whole link pasted: the token is the part after '#'; then signed in with the new account.
        Type(window, "VerificationLink", "https://sync.example.com/verify-email#" + agent.Token);
        await Click(window, "VerifyButton");
        Assert.True(agent.Verified);
        Assert.True(agent.SignedIn);
        Assert.Equal(string.Empty, page.Password);
        Assert.True(Shown(window, "Folder"));
        Assert.Equal(agent.DefaultFolder, Find<TextBox>(window, "FolderPath").Text);

        // The folder dialog's answer, then the first selection.
        await page.BrowseCommand.ExecuteAsync(null);
        Headless.Pump();
        Assert.Equal(Chosen, Find<TextBox>(window, "FolderPath").Text);
        await Click(window, "UseFolderButton");
        Assert.True(Shown(window, "Selection"));
        Assert.Contains("3 items", page.FolderNote, StringComparison.Ordinal);
        Assert.Equal(["Docs", "Photos"], page.RemoteFolders.Select(f => f.Name));
        Assert.Equal(["Old"], page.RemoteFolders[0].Children.Select(f => f.Name)); // one level ahead, so the tree can open it
        Assert.Empty(page.RemoteFolders[1].Children);
        var photos = window.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content as string == "Photos");
        photos.IsChecked = false;
        Headless.Pump();
        await page.RemoteFolders[1].Pending;
        Assert.Equal(["Photos"], agent.Excluded);
        Assert.DoesNotContain("StartSync", agent.Calls);

        await Click(window, "StartSyncButton");
        Assert.True(agent.SelectionDone);
        Assert.IsType<ShellViewModel>(vm.Page);
        Assert.Equal(AppSection.Overview, vm.Shell!.Section);
        await Headless.UntilAsync(() => Shown(window, "Headline") && Find<TextBlock>(window, "Headline").Text == "Syncing 2 files…", "the status");
        Assert.Contains(Chosen, Find<TextBlock>(window, "Detail").Text, StringComparison.Ordinal);
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task A_returning_user_signs_in_with_the_second_factor_and_a_wrong_code_starts_over() => Headless.RunAsync(async () =>
    {
        var agent = new FakeAgent { Email = "me@example.com", Mfa = true, Verified = true };
        var (window, vm, _) = Open(agent);
        await vm.StartAsync();
        await Click(window, "GoSignIn");
        Type(window, "SignInServer", "https://sync.example.com");
        Type(window, "SignInEmail", "me@example.com");
        Type(window, "SignInPassword", "not it");
        Type(window, "SignInDeviceName", "Work laptop");
        await Click(window, "SignInButton");
        Assert.Equal("Wrong email or password.", ErrorShown(window));
        Assert.True(Shown(window, "SignIn"));

        Type(window, "SignInPassword", agent.Password);
        await Click(window, "SignInButton");
        Assert.True(Shown(window, "Mfa"));
        Assert.Contains("SignIn me@example.com as Work laptop", agent.Calls);
        Assert.Equal(string.Empty, Find<TextBox>(window, "SignInPassword").Text);

        await Click(window, "MfaButton");
        Assert.Contains("6-digit", ErrorShown(window), StringComparison.Ordinal);
        Type(window, "MfaCode", "000000");
        await Click(window, "MfaButton");
        Assert.Equal("That code isn't right.", ErrorShown(window));
        Assert.True(Shown(window, "SignIn")); // the attempt ended: from the password again

        Type(window, "SignInPassword", agent.Password);
        await Click(window, "SignInButton");
        Find<CheckBox>(window, "MfaUseBackup").IsChecked = true;
        Type(window, "MfaCode", " backup-1 ");
        await Click(window, "MfaButton");
        Assert.Contains("CompleteSignIn BackupCode backup-1", agent.Calls);
        Assert.True(Shown(window, "Folder"));
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task Reopened_half_way_it_picks_up_where_setup_is() => Headless.RunAsync(async () =>
    {
        // Signed in with a folder, selection not made: straight to the selection.
        var agent = new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Chosen, Attached = true };
        var (window, vm, _) = Open(agent);
        await vm.StartAsync();
        Headless.Pump();
        Assert.True(Shown(window, "Selection"));
        window.Close();

        // All set: the status, and signing out there goes back to the start.
        agent = new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Chosen, Attached = true, SelectionDone = true };
        agent.Publish(new AgentStatus { State = SyncState.UpToDate, AccountEmail = "me@example.com", SyncRoot = Chosen, Conflicts = 2 });
        (window, vm, _) = Open(agent);
        await vm.StartAsync();
        await Headless.UntilAsync(() => Shown(window, "Headline") && Find<TextBlock>(window, "Headline").Text == "Up to date", "the status");
        Assert.Equal($"me@example.com · {Chosen} · 2 conflicts", Find<TextBlock>(window, "Detail").Text);
        Assert.Contains("ok", Find<Avalonia.Controls.Shapes.Ellipse>(window, "StateDot").Classes);

        await Click(window, "PauseButton");
        await Headless.UntilAsync(() => Find<TextBlock>(window, "Headline").Text == "Paused", "paused");
        Assert.Equal("Resume", Find<Button>(window, "PauseButton").Content);
        Assert.Contains("paused", Find<Avalonia.Controls.Shapes.Ellipse>(window, "StateDot").Classes);
        await Click(window, "PauseButton");
        await Headless.UntilAsync(() => Find<TextBlock>(window, "Headline").Text == "Up to date", "resumed");

        // Signing out (Settings, Account; asked twice) goes back to the start.
        var settings = await vm.OpenSettingsAsync();
        await settings!.SignOutCommand.ExecuteAsync(null);
        Assert.True(agent.SignedIn);
        await settings.SignOutCommand.ExecuteAsync(null);
        await Headless.UntilAsync(() => Shown(window, "Welcome"), "back to the start");
        Assert.False(agent.SignedIn);
        await Headless.UntilAsync(() => agent.Watchers == 0, "the status watch to stop");
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public Task Without_the_agent_it_says_so_and_can_try_again() => Headless.RunAsync(async () =>
    {
        var (window, vm, _) = Open(agentRuns: false);
        await vm.StartAsync();
        Headless.Pump();
        Assert.True(Shown(window, "Connecting"));
        Assert.Contains("datasynx-agent serve", Find<TextBlock>(window, "ConnectError").Text, StringComparison.Ordinal);
        Assert.Null(vm.Page);
        window.Close();
    });

    [Fact]
    public Task A_session_ended_elsewhere_returns_to_sign_in_but_an_agent_still_starting_does_not() => Headless.RunAsync(async () =>
    {
        var agent = new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Chosen, Attached = true, SelectionDone = true };
        agent.Publish(new AgentStatus { State = SyncState.SignedOut }); // the agent just started: no session attached yet
        var (window, vm, _) = Open(agent);
        var onboardings = 0;
        vm.PropertyChanged += (_, e) => onboardings += e.PropertyName == nameof(vm.Page) && vm.Page is OnboardingViewModel ? 1 : 0;
        await vm.StartAsync();
        await Headless.UntilAsync(() => Shown(window, "Headline") && Find<TextBlock>(window, "Headline").Text == "Starting…", "starting");
        Assert.IsType<ShellViewModel>(vm.Page);

        agent.Publish(new AgentStatus { State = SyncState.Offline });
        await Headless.UntilAsync(() => (Find<TextBlock>(window, "Headline").Text ?? string.Empty).StartsWith("Offline", StringComparison.Ordinal), "offline");
        Assert.Equal(1, onboardings); // only the first look at setup: never sent back to sign in

        // Revoked from another device: the agent signs out.
        agent.SignedIn = agent.Attached = false;
        agent.Publish(new AgentStatus { State = SyncState.SignedOut });
        await Headless.UntilAsync(() => Shown(window, "Welcome"), "back to the start");
        window.Close();
        vm.Dispose();
    });

    [Theory]
    [InlineData("https://x.example/verify-email#abc", "abc")]
    [InlineData("  abc  ", "abc")]
    [InlineData("", "")]
    public void The_token_is_taken_from_a_pasted_link(string pasted, string token) => Assert.Equal(token, OnboardingViewModel.TokenOf(pasted));
}

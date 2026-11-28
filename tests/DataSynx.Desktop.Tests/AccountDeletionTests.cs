using Avalonia.Controls;
using Avalonia.VisualTree;
using DataSynx.Desktop.ViewModels;
using DataSynx.Desktop.Views;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;

namespace DataSynx.Desktop.Tests;

/// <summary>Deleting the account and signing in to one waiting to be deleted, through the real views (F-3.9).</summary>
public sealed class AccountDeletionTests
{
    private sealed class Picker(string? answer) : IFolderPicker
    {
        public Task<string?> PickFolderAsync(string? start) => Task.FromResult(answer);
    }

    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\Users\me\DataSynx" : "/home/me/DataSynx";

    private static T Find<T>(Window window, string name) where T : Control
    {
        Headless.Pump();
        window.UpdateLayout();
        Headless.Pump();
        return window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name) ?? throw new InvalidOperationException($"No {typeof(T).Name} named {name}.");
    }

    private static bool Shown(Window window, string name)
    {
        Headless.Pump();
        window.UpdateLayout();
        Headless.Pump();
        return window.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == name) is { IsEffectivelyVisible: true };
    }

    private static async Task Click(Window window, string name)
    {
        var button = Find<Button>(window, name);
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, $"{name} can't be clicked.");
        await Ui.Click(button);
    }

    [Fact]
    public Task Settings_explain_what_deleting_does_then_need_the_password_and_code_and_the_app_returns_to_the_start_saying_when() => Headless.RunAsync(async () =>
    {
        var agent = new FakeAgent { Email = "me@example.com", SignedIn = true, Folder = Root, Attached = true, SelectionDone = true };
        agent.AccountDevices.Add(new AccountDevice { DeviceId = ByteString.CopyFromUtf8("this-device-0001"), Name = "My PC", Current = true });
        agent.AccountDevices.Add(new AccountDevice { DeviceId = ByteString.CopyFromUtf8("old-laptop-00001"), Name = "Old laptop" });
        agent.Owned.Add(new OwnedShare { Status = OwnedShareStatus.Active, ByMe = true });
        agent.Owned.Add(new OwnedShare { Status = OwnedShareStatus.Ended, ByMe = true });
        agent.LinkList.Add(new PublicLink { Status = LinkStatus.Active });
        agent.Publish(new AgentStatus { State = SyncState.UpToDate, AccountEmail = "me@example.com", SyncRoot = Root });
        var client = new AgentService.AgentServiceClient(new InProcessInvoker(agent));
        var main = new MainWindow();
        var vm = new MainWindowViewModel(client, new Picker(null), _ => Task.FromResult(true));
        main.DataContext = vm;
        main.Show();
        await vm.StartAsync();
        await Headless.UntilAsync(() => vm.Page is ShellViewModel, "the sections");
        var prefs = (await vm.OpenSettingsAsync())!;
        var settings = new SettingsWindow { DataContext = prefs };
        settings.Show();
        prefs.Tab = 1;

        // What happens, first; nothing goes on until the box is ticked.
        Assert.False(Shown(settings, "DeleteDialog"));
        await Click(settings, "PrefsDeleteAccount");
        Assert.True(Shown(settings, "DeleteDialog"));
        Assert.Equal("The 1 share you've made end, and your 1 link stop working.", prefs.DeletionSharing);
        Assert.Equal("DataSynx signs out on all 2 of your devices.", prefs.DeletionDevices);
        Assert.False(Find<Button>(settings, "ContinueDelete").IsEffectivelyEnabled);
        Find<CheckBox>(settings, "DeleteUnderstood").IsChecked = true;
        await Click(settings, "ContinueDelete");

        // Then the password and code; a wrong one is refused in the agent's words and nothing is deleted.
        Assert.True(Shown(settings, "DeletePassword") && Shown(settings, "DeleteCode"));
        Find<TextBox>(settings, "DeletePassword").Text = "not my password";
        Find<TextBox>(settings, "DeleteCode").Text = agent.TotpCode;
        await Click(settings, "DeleteAccountButton");
        Assert.Equal("Your password isn't right.", prefs.Error);
        Assert.Null(agent.DeletesAt);
        Assert.Equal(string.Empty, prefs.DeletionPassword); // never kept after a try

        Find<TextBox>(settings, "DeletePassword").Text = agent.Password;
        Find<TextBox>(settings, "DeleteCode").Text = agent.TotpCode;
        await Click(settings, "DeleteAccountButton");
        Assert.NotNull(agent.DeletesAt);

        // Signed out: back at the start, which says when it goes and how to keep it.
        await Headless.UntilAsync(() => vm.Page is OnboardingViewModel { Step: OnboardingStep.Welcome }, "the welcome screen");
        Assert.Null(vm.Settings);
        Assert.True(Shown(main, "AccountDeletedNotice"));
        Assert.Contains(OnboardingViewModel.LongDay(agent.DeletesAt!.Value), ((OnboardingViewModel)vm.Page!).AccountDeletedNotice, StringComparison.Ordinal);
        settings.Close();
        main.Close();
        vm.Dispose();
    });

    [Fact]
    public Task Signing_in_to_an_account_waiting_to_be_deleted_offers_to_keep_it_or_carry_on() => Headless.RunAsync(async () =>
    {
        var deletesAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddDays(4);
        var agent = new FakeAgent { Email = "me@example.com", DeletesAt = deletesAt, Mfa = true };
        var client = new AgentService.AgentServiceClient(new InProcessInvoker(agent));
        var main = new MainWindow();
        var vm = new MainWindowViewModel(client, new Picker(Root), _ => Task.FromResult(true));
        main.DataContext = vm;
        main.Show();
        await vm.StartAsync();
        var onboarding = (OnboardingViewModel)vm.Page!;

        async Task SignInAsync()
        {
            await Click(main, "GoSignIn");
            Find<TextBox>(main, "SignInServer").Text = "https://sync.example.com";
            Find<TextBox>(main, "SignInEmail").Text = "me@example.com";
            Find<TextBox>(main, "SignInPassword").Text = agent.Password;
            await Click(main, "SignInButton");
            Find<TextBox>(main, "MfaCode").Text = agent.TotpCode;
            await Click(main, "MfaButton");
        }

        // After the password and code: when it will be deleted, and the choice.
        await SignInAsync();
        Assert.True(Shown(main, "KeepAccount"));
        Assert.Equal(OnboardingViewModel.LongDay(deletesAt), onboarding.DeletionDay);
        Assert.Equal("4 days are left to change your mind.", onboarding.DeletionDaysLeft);

        // Carrying on leaves it to be deleted, signed out.
        await Click(main, "LeaveAccountButton");
        Assert.True(Shown(main, "LeftToDelete"));
        Assert.False(agent.SignedIn);
        Assert.Equal(deletesAt, agent.DeletesAt);

        // Keeping it signs in and goes on to the folder.
        onboarding.BackCommand.Execute(null);
        await SignInAsync();
        await Click(main, "KeepAccountButton");
        Assert.Equal(OnboardingStep.Folder, onboarding.Step);
        Assert.True(agent.SignedIn);
        Assert.Null(agent.DeletesAt);
        Assert.Contains("KeepAccount False", agent.Calls);
        Assert.Contains("KeepAccount True", agent.Calls);
        main.Close();
        vm.Dispose();
    });

    [Fact]
    public void A_shared_folder_whose_owner_is_leaving_says_so_and_when()
    {
        var on = DateTimeOffset.FromUnixTimeSeconds(1_800_604_800);
        var share = new ReceivedShare { OwnerEmail = "kim@example.com", Folder = true, Status = ReceivedShareStatus.Active, AccountDeletionUnixSeconds = on.ToUnixTimeSeconds() };
        var vm = new SharingViewModel(new AgentService.AgentServiceClient(new InProcessInvoker(new FakeAgent())), new Picker(null), null, null);
        var item = vm.ItemFor(share, DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        Assert.True(item.IsLeaving);
        Assert.Equal($"kim@example.com is deleting their account. This folder is paused, and on {OnboardingViewModel.LongDay(on)} it stops being shared with you. Copy anything you want to keep into your own folders before then.", item.Leaving);
        share.AccountDeletionUnixSeconds = 0;
        Assert.False(vm.ItemFor(share, DateTimeOffset.FromUnixTimeSeconds(1_800_000_000)).IsLeaving);
    }
}

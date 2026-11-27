using Avalonia.Controls;
using Avalonia.Headless;
using DataSynx.Desktop.ViewModels;
using DataSynx.Desktop.Views;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;

namespace DataSynx.Desktop.Tests;

/// <summary>
/// Pictures of every screen (F-8.20), to look at the layout without a display: set DATASYNX_SNAPSHOTS to a folder and
/// run these; PNGs land there. Skipped otherwise (they need real drawing, which the other tests don't).
/// </summary>
public sealed class SnapshotTests
{
    private sealed class NoPicker : IFolderPicker
    {
        public Task<string?> PickFolderAsync(string? start) => Task.FromResult<string?>(null);
    }

    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\Users\me\DataSynx" : "/home/me/DataSynx";
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static string Folder => Environment.GetEnvironmentVariable("DATASYNX_SNAPSHOTS")!;

    private static void Save(Window window, string name)
    {
        Headless.Pump();
        window.UpdateLayout();
        Headless.Pump();
        window.CaptureRenderedFrame()?.Save(Path.Combine(Folder, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    [Fact]
    public Task Every_screen() => Headless.RunAsync(async () =>
    {
        Assert.SkipUnless(Headless.Drawing, "Set DATASYNX_SNAPSHOTS to picture the screens.");
        Directory.CreateDirectory(Folder);

        // Onboarding.
        var fresh = new FakeAgent();
        var onboardingWindow = new MainWindow { Width = 1100, Height = 740 };
        var onboarding = new MainWindowViewModel(new AgentService.AgentServiceClient(new InProcessInvoker(fresh)), new NoPicker(), _ => Task.FromResult(true));
        onboardingWindow.DataContext = onboarding;
        onboardingWindow.Show();
        await onboarding.StartAsync();
        var steps = (OnboardingViewModel)onboarding.Page!;
        foreach (var step in new[] { OnboardingStep.Welcome, OnboardingStep.SignIn, OnboardingStep.SignUp, OnboardingStep.Folder })
        {
            steps.Step = step;
            Save(onboardingWindow, $"onboarding-{step}");
        }

        onboardingWindow.Close();

        // The sections, with something in each.
        var agent = new FakeAgent { Email = "you@example.com", SignedIn = true, Folder = Root, Attached = true, SelectionDone = true };
        agent.Recent.Add(new Activity { Path = Path.Combine(Root, "Docs", "report.docx"), Kind = ActivityKind.Uploaded, UnixMs = Now.AddMinutes(-2).ToUnixTimeMilliseconds() });
        agent.Recent.Add(new Activity { Path = Path.Combine(Root, "Shared with me", "Design Reviews", "floorplan-v4.pdf"), Kind = ActivityKind.Downloaded, UnixMs = Now.AddMinutes(-14).ToUnixTimeMilliseconds() });
        agent.Recent.Add(new Activity { Path = Path.Combine(Root, "Photos", "IMG_2231.jpg"), Kind = ActivityKind.Uploaded, UnixMs = Now.AddHours(-1).ToUnixTimeMilliseconds() });
        agent.Received.Add(new ReceivedShare { ShareId = ByteString.CopyFromUtf8("in-1"), OwnerEmail = "anna@example.com", GranterEmail = "anna@example.com", CanEdit = true, Folder = true, Status = ReceivedShareStatus.Pending, SafetyNumber = "48213 90551 17730 62094" });
        agent.Received.Add(new ReceivedShare { ShareId = ByteString.CopyFromUtf8("in-2"), OwnerEmail = "ben@example.com", Folder = true, Status = ReceivedShareStatus.Active, MountPath = "Shared with me/Family Admin", Verified = true });
        agent.Owned.Add(new OwnedShare { ShareId = ByteString.CopyFromUtf8("out-1"), Path = "Projects/Plans", RecipientEmail = "anna@example.com", CanEdit = true, Status = OwnedShareStatus.Active, ByMe = true });
        agent.LinkList.Add(new PublicLink { LinkId = ByteString.CopyFromUtf8("l1"), Path = "report.pdf", Url = "https://files.example.com/l/x#y", PasswordProtected = true, Opens = 12, Status = LinkStatus.Active, ExpiresUnixSeconds = Now.AddDays(7).ToUnixTimeSeconds() });
        agent.ConflictList.Add(new Conflict { Id = 7, Kind = ConflictKind.Content, Path = "Docs/report.docx", CopyPath = "Docs/report (conflicted copy, Laptop, 2026-11-25).docx", DetectedUnixMs = Now.AddMinutes(-30).ToUnixTimeMilliseconds() });
        agent.UnsyncableList.Add(new Unsyncable { Path = "notes/aux.txt", Reason = UnsyncableReason.Name });
        agent.ServerTrashList.Add(new ServerTrashItem { NodeId = ByteString.CopyFromUtf8("n1"), Path = "old-logo.svg", Size = 2048, DeletedUnixSeconds = Now.AddDays(-3).ToUnixTimeSeconds() });
        agent.LocalTrashList.Add(new TrashedItem { Id = "t1", OriginalPath = "meeting-notes.md", TrashedUnixMs = Now.AddDays(-1).ToUnixTimeMilliseconds() });
        agent.ApprovalRequests.Add(new DeviceApprovalRequest { RequestId = ByteString.CopyFromUtf8("r1"), Platform = "Linux", Phrase = "harbor violet tundra copper seven maple", CreatedUnixSeconds = Now.AddMinutes(-3).ToUnixTimeSeconds() });
        agent.ContactList.Add(new Contact { AccountId = ByteString.CopyFromUtf8("a"), Email = "anna@example.com", SafetyNumber = "48213 90551 17730 62094", Verified = true });
        agent.Security.Events.Add(new AccountSecurityEvent { Description = "Signed in", Device = "Laptop", AtUnixSeconds = Now.AddHours(-2).ToUnixTimeSeconds() });
        agent.AccountDevices.Add(new AccountDevice { DeviceId = ByteString.CopyFromUtf8("d1"), Name = "Studio PC", Current = true });
        agent.AccountDevices.Add(new AccountDevice { DeviceId = ByteString.CopyFromUtf8("d2"), Name = "MacBook Air", LastSeenUnixSeconds = Now.AddHours(-2).ToUnixTimeSeconds() });
        agent.Publish(new AgentStatus { State = SyncState.Syncing, AccountEmail = "you@example.com", SyncRoot = Root, FilesPending = 3, BytesPending = 720_000_000, UploadBytesPerSecond = 42_000_000, DownloadBytesPerSecond = 1_000_000, Conflicts = 1, Unsyncable = 1 });
        var window = new MainWindow { Width = 1100, Height = 740 };
        var vm = new MainWindowViewModel(new AgentService.AgentServiceClient(new InProcessInvoker(agent)), new NoPicker(), _ => Task.FromResult(true));
        window.DataContext = vm;
        window.Show();
        await vm.StartAsync();
        await vm.Badges;
        await Headless.UntilAsync(() => vm.Shell!.Status.Activity.Count == 3, "the activity");
        Save(window, "main-overview");
        foreach (var (section, tabs) in new[] { (AppSection.Sharing, 3), (AppSection.Problems, 3), (AppSection.History, 3), (AppSection.Security, 3) })
        {
            await Ui.Section(window, vm, section);
            for (var t = 0; t < tabs; t++)
            {
                Ui.Tab(window, t);
                Save(window, $"main-{section}-{t}");
            }
        }

        await Ui.Section(window, vm, AppSection.Sharing);
        vm.Shell!.Sharing.PrepareShare("Projects/Plans");
        Save(window, "dialog-share");
        vm.Shell.Sharing.CloseDialogCommand.Execute(null);
        vm.Shell.Sharing.PrepareLink("Docs/report.pdf");
        Save(window, "dialog-link");
        vm.Shell.Sharing.CloseDialogCommand.Execute(null);
        await Ui.Section(window, vm, AppSection.Security);
        vm.Shell.Security.OpenPasswordDialogCommand.Execute(null);
        Save(window, "dialog-password");
        vm.Shell.Security.CloseDialogCommand.Execute(null);

        // Settings.
        var settings = (await vm.OpenSettingsAsync())!;
        var settingsWindow = new SettingsWindow { DataContext = settings, Width = 760, Height = 600 };
        settingsWindow.Show();
        await Headless.UntilAsync(() => settings.Devices.Count == 2, "settings loaded");
        for (var t = 0; t < 5; t++)
        {
            settings.Tab = t;
            Save(settingsWindow, $"settings-{t}");
        }

        settingsWindow.Close();
        window.Close();
        vm.Dispose();
    });
}

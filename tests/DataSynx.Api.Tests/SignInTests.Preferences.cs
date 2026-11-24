extern alias agent;

using agent::DataSynx.Agent.Daemon;
using Google.Protobuf;
using Grpc.Core;
using AgentV1 = DataSynx.Protocol.Agent.V1;

namespace DataSynx.Api.Tests;

/// <summary>
/// The app's preferences through the background agent against the real API (F-8.4): ignore patterns and limits, pausing
/// on battery, moving the folder, and the account's devices.
/// </summary>
public sealed partial class SignInTests
{
    private async Task<(RunningDaemon Daemon, string Folder)> SyncingDaemonAsync(TestAccount a, IPowerState? power = null)
    {
        var d = await StartDaemonAsync(power: power);
        await d.Client.SignInAsync(new AgentV1.SignInRequest { Server = _factory.Server.BaseAddress.ToString(), Email = a.Email, Password = Password, DeviceName = "desktop" }, cancellationToken: Ct);
        var folder = Path.Combine(Path.GetTempPath(), "dsx-pref-" + Guid.NewGuid().ToString("N")[..8], "DataSynx");
        _cleanupDirectories.Add(Path.GetDirectoryName(folder)!);
        await d.Client.ChooseFolderAsync(new AgentV1.ChooseFolderRequest { Path = folder }, cancellationToken: Ct);
        await WaitForAsync(() => d.Daemon.Supervisor.Control is not null ? "ok" : null);
        await d.Client.StartSyncAsync(new AgentV1.StartSyncRequest(), cancellationToken: Ct);
        await WaitForAsync(() => d.Daemon.Supervisor.Status.State == AgentV1.SyncState.UpToDate ? "ok" : null);
        return (d, folder);
    }

    [Fact]
    public async Task Preferences_set_from_the_app_change_what_syncs_and_survive_a_restart()
    {
        var a = await SyncAccountAsync("prefs@example.com");
        await using var other = await DeviceAsync(a, "other");
        var (d, folder) = await SyncingDaemonAsync(a);
        await using var _ = d;
        var c = d.Client;

        // Ignore *.log and build: the session restarts with them, and such names stay on this device only.
        var prefs = await c.GetPreferencesAsync(new AgentV1.GetPreferencesRequest(), cancellationToken: Ct);
        prefs.IgnorePatterns.AddRange(["*.log", "build"]);
        prefs.UploadLimitBytesPerSecond = 10_000_000;
        var control = d.Daemon.Supervisor.Control;
        var saved = await c.SetPreferencesAsync(prefs, cancellationToken: Ct);
        Assert.Equal(["*.log", "build"], saved.IgnorePatterns);
        await WaitForAsync(() => d.Daemon.Supervisor.Control is { } now && now != control && d.Daemon.Supervisor.Status.State == AgentV1.SyncState.UpToDate ? "ok" : null);
        Assert.Equal((10_000_000L, 0L), d.Daemon.Supervisor.Control!.BandwidthLimits);

        File.WriteAllText(Path.Combine(folder, "debug.log"), "noise");
        Directory.CreateDirectory(Path.Combine(folder, "build"));
        File.WriteAllText(Path.Combine(folder, "build", "out.bin"), "artefact");
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "keep me");
        await Until(() => { other.SyncAsync().GetAwaiter().GetResult(); return other.Exists("notes.txt"); }, "notes.txt at the other device");
        Assert.False(other.Exists("debug.log"));
        Assert.False(other.Exists("build"));

        // Kept across a restart of the agent.
        Assert.Equal(["*.log", "build"], AgentSettings.Load(d.Data).IgnorePatterns);
    }

    [Fact]
    public async Task On_battery_the_agent_pauses_with_the_reason_and_resumes_on_mains()
    {
        var a = await SyncAccountAsync("battery@example.com");
        await using var other = await DeviceAsync(a, "other");
        var power = new FixedPower(new PowerReading(true, false));
        var (d, folder) = await SyncingDaemonAsync(a, power);
        await using var _ = d;
        var c = d.Client;
        Assert.Equal(AgentV1.SyncState.UpToDate, (await c.GetStatusAsync(new AgentV1.GetStatusRequest(), cancellationToken: Ct)).State); // not asked to pause yet

        var prefs = await c.GetPreferencesAsync(new AgentV1.GetPreferencesRequest(), cancellationToken: Ct);
        prefs.PauseOnBattery = true;
        await c.SetPreferencesAsync(prefs, cancellationToken: Ct);
        var paused = await c.GetStatusAsync(new AgentV1.GetStatusRequest(), cancellationToken: Ct);
        Assert.Equal((AgentV1.SyncState.Paused, "Paused while on battery power"), (paused.State, paused.PausedReason));

        File.WriteAllText(Path.Combine(folder, "while-on-battery.txt"), "waits");
        await Task.Delay(1500, Ct);
        await other.SyncAsync();
        Assert.False(other.Exists("while-on-battery.txt"));

        power.Reading = new PowerReading(false, false); // plugged in: the next check lets it go
        await WaitForAsync(() => d.Daemon.Supervisor.Status.State != AgentV1.SyncState.Paused ? "ok" : null);
        await Until(() => { other.SyncAsync().GetAwaiter().GetResult(); return other.Exists("while-on-battery.txt"); }, "the file once on mains");
    }

    [Fact]
    public async Task Moving_the_folder_stops_syncing_moves_it_and_syncs_from_the_new_place()
    {
        var a = await SyncAccountAsync("move-folder@example.com");
        await using var other = await DeviceAsync(a, "other");
        other.Write("Docs/a.txt", "from the other device");
        await ConvergeAsync(other);
        var (d, folder) = await SyncingDaemonAsync(a);
        await using var _ = d;
        await WaitForAsync(() => File.Exists(Path.Combine(folder, "Docs", "a.txt")) ? "ok" : null);

        var to = Path.Combine(Path.GetDirectoryName(folder)!, "Elsewhere");
        var moved = await d.Client.MoveFolderAsync(new AgentV1.MoveFolderRequest { Path = to }, deadline: DateTime.UtcNow.AddSeconds(60), cancellationToken: Ct);
        Assert.Equal(to, moved.Path);
        Assert.False(Directory.Exists(folder));
        Assert.Equal("from the other device", File.ReadAllText(Path.Combine(to, "Docs", "a.txt")));
        Assert.Equal(to, (await d.Client.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct)).Folder);
        await WaitForAsync(() => d.Daemon.Supervisor.Status is { State: AgentV1.SyncState.UpToDate } s && s.SyncRoot == to ? "ok" : null);

        // Nothing was taken for deleted, and the new place syncs both ways.
        await other.SyncAsync();
        Assert.Equal("from the other device", other.Read("Docs/a.txt"));
        File.WriteAllText(Path.Combine(to, "new-here.txt"), "after the move");
        await Until(() => { other.SyncAsync().GetAwaiter().GetResult(); return other.Exists("new-here.txt"); }, "the new file at the other device");
        other.Write("from-other.txt", "hello");
        await other.SyncAsync();
        await WaitForAsync(() => File.Exists(Path.Combine(to, "from-other.txt")) ? "ok" : null);
    }

    [Fact]
    public async Task The_accounts_devices_are_listed_with_their_names_renamed_and_another_revoked()
    {
        var a = await SyncAccountAsync("devices-app@example.com");
        var (d, _) = await SyncingDaemonAsync(a);
        await using var _ = d;
        var c = d.Client;
        var otherSession = (await LoginAsync(a, NewDevice())).Session;
        var otherId = (await new DataSynx.Protocol.Account.V1.DeviceService.DeviceServiceClient(_channel).ListDevicesAsync(new DataSynx.Protocol.Account.V1.ListDevicesRequest(), Bearer(otherSession.AccessToken), cancellationToken: Ct))
            .Devices.Single(x => x.Current).DeviceId;
        // Its name as the test registered it doesn't open (random bytes): shown as such, not an error.
        Assert.Equal("(name can't be read)", (await c.ListAccountDevicesAsync(new AgentV1.ListAccountDevicesRequest(), cancellationToken: Ct)).Devices.Single(x => x.DeviceId == otherId).Name);
        await c.RenameAccountDeviceAsync(new AgentV1.RenameAccountDeviceRequest { DeviceId = otherId, Name = "  Jon's phone " }, cancellationToken: Ct);

        var devices = (await c.ListAccountDevicesAsync(new AgentV1.ListAccountDevicesRequest(), cancellationToken: Ct)).Devices;
        Assert.Equal(("desktop", true), (devices[0].Name, devices[0].Current)); // this one first
        Assert.Contains(devices, x => x.DeviceId == otherId && x.Name == "Jon's phone" && !x.Current);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => c.RenameAccountDeviceAsync(new AgentV1.RenameAccountDeviceRequest { DeviceId = otherId, Name = " " }, cancellationToken: Ct).ResponseAsync));

        // This device can't revoke itself (it signs out); another one is cut off.
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => c.RevokeAccountDeviceAsync(new AgentV1.RevokeAccountDeviceRequest { DeviceId = devices[0].DeviceId }, cancellationToken: Ct).ResponseAsync));
        await c.RevokeAccountDeviceAsync(new AgentV1.RevokeAccountDeviceRequest { DeviceId = otherId }, cancellationToken: Ct);
        Assert.DoesNotContain((await c.ListAccountDevicesAsync(new AgentV1.ListAccountDevicesRequest(), cancellationToken: Ct)).Devices, x => x.DeviceId == otherId);
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => new DataSynx.Protocol.Account.V1.DeviceService.DeviceServiceClient(_channel)
            .ListDevicesAsync(new DataSynx.Protocol.Account.V1.ListDevicesRequest(), Bearer(otherSession.AccessToken), cancellationToken: Ct).ResponseAsync));
    }
}

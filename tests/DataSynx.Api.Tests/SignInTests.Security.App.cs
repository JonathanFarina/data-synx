extern alias agent;

using DataSynx.Keys;
using DataSynx.Sync.Secrets;
using Grpc.Core;
using AgentV1 = DataSynx.Protocol.Agent.V1;

namespace DataSynx.Api.Tests;

/// <summary>The app's security screens through the background agent, against the real API (F-8.6).</summary>
public sealed partial class SignInTests
{
    [Fact]
    public async Task The_password_is_changed_from_the_app_other_devices_are_signed_out_and_the_agent_restarts_with_it()
    {
        var a = await SyncAccountAsync("change-app@example.com");
        var phone = (await LoginAsync(a, NewDevice())).Session;
        var secrets = new InMemorySecretStore();
        var d = await StartDaemonAsync(secrets: secrets);
        await d.Client.SignInAsync(new AgentV1.SignInRequest { Server = _factory.Server.BaseAddress.ToString(), Email = a.Email, Password = Password }, cancellationToken: Ct);
        var folder = Path.Combine(Path.GetTempPath(), "dsx-sec-" + Guid.NewGuid().ToString("N")[..8]);
        _cleanupDirectories.Add(folder);
        await d.Client.ChooseFolderAsync(new AgentV1.ChooseFolderRequest { Path = folder }, cancellationToken: Ct);
        await WaitForAsync(() => d.Daemon.Supervisor.Control is not null ? "ok" : null);
        await d.Client.StartSyncAsync(new AgentV1.StartSyncRequest(), cancellationToken: Ct);
        await WaitForAsync(() => d.Daemon.Supervisor.Control?.Security is not null ? "ok" : null);
        var c = d.Client;

        var overview = await c.GetSecurityAsync(new AgentV1.GetSecurityRequest(), cancellationToken: Ct);
        Assert.Equal((a.Email, false), (overview.AccountEmail, overview.MfaEnabled));
        Assert.Contains(overview.Events, e => e.Description == "Signed in" && e.Device == Environment.MachineName);

        // Refused: a wrong current password, a short new one, the same one.
        var wrong = await Assert.ThrowsAsync<RpcException>(() => c.ChangePasswordAsync(new AgentV1.ChangePasswordRequest { CurrentPassword = "not it at all", NewPassword = NewPassword }, cancellationToken: Ct).ResponseAsync);
        Assert.Equal((StatusCode.PermissionDenied, "Your current password isn't right."), (wrong.StatusCode, wrong.Status.Detail));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => c.ChangePasswordAsync(new AgentV1.ChangePasswordRequest { CurrentPassword = Password, NewPassword = "short" }, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => c.ChangePasswordAsync(new AgentV1.ChangePasswordRequest { CurrentPassword = Password, NewPassword = Password }, cancellationToken: Ct).ResponseAsync));

        await c.ChangePasswordAsync(new AgentV1.ChangePasswordRequest { CurrentPassword = Password, NewPassword = NewPassword }, cancellationToken: Ct);
        Assert.Equal(StatusCode.Unauthenticated, await WhoAmIStatus(phone.AccessToken)); // the other device is signed out
        using (var unlocked = await SignInAndUnlockAsync(a, NewPassword))
        {
            Assert.Equal(a.AccountId, unlocked.AccountId);
        }

        Assert.Contains((await c.GetSecurityAsync(new AgentV1.GetSecurityRequest(), cancellationToken: Ct)).Events, e => e.Description == "Password changed");

        // The agent starts again with what it saved, and keeps syncing.
        await d.Stop.CancelAsync();
        await d.Running;
        d.Channel.Dispose();
        await using var again = await StartDaemonAsync(d.Data, secrets);
        await WaitForAsync(() => again.Daemon.Supervisor.Status.State == AgentV1.SyncState.UpToDate ? "ok" : null, TimeSpan.FromSeconds(30));
        File.WriteAllText(Path.Combine(folder, "after-change.txt"), "still syncing");
        for (var i = 0; !(await again.Client.ListActivityAsync(new AgentV1.ListActivityRequest(), cancellationToken: Ct)).Activity
            .Any(x => x.Kind == AgentV1.ActivityKind.Uploaded && x.Path.EndsWith("after-change.txt", StringComparison.Ordinal)); i++)
        {
            Assert.True(i < 300, "The file never uploaded after the restart.");
            await Task.Delay(100, Ct);
        }

        // A second change from the restarted agent needs the new password as the current one.
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => again.Client.ChangePasswordAsync(new AgentV1.ChangePasswordRequest { CurrentPassword = Password, NewPassword = "yet another long passphrase" }, cancellationToken: Ct).ResponseAsync));
        await again.Client.ChangePasswordAsync(new AgentV1.ChangePasswordRequest { CurrentPassword = NewPassword, NewPassword = "yet another long passphrase" }, cancellationToken: Ct);
        await d.DisposeAsync();
    }

    [Fact]
    public async Task A_new_recovery_key_replaces_the_old_one_which_stops_working()
    {
        var a = await SyncAccountAsync("recovery-app@example.com");
        var (d, _) = await SyncingDaemonAsync(a);
        await using var _ = d;
        var c = d.Client;
        await WaitForAsync(() => d.Daemon.Supervisor.Control?.Security is not null ? "ok" : null);
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => c.ReplaceRecoveryKeyAsync(new AgentV1.ReplaceRecoveryKeyRequest { CurrentPassword = "wrong password here" }, cancellationToken: Ct).ResponseAsync));

        var words = (await c.ReplaceRecoveryKeyAsync(new AgentV1.ReplaceRecoveryKeyRequest { CurrentPassword = Password }, cancellationToken: Ct)).RecoveryKey;
        Assert.Equal(24, words.Split(' ').Length);
        var start = await StartRecovery(a.Email);
        var material = ToMaterial(start.Keys, start.WrappedAmkRecovery.ToByteArray());
        using (var newKey = RecoveryKey.Parse(words))
        using (var unlocked = AccountKeys.UnlockWithRecoveryKey(material, newKey))
        {
            Assert.Equal(a.AccountId, unlocked.AccountId);
        }

        Assert.ThrowsAny<Exception>(() => AccountKeys.UnlockWithRecoveryKey(material, a.Keys.RecoveryKey).Dispose());
        Assert.Contains((await c.GetSecurityAsync(new AgentV1.GetSecurityRequest(), cancellationToken: Ct)).Events, e => e.Description == "Recovery key replaced");
        Assert.Contains("the old one no longer works", await OutboxBodyContaining("new recovery key was just made"), StringComparison.Ordinal);

        // The password is unchanged, and so is this device's session.
        await c.PauseAsync(new AgentV1.PauseRequest(), cancellationToken: Ct);
        using var still = await SignInAndUnlockAsync(a, Password);
    }

    private async Task<string> OutboxBodyContaining(string text)
    {
        await using var cmd = _db.DataSource.CreateCommand("SELECT text_body FROM email_outbox WHERE text_body ILIKE @t ORDER BY id DESC LIMIT 1");
        cmd.Parameters.AddWithValue("t", "%" + text + "%");
        return (string?)await cmd.ExecuteScalarAsync(Ct) ?? string.Empty;
    }

    [Fact]
    public async Task A_new_device_joins_without_its_password_when_another_device_approves_after_comparing_the_phrase()
    {
        var a = await SyncAccountAsync("approve-app@example.com");
        var (approver, folder) = await SyncingDaemonAsync(a);
        await using var _ = approver;
        File.WriteAllText(Path.Combine(folder, "before.txt"), "from the first device");
        await WaitForAsync(() => approver.Daemon.Supervisor.Status.State == AgentV1.SyncState.UpToDate ? "ok" : null);
        await WaitForAsync(() => approver.Daemon.Supervisor.Control?.Security is not null ? "ok" : null);

        // A request that's refused: the new device hears why.
        await using var refused = await StartDaemonAsync();
        var server = _factory.Server.BaseAddress.ToString();
        await refused.Client.RequestApprovalAsync(new AgentV1.RequestApprovalRequest { Server = server, Email = a.Email }, cancellationToken: Ct);
        var pending = Assert.Single((await approver.Client.ListDeviceApprovalsAsync(new AgentV1.ListDeviceApprovalsRequest(), cancellationToken: Ct)).Requests);
        await approver.Client.DenyDeviceAsync(new AgentV1.DenyDeviceRequest { RequestId = pending.RequestId }, cancellationToken: Ct);
        await refused.Daemon.Onboarding.ApprovalWait;
        var setup = await refused.Client.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct);
        Assert.Equal((false, false, "The request was refused on your other device."), (setup.SignedIn, setup.ApprovalPending, setup.ApprovalError));

        // Approved after comparing: the phrase on both is the same, and the new device signs in with no password.
        await using var joining = await StartDaemonAsync();
        var asked = await joining.Client.RequestApprovalAsync(new AgentV1.RequestApprovalRequest { Server = server, Email = a.Email.ToUpperInvariant(), DeviceName = "Jon's new laptop" }, cancellationToken: Ct);
        setup = await joining.Client.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct);
        Assert.Equal((true, asked.Phrase), (setup.ApprovalPending, setup.ApprovalPhrase));
        var request = Assert.Single((await approver.Client.ListDeviceApprovalsAsync(new AgentV1.ListDeviceApprovalsRequest(), cancellationToken: Ct)).Requests);
        Assert.Equal(asked.Phrase, request.Phrase);
        Assert.Equal(OperatingSystem.IsMacOS() ? "Mac" : "Linux or command line", request.Platform);
        await approver.Client.ApproveDeviceAsync(new AgentV1.ApproveDeviceRequest { RequestId = request.RequestId }, cancellationToken: Ct);
        await joining.Daemon.Onboarding.ApprovalWait;
        setup = await joining.Client.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct);
        Assert.Equal((true, a.Email, false), (setup.SignedIn, setup.AccountEmail, setup.ApprovalPending));
        Assert.Contains((await approver.Client.ListAccountDevicesAsync(new AgentV1.ListAccountDevicesRequest(), cancellationToken: Ct)).Devices, x => x.Name == "Jon's new laptop");
        Assert.Equal(StatusCode.NotFound, await Status(() => approver.Client.ApproveDeviceAsync(new AgentV1.ApproveDeviceRequest { RequestId = request.RequestId }, cancellationToken: Ct).ResponseAsync));

        // It opens the account's files.
        var newFolder = Path.Combine(Path.GetTempPath(), "dsx-joined-" + Guid.NewGuid().ToString("N")[..8]);
        _cleanupDirectories.Add(newFolder);
        await joining.Client.ChooseFolderAsync(new AgentV1.ChooseFolderRequest { Path = newFolder }, cancellationToken: Ct);
        await WaitForAsync(() => joining.Daemon.Supervisor.Control is not null ? "ok" : null);
        await joining.Client.StartSyncAsync(new AgentV1.StartSyncRequest(), cancellationToken: Ct);
        await WaitForAsync(() => File.Exists(Path.Combine(newFolder, "before.txt")) ? "ok" : null);
        Assert.Equal("from the first device", File.ReadAllText(Path.Combine(newFolder, "before.txt")));

        // Asking while signed in is refused; a waiting request can be cancelled.
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => joining.Client.RequestApprovalAsync(new AgentV1.RequestApprovalRequest { Server = server, Email = a.Email }, cancellationToken: Ct).ResponseAsync));
        await using var cancelled = await StartDaemonAsync();
        await cancelled.Client.RequestApprovalAsync(new AgentV1.RequestApprovalRequest { Server = server, Email = a.Email }, cancellationToken: Ct);
        await cancelled.Client.CancelApprovalAsync(new AgentV1.CancelApprovalRequest(), cancellationToken: Ct);
        Assert.False((await cancelled.Client.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct)).ApprovalPending);
    }

    [Fact]
    public async Task Contacts_are_listed_with_safety_numbers_and_can_be_marked_as_compared()
    {
        var a = await SyncAccountAsync("contacts-owner@example.com");
        var b = await SyncAccountAsync("contacts-friend@example.com");
        var (d, folder) = await SyncingDaemonAsync(a);
        await using var _ = d;
        Directory.CreateDirectory(Path.Combine(folder, "Team"));
        File.WriteAllText(Path.Combine(folder, "Team", "x.txt"), "x");
        // Until the file has uploaded (so "Team" is in the account), not just "up to date": on macOS the watcher can
        // report the new file after the status already read "up to date" once.
        await WaitForAsync(() => d.Client.ListActivity(new AgentV1.ListActivityRequest(), cancellationToken: Ct).Activity
            .Any(x => x.Kind == AgentV1.ActivityKind.Uploaded && x.Path.EndsWith("x.txt", StringComparison.Ordinal)) ? "ok" : null);
        await WaitForAsync(() => d.Daemon.Supervisor.Status.State == AgentV1.SyncState.UpToDate ? "ok" : null);
        await WaitForAsync(() => d.Daemon.Supervisor.Control?.Security is not null ? "ok" : null);
        Assert.Empty((await d.Client.ListContactsAsync(new AgentV1.ListContactsRequest(), cancellationToken: Ct)).Contacts);

        var shared = await d.Client.ShareFolderAsync(new AgentV1.ShareFolderRequest { Path = "Team", Email = b.Email }, cancellationToken: Ct);
        var contact = Assert.Single((await d.Client.ListContactsAsync(new AgentV1.ListContactsRequest(), cancellationToken: Ct)).Contacts);
        Assert.Equal((b.Email, false, shared.SafetyNumber), (contact.Email, contact.Verified, contact.SafetyNumber));
        Assert.Matches("^[0-9 ]+$", contact.SafetyNumber);

        await d.Client.MarkContactVerifiedAsync(new AgentV1.MarkContactVerifiedRequest { AccountId = contact.AccountId }, cancellationToken: Ct);
        Assert.True(Assert.Single((await d.Client.ListContactsAsync(new AgentV1.ListContactsRequest(), cancellationToken: Ct)).Contacts).Verified);
        Assert.Equal(StatusCode.NotFound, await Status(() => d.Client.MarkContactVerifiedAsync(new AgentV1.MarkContactVerifiedRequest { AccountId = Google.Protobuf.ByteString.CopyFrom(new byte[16]) }, cancellationToken: Ct).ResponseAsync));
    }
}

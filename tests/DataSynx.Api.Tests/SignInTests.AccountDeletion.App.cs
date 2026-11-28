extern alias agent;

using DataSynx.Data;
using DataSynx.Protocol.Account.V1;
using Grpc.Core;
using AgentV1 = DataSynx.Protocol.Agent.V1;
using GrantRole = DataSynx.Core.Formats.ShareRole;

namespace DataSynx.Api.Tests;

/// <summary>Account deletion through the background agent, as the apps do it (F-3.9).</summary>
public sealed partial class SignInTests
{
    [Fact]
    public async Task The_app_deletes_the_account_signs_out_keeps_the_files_and_signing_in_again_can_leave_it_or_keep_it()
    {
        var a = await SyncAccountAsync("app-leaves@example.com");
        var (d, folder) = await SyncingDaemonAsync(a);
        await using var _ = d;
        var c = d.Client;
        await WaitForAsync(() => d.Daemon.Supervisor.Control?.Security is not null ? "ok" : null);
        File.WriteAllText(Path.Combine(folder, "mine.txt"), "stays on this computer");

        // The server's words for a wrong password.
        var wrong = await Assert.ThrowsAsync<RpcException>(() => c.DeleteAccountAsync(new AgentV1.DeleteAccountRequest { CurrentPassword = "not the password at all" }, cancellationToken: Ct).ResponseAsync);
        Assert.Equal((StatusCode.PermissionDenied, "Your password isn't right."), (wrong.StatusCode, wrong.Status.Detail));

        var asked = _time.GetUtcNow();
        var deleted = await c.DeleteAccountAsync(new AgentV1.DeleteAccountRequest { CurrentPassword = Password }, cancellationToken: Ct);
        var deletesAt = (asked + AccountDeletionPolicy.GracePeriod).ToUnixTimeSeconds();
        Assert.Equal(deletesAt, deleted.DeletesUnixSeconds);

        // Signed out here; the files stay.
        await WaitForAsync(async () => (await c.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct)).SignedIn ? null : "ok");
        Assert.Equal("stays on this computer", File.ReadAllText(Path.Combine(folder, "mine.txt")));

        // Signing in says when it will be deleted, and waits for an answer; leaving it signs nobody in.
        var server = _factory.Server.BaseAddress.ToString();
        var pending = await c.SignInAsync(new AgentV1.SignInRequest { Server = server, Email = a.Email, Password = Password }, cancellationToken: Ct);
        Assert.Equal((false, false, deletesAt), (pending.SignedIn, pending.MfaRequired, pending.DeletionScheduledUnixSeconds));
        Assert.Equal(deletesAt, (await c.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct)).KeepAccountPendingUnixSeconds);
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => c.CompleteSignInAsync(new AgentV1.CompleteSignInRequest { TotpCode = "123456" }, cancellationToken: Ct).ResponseAsync));
        var left = await c.KeepAccountAsync(new AgentV1.KeepAccountRequest { Keep = false }, cancellationToken: Ct);
        Assert.False(left.SignedIn);
        var setup = await c.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct);
        Assert.Equal((false, 0L), (setup.SignedIn, setup.KeepAccountPendingUnixSeconds));
        Assert.Equal(1L, await Count("SELECT count(*) FROM accounts WHERE id = @a AND deletion_requested_at IS NOT NULL", ("a", a.AccountId)));
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => c.KeepAccountAsync(new AgentV1.KeepAccountRequest { Keep = true }, cancellationToken: Ct).ResponseAsync));

        // Keeping it cancels the deletion and signs in.
        await c.SignInAsync(new AgentV1.SignInRequest { Server = server, Email = a.Email, Password = Password }, cancellationToken: Ct);
        var kept = await c.KeepAccountAsync(new AgentV1.KeepAccountRequest { Keep = true }, cancellationToken: Ct);
        Assert.Equal((true, a.Email), (kept.SignedIn, kept.AccountEmail));
        Assert.Equal(0L, await Count("SELECT count(*) FROM accounts WHERE id = @a AND deletion_requested_at IS NOT NULL", ("a", a.AccountId)));
    }

    [Fact]
    public async Task A_shared_folder_whose_owner_is_leaving_pauses_on_the_recipients_computer_keeps_its_files_and_resumes_if_they_stay()
    {
        var owner = await SyncAccountAsync("owner-leaving@example.com");
        var editor = await SyncAccountAsync("editor-stays@example.com");
        await using var ownerPc = await DeviceAsync(owner, "owner-pc", sharing: true);
        await using var editorPc = await DeviceAsync(editor, "editor-pc", sharing: true, withControl: true);
        ownerPc.Write("Team/plan.md", "v1");
        await ConvergeAsync(ownerPc);
        var share = await ShareFolderAsync(ownerPc, "Team", editor, GrantRole.Editor);
        var mount = await editorPc.Shares!.AcceptAsync(share, "Team", Ct);
        ownerPc.Start();
        editorPc.Start();
        await Until(() => editorPc.Read($"{mount}/plan.md") == "v1", "the shared file to arrive");

        // The owner asks to delete their account: on the editor's computer the share stops syncing, its files stay,
        // and the app is told whose account is going and when.
        var deletes = (await Client.DeleteAccountAsync(new DeleteAccountRequest { AuthKey = Google.Protobuf.ByteString.CopyFrom(owner.Keys.PasswordKeys.AuthKey.Span) }, ownerPc.Auth, cancellationToken: Ct)).DataDeletedByUnixSeconds;
        await editorPc.Mounts!.ReconcileAsync(Ct);
        Assert.Empty(editorPc.Mounts.Active);
        Assert.Equal("v1", editorPc.Read($"{mount}/plan.md"));
        var listed = (await editorPc.Shares.ListAsync(Ct)).Shares.Single();
        Assert.Equal((AgentV1.ReceivedShareStatus.Active, deletes, mount), (listed.Status, listed.AccountDeletionUnixSeconds, listed.MountPath));
        Assert.Contains(editorPc.Control!.Status.Mounts, m => m.Path == mount && m.State.Contains("owner-leaving@example.com is deleting their account", StringComparison.Ordinal));
        Assert.Contains(editorPc.Control.Status.Notices, n => n.Contains("is paused", StringComparison.Ordinal));

        // They keep it after all: the share syncs again.
        var login = await LoginAsync(owner, NewDevice());
        await Client.KeepAccountAsync(new KeepAccountRequest { KeepAccountToken = login.KeepAccountToken }, cancellationToken: Ct);
        await editorPc.Mounts.ReconcileAsync(Ct);
        Assert.Single(editorPc.Mounts.Active);
        Assert.Equal(0L, (await editorPc.Shares.ListAsync(Ct)).Shares.Single().AccountDeletionUnixSeconds);
    }
}

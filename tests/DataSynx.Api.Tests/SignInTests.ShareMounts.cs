extern alias agent;

using agent::DataSynx.Agent.Engine;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Sync.Remote;
using DataSynx.Sync.State;
using Google.Protobuf;
using Grpc.Core;
using AgentV1 = DataSynx.Protocol.Agent.V1;
using GrantRole = DataSynx.Core.Formats.ShareRole;

namespace DataSynx.Api.Tests;

/// <summary>
/// The agent's sharing support (F-6.5): real engines on both sides, a share accepted into "Shared with me" and synced
/// through it, an editor's writes reaching the owner (checked against their grant), a viewer's edits kept as copies,
/// role changes and revocation applied live, and invites completed by the owner's agent.
/// </summary>
public sealed partial class SignInTests
{
    private static readonly TimeSpan MountWait = TimeSpan.FromSeconds(30);

    /// <summary>Waits until <paramref name="condition"/> holds (engines run in the background), or fails.</summary>
    private static async Task Until(Func<bool> condition, string what, Func<string>? explain = null)
    {
        // An engine may be replacing a file at that moment (a viewer's edit set aside, say): not there yet, so look again.
        bool Holds()
        {
            try
            {
                return condition();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        var deadline = DateTime.UtcNow + MountWait;
        while (!Holds())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Timed out waiting for: {what}{(explain is null ? string.Empty : $" ({explain()})")}");
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>The owner shares a folder of their tree (by its path on <paramref name="owner"/>), sealed as their client would.</summary>
    private async Task<Guid> ShareFolderAsync(SyncDevice owner, string path, TestAccount recipient, GrantRole role, Guid? shareId = null, bool update = false)
    {
        var id = shareId ?? Guid.CreateVersion7();
        SealedGrant sealedGrant;
        Guid node;
        using (var keyring = new RemoteKeyring(owner.Account.Keys.Keys.RootFolder))
        {
            lock (owner.Gate)
            {
                node = owner.State.GetLocal(path)!.NodeId!.Value;
                var key = keyring.KeyOf(node, n => owner.State.GetRemote(n))!;
                var keys = recipient.Keys.Material;
                var grant = new ShareGrant(id, node, true, key.Generation, role, false, owner.Account.AccountId, recipient.AccountId,
                    ShareGrant.IdentityFingerprint(keys.IdentityAgreementPublicKey, keys.IdentitySigningPublicKey), GrantTime, null);
                var s = ShareSeal.Create(owner.Account.Keys.Keys.IdentitySigning, key, grant, keys.IdentityAgreementPublicKey, keys.IdentitySigningPublicKey);
                sealedGrant = new SealedGrant { Grant = ByteString.CopyFrom(s.Grant), Signature = ByteString.CopyFrom(s.Signature), SealedNodeKey = ByteString.CopyFrom(s.SealedNodeKey) };
            }
        }

        if (update)
        {
            await Sharing.UpdateShareAsync(new UpdateShareRequest { ShareId = IdOf(id), Grant = sealedGrant }, owner.Auth, cancellationToken: Ct);
        }
        else
        {
            await Sharing.CreateSharesAsync(Shares(node, null, WithGrant(id, sealedGrant)), owner.Auth, cancellationToken: Ct);
        }

        return id;
    }

    private static void MakeWritable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }
        else
        {
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserWrite);
        }
    }

    private static bool ReadOnlyOnDisk(string path) =>
        OperatingSystem.IsWindows() ? File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly) : (File.GetUnixFileMode(path) & UnixFileMode.UserWrite) == 0;

    [Fact]
    public async Task Shared_folders_sync_through_mounts_for_editors_and_viewers_and_follow_changes_of_role_and_revocation()
    {
        var owner = await SyncAccountAsync("mount-owner@example.com");
        var editor = await SyncAccountAsync("mount-editor@example.com");
        var viewer = await SyncAccountAsync("mount-viewer@example.com");
        await using var ownerPc = await DeviceAsync(owner, "owner-pc", sharing: true);
        await using var editorPc = await DeviceAsync(editor, "editor-pc", sharing: true);
        await using var viewerPc = await DeviceAsync(viewer, "viewer-pc", sharing: true, withControl: true);
        ownerPc.Write("Team/plan.md", "v1");
        ownerPc.Write("Team/Sub/a.txt", "a");
        ownerPc.Write("Private/secret.txt", "mine");
        await ConvergeAsync(ownerPc);

        var toEditor = await ShareFolderAsync(ownerPc, "Team", editor, GrantRole.Editor);
        var toViewer = await ShareFolderAsync(ownerPc, "Team", viewer, GrantRole.Viewer);

        // The recipient sees it pending, with a safety number for the owner, and accepts it into "Shared with me".
        var listed = (await editorPc.Shares!.ListAsync(Ct)).Shares.Single();
        Assert.Equal((AgentV1.ReceivedShareStatus.Pending, "mount-owner@example.com", true, true, false, string.Empty),
            (listed.Status, listed.OwnerEmail, listed.CanEdit, listed.Folder, listed.KeysChanged, listed.MountPath));
        Assert.Matches("^[0-9 ]+$", listed.SafetyNumber);
        Assert.Equal("Shared with me/mount-owner@example.com", await editorPc.Shares.AcceptAsync(toEditor, null, Ct));
        Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(() => editorPc.Shares.AcceptAsync(toEditor, null, Ct))).StatusCode);
        Assert.Equal("Shared with me/Team", await viewerPc.Shares!.AcceptAsync(toViewer, "Team", Ct));

        // Their own engines place the folders; then the share engines fill them, through the share.
        foreach (var d in new[] { ownerPc, editorPc, viewerPc })
        {
            d.Start();
        }

        var editorMount = "Shared with me/mount-owner@example.com";
        // Every file at both, before anyone edits: an edit to a file the engine hasn't written yet is a conflict, not an edit.
        await Until(() => editorPc.Exists($"{editorMount}/Sub/a.txt") && editorPc.Read($"{editorMount}/plan.md") == "v1"
            && viewerPc.Exists("Shared with me/Team/Sub/a.txt") && viewerPc.Read("Shared with me/Team/plan.md") == "v1", "the shared files to arrive");
        Assert.Equal("v1", editorPc.Read($"{editorMount}/plan.md"));
        Assert.False(editorPc.Exists("Private") || viewerPc.Exists("Private"));
        Assert.Equal(editorMount, (await editorPc.Shares.ListAsync(Ct)).Shares.Single().MountPath);
        foreach (var inside in new[] { editorMount, $"{editorMount}/Sub" })
        {
            var refused = await Assert.ThrowsAsync<RpcException>(() => editorPc.Shares.ShareFolderAsync(inside, "mount-viewer@example.com", false, false, 0, Ct));
            Assert.Contains("is in a folder shared with you", refused.Status.Detail, StringComparison.Ordinal);
        }

        Assert.True(ReadOnlyOnDisk(viewerPc.Os("Shared with me/Team/plan.md")));
        Assert.False(ReadOnlyOnDisk(editorPc.Os($"{editorMount}/plan.md")));

        // An editor's change reaches the owner (whose engine checks the editor's grant) and the viewer.
        editorPc.Write($"{editorMount}/plan.md", "v2 by the editor");
        editorPc.Write($"{editorMount}/Sub/new.txt", "added by the editor");
        await Until(() => ownerPc.Exists("Team/Sub/new.txt") && ownerPc.Read("Team/plan.md") == "v2 by the editor", "the editor's changes at the owner");
        await Until(() => viewerPc.Exists("Shared with me/Team/Sub/new.txt") && viewerPc.Read("Shared with me/Team/plan.md") == "v2 by the editor", "the editor's changes at the viewer");

        // A viewer's edit is kept as their own copy, the share's version comes back, and they're told.
        var viewed = viewerPc.Os("Shared with me/Team/plan.md");
        MakeWritable(viewed);
        File.WriteAllText(viewed, "the viewer's idea");
        viewerPc.Write("Shared with me/Team/Sub/mine.txt", "a viewer's new file");
        await Until(() => viewerPc.Exists("Team (my changes)/plan.md") && viewerPc.Exists("Team (my changes)/Sub/mine.txt")
            && !viewerPc.Exists("Shared with me/Team/Sub/mine.txt") && viewerPc.Read("Shared with me/Team/plan.md") == "v2 by the editor", "the viewer's edits set aside");
        Assert.Equal("the viewer's idea", viewerPc.Read("Team (my changes)/plan.md"));
        Assert.Contains(viewerPc.Control!.Status.Notices, n => n.Contains("You can only view", StringComparison.Ordinal));
        Assert.Contains(viewerPc.Control.Status.Mounts, m => m is { Path: "Shared with me/Team", ReadOnly: true, OwnerEmail: "mount-owner@example.com" });
        await Until(() => ownerPc.Exists("Team (my changes)") is false && !ownerPc.Exists("Team/Sub/mine.txt"), "nothing of the viewer's at the owner");
        Assert.Equal("v2 by the editor", ownerPc.Read("Team/plan.md"));

        // The owner makes the viewer an editor: the mount becomes writable and their next edit goes up.
        await ShareFolderAsync(ownerPc, "Team", viewer, GrantRole.Editor, toViewer, update: true);
        await viewerPc.Mounts!.ReconcileAsync(Ct);
        Assert.Single(viewerPc.Mounts.Active);
        Assert.Contains(viewerPc.Control.Status.Notices, n => n.Contains("You can now edit this share.", StringComparison.Ordinal));
        Assert.False(ReadOnlyOnDisk(viewerPc.Os("Shared with me/Team/plan.md")));
        viewerPc.Write("Shared with me/Team/from-viewer.txt", "now I can");
        await Until(() => ownerPc.Exists("Team/from-viewer.txt"), "the former viewer's file at the owner", () => $"viewer: {viewerPc.Control.Status}; owner: {ownerPc.Tree().Count}");

        // Revoked: the editor's share engine stops and the mount folder leaves their tree (into the local trash).
        await Sharing.RevokeShareAsync(new RevokeShareRequest { ShareId = IdOf(toEditor) }, ownerPc.Auth, cancellationToken: Ct);
        await editorPc.Mounts!.ReconcileAsync(Ct);
        Assert.Empty(editorPc.Mounts.Active);
        await Until(() => !editorPc.Exists(editorMount), "the revoked mount to leave the editor's tree");
        Assert.Equal(AgentV1.ReceivedShareStatus.Ended, (await editorPc.Shares.ListAsync(Ct)).Shares.Single().Status);

        // Leaving a share: declined by the recipient, the same.
        await viewerPc.Shares.DeclineAsync(toViewer, Ct);
        await Until(() => !viewerPc.Exists("Shared with me/Team") && viewerPc.Mounts.Active.Count == 0, "the left share to leave the viewer's tree");
        Assert.True(viewerPc.Exists("Team (my changes)/plan.md")); // their own copies stay
    }

    [Fact]
    public async Task Accepting_checks_the_granters_keys_and_the_grant_and_invites_are_completed_by_the_owners_agent()
    {
        var owner = await SyncAccountAsync("invite-owner@example.com");
        var friend = await SyncAccountAsync("invite-friend@example.com");
        await using var ownerPc = await DeviceAsync(owner, "owner-pc", sharing: true, withControl: true);
        await using var friendPc = await DeviceAsync(friend, "friend-pc", sharing: true, withControl: true);
        ownerPc.Write("Photos/one.jpg", "jpeg");
        ownerPc.Write("notes.txt", "a file");
        await ConvergeAsync(ownerPc);

        // A changed key for the owner (as this device pinned it) holds the share back until the user trusts the new keys.
        var shared = await ShareFolderAsync(ownerPc, "Photos", friend, GrantRole.Viewer);
        lock (friendPc.Gate)
        {
            using var tx = friendPc.State.Begin();
            using var stranger = Ed25519KeyPair.Generate();
            tx.Pin(new IdentityPin(owner.AccountId, new byte[32], stranger.PublicKey, "invite-owner@example.com", DateTimeOffset.UnixEpoch, false));
            tx.Commit();
        }

        Assert.True((await friendPc.Shares!.ListAsync(Ct)).Shares.Single().KeysChanged);
        var refused = await Assert.ThrowsAsync<RpcException>(() => friendPc.Shares.AcceptAsync(shared, null, Ct));
        Assert.Contains("keys have changed", refused.Status.Detail, StringComparison.Ordinal);
        Assert.Matches("^[0-9 ]+$", await friendPc.Shares.TrustNewKeysAsync(shared, Ct));
        Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(() => friendPc.Shares.TrustNewKeysAsync(shared, Ct))).StatusCode);
        Assert.Equal("Shared with me/invite-owner@example.com", await friendPc.Shares.AcceptAsync(shared, null, Ct));

        // A second share from the same owner gets the next free name.
        ownerPc.Write("Music/song.mp3", "mp3");
        await ConvergeAsync(ownerPc);
        var second = await ShareFolderAsync(ownerPc, "Music", friend, GrantRole.Viewer);
        Assert.Equal("Shared with me/invite-owner@example.com (2)", await friendPc.Shares.AcceptAsync(second, null, Ct));

        // A file share is listed but not accepted by the agent (D-57); an unknown share is not found.
        var fileShare = Guid.CreateVersion7();
        Guid fileNode;
        lock (ownerPc.Gate)
        {
            fileNode = ownerPc.State.GetLocal("notes.txt")!.NodeId!.Value;
        }

        await ShareAsync(ownerPc.Auth, fileNode, WithGrant(fileShare, GrantFor(owner, friend, fileShare, fileNode, GrantRole.Viewer, folder: false)));
        Assert.False((await friendPc.Shares.ListAsync(Ct)).Shares.Single(s => new Guid(s.ShareId.Span, bigEndian: true) == fileShare).Folder);
        Assert.Contains("only folders", (await Assert.ThrowsAsync<RpcException>(() => friendPc.Shares.AcceptAsync(fileShare, null, Ct))).Status.Detail, StringComparison.Ordinal);
        Assert.Equal(StatusCode.NotFound, (await Assert.ThrowsAsync<RpcException>(() => friendPc.Shares.AcceptAsync(Guid.CreateVersion7(), null, Ct))).StatusCode);

        // The same check before each share engine starts: with the owner's keys changed again, the mounts wait.
        await ConvergeAsync(friendPc);
        lock (friendPc.Gate)
        {
            using var tx = friendPc.State.Begin();
            using var stranger = Ed25519KeyPair.Generate();
            tx.Pin(new IdentityPin(owner.AccountId, new byte[32], stranger.PublicKey, "invite-owner@example.com", DateTimeOffset.UnixEpoch, false));
            tx.Commit();
        }

        await friendPc.Mounts!.ReconcileAsync(Ct);
        Assert.Empty(friendPc.Mounts.Active);
        Assert.Contains(friendPc.Control!.Status.Notices, n => n.Contains("keys have changed since this device last saw them", StringComparison.Ordinal));
        Assert.All(friendPc.Control.Status.Mounts, m => Assert.Contains("keys have changed", m.State, StringComparison.Ordinal));
        await friendPc.Shares.TrustNewKeysAsync(shared, Ct);
        await friendPc.Mounts.ReconcileAsync(Ct);
        Assert.Equal(2, friendPc.Mounts.Active.Count);

        // An invite to an address with no account: once they sign up and confirm it, the owner's agent completes it.
        var invite = Guid.CreateVersion7();
        Guid photos;
        lock (ownerPc.Gate)
        {
            photos = ownerPc.State.GetLocal("Photos")!.NodeId!.Value;
        }

        await ShareAsync(ownerPc.Auth, photos, new NewShare { ShareId = IdOf(invite), Invite = new Invite { Email = "invite-later@example.com", Role = WireRoleOf(GrantRole.Editor) } });
        Assert.Equal(0, await ownerPc.Mounts!.Invites!.CompleteAsync(Ct)); // nobody to seal it to yet
        var later = await SyncAccountAsync("invite-later@example.com");
        Assert.Equal(1, await ownerPc.Mounts.Invites.CompleteAsync(Ct));
        Assert.Equal(0, await ownerPc.Mounts.Invites.CompleteAsync(Ct));
        await using var laterPc = await DeviceAsync(later, "later-pc", sharing: true);
        var pending = (await laterPc.Shares!.ListAsync(Ct)).Shares.Single();
        Assert.Equal((AgentV1.ReceivedShareStatus.Pending, true), (pending.Status, pending.CanEdit));
        await laterPc.Shares.AcceptAsync(invite, "Photos", Ct);
        laterPc.Start();
        await Until(() => laterPc.Exists("Shared with me/Photos/one.jpg"), "the invited folder to arrive");
        Assert.Equal("jpeg", laterPc.Read("Shared with me/Photos/one.jpg"));
    }

    private static Protocol.Sharing.V1.ShareRole WireRoleOf(GrantRole role) => role == GrantRole.Editor ? Protocol.Sharing.V1.ShareRole.Editor : Protocol.Sharing.V1.ShareRole.Viewer;
}

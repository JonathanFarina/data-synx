extern alias agent;

using DataSynx.Keys;
using DataSynx.Protocol.Sharing.V1;
using Google.Protobuf;
using Grpc.Core;
using AgentV1 = DataSynx.Protocol.Agent.V1;

namespace DataSynx.Api.Tests;

/// <summary>
/// Revocation and re-keying from the owner's agent (F-6.6, encryption.md §6.3): a revoked recipient is cut off at once, the
/// folder gets a new key its other recipients are given, and links made with the old key stop until they get new secrets.
/// </summary>
public sealed partial class SignInTests
{
    [Fact]
    public async Task Revoking_a_share_rekeys_the_folder_renews_the_other_shares_and_retires_its_links()
    {
        var owner = await SyncAccountAsync("rekey-owner@example.com");
        var alice = await SyncAccountAsync("rekey-alice@example.com");
        var bob = await SyncAccountAsync("rekey-bob@example.com");
        await using var ownerPc = await DeviceAsync(owner, "owner-pc", sharing: true);
        await using var alicePc = await DeviceAsync(alice, "alice-pc", sharing: true);
        await using var bobPc = await DeviceAsync(bob, "bob-pc", sharing: true);
        ownerPc.Write("Team/plan.md", "v1");
        ownerPc.Write("Team/Sub/a.txt", "a");
        ownerPc.Write("loose.txt", "a file");
        ownerPc.Write("Unsynced/later.txt", "not yet");
        await ConvergeAsync(ownerPc);

        // The owner's agent shares by address: sealed to the pinned keys of an account, or an invite for an address without one.
        var shares = ownerPc.Shares!;
        var toAlice = await shares.ShareFolderAsync("Team", "rekey-alice@example.com", canEdit: true, canReshare: false, 0, Ct);
        var toBob = await shares.ShareFolderAsync("/Team/", "Rekey-Bob@Example.com", canEdit: false, canReshare: false, 0, Ct);
        var invite = await shares.ShareFolderAsync("Team", "rekey-later@example.com", canEdit: false, canReshare: false, 0, Ct);
        Assert.Equal((false, false, true), (toAlice.Invited, toBob.Invited, invite.Invited));
        Assert.Matches("^[0-9 ]+$", toAlice.SafetyNumber);
        foreach (var (path, why) in new[] { ("loose.txt", "Only folders"), ("Nowhere", "isn't in the sync folder"), ("Unsynced/new", "isn't in the sync folder") })
        {
            var refused = await Assert.ThrowsAsync<RpcException>(() => shares.ShareFolderAsync(path, "rekey-alice@example.com", false, false, 0, Ct));
            Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
            Assert.Contains(why, refused.Status.Detail, StringComparison.Ordinal);
        }

        var owned = (await shares.ListOwnedAsync(Ct)).Shares;
        Assert.Equal(3, owned.Count);
        Assert.All(owned, s => Assert.Equal(("Team", true), (s.Path, s.ByMe)));
        Assert.Equal([AgentV1.OwnedShareStatus.Invited, AgentV1.OwnedShareStatus.Pending, AgentV1.OwnedShareStatus.Pending], owned.Select(s => s.Status).Order());

        Guid Id(AgentV1.ShareFolderResponse r) => new(r.ShareId.Span, bigEndian: true);
        await alicePc.Shares!.AcceptAsync(Id(toAlice), "Team", Ct);
        await bobPc.Shares!.AcceptAsync(Id(toBob), "Team", Ct);
        foreach (var d in new[] { ownerPc, alicePc, bobPc })
        {
            d.Start();
        }

        await Until(() => new[] { alicePc, bobPc }.All(d => d.Exists("Shared with me/Team/Sub/a.txt") && d.Read("Shared with me/Team/plan.md") == "v1"), "the shared folder at both recipients");

        // A link to the folder, and the key Alice was given (which she keeps).
        Guid team;
        lock (ownerPc.Gate)
        {
            team = ownerPc.State.GetLocal("Team")!.NodeId!.Value;
        }

        var (link, secret, record) = NewLink(team, folder: true);
        var linkId = new Guid(link.LinkId.Span, bigEndian: true);
        await Links.CreateLinkAsync(link, ownerPc.Auth, cancellationToken: Ct);
        await OpenAsync(linkId, AuthOf(secret, record));
        var aliceGrant = (await alicePc.Directory_.ReceivedAsync(Ct)).Single().Grant;
        var (_, oldKey) = ShareSeal.Accept(alice.Keys.Keys, new SealedShare(aliceGrant.Grant.ToByteArray(), aliceGrant.Signature.ToByteArray(), aliceGrant.SealedNodeKey.ToByteArray()),
            owner.Keys.Material.IdentitySigningPublicKey, _time.GetUtcNow());
        using var _ = oldKey;

        // Revoked: the folder is re-keyed, Bob's share is given the new key, and the link is retired.
        var revoked = await shares.RevokeAsync(Id(toAlice), Ct);
        Assert.Equal((true, 1u), (revoked.Rekeyed, revoked.Renewed));
        Assert.Contains(revoked.Notes, n => n.Contains("1 public link to this folder stopped working", StringComparison.Ordinal));
        Assert.Equal(1L, await Count("SELECT key_generation::bigint FROM nodes WHERE account_id = @a AND node_id = @n", ("a", owner.AccountId), ("n", team)));
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(linkId, AuthOf(secret, record))));
        Assert.True((await Links.ListLinksAsync(new ListLinksRequest { NodeId = link.NodeId }, ownerPc.Auth, cancellationToken: Ct)).Links.Single().NeedsNewSecret);

        // Alice is cut off and her mount leaves her tree; Bob's mount restarts with the new key and keeps syncing.
        await alicePc.Mounts!.ReconcileAsync(Ct);
        await bobPc.Mounts!.ReconcileAsync(Ct);
        Assert.Empty(alicePc.Mounts.Active);
        Assert.Single(bobPc.Mounts.Active);
        ownerPc.Write("Team/after.txt", "after the revocation");
        await Until(() => bobPc.Exists("Shared with me/Team/after.txt") && !alicePc.Exists("Shared with me/Team"), "the new file at Bob, and Alice's mount gone");
        Assert.Equal("after the revocation", bobPc.Read("Shared with me/Team/after.txt"));
        Assert.Equal("v1", bobPc.Read("Shared with me/Team/plan.md"));

        // The key Alice kept opens none of the folder's names any more (they were sealed again under the new key).
        Guid after;
        lock (ownerPc.Gate)
        {
            after = ownerPc.State.GetLocal("Team/after.txt")!.NodeId!.Value;
        }

        foreach (var child in new[] { after, ownerPc.State.GetLocal("Team/plan.md")!.NodeId!.Value })
        {
            var sealedName = await Bytes("SELECT enc_name FROM nodes WHERE account_id = @a AND node_id = @n", ("a", owner.AccountId), ("n", child));
            using var names = oldKey.DeriveFolderKeys();
            Assert.ThrowsAny<Exception>(() => names.OpenName(child, team, sealedName));
        }

        // A new secret for the link makes it work again with the new key.
        using (var key = NodeKey.Create(team, NodeKind.Folder))
        {
            var (rec, sec) = PublicLinks.Create(key, linkId);
            using var acc = PublicLinks.Derive(sec, rec, null);
            await Links.UpdateLinkAsync(new UpdateLinkRequest
            {
                LinkId = link.LinkId,
                NewSecret = new NewLinkSecret { WrappedNodeKey = ByteString.CopyFrom(rec.WrappedNodeKey), AuthHash = ByteString.CopyFrom(rec.AuthVerifier), SealedMetadata = ByteString.CopyFrom(PublicLinks.SealMetadata(acc, linkId, team, true, "Team")) },
            }, ownerPc.Auth, cancellationToken: Ct);
            Assert.False((await Links.ListLinksAsync(new ListLinksRequest { NodeId = link.NodeId }, ownerPc.Auth, cancellationToken: Ct)).Links.Single().NeedsNewSecret);
            await OpenAsync(linkId, acc.Auth.ToArray());
        }

        // Revoking an invite needs no re-key (nobody had the key); an unknown share isn't found.
        var ended = await shares.RevokeAsync(Id(invite), Ct);
        Assert.Equal((false, 0u), (ended.Rekeyed, ended.Renewed));
        Assert.Equal(StatusCode.NotFound, (await Assert.ThrowsAsync<RpcException>(() => shares.RevokeAsync(Guid.CreateVersion7(), Ct))).StatusCode);
        Assert.Equal(1L, await Count("SELECT key_generation::bigint FROM nodes WHERE account_id = @a AND node_id = @n", ("a", owner.AccountId), ("n", team)));
    }
}

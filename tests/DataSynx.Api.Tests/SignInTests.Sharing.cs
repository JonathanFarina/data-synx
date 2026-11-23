using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;
using static DataSynx.Testing.CommitBuilder;
using GrantRole = DataSynx.Core.Formats.ShareRole;
using KeyKind = DataSynx.Keys.NodeKind;
using NodeKind = DataSynx.Protocol.Namespace.V1.NodeKind;
using WireRole = DataSynx.Protocol.Sharing.V1.ShareRole;

namespace DataSynx.Api.Tests;

/// <summary>SharingService (F-6.2): grants, mounts, invites, changes and ends, and who may do which.</summary>
public sealed partial class SignInTests
{
    private SharingService.SharingServiceClient Sharing => new(_channel);

    private DateTimeOffset GrantTime => DateTimeOffset.FromUnixTimeMilliseconds(_time.GetUtcNow().ToUnixTimeMilliseconds());

    /// <summary>A grant from <paramref name="granter"/> to <paramref name="recipient"/>, sealed as a client would.</summary>
    private SealedGrant GrantFor(
        TestAccount granter, TestAccount recipient, Guid shareId, Guid node, GrantRole role = GrantRole.Editor, bool reshare = false,
        DateTimeOffset? expires = null, bool folder = true, DateTimeOffset? created = null, TestAccount? keysOf = null, Guid? recipientId = null)
    {
        var keys = (keysOf ?? recipient).Keys.Material;
        var grant = new ShareGrant(shareId, node, folder, 0, role, reshare, granter.AccountId, recipientId ?? recipient.AccountId,
            ShareGrant.IdentityFingerprint(keys.IdentityAgreementPublicKey, keys.IdentitySigningPublicKey), created ?? GrantTime, expires);
        using var nodeKey = NodeKey.Create(node, folder ? KeyKind.Folder : KeyKind.File);
        var sealedShare = ShareSeal.Create(granter.Keys.Keys.IdentitySigning, nodeKey, grant, keys.IdentityAgreementPublicKey, keys.IdentitySigningPublicKey);
        return new SealedGrant { Grant = B(sealedShare.Grant), Signature = B(sealedShare.Signature), SealedNodeKey = B(sealedShare.SealedNodeKey) };
    }

    private static CreateSharesRequest Shares(Guid node, Guid? via = null, params NewShare[] shares)
    {
        var r = new CreateSharesRequest { NodeId = IdOf(node) };
        if (via is { } v)
        {
            r.Scope = new NamespaceScope { ShareId = IdOf(v) };
        }

        r.Shares.AddRange(shares);
        return r;
    }

    private static NewShare WithGrant(Guid shareId, SealedGrant grant) => new() { ShareId = IdOf(shareId), Grant = grant };

    /// <summary>A share with a new ID and a grant for it.</summary>
    private NewShare Fresh(TestAccount granter, TestAccount recipient, Guid node)
    {
        var id = Guid.CreateVersion7();
        return WithGrant(id, GrantFor(granter, recipient, id, node));
    }

    private async Task<Share> ShareAsync(Metadata auth, Guid node, NewShare share, Guid? via = null) =>
        (await Sharing.CreateSharesAsync(Shares(node, via, share), auth, cancellationToken: Ct)).Shares.Single();

    private async Task<(Guid Mount, ulong Seq)> AcceptAsync(Metadata auth, Guid shareId, Guid root)
    {
        var mount = Guid.CreateVersion7();
        var r = await Sharing.AcceptShareAsync(new AcceptShareRequest { ShareId = IdOf(shareId), MountNodeId = IdOf(mount), ParentId = IdOf(root), EncName = B(Name()), NameIndex = B(Index()) }, auth, cancellationToken: Ct);
        return (mount, r.Seq);
    }

    private async Task<List<Share>> ListAsync(Metadata auth, ShareDirection direction) =>
        [.. (await Sharing.ListSharesAsync(new ListSharesRequest { Direction = direction }, auth, cancellationToken: Ct)).Shares];

    private async Task<Share> OneAsync(Metadata auth, ShareDirection direction, Guid shareId) =>
        (await ListAsync(auth, direction)).Single(s => FromId(s.ShareId) == shareId);

    private async Task<bool> TrashedAsync(Guid account, Guid node) =>
        await Count("SELECT count(*) FROM nodes WHERE account_id = @a AND node_id = @n AND deleted_at IS NOT NULL", ("a", account), ("n", node)) == 1;

    [Fact]
    public async Task Owners_share_with_accounts_and_recipients_accept_into_their_own_tree()
    {
        var (owner, ownerAuth, ownerRoot) = await NamespaceUserAsync("sharer@example.com");
        var (recipient, recipientAuth, recipientRoot) = await NamespaceUserAsync("receiver@example.com");
        var (other, otherAuth, otherRoot) = await NamespaceUserAsync("outsider@example.com");
        var folder = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, ownerRoot);
        var file = (await TestNamespace.AddFileAsync(_db.DataSource, owner.AccountId, folder)).Node;

        // Everything a client can get wrong is refused, and nothing is stored.
        Task<StatusCode> Create(Guid node, NewShare s, Metadata? auth = null, Guid? via = null) => Status(() => Sharing.CreateSharesAsync(Shares(node, via, s), auth ?? ownerAuth, cancellationToken: Ct).ResponseAsync);
        NewShare Bad(Func<Guid, SealedGrant> make)
        {
            var id = Guid.CreateVersion7();
            return WithGrant(id, make(id));
        }

        var forged = GrantFor(owner, recipient, Guid.CreateVersion7(), folder);
        forged.Signature = B([.. forged.Signature.Span[..63], (byte)(forged.Signature[63] ^ 1)]);
        Assert.Equal(StatusCode.InvalidArgument, await Create(folder, WithGrant(Guid.CreateVersion7(), forged)));
        Assert.Equal(StatusCode.InvalidArgument, await Create(folder, Bad(id => GrantFor(other, recipient, id, folder))));                     // signed by someone else
        Assert.Equal(StatusCode.InvalidArgument, await Create(folder, WithGrant(Guid.CreateVersion7(), GrantFor(owner, recipient, Guid.CreateVersion7(), folder))));   // another share's grant
        Assert.Equal(StatusCode.InvalidArgument, await Create(folder, Bad(id => GrantFor(owner, recipient, id, file, folder: false))));       // another node's grant
        Assert.Equal(StatusCode.InvalidArgument, await Create(file, Bad(id => GrantFor(owner, recipient, id, file))));                         // a file called a folder
        Assert.Equal(StatusCode.InvalidArgument, await Create(folder, Bad(id => GrantFor(owner, recipient, id, folder, created: GrantTime.AddMinutes(-11)))));
        Assert.Equal(StatusCode.InvalidArgument, await Create(folder, Bad(id => GrantFor(owner, recipient, id, folder, created: GrantTime.AddMinutes(11)))));
        Assert.Equal(StatusCode.InvalidArgument, await Create(folder, Bad(id => GrantFor(owner, recipient, id, folder, created: GrantTime.AddDays(-1), expires: GrantTime.AddSeconds(-1)))));
        Assert.Equal(StatusCode.InvalidArgument, await Create(folder, Bad(id => GrantFor(owner, owner, id, folder))));                         // to themself
        Assert.Equal(StatusCode.FailedPrecondition, await Create(folder, Bad(id => GrantFor(owner, recipient, id, folder, keysOf: other))));   // keys that aren't the recipient's
        Assert.Equal(StatusCode.NotFound, await Create(folder, Bad(id => GrantFor(owner, recipient, id, folder, recipientId: Guid.CreateVersion7(), keysOf: recipient))));
        Assert.Equal(StatusCode.FailedPrecondition, await Create(ownerRoot, Bad(id => GrantFor(owner, recipient, id, ownerRoot))));            // the root
        Assert.Equal(StatusCode.NotFound, await Create(folder, Bad(id => GrantFor(other, recipient, id, folder)), otherAuth));                 // someone else's node
        Assert.Equal(StatusCode.NotFound, await Create(Guid.CreateVersion7(), Bad(id => GrantFor(owner, recipient, id, folder))));
        Assert.Equal(StatusCode.InvalidArgument, await Create(folder, new NewShare { ShareId = IdOf(Guid.CreateVersion7()) }));
        Assert.Equal(StatusCode.InvalidArgument, await Create(folder, new NewShare { ShareId = IdOf(Guid.CreateVersion7()), Grant = new SealedGrant() }));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Sharing.CreateSharesAsync(Shares(folder), ownerAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.PermissionDenied, await Create(folder, Bad(id => GrantFor(owner, recipient, id, folder)), via: Guid.CreateVersion7()));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Sharing.ListSharesAsync(new ListSharesRequest { Direction = ShareDirection.Owned }, cancellationToken: Ct).ResponseAsync));
        await Exec("UPDATE nodes SET key_generation = 1 WHERE account_id = @a AND node_id = @n", ("a", owner.AccountId), ("n", folder));
        Assert.Equal(StatusCode.FailedPrecondition, await Create(folder, Bad(id => GrantFor(owner, recipient, id, folder))));                  // re-keyed since
        await Exec("UPDATE nodes SET key_generation = 0 WHERE account_id = @a AND node_id = @n", ("a", owner.AccountId), ("n", folder));
        Assert.Equal(0L, await Count("SELECT count(*) FROM shares"));

        // A good grant is stored as sent, and the recipient is told by email (which says who, not what).
        var shareId = Guid.CreateVersion7();
        var grant = GrantFor(owner, recipient, shareId, folder, GrantRole.Viewer);
        var created = await ShareAsync(ownerAuth, folder, WithGrant(shareId, grant));
        Assert.Equal((ShareStatus.Pending, WireRole.Viewer, false, grant), (created.Status, created.Role, created.CanReshare, created.Grant));
        Assert.Equal((owner.AccountId, recipient.AccountId, "receiver@example.com", "sharer@example.com"), (FromId(created.GranterAccountId), FromId(created.RecipientAccountId), created.RecipientEmail, created.OwnerEmail));
        Assert.Equal(1L, await Count("SELECT count(*) FROM email_outbox WHERE kind = 7 AND to_address = 'receiver@example.com' AND subject LIKE 'sharer@example.com shared a folder%'"));
        Assert.Equal(StatusCode.AlreadyExists, await Create(folder, Bad(id => GrantFor(owner, recipient, id, folder))));                       // one live share per address
        Assert.Equal(StatusCode.AlreadyExists, await Create(file, WithGrant(shareId, GrantFor(owner, recipient, shareId, file, folder: false))));

        // The recipient can open the key; outsiders see nothing.
        var received = await OneAsync(recipientAuth, ShareDirection.Received, shareId);
        using (ShareSeal.Accept(recipient.Keys.Keys, new SealedShare(received.Grant.Grant.ToByteArray(), received.Grant.Signature.ToByteArray(), received.Grant.SealedNodeKey.ToByteArray()), owner.Keys.Material.IdentitySigningPublicKey, GrantTime).NodeKey)
        {
        }

        Assert.Empty(await ListAsync(otherAuth, ShareDirection.Received));
        Assert.Empty(await ListAsync(otherAuth, ShareDirection.Owned));
        Assert.Empty(await ListAsync(recipientAuth, ShareDirection.Owned));
        Assert.Equal(StatusCode.NotFound, await Status(() => Sharing.RevokeShareAsync(new RevokeShareRequest { ShareId = IdOf(shareId) }, otherAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Sharing.DeclineShareAsync(new DeclineShareRequest { ShareId = IdOf(shareId) }, otherAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Sharing.DeclineShareAsync(new DeclineShareRequest { ShareId = IdOf(shareId) }, ownerAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Sharing.UpdateShareAsync(new UpdateShareRequest { ShareId = IdOf(shareId), Grant = grant }, recipientAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Sharing.ListSharesAsync(new ListSharesRequest(), ownerAuth, cancellationToken: Ct).ResponseAsync));

        // Only the recipient accepts, into their own tree; a retry gets the same answer, a second placement doesn't happen.
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => AcceptAsync(otherAuth, shareId, otherRoot)));
        var accept = new AcceptShareRequest { ShareId = IdOf(shareId), MountNodeId = IdOf(Guid.CreateVersion7()), ParentId = IdOf(recipientRoot), EncName = B(Name()), NameIndex = B(Index()) };
        var first = await Sharing.AcceptShareAsync(accept, recipientAuth, cancellationToken: Ct);
        Assert.Equal(first.Seq, (await Sharing.AcceptShareAsync(accept, recipientAuth, cancellationToken: Ct)).Seq);
        Assert.Equal(StatusCode.AlreadyExists, await Status(() => AcceptAsync(recipientAuth, shareId, recipientRoot)));
        var mount = FromId(accept.MountNodeId);
        received = await OneAsync(recipientAuth, ShareDirection.Received, shareId);
        Assert.Equal((ShareStatus.Active, mount), (received.Status, FromId(received.MountNodeId)));
        Assert.True((await OneAsync(ownerAuth, ShareDirection.Owned, shareId)).MountNodeId.IsEmpty); // the owner doesn't learn the recipient's tree

        var snapshot = await Namespace.GetSnapshotAsync(new GetSnapshotRequest(), recipientAuth, cancellationToken: Ct);
        var node = snapshot.Nodes.Single(n => FromId(n.NodeId) == mount);
        Assert.Equal((NodeKind.Mount, shareId, recipientRoot, true), (node.Kind, FromId(node.MountShareId), FromId(node.ParentId), node.WrappedKey.IsEmpty));

        // A mount in trash can be placed again (and the old one then can't come back); a mount has no wrapped key to move with.
        Task<CommitResponse> Commit(params Operation[] ops) => Namespace.CommitAsync(Request(ops), recipientAuth, cancellationToken: Ct).ResponseAsync;
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Commit(new Operation { Move = new MoveNode { NodeId = IdOf(mount), BaseSeq = node.Seq, NewParentId = IdOf(recipientRoot), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()) } })));
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, (await Commit(new Operation { Move = new MoveNode { NodeId = IdOf(mount), BaseSeq = node.Seq, NewParentId = IdOf(recipientRoot), EncName = B(Name()), NameIndex = B(Index()) } })).OutcomeCase);
        var moved = (await Namespace.GetSnapshotAsync(new GetSnapshotRequest(), recipientAuth, cancellationToken: Ct)).Nodes.Single(n => FromId(n.NodeId) == mount);
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, (await Commit(new Operation { Delete = new DeleteNode { NodeId = IdOf(mount), BaseSeq = moved.Seq } })).OutcomeCase);
        var again = Guid.CreateVersion7();
        var mountAgain = new Operation { CreateMount = new CreateMount { NodeId = IdOf(again), ParentId = IdOf(recipientRoot), EncName = B(Name()), NameIndex = B(Index()), ShareId = IdOf(shareId) } };
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, (await Commit(mountAgain)).OutcomeCase);
        Assert.Equal(again, FromId((await OneAsync(recipientAuth, ShareDirection.Received, shareId)).MountNodeId));
        var trashedSeq = await ScalarOf<long>("SELECT seq FROM nodes WHERE account_id = @a AND node_id = @n", ("a", recipient.AccountId), ("n", mount));
        var undelete = await Commit(new Operation { Undelete = new Undelete { NodeId = IdOf(mount), BaseSeq = (ulong)trashedSeq } });
        Assert.Equal((ConflictReason.AlreadyExists, again), (undelete.Conflicted.Conflicts[0].Reason, FromId(undelete.Conflicted.Conflicts[0].Current.NodeId)));
        mountAgain.CreateMount.NodeId = IdOf(Guid.CreateVersion7());
        Assert.Equal(ConflictReason.AlreadyExists, (await Commit(mountAgain)).Conflicted.Conflicts[0].Reason);
    }

    [Fact]
    public async Task Reshares_stay_within_their_share_and_end_with_it()
    {
        var (owner, ownerAuth, ownerRoot) = await NamespaceUserAsync("tree-owner@example.com");
        var (editor, editorAuth, editorRoot) = await NamespaceUserAsync("editor@example.com");
        var (second, secondAuth, secondRoot) = await NamespaceUserAsync("second@example.com");
        var (third, thirdAuth, _) = await NamespaceUserAsync("third@example.com");
        var (fourth, fourthAuth, _) = await NamespaceUserAsync("fourth@example.com");
        var top = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, ownerRoot);
        var inner = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, top);
        var elsewhere = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, ownerRoot);

        var parent = Guid.CreateVersion7();
        await ShareAsync(ownerAuth, top, WithGrant(parent, GrantFor(owner, editor, parent, top, GrantRole.Editor, reshare: true)));

        // Not before it's accepted.
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => ShareAsync(editorAuth, inner, Fresh(editor, second, inner), parent)));
        var (editorMount, _) = await AcceptAsync(editorAuth, parent, editorRoot);

        // A re-share of anything inside the share, signed by the re-sharer; then of the share's top.
        var deep = Guid.CreateVersion7();
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => ShareAsync(editorAuth, inner, WithGrant(deep, GrantFor(owner, second, deep, inner)), parent)));
        var deepShare = await ShareAsync(editorAuth, inner, WithGrant(deep, GrantFor(editor, second, deep, inner, GrantRole.Editor)), parent);
        Assert.Equal((owner.AccountId, editor.AccountId), (FromId(deepShare.OwnerAccountId), FromId(deepShare.GranterAccountId)));
        var (deepMount, _) = await AcceptAsync(secondAuth, deep, secondRoot);
        var wide = Guid.CreateVersion7();
        await ShareAsync(editorAuth, top, WithGrant(wide, GrantFor(editor, third, wide, top, GrantRole.Viewer)), parent);
        var toOwner = Guid.CreateVersion7();
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => ShareAsync(editorAuth, inner, WithGrant(toOwner, GrantFor(editor, owner, toOwner, inner)), parent))); // back to the owner
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => ShareAsync(editorAuth, elsewhere, Fresh(editor, fourth, elsewhere), parent)));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => ShareAsync(editorAuth, top, new NewShare { ShareId = IdOf(Guid.CreateVersion7()), Invite = new Invite { Email = "nobody-yet@example.com", Role = WireRole.Viewer } }, parent)));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => ShareAsync(secondAuth, inner, Fresh(second, fourth, inner), deep))); // no re-share right

        // The owner sees every share of their nodes; a re-sharer sees the ones they granted.
        Assert.Equal(3, (await ListAsync(ownerAuth, ShareDirection.Owned)).Count);
        Assert.Equal([wide, deep], (await ListAsync(editorAuth, ShareDirection.Owned)).Select(s => FromId(s.ShareId)));
        var page = await Sharing.ListSharesAsync(new ListSharesRequest { Direction = ShareDirection.Owned, PageSize = 2 }, ownerAuth, cancellationToken: Ct);
        Assert.Equal([wide, deep], page.Shares.Select(s => FromId(s.ShareId)));
        var rest = await Sharing.ListSharesAsync(new ListSharesRequest { Direction = ShareDirection.Owned, PageSize = 2, PageToken = page.NextPageToken }, ownerAuth, cancellationToken: Ct);
        Assert.Equal([parent], rest.Shares.Select(s => FromId(s.ShareId)));
        Assert.Empty(rest.NextPageToken);
        Assert.Equal([wide], (await Sharing.ListSharesAsync(new ListSharesRequest { Direction = ShareDirection.Owned, NodeId = IdOf(top) }, editorAuth, cancellationToken: Ct)).Shares.Select(s => FromId(s.ShareId)));
        Assert.Equal([parent], (await ListAsync(editorAuth, ShareDirection.Received)).Select(s => FromId(s.ShareId)));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Sharing.ListSharesAsync(new ListSharesRequest { Direction = ShareDirection.Owned, PageToken = "nope" }, ownerAuth, cancellationToken: Ct).ResponseAsync));

        // Narrowing the share ends the re-shares that now give more than it: first by role, then by expiry.
        Task<UpdateShareResponse> Update(Guid id, SealedGrant g, Metadata? auth = null) => Sharing.UpdateShareAsync(new UpdateShareRequest { ShareId = IdOf(id), Grant = g }, auth ?? ownerAuth, cancellationToken: Ct).ResponseAsync;
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Update(deep, GrantFor(editor, second, deep, inner), ownerAuth))); // only the granter re-signs
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Update(parent, GrantFor(owner, third, parent, top))));          // or changes the recipient
        var narrowed = await Update(parent, GrantFor(owner, editor, parent, top, GrantRole.Viewer, reshare: true));
        Assert.Equal((WireRole.Viewer, ShareStatus.Active), (narrowed.Share.Role, narrowed.Share.Status));
        Assert.Equal(ShareStatus.Revoked, (await OneAsync(ownerAuth, ShareDirection.Owned, deep)).Status);
        Assert.True(await TrashedAsync(second.AccountId, deepMount));
        Assert.Equal(ShareStatus.Pending, (await OneAsync(ownerAuth, ShareDirection.Owned, wide)).Status);
        var until = GrantTime.AddDays(1);
        await Update(parent, GrantFor(owner, editor, parent, top, GrantRole.Viewer, reshare: true, expires: until));
        Assert.Equal(ShareStatus.Revoked, (await OneAsync(ownerAuth, ShareDirection.Owned, wide)).Status);

        // New re-shares fit inside it too.
        Task<StatusCode> Reshare(GrantRole role, DateTimeOffset? expires)
        {
            var id = Guid.CreateVersion7();
            return Status(() => ShareAsync(editorAuth, top, WithGrant(id, GrantFor(editor, fourth, id, top, role, expires: expires)), parent));
        }

        Assert.Equal(StatusCode.PermissionDenied, await Reshare(GrantRole.Viewer, null));
        Assert.Equal(StatusCode.PermissionDenied, await Reshare(GrantRole.Viewer, until.AddSeconds(1)));
        Assert.Equal(StatusCode.PermissionDenied, await Reshare(GrantRole.Editor, until));
        var last = Guid.CreateVersion7();
        await ShareAsync(editorAuth, top, WithGrant(last, GrantFor(editor, fourth, last, top, GrantRole.Viewer, expires: until)), parent);
        await Update(parent, GrantFor(owner, editor, parent, top, GrantRole.Viewer, reshare: false, expires: until));
        Assert.Equal(ShareStatus.Revoked, (await OneAsync(fourthAuth, ShareDirection.Received, last)).Status); // the re-share right went
        var lastAgain = Guid.CreateVersion7();
        await Update(parent, GrantFor(owner, editor, parent, top, GrantRole.Viewer, reshare: true, expires: until));
        await ShareAsync(editorAuth, top, WithGrant(lastAgain, GrantFor(editor, fourth, lastAgain, top, GrantRole.Viewer, expires: until)), parent);

        // Revoking ends the share and everything re-shared through it, and the mounts go to trash.
        await Sharing.RevokeShareAsync(new RevokeShareRequest { ShareId = IdOf(parent) }, ownerAuth, cancellationToken: Ct);
        Assert.Equal(ShareStatus.Revoked, (await OneAsync(editorAuth, ShareDirection.Received, parent)).Status);
        Assert.Equal(ShareStatus.Revoked, (await OneAsync(fourthAuth, ShareDirection.Received, lastAgain)).Status);
        Assert.True(await TrashedAsync(editor.AccountId, editorMount));
        Assert.True((await OneAsync(editorAuth, ShareDirection.Received, parent)).MountNodeId.IsEmpty);
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => AcceptAsync(editorAuth, parent, editorRoot)));
        Assert.Equal(StatusCode.NotFound, await Status(() => Sharing.RevokeShareAsync(new RevokeShareRequest { ShareId = IdOf(parent) }, ownerAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Update(parent, GrantFor(owner, editor, parent, top))));

        // Declining: the recipient's own choice, recorded as such; the re-shares beneath it end as revoked.
        var offered = Guid.CreateVersion7();
        await ShareAsync(ownerAuth, elsewhere, WithGrant(offered, GrantFor(owner, third, offered, elsewhere, reshare: true)));
        await AcceptAsync(thirdAuth, offered, (await TestNamespace.RootAsync(_db.DataSource, third.AccountId)));
        var onward = Guid.CreateVersion7();
        await ShareAsync(thirdAuth, elsewhere, WithGrant(onward, GrantFor(third, fourth, onward, elsewhere)), offered);
        await Sharing.DeclineShareAsync(new DeclineShareRequest { ShareId = IdOf(offered) }, thirdAuth, cancellationToken: Ct);
        Assert.Equal(ShareStatus.Declined, (await OneAsync(ownerAuth, ShareDirection.Owned, offered)).Status);
        Assert.Equal(ShareStatus.Revoked, (await OneAsync(ownerAuth, ShareDirection.Owned, onward)).Status);
        Assert.Equal(StatusCode.NotFound, await Status(() => Sharing.DeclineShareAsync(new DeclineShareRequest { ShareId = IdOf(offered) }, thirdAuth, cancellationToken: Ct).ResponseAsync));
        _ = (second, secondAuth);
    }

    [Fact]
    public async Task Invites_go_to_new_addresses_and_their_sender_completes_them_after_sign_up()
    {
        var (owner, ownerAuth, ownerRoot) = await NamespaceUserAsync("inviter@example.com");
        var (_, _, _) = await NamespaceUserAsync("existing@example.com");
        var file = (await TestNamespace.AddFileAsync(_db.DataSource, owner.AccountId, ownerRoot)).Node;
        NewShare Invite(Guid id, string email, WireRole role = WireRole.Viewer, long expires = 0) =>
            new() { ShareId = IdOf(id), Invite = new Invite { Email = email, Role = role, ExpiresUnixSeconds = expires } };

        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => ShareAsync(ownerAuth, file, Invite(Guid.CreateVersion7(), "Existing@Example.com"))));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => ShareAsync(ownerAuth, file, Invite(Guid.CreateVersion7(), "not an address"))));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => ShareAsync(ownerAuth, file, Invite(Guid.CreateVersion7(), "later@example.com", WireRole.Unspecified))));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => ShareAsync(ownerAuth, file, Invite(Guid.CreateVersion7(), "later@example.com", expires: Now))));

        var id = Guid.CreateVersion7();
        var invited = await ShareAsync(ownerAuth, file, Invite(id, " Later@Example.com "));
        Assert.Equal((ShareStatus.Invited, "later@example.com", true, null), (invited.Status, invited.RecipientEmail, invited.RecipientAccountId.IsEmpty, invited.Grant));
        Assert.Equal(1L, await Count("SELECT count(*) FROM email_outbox WHERE kind = 6 AND to_address = 'later@example.com' AND subject LIKE 'inviter@example.com shared a file%'"));

        // The invite's terms can change before it's completed (not its address, and not with a grant).
        var expires = Now + 86400;
        var changed = await Sharing.UpdateShareAsync(new UpdateShareRequest { ShareId = IdOf(id), Invite = new Invite { Email = "later@example.com", Role = WireRole.Editor, CanReshare = true, ExpiresUnixSeconds = expires } }, ownerAuth, cancellationToken: Ct);
        Assert.Equal((WireRole.Editor, true, expires), (changed.Share.Role, changed.Share.CanReshare, changed.Share.ExpiresUnixSeconds));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Sharing.UpdateShareAsync(new UpdateShareRequest { ShareId = IdOf(id), Invite = new Invite { Email = "else@example.com", Role = WireRole.Viewer } }, ownerAuth, cancellationToken: Ct).ResponseAsync));

        // Until they've signed up and confirmed the address, there's no one to seal it to.
        Task<CompletePendingShareResponse> Complete(SealedGrant g) => Sharing.CompletePendingShareAsync(new CompletePendingShareRequest { ShareId = IdOf(id), Grant = g }, ownerAuth, cancellationToken: Ct).ResponseAsync;
        var invitee = await RegisterAsync("later@example.com");
        var terms = DateTimeOffset.FromUnixTimeSeconds(expires);
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Complete(GrantFor(owner, invitee, id, file, GrantRole.Editor, true, terms, folder: false))));
        Assert.True((await OneAsync(ownerAuth, ShareDirection.Owned, id)).RecipientAccountId.IsEmpty);
        await VerifyEmailAsync(invitee.AccountId);
        Assert.Equal(invitee.AccountId, FromId((await OneAsync(ownerAuth, ShareDirection.Owned, id)).RecipientAccountId));

        // The grant must give exactly what the invite promised.
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Complete(GrantFor(owner, invitee, id, file, GrantRole.Viewer, true, terms, folder: false))));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Complete(GrantFor(owner, invitee, id, file, GrantRole.Editor, false, terms, folder: false))));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Complete(GrantFor(owner, invitee, id, file, GrantRole.Editor, true, null, folder: false))));
        var completed = await Complete(GrantFor(owner, invitee, id, file, GrantRole.Editor, true, terms, folder: false));
        Assert.Equal((ShareStatus.Pending, invitee.AccountId), (completed.Share.Status, FromId(completed.Share.RecipientAccountId)));
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Complete(GrantFor(owner, invitee, id, file, GrantRole.Editor, true, terms, folder: false))));
        Assert.Equal(1L, await Count("SELECT count(*) FROM email_outbox WHERE kind = 7 AND to_address = 'later@example.com'"));

        // Past its expiry a share reads as expired and can't be accepted.
        var inviteeAuth = Bearer((await LoginAsync(invitee, NewDevice())).Session.AccessToken);
        await Exec("UPDATE shares SET expires_at = @e WHERE share_id = @s", ("e", _time.GetUtcNow().AddSeconds(-1)), ("s", id));
        Assert.Equal(ShareStatus.Expired, (await OneAsync(inviteeAuth, ShareDirection.Received, id)).Status);
        var inviteeRoot = await TestNamespace.RootAsync(_db.DataSource, invitee.AccountId);
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => AcceptAsync(inviteeAuth, id, inviteeRoot)));
    }
}

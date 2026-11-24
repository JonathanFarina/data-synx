using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Transfer.V1;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;
using static DataSynx.Testing.CommitBuilder;

namespace DataSynx.Api.Tests;

/// <summary>Calls through a share (F-6.3): exactly the shared subtree, on every RPC, and a change feed that follows it.</summary>
public sealed partial class SignInTests
{
    private sealed record OwnerNode(Guid Id, Guid? Parent, bool Folder, bool Deleted, long Seq, Guid? Version);

    private async Task<Dictionary<Guid, OwnerNode>> OwnerTreeAsync(Guid account)
    {
        var tree = new Dictionary<Guid, OwnerNode>();
        await using var cmd = _db.DataSource.CreateCommand("SELECT node_id, parent_id, kind, deleted_at IS NOT NULL, seq, current_version_id FROM nodes WHERE account_id = @a");
        cmd.Parameters.AddWithValue("a", account);
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        while (await r.ReadAsync(Ct))
        {
            tree[r.GetGuid(0)] = new OwnerNode(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetInt16(2) == 1, r.GetBoolean(3), r.GetInt64(4), r.IsDBNull(5) ? null : r.GetGuid(5));
        }

        return tree;
    }

    /// <summary>OK, or the status the call failed with.</summary>
    private static async Task<StatusCode> Outcome(Func<Task> call)
    {
        try
        {
            await call();
            return StatusCode.OK;
        }
        catch (RpcException e)
        {
            return e.StatusCode;
        }
    }

    private static bool Under(Dictionary<Guid, OwnerNode> tree, Guid node, Guid ancestor)
    {
        for (Guid? at = node; at is { } id; at = tree[id].Parent)
        {
            if (id == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<Guid> LiveSubtree(Dictionary<Guid, OwnerNode> tree, Guid root) =>
        [.. tree.Values.Where(n => !n.Deleted && Under(tree, n.Id, root)).Select(n => n.Id)];

    // 0: a new random seed each run (DSX_SEED repeats one). The fixed seeds found feed bugs that paging hid: a folder that
    // moved in on one page and moved again on a later one, and a folder that came in with an arrived ancestor and then moved
    // within the share (Session 41).
    [Theory]
    [InlineData(0)]
    [InlineData(606804)]
    [InlineData(1000)]
    public async Task A_share_reaches_exactly_its_subtree_and_its_feed_follows_moves_in_and_out(int fixedSeed)
    {
        var seed = fixedSeed != 0 ? fixedSeed : int.TryParse(Environment.GetEnvironmentVariable("DSX_SEED"), out var s) ? s : Environment.TickCount;
        TestContext.Current.TestOutputHelper?.WriteLine($"seed {seed}");
        var rng = new Random(seed);
        var (owner, ownerAuth, ownerRoot) = await NamespaceUserAsync("scope-owner@example.com");
        var (recipient, recipientAuth, recipientRoot) = await NamespaceUserAsync("scope-recipient@example.com");
        var (_, outsiderAuth, _) = await NamespaceUserAsync("scope-outsider@example.com");

        // A random tree; the share is a folder with something below it.
        List<Guid> folders = [ownerRoot];
        for (var i = 0; i < 40; i++)
        {
            var parent = folders[rng.Next(folders.Count)];
            if (rng.Next(3) == 0)
            {
                await TestNamespace.AddFileAsync(_db.DataSource, owner.AccountId, parent);
            }
            else
            {
                folders.Add(await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, parent));
            }
        }

        var tree = await OwnerTreeAsync(owner.AccountId);
        var shared = folders.Skip(1).OrderByDescending(f => LiveSubtree(tree, f).Count).ThenBy(_ => rng.Next()).Skip(rng.Next(3)).First();
        var shareId = Guid.CreateVersion7();
        await ShareAsync(ownerAuth, shared, WithGrant(shareId, GrantFor(owner, recipient, shareId, shared, Core.Formats.ShareRole.Viewer)));
        var scope = new NamespaceScope { ShareId = IdOf(shareId) };

        // Pending isn't enough: the share must be accepted.
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Namespace.GetSnapshotAsync(new GetSnapshotRequest { Scope = scope }, recipientAuth, cancellationToken: Ct).ResponseAsync));
        await AcceptAsync(recipientAuth, shareId, recipientRoot);

        // The snapshot is the subtree, paged; its top comes without a place of its own.
        async Task<(Dictionary<Guid, Node> Nodes, string Cursor)> SnapshotAsync()
        {
            var nodes = new Dictionary<Guid, Node>();
            var request = new GetSnapshotRequest { Scope = scope, PageSize = 7 };
            while (true)
            {
                var page = await Namespace.GetSnapshotAsync(request, recipientAuth, cancellationToken: Ct);
                foreach (var n in page.Nodes)
                {
                    nodes.Add(FromId(n.NodeId), n);
                }

                if (page.NextPageToken.Length == 0)
                {
                    return (nodes, page.Cursor);
                }

                request.PageToken = page.NextPageToken;
            }
        }

        var (snapshot, cursor) = await SnapshotAsync();
        Assert.Equal(LiveSubtree(tree, shared).Order(), snapshot.Keys.Order());
        Assert.True(snapshot[shared] is { ParentId.IsEmpty: true, EncName.IsEmpty: true, WrappedKey.IsEmpty: true });

        // Every RPC that names a node or version reaches it through the share only if it's in the subtree; outside, it's
        // as if it didn't exist. Other people get nothing through the share, and nobody gets the owner's tree without it.
        foreach (var n in tree.Values.Where(n => n.Parent is not null))
        {
            var inside = Under(tree, n.Id, shared);
            var versions = await Outcome(() => Namespace.GetVersionsAsync(new GetVersionsRequest { Scope = scope, NodeId = IdOf(n.Id) }, recipientAuth, cancellationToken: Ct).ResponseAsync);
            Assert.True(inside ? versions != StatusCode.NotFound : versions == StatusCode.NotFound, $"GetVersions {n.Id} inside={inside}: {versions}");
            if (n.Version is { } v)
            {
                var manifest = await Outcome(() => Namespace.GetManifestAsync(new GetManifestRequest { Scope = scope, VersionId = IdOf(v) }, recipientAuth, cancellationToken: Ct).ResponseAsync);
                Assert.Equal(inside ? StatusCode.OK : StatusCode.NotFound, manifest);
                Assert.Equal(StatusCode.NotFound, await Status(() => Namespace.GetManifestAsync(new GetManifestRequest { VersionId = IdOf(v) }, recipientAuth, cancellationToken: Ct).ResponseAsync));
                var tickets = new GetDownloadTicketsRequest { Scope = scope, VersionId = IdOf(v) };
                tickets.ChunkIds.Add(ByteString.CopyFrom(new byte[32]));
                var download = await Outcome(() => Transfer.GetDownloadTicketsAsync(tickets, recipientAuth, cancellationToken: Ct).ResponseAsync);
                Assert.True(inside || download == StatusCode.NotFound, $"GetDownloadTickets outside: {download}");
            }
        }

        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Namespace.GetSnapshotAsync(new GetSnapshotRequest { Scope = scope }, outsiderAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Namespace.ListChangesAsync(new ListChangesRequest { Scope = scope, Cursor = cursor }, ownerAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Namespace.ListTrashAsync(new ListTrashRequest { Scope = scope }, recipientAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Namespace.CommitAsync(new CommitRequest { Scope = scope, IdempotencyKey = B(new byte[16]) }, recipientAuth, cancellationToken: Ct).ResponseAsync)); // a viewer

        // The feed: a device that applies it to its snapshot ends up with exactly the subtree, whatever moves in, out or
        // around, gets created or goes to trash meanwhile.
        var model = snapshot.ToDictionary(kv => kv.Key, kv => kv.Value.ParentId.IsEmpty ? (Guid?)null : FromId(kv.Value.ParentId));
        for (var round = 0; round < 4; round++)
        {
            for (var op = 0; op < 6; op++)
            {
                tree = await OwnerTreeAsync(owner.AccountId);
                var live = tree.Values.Where(n => !n.Deleted && n.Parent is not null).ToList();
                var liveFolders = tree.Values.Where(n => !n.Deleted && n.Folder).Select(n => n.Id).ToList();
                switch (rng.Next(5))
                {
                    case 0:
                        folders.Add(await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, liveFolders[rng.Next(liveFolders.Count)]));
                        break;
                    case 1 when live.Any(n => n.Id != shared):
                        var candidates = live.Where(n => n.Id != shared).ToList();
                        var gone = candidates[rng.Next(candidates.Count)];
                        await CommittedAsync(ownerAuth, new Operation { Delete = new DeleteNode { NodeId = IdOf(gone.Id), BaseSeq = (ulong)gone.Seq } });
                        break;
                    case >= 2 when live.Count > 0: // a delete of the share's ancestor can leave nothing live but the root
                        var node = live[rng.Next(live.Count)];
                        var targets = liveFolders.Where(f => !Under(tree, f, node.Id) && f != node.Parent).ToList();
                        if (targets.Count > 0)
                        {
                            var target = targets[rng.Next(targets.Count)];
                            await CommittedAsync(ownerAuth, new Operation { Move = new MoveNode { NodeId = IdOf(node.Id), BaseSeq = (ulong)node.Seq, NewParentId = IdOf(target), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()) } });
                        }

                        break;
                }
            }

            var request = new ListChangesRequest { Scope = scope, Cursor = cursor, Limit = 3 };
            while (true)
            {
                var batch = await Namespace.ListChangesAsync(request, recipientAuth, cancellationToken: Ct);
                Assert.False(batch.ResetRequired);
                foreach (var n in batch.Changes)
                {
                    var id = FromId(n.NodeId);
                    if (n.DeletedUnixSeconds != 0)
                    {
                        RemoveWithChildren(model, id);
                    }
                    else
                    {
                        model[id] = n.ParentId.IsEmpty ? null : FromId(n.ParentId);
                    }
                }

                request.Cursor = cursor = batch.Cursor;
                if (!batch.HasMore)
                {
                    break;
                }
            }

            tree = await OwnerTreeAsync(owner.AccountId);
            var expected = LiveSubtree(tree, shared);
            Assert.True(expected.SetEquals(model.Keys), $"round {round}, seed {seed}: missing {string.Join(",", expected.Except(model.Keys))}; extra {string.Join(",", model.Keys.Except(expected))}");
            Assert.All(expected.Where(id => id != shared), id => Assert.Equal(tree[id].Parent, model[id]));
            Assert.Equal(expected.Order(), (await SnapshotAsync()).Nodes.Keys.Order());
        }

        // Ended: nothing more through it.
        await Sharing.RevokeShareAsync(new Protocol.Sharing.V1.RevokeShareRequest { ShareId = IdOf(shareId) }, ownerAuth, cancellationToken: Ct);
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Namespace.ListChangesAsync(new ListChangesRequest { Scope = scope, Cursor = cursor }, recipientAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Namespace.GetSnapshotAsync(new GetSnapshotRequest { Scope = scope }, recipientAuth, cancellationToken: Ct).ResponseAsync));
    }

    [Fact]
    public async Task A_share_leaves_out_the_owners_own_mounts_and_reports_trash_taken_above_it()
    {
        var (owner, ownerAuth, ownerRoot) = await NamespaceUserAsync("above-owner@example.com");
        var (recipient, recipientAuth, recipientRoot) = await NamespaceUserAsync("above-recipient@example.com");
        var (third, thirdAuth, thirdRoot) = await NamespaceUserAsync("above-third@example.com");
        var outer = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, ownerRoot);
        var folder = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, outer);

        // The owner keeps someone else's share inside the folder they share: it isn't theirs to pass on.
        var theirs = await TestNamespace.AddFolderAsync(_db.DataSource, third.AccountId, thirdRoot);
        var received = Guid.CreateVersion7();
        await ShareAsync(thirdAuth, theirs, WithGrant(received, GrantFor(third, owner, received, theirs)));
        var (mount, _) = await AcceptAsync(ownerAuth, received, folder);

        var shareId = Guid.CreateVersion7();
        await ShareAsync(ownerAuth, folder, WithGrant(shareId, GrantFor(owner, recipient, shareId, folder)));
        await AcceptAsync(recipientAuth, shareId, recipientRoot);
        var scope = new NamespaceScope { ShareId = IdOf(shareId) };
        var snapshot = await Namespace.GetSnapshotAsync(new GetSnapshotRequest { Scope = scope }, recipientAuth, cancellationToken: Ct);
        Assert.Equal([folder], snapshot.Nodes.Select(n => FromId(n.NodeId)));
        Assert.Equal(StatusCode.NotFound, await Outcome(() => Namespace.GetVersionsAsync(new GetVersionsRequest { Scope = scope, NodeId = IdOf(mount) }, recipientAuth, cancellationToken: Ct).ResponseAsync));

        // Trash above the shared folder: the folder itself didn't change position, but the feed reports it gone.
        var seq = await ScalarOf<long>("SELECT seq FROM nodes WHERE account_id = @a AND node_id = @n", ("a", owner.AccountId), ("n", outer));
        await CommittedAsync(ownerAuth, new Operation { Delete = new DeleteNode { NodeId = IdOf(outer), BaseSeq = (ulong)seq } });
        var changes = await Namespace.ListChangesAsync(new ListChangesRequest { Scope = scope, Cursor = snapshot.Cursor }, recipientAuth, cancellationToken: Ct);
        Assert.Equal([(folder, true)], changes.Changes.Select(n => (FromId(n.NodeId), n.DeletedUnixSeconds != 0)));
        Assert.Empty((await Namespace.GetSnapshotAsync(new GetSnapshotRequest { Scope = scope }, recipientAuth, cancellationToken: Ct)).Nodes);
    }

    private static void RemoveWithChildren(Dictionary<Guid, Guid?> model, Guid id)
    {
        if (!model.Remove(id))
        {
            return;
        }

        foreach (var child in model.Where(kv => kv.Value == id).Select(kv => kv.Key).ToList())
        {
            RemoveWithChildren(model, child);
        }
    }

    [Fact]
    public async Task Downloads_and_watches_go_through_a_share()
    {
        var (owner, ownerAuth, ownerRoot, builder) = await UploaderAsync("dl-owner@example.com", await AddFileSystemStoreAsync("fs-shared"));
        var (recipient, recipientAuth, recipientRoot) = await NamespaceUserAsync("dl-recipient@example.com");
        var folder = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, ownerRoot);
        TestChunk[] insideChunks = [NewChunk(500)], outsideChunks = [NewChunk(600)];
        var inside = await UploadFileAsync(ownerAuth, builder, folder, insideChunks);
        var outside = await UploadFileAsync(ownerAuth, builder, ownerRoot, outsideChunks);
        var shareId = Guid.CreateVersion7();
        await ShareAsync(ownerAuth, folder, WithGrant(shareId, GrantFor(owner, recipient, shareId, folder)));
        await AcceptAsync(recipientAuth, shareId, recipientRoot);
        var scope = new NamespaceScope { ShareId = IdOf(shareId) };

        GetDownloadTicketsRequest Tickets(Guid version, TestChunk chunk, NamespaceScope? s)
        {
            var r = new GetDownloadTicketsRequest { VersionId = IdOf(version), Scope = s };
            r.ChunkIds.Add(ByteString.CopyFrom(chunk.Id));
            return r;
        }

        Assert.NotEmpty((await Transfer.GetDownloadTicketsAsync(Tickets(inside.Version, insideChunks[0], scope), recipientAuth, cancellationToken: Ct)).Ranges);
        Assert.Equal(StatusCode.NotFound, await Status(() => Transfer.GetDownloadTicketsAsync(Tickets(outside.Version, outsideChunks[0], scope), recipientAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Transfer.GetDownloadTicketsAsync(Tickets(inside.Version, insideChunks[0], null), recipientAuth, cancellationToken: Ct).ResponseAsync));

        // A watch over the share signals the owner's changes under that scope, and reports when the share ends.
        var head = (await Namespace.GetSnapshotAsync(new GetSnapshotRequest { Scope = scope }, recipientAuth, cancellationToken: Ct)).Cursor;
        var watch = new WatchChangesRequest();
        watch.Scopes.Add(new WatchedScope { Scope = scope, Cursor = head });
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var call = Namespace.WatchChanges(watch, recipientAuth, cancellationToken: limit.Token);
        await Task.Delay(300, Ct);
        await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, folder);
        Assert.True(await call.ResponseStream.MoveNext(limit.Token));
        Assert.Equal((scope, false), (call.ResponseStream.Current.Scope, call.ResponseStream.Current.AccessLost));
        await Sharing.RevokeShareAsync(new Protocol.Sharing.V1.RevokeShareRequest { ShareId = IdOf(shareId) }, ownerAuth, cancellationToken: Ct);
        Assert.True(await call.ResponseStream.MoveNext(limit.Token));
        Assert.Equal((scope, true), (call.ResponseStream.Current.Scope, call.ResponseStream.Current.AccessLost));
    }
}

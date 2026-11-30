using DataSynx.Protocol.Namespace.V1;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;

namespace DataSynx.Api.Tests;

/// <summary>NamespaceService reads (F-4.2): snapshots and the change feed, over gRPC.</summary>
public sealed partial class SignInTests
{
    private NamespaceService.NamespaceServiceClient Namespace => new(_channel);

    private static Guid FromId(ByteString b) => new(b.ToByteArray(), bigEndian: true);

    private async Task<(TestAccount Account, Metadata Auth, Guid Root)> NamespaceUserAsync(string email)
    {
        var a = await RegisterAsync(email);
        var session = (await LoginAsync(a, NewDevice())).Session;
        return (a, Bearer(session.AccessToken), await TestNamespace.RootAsync(_db.DataSource, a.AccountId));
    }

    [Fact]
    public async Task A_new_account_snapshot_is_its_root_with_the_key_from_registration()
    {
        var (a, auth, root) = await NamespaceUserAsync("tree@example.com");
        var snap = await Namespace.GetSnapshotAsync(new GetSnapshotRequest(), auth, cancellationToken: Ct);
        var node = Assert.Single(snap.Nodes);
        Assert.Equal((root, NodeKind.Folder, 0UL, 0, 0), (FromId(node.NodeId), node.Kind, node.Seq, node.ParentId.Length, node.EncName.Length));
        Assert.Equal(a.Keys.Material.WrappedRootFolderKey, node.WrappedKey.ToByteArray());
        Assert.Equal(0, PositionOf(snap.Cursor));
        Assert.Empty(snap.NextPageToken);

        var changes = await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = snap.Cursor }, auth, cancellationToken: Ct);
        Assert.Equal((0, 0L, false, false), (changes.Changes.Count, PositionOf(changes.Cursor), changes.HasMore, changes.ResetRequired));
    }

    [Fact]
    public async Task Snapshot_then_changes_converge_on_the_server_tree_and_stay_within_the_account()
    {
        var (a, auth, root) = await NamespaceUserAsync("pager@example.com");
        var db = _db.DataSource;
        var folder = await TestNamespace.AddFolderAsync(db, a.AccountId, root);
        var (file, version) = await TestNamespace.AddFileAsync(db, a.AccountId, folder, sizeBytes: 4321, manifestBytes: 100);
        var big = (await TestNamespace.AddFileAsync(db, a.AccountId, root, manifestBytes: 70_000)).Node;
        for (var i = 0; i < 7; i++)
        {
            await TestNamespace.AddFolderAsync(db, a.AccountId, folder);
        }

        // Someone else's tree is never visible.
        var (b, _, otherRoot) = await NamespaceUserAsync("neighbour@example.com");
        await TestNamespace.AddFolderAsync(db, b.AccountId, otherRoot);

        // Page through, with changes landing part-way.
        var nodes = new Dictionary<Guid, Node>();
        var first = await Namespace.GetSnapshotAsync(new GetSnapshotRequest { PageSize = 4 }, auth, cancellationToken: Ct);
        foreach (var n in first.Nodes)
        {
            nodes[FromId(n.NodeId)] = n;
        }

        var late = await TestNamespace.AddFolderAsync(db, a.AccountId, root);
        await TestNamespace.RenameAsync(db, a.AccountId, folder);
        var token = first.NextPageToken;
        var cursor = string.Empty;
        while (token.Length > 0)
        {
            var page = await Namespace.GetSnapshotAsync(new GetSnapshotRequest { PageSize = 4, PageToken = token }, auth, cancellationToken: Ct);
            Assert.True(page.Nodes.Count <= 4);
            foreach (var n in page.Nodes)
            {
                nodes[FromId(n.NodeId)] = n;
            }

            token = page.NextPageToken;
            cursor = page.Cursor;
        }

        Assert.Equal(10, PositionOf(cursor)); // the position when the snapshot began
        var changes = await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = cursor, Limit = 1 }, auth, cancellationToken: Ct);
        Assert.True(changes.HasMore);
        var all = new List<Node>(changes.Changes);
        while (changes.HasMore)
        {
            changes = await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = changes.Cursor, Limit = 1 }, auth, cancellationToken: Ct);
            all.AddRange(changes.Changes);
        }

        foreach (var n in all)
        {
            nodes[FromId(n.NodeId)] = n;
        }

        Assert.Equal([late, folder], all.Select(n => FromId(n.NodeId)));
        Assert.Equal(12, PositionOf(changes.Cursor));
        Assert.Equal(12, nodes.Count); // root, folder, two files, seven subfolders, and the late one
        Assert.DoesNotContain(nodes.Values, n => FromId(n.NodeId) == otherRoot);

        // What a client needs for each node is there; small manifests come inline, large ones are fetched separately.
        var f = nodes[file];
        Assert.Equal((folder, NodeKind.File, 61, 32, 61), (FromId(f.ParentId), f.Kind, f.EncName.Length, f.NameIndex.Length, f.WrappedKey.Length));
        Assert.Equal((version, file, 4321UL, 100u, 100), (FromId(f.CurrentVersion.VersionId), FromId(f.CurrentVersion.NodeId), f.CurrentVersion.SizeBytes, f.CurrentVersion.ManifestRootBytes, f.CurrentVersion.ManifestRoot.Length));
        Assert.Equal((32, 32, 64, a.AccountId), (f.CurrentVersion.ManifestHash.Length, f.CurrentVersion.VersionMac.Length, f.CurrentVersion.AuthorSig.Length, FromId(f.CurrentVersion.AuthorAccountId)));
        Assert.Equal((70_000u, 0), (nodes[big].CurrentVersion.ManifestRootBytes, nodes[big].CurrentVersion.ManifestRoot.Length));
    }

    [Fact]
    public async Task Deletions_reach_the_change_feed_and_leave_the_snapshot()
    {
        var (a, auth, root) = await NamespaceUserAsync("trash@example.com");
        var folder = await TestNamespace.AddFolderAsync(_db.DataSource, a.AccountId, root);
        var inner = (await TestNamespace.AddFileAsync(_db.DataSource, a.AccountId, folder)).Node;
        await TestNamespace.TrashAsync(_db.DataSource, a.AccountId, folder);

        var changes = await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = "c1.2" }, auth, cancellationToken: Ct);
        var deleted = Assert.Single(changes.Changes);
        Assert.Equal(folder, FromId(deleted.NodeId));
        Assert.True(deleted.DeletedUnixSeconds > 0);
        var snap = await Namespace.GetSnapshotAsync(new GetSnapshotRequest(), auth, cancellationToken: Ct);
        Assert.Equal([root], snap.Nodes.Select(n => FromId(n.NodeId)));
        Assert.DoesNotContain(snap.Nodes, n => FromId(n.NodeId) == inner);
    }

    [Fact]
    public async Task Untrustworthy_cursors_ask_for_a_fresh_snapshot_and_bad_requests_are_refused()
    {
        var (a, auth, root) = await NamespaceUserAsync("cursor@example.com");
        await TestNamespace.AddFolderAsync(_db.DataSource, a.AccountId, root);
        await TestNamespace.AddFolderAsync(_db.DataSource, a.AccountId, root);

        foreach (var bad in new[] { "", "c1.", "c1.-1", "c1.x", "c2.1", "c1.3", "c1.99999999999999999999", "c2.1.zz", "c3.1" })
        {
            var r = await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = bad }, auth, cancellationToken: Ct);
            Assert.True(r.ResetRequired, bad);
            Assert.Empty(r.Changes);
        }

        // Positions before the floor (compacted history) can't be resumed from either.
        await Exec("UPDATE namespace_heads SET floor_seq = 1 WHERE account_id = @a", ("a", a.AccountId));
        Assert.True((await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = "c1.0" }, auth, cancellationToken: Ct)).ResetRequired);
        Assert.False((await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = "c1.1" }, auth, cancellationToken: Ct)).ResetRequired);

        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Namespace.GetSnapshotAsync(new GetSnapshotRequest { PageSize = 5001 }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Namespace.ListChangesAsync(new ListChangesRequest { Cursor = "c1.0", Limit = 5001 }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Namespace.GetSnapshotAsync(new GetSnapshotRequest { PageToken = "s1.x.y" }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Namespace.GetSnapshotAsync(new GetSnapshotRequest { Scope = new NamespaceScope { ShareId = ByteString.CopyFrom(new byte[16]) } }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Namespace.GetSnapshotAsync(new GetSnapshotRequest(), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Namespace.ListChangesAsync(new ListChangesRequest(), cancellationToken: Ct).ResponseAsync));
    }

    /// <summary>The position a cursor the server issued stands at (always the fingerprinted form now, F-9.6).</summary>
    private static long PositionOf(string cursor)
    {
        Assert.StartsWith("c2.", cursor, StringComparison.Ordinal);
        Assert.True(DataSynx.Api.Nodes.NamespaceCursor.TryParse(cursor, out var seq, out _, out var fingerprint) && fingerprint is not null, cursor);
        return seq;
    }

    [Fact]
    public async Task A_cursor_from_a_history_the_server_no_longer_has_is_reported_as_rewound()
    {
        // F-9.6: after a restore from backup, a device's cursor may point past the head, or (once others have committed
        // since) at a position now holding another entry. Either way it's "rewound", unlike a merely stale or bad one.
        var (a, auth, root) = await NamespaceUserAsync("rewound@example.com");
        await TestNamespace.AddFolderAsync(_db.DataSource, a.AccountId, root);
        await TestNamespace.AddFolderAsync(_db.DataSource, a.AccountId, root);
        var at2 = (await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = "c1.0" }, auth, cancellationToken: Ct)).Cursor;
        Assert.Equal(2, PositionOf(at2));

        var resumed = await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = at2 }, auth, cancellationToken: Ct);
        Assert.Equal((false, false, 0), (resumed.ResetRequired, resumed.Rewound, resumed.Changes.Count));

        // "Restore": position 2's entry is gone and the head is back at 1; then a new commit takes position 2 again.
        await Exec("DELETE FROM journal WHERE account_id = @a AND seq = 2", ("a", a.AccountId));
        await Exec("UPDATE namespace_heads SET seq = 1 WHERE account_id = @a", ("a", a.AccountId));
        var ahead = await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = at2 }, auth, cancellationToken: Ct);
        Assert.Equal((true, true), (ahead.ResetRequired, ahead.Rewound));
        await TestNamespace.AddFolderAsync(_db.DataSource, a.AccountId, root); // position 2 again, another entry
        var reused = await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = at2 }, auth, cancellationToken: Ct);
        Assert.Equal((true, true, 0), (reused.ResetRequired, reused.Rewound, reused.Changes.Count));

        // A cursor of this history resumes; an old fingerprint-less one past the head is rewound; a bad one only resets.
        var fresh = (await Namespace.GetSnapshotAsync(new GetSnapshotRequest(), auth, cancellationToken: Ct)).Cursor;
        Assert.False((await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = fresh }, auth, cancellationToken: Ct)).ResetRequired);
        Assert.True((await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = "c1.9" }, auth, cancellationToken: Ct)).Rewound);
        var bad = await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = "c2.1.zz" }, auth, cancellationToken: Ct);
        Assert.Equal((true, false), (bad.ResetRequired, bad.Rewound));
    }
}

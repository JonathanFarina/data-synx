using DataSynx.Protocol.Namespace.V1;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;
using static DataSynx.Testing.CommitBuilder;

namespace DataSynx.Api.Tests;

/// <summary>NamespaceService.GetVersions, ListTrash and PurgeFromTrash (F-4.6) over gRPC.</summary>
public sealed partial class SignInTests
{
    private async Task<Committed> CommittedAsync(Metadata auth, params Operation[] ops)
    {
        var r = await Namespace.CommitAsync(Request(ops), auth, cancellationToken: Ct);
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, r.OutcomeCase);
        return r.Committed;
    }

    [Fact]
    public async Task Version_history_is_listed_newest_first_in_pages_and_an_old_version_is_restored_with_a_commit()
    {
        var (a, auth, root) = await NamespaceUserAsync("history@example.com");
        var seed = (await TestNamespace.AddFileAsync(_db.DataSource, a.AccountId, root)).Version;
        var builder = new CommitBuilder(a.AccountId, a.Keys.Keys.IdentitySigning);
        var file = Guid.CreateVersion7();
        var first = builder.Version(file, seed, size: 1);
        var node = (await CommittedAsync(auth, new Operation { CreateFile = new CreateFile { NodeId = IdOf(file), ParentId = IdOf(root), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()), NewVersion = ProtoVersion(first) } })).Nodes[0];
        var created = new List<Guid> { first.VersionId };
        for (var i = 0; i < 2; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            var next = builder.Version(file, seed, created[^1], size: 2 + i);
            node = (await CommittedAsync(auth, new Operation { UpdateFile = new UpdateFile { NodeId = IdOf(file), BaseSeq = node.Seq, NewVersion = ProtoVersion(next) } })).Nodes[0];
            created.Add(next.VersionId);
        }

        var page1 = await Namespace.GetVersionsAsync(new GetVersionsRequest { NodeId = IdOf(file), PageSize = 2 }, auth, cancellationToken: Ct);
        Assert.Equal([created[2], created[1]], page1.Versions.Select(v => FromId(v.VersionId)));
        Assert.Equal(0, page1.Versions[0].ExpiresUnixSeconds);
        Assert.InRange(page1.Versions[1].ExpiresUnixSeconds - _time.GetUtcNow().AddDays(30).ToUnixTimeSeconds(), -5, 0);
        var page2 = await Namespace.GetVersionsAsync(new GetVersionsRequest { NodeId = IdOf(file), PageSize = 2, PageToken = page1.NextPageToken }, auth, cancellationToken: Ct);
        Assert.Equal([created[0]], page2.Versions.Select(v => FromId(v.VersionId)));
        Assert.Empty(page2.NextPageToken);

        // Restoring the first version: a new version reusing its chunk set.
        var restore = builder.Version(file, created[0], created[2]);
        node = (await CommittedAsync(auth, new Operation { UpdateFile = new UpdateFile { NodeId = IdOf(file), BaseSeq = node.Seq, NewVersion = ProtoVersion(restore) } })).Nodes[0];
        Assert.Equal(restore.VersionId, FromId(node.CurrentVersion.VersionId));
        Assert.Equal(4, (await Namespace.GetVersionsAsync(new GetVersionsRequest { NodeId = IdOf(file) }, auth, cancellationToken: Ct)).Versions.Count);

        // Bad requests; another account's file isn't found.
        Task<GetVersionsResponse> Get(GetVersionsRequest r, Metadata? headers = null) => Namespace.GetVersionsAsync(r, headers ?? auth, cancellationToken: Ct).ResponseAsync;
        Assert.Equal(StatusCode.NotFound, await Status(() => Get(new GetVersionsRequest { NodeId = IdOf(Guid.CreateVersion7()) })));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Get(new GetVersionsRequest())));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Get(new GetVersionsRequest { NodeId = IdOf(file), PageSize = 501 })));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Get(new GetVersionsRequest { NodeId = IdOf(file), PageToken = "v1.x.y" })));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Get(new GetVersionsRequest { NodeId = IdOf(file), PageToken = "t1" + page1.NextPageToken[2..] })));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Get(new GetVersionsRequest { NodeId = IdOf(file), Scope = new NamespaceScope { ShareId = ByteString.CopyFrom(new byte[16]) } })));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Namespace.GetVersionsAsync(new GetVersionsRequest { NodeId = IdOf(file) }, cancellationToken: Ct).ResponseAsync));
        var (_, otherAuth, _) = await NamespaceUserAsync("history-bystander@example.com");
        Assert.Equal(StatusCode.NotFound, await Status(() => Get(new GetVersionsRequest { NodeId = IdOf(file) }, otherAuth)));
    }

    [Fact]
    public async Task Trash_is_listed_purged_for_good_and_restored_through_the_api()
    {
        var (_, auth, root) = await NamespaceUserAsync("trash@example.com");
        var folders = new List<(Guid Id, ulong Seq)>();
        for (var i = 0; i < 3; i++)
        {
            var id = Guid.CreateVersion7();
            var n = (await CommittedAsync(auth, Folder(id, root))).Nodes[0];
            folders.Add((id, n.Seq));
        }

        var trashedSeqs = new Dictionary<Guid, ulong>();
        foreach (var (id, seq) in folders)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            trashedSeqs[id] = (await CommittedAsync(auth, new Operation { Delete = new DeleteNode { NodeId = IdOf(id), BaseSeq = seq } })).Nodes[0].Seq;
        }

        // Newest deletion first, one per page.
        var listed = new List<Guid>();
        var token = string.Empty;
        do
        {
            var page = await Namespace.ListTrashAsync(new ListTrashRequest { PageSize = 1, PageToken = token }, auth, cancellationToken: Ct);
            listed.AddRange(page.Nodes.Select(n => FromId(n.NodeId)));
            Assert.All(page.Nodes, n => Assert.NotEqual(0, n.DeletedUnixSeconds));
            token = page.NextPageToken;
        }
        while (token.Length > 0);
        Assert.Equal(folders.Select(f => f.Id).Reverse(), listed);

        // Purge two: one position each, gone from trash; the change feed shows them still deleted.
        var cursor = await HeadCursorAsync(Namespace, auth);
        var purge = new PurgeFromTrashRequest();
        purge.NodeIds.Add(IdOf(folders[0].Id));
        purge.NodeIds.Add(IdOf(folders[1].Id));
        var purged = await Namespace.PurgeFromTrashAsync(purge, auth, cancellationToken: Ct);
        Assert.Equal(ulong.Parse(cursor[3..], System.Globalization.CultureInfo.InvariantCulture) + 2, purged.Seq);
        var changes = await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = cursor }, auth, cancellationToken: Ct);
        Assert.Equal([folders[0].Id, folders[1].Id], changes.Changes.Select(n => FromId(n.NodeId)));
        Assert.All(changes.Changes, n => Assert.NotEqual(0, n.DeletedUnixSeconds));
        var left = await Namespace.ListTrashAsync(new ListTrashRequest(), auth, cancellationToken: Ct);
        Assert.Equal([folders[2].Id], left.Nodes.Select(n => FromId(n.NodeId)));

        // Purged nodes can't be purged again or restored; the one left can be restored.
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Namespace.PurgeFromTrashAsync(purge, auth, cancellationToken: Ct).ResponseAsync));
        var gone = await Namespace.CommitAsync(Request(new Operation { Undelete = new Undelete { NodeId = IdOf(folders[0].Id), BaseSeq = purged.Seq - 1 } }), auth, cancellationToken: Ct);
        Assert.Equal(ConflictReason.NodeMissing, Assert.Single(gone.Conflicted.Conflicts).Reason);
        await CommittedAsync(auth, new Operation { Undelete = new Undelete { NodeId = IdOf(folders[2].Id), BaseSeq = trashedSeqs[folders[2].Id] } });
        Assert.Empty((await Namespace.ListTrashAsync(new ListTrashRequest(), auth, cancellationToken: Ct)).Nodes);

        // Bad requests; another account can't touch this trash.
        Task<PurgeFromTrashResponse> Purge(PurgeFromTrashRequest r, Metadata? headers = null) => Namespace.PurgeFromTrashAsync(r, headers ?? auth, cancellationToken: Ct).ResponseAsync;
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Purge(new PurgeFromTrashRequest())));
        var tooMany = new PurgeFromTrashRequest();
        tooMany.NodeIds.AddRange(Enumerable.Range(0, 1001).Select(_ => IdOf(Guid.CreateVersion7())));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Purge(tooMany)));
        var shortId = new PurgeFromTrashRequest();
        shortId.NodeIds.Add(ByteString.CopyFrom(new byte[15]));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Purge(shortId)));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Namespace.ListTrashAsync(new ListTrashRequest { PageSize = 1001 }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Namespace.ListTrashAsync(new ListTrashRequest { PageToken = "t1.1" }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Namespace.PurgeFromTrashAsync(purge, cancellationToken: Ct).ResponseAsync));

        var (_, otherAuth, _) = await NamespaceUserAsync("trash-bystander@example.com");
        var mine = Guid.CreateVersion7();
        var m = (await CommittedAsync(auth, Folder(mine, root))).Nodes[0];
        await CommittedAsync(auth, new Operation { Delete = new DeleteNode { NodeId = IdOf(mine), BaseSeq = m.Seq } });
        var reach = new PurgeFromTrashRequest();
        reach.NodeIds.Add(IdOf(mine));
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Purge(reach, otherAuth)));
        Assert.Empty((await Namespace.ListTrashAsync(new ListTrashRequest(), otherAuth, cancellationToken: Ct)).Nodes);
        Assert.Single((await Namespace.ListTrashAsync(new ListTrashRequest(), auth, cancellationToken: Ct)).Nodes);
    }
}

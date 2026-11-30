using DataSynx.Core.Crypto;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;
using static DataSynx.Testing.CommitBuilder;

namespace DataSynx.Api.Tests;

/// <summary>NamespaceService.Commit (F-4.3) over gRPC: request shapes, conflicts in the reply, idempotent retries.</summary>
public sealed partial class SignInTests
{
    private static ByteString B(byte[] b) => ByteString.CopyFrom(b);

    private static ByteString IdOf(Guid g) => B(g.ToByteArray(bigEndian: true));

    private static Operation Folder(Guid id, Guid parent, byte[]? index = null) => new()
    {
        CreateFolder = new CreateFolder { NodeId = IdOf(id), ParentId = IdOf(parent), EncName = B(Name()), NameIndex = B(index ?? Index()), WrappedKey = B(Key()) },
    };

    private static NewVersion ProtoVersion(Data.Nodes.NewVersionSpec v) => new()
    {
        VersionId = IdOf(v.VersionId),
        BaseVersionId = v.BaseVersionId is { } b ? IdOf(b) : ByteString.Empty,
        SizeBytes = (ulong)v.SizeBytes,
        ManifestHash = B(v.ManifestHash),
        ManifestRoot = B(v.ManifestRoot),
        VersionMac = B(v.VersionMac),
        AuthorSig = B(v.AuthorSig),
        KeyGeneration = (uint)v.KeyGeneration,
        FromVersionId = IdOf(v.FromVersionId!.Value),
        ChunkCount = (ulong)v.ChunkCount,
        ChunkSetDigest = B(v.ChunkSetDigest),
    };

    private static CommitRequest Request(params Operation[] ops)
    {
        var r = new CommitRequest { IdempotencyKey = B(SecureRandom.GetBytes(16)) };
        r.Operations.AddRange(ops);
        return r;
    }

    [Fact]
    public async Task Commits_apply_and_show_in_the_change_feed_and_conflicts_come_back_in_the_reply()
    {
        var (a, auth, root) = await NamespaceUserAsync("committer@example.com");
        var seed = (await TestNamespace.AddFileAsync(_db.DataSource, a.AccountId, root)).Version;
        var builder = new CommitBuilder(a.AccountId, a.Keys.Keys.IdentitySigning);
        var folder = Guid.CreateVersion7();
        var file = Guid.CreateVersion7();
        var version = builder.Version(file, seed, size: 777);

        var request = Request(
            Folder(folder, root),
            new Operation { CreateFile = new CreateFile { NodeId = IdOf(file), ParentId = IdOf(folder), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()), NewVersion = ProtoVersion(version) } });
        var reply = await Namespace.CommitAsync(request, auth, cancellationToken: Ct);
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, reply.OutcomeCase);
        Assert.Equal(3UL, reply.Committed.Seq);
        Assert.Equal([folder, file], reply.Committed.Nodes.Select(n => FromId(n.NodeId)));
        Assert.Equal(777UL, reply.Committed.Nodes[1].CurrentVersion.SizeBytes);

        // A retry (same key, same request) gets the same reply and applies nothing more.
        Assert.Equal(reply, await Namespace.CommitAsync(request, auth, cancellationToken: Ct));
        var changes = await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = "c1.1" }, auth, cancellationToken: Ct);
        Assert.Equal([folder, file], changes.Changes.Select(n => FromId(n.NodeId)));
        Assert.Equal(3, PositionOf(changes.Cursor));

        // The same key with a different request is refused.
        var reused = Request(Folder(Guid.CreateVersion7(), root));
        reused.IdempotencyKey = request.IdempotencyKey;
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Namespace.CommitAsync(reused, auth, cancellationToken: Ct).ResponseAsync));

        // A stale base: the reply says which operation, why, and what the node looks like now.
        var stale = Request(new Operation { Delete = new DeleteNode { NodeId = IdOf(folder), BaseSeq = 1 } });
        var conflict = await Namespace.CommitAsync(stale, auth, cancellationToken: Ct);
        var c = Assert.Single(conflict.Conflicted.Conflicts);
        Assert.Equal((0u, ConflictReason.Changed, folder, 2UL), (c.OperationIndex, c.Reason, FromId(c.Current.NodeId), c.Current.Seq));

        // Another account's tree is out of reach: its nodes look missing.
        var (_, otherAuth, _) = await NamespaceUserAsync("bystander@example.com");
        var reach = await Namespace.CommitAsync(Request(new Operation { Delete = new DeleteNode { NodeId = IdOf(folder), BaseSeq = 2 } }), otherAuth, cancellationToken: Ct);
        Assert.Equal(ConflictReason.NodeMissing, Assert.Single(reach.Conflicted.Conflicts).Reason);
        Assert.Null(reach.Conflicted.Conflicts[0].Current);
    }

    [Fact]
    public async Task Malformed_commits_are_refused_before_anything_is_checked()
    {
        var (a, auth, root) = await NamespaceUserAsync("shapes@example.com");
        var seed = (await TestNamespace.AddFileAsync(_db.DataSource, a.AccountId, root)).Version;
        var builder = new CommitBuilder(a.AccountId, a.Keys.Keys.IdentitySigning);

        Task<CommitResponse> Send(CommitRequest r) => Namespace.CommitAsync(r, auth, cancellationToken: Ct).ResponseAsync;
        async Task Refused(CommitRequest r, StatusCode code = StatusCode.InvalidArgument) => Assert.Equal(code, await Status(() => Send(r)));
        Operation WithFolder(Action<CreateFolder> change)
        {
            var op = Folder(Guid.CreateVersion7(), root);
            change(op.CreateFolder);
            return op;
        }

        await Refused(new CommitRequest { IdempotencyKey = B(new byte[16]) });                                              // no operations
        await Refused(Request([.. Enumerable.Range(0, 1001).Select(_ => Folder(Guid.CreateVersion7(), root))]));             // too many
        var shortKey = Request(Folder(Guid.CreateVersion7(), root));
        shortKey.IdempotencyKey = B(new byte[8]);
        await Refused(shortKey);
        await Refused(Request(new Operation()));                                                                              // empty operation
        await Refused(Request(WithFolder(f => f.NodeId = B(new byte[15]))));
        await Refused(Request(WithFolder(f => f.NodeId = B(new byte[16]))));                                                  // the nil UUID
        await Refused(Request(WithFolder(f => f.EncName = B(new byte[61]))));                                                 // not version 1
        await Refused(Request(WithFolder(f => f.EncName = B([1, .. new byte[61]]))));                                         // not 29 + 32k bytes
        await Refused(Request(WithFolder(f => f.EncName = B([1, .. new byte[316]]))));                                        // too long
        await Refused(Request(WithFolder(f => f.NameIndex = B(new byte[31]))));
        await Refused(Request(WithFolder(f => f.WrappedKey = B(new byte[61]))));                                              // not version 1
        await Refused(Request(WithFolder(f => f.WrappedKey = B([1, .. new byte[59]]))));
        await Refused(Request(new Operation { Rekey = new RekeyNode { NodeId = IdOf(root), NewGeneration = 256, WrappedKey = B(Key()) } }));
        await Refused(Request(new Operation { Rekey = new RekeyNode { NodeId = IdOf(root), NewGeneration = 1, WrappedKey = B(Key()) } }));          // the root

        var id = Guid.CreateVersion7();
        var v = ProtoVersion(builder.Version(id, seed));
        Operation File(NewVersion nv) => new() { CreateFile = new CreateFile { NodeId = IdOf(id), ParentId = IdOf(root), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()), NewVersion = nv } };
        NewVersion Changed(Action<NewVersion> change)
        {
            var copy = v.Clone();
            change(copy);
            return copy;
        }

        await Refused(Request(new Operation { CreateFile = new CreateFile { NodeId = IdOf(id), ParentId = IdOf(root), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()) } })); // no version
        await Refused(Request(File(Changed(x => x.ClearChunks()))));
        await Refused(Request(File(Changed(x => x.ManifestHash = B(new byte[31])))));
        await Refused(Request(File(Changed(x => x.ManifestRoot = ByteString.Empty))));
        await Refused(Request(File(Changed(x => x.ManifestRoot = B(new byte[(2 * 1024 * 1024) + 1])))));
        await Refused(Request(File(Changed(x => x.AuthorSig = B(new byte[64])))));    // well-formed but forged
        await Refused(Request(File(Changed(x => x.KeyGeneration = 300))));
        await Refused(Request(File(Changed(x => x.SizeBytes = ulong.MaxValue))));
        await Refused(Request(File(Changed(x => x.ChunkSetDigest = B(new byte[3])))));

        // A mount needs a placement and a share the caller received; only a mount goes without a wrapped key.
        await Refused(Request(new Operation { CreateMount = new CreateMount { NodeId = IdOf(Guid.CreateVersion7()) } }));
        await Refused(Request(new Operation { CreateMount = new CreateMount { NodeId = IdOf(Guid.CreateVersion7()), ParentId = IdOf(root), EncName = B(Name()), NameIndex = B(Index()), ShareId = IdOf(Guid.CreateVersion7()) } }));
        var keyless = Folder(Guid.CreateVersion7(), root);
        keyless.CreateFolder.WrappedKey = ByteString.Empty;
        await Refused(Request(keyless));

        // A share the caller doesn't hold gives nothing; unsigned callers get nothing.
        var shared = Request(Folder(Guid.CreateVersion7(), root));
        shared.Scope = new NamespaceScope { ShareId = IdOf(Guid.CreateVersion7()) };
        await Refused(shared, StatusCode.PermissionDenied);
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Namespace.CommitAsync(Request(Folder(Guid.CreateVersion7(), root)), cancellationToken: Ct).ResponseAsync));

        // None of it changed anything; the well-formed version commits.
        Assert.Equal(1, PositionOf((await Namespace.GetSnapshotAsync(new GetSnapshotRequest(), auth, cancellationToken: Ct)).Cursor));
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, (await Send(Request(File(v)))).OutcomeCase);
    }
}

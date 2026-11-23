using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Protocol.Transfer.V1;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;
using static DataSynx.Testing.CommitBuilder;
using GrantRole = DataSynx.Core.Formats.ShareRole;

namespace DataSynx.Api.Tests;

/// <summary>Editor writes (F-6.4): into the owner's tree and quota, inside the share only, signed by the editor.</summary>
public sealed partial class SignInTests
{
    [Fact]
    public async Task Editors_write_inside_the_share_as_themselves_and_the_owner_pays()
    {
        var store = await AddFileSystemStoreAsync("fs-editors");
        var (owner, ownerAuth, ownerRoot, _) = await UploaderAsync("ed-owner@example.com", store);
        var (editor, editorAuth, editorRoot, editorBuilder) = await UploaderAsync("ed-editor@example.com", store);
        var (viewer, viewerAuth, viewerRoot, viewerBuilder) = await UploaderAsync("ed-viewer@example.com", store);
        var folder = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, ownerRoot);
        var inner = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, folder);
        var outside = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, ownerRoot);

        var editorShare = Guid.CreateVersion7();
        await ShareAsync(ownerAuth, folder, WithGrant(editorShare, GrantFor(owner, editor, editorShare, folder, GrantRole.Editor)));
        await AcceptAsync(editorAuth, editorShare, editorRoot);
        var viewerShare = Guid.CreateVersion7();
        await ShareAsync(ownerAuth, folder, WithGrant(viewerShare, GrantFor(owner, viewer, viewerShare, folder, GrantRole.Viewer)));
        await AcceptAsync(viewerAuth, viewerShare, viewerRoot);
        var asEditor = new NamespaceScope { ShareId = IdOf(editorShare) };
        var asViewer = new NamespaceScope { ShareId = IdOf(viewerShare) };

        // A new file, uploaded and committed by the editor: in the owner's tree, the editor's version, the owner's bytes.
        long Usage(Guid a) => ScalarOf<long>("SELECT logical_bytes FROM usage_current WHERE account_id = @a", ("a", a)).GetAwaiter().GetResult();
        var (ownerBefore, editorBefore) = (Usage(owner.AccountId), Usage(editor.AccountId));
        var up = await UploadFileAsync(editorAuth, editorBuilder, inner, [NewChunk(4000)], asEditor);
        Assert.Equal(editor.AccountId, await ScalarOf<Guid>("SELECT author_account_id FROM versions WHERE account_id = @a AND version_id = @v", ("a", owner.AccountId), ("v", up.Version)));
        Assert.True(Usage(owner.AccountId) > ownerBefore);
        Assert.Equal(editorBefore, Usage(editor.AccountId));
        Assert.Equal(1L, await Count("SELECT count(*) FROM upload_sessions WHERE account_id = @a AND uploader_account_id = @e AND committed_at IS NOT NULL", ("a", owner.AccountId), ("e", editor.AccountId)));

        // Everything else through the share stays inside it, and the shared folder's own place is the owner's.
        Task<CommitResponse> Commit(Metadata auth, NamespaceScope scope, params Operation[] ops)
        {
            var r = Request(ops);
            r.Scope = scope;
            return Namespace.CommitAsync(r, auth, cancellationToken: Ct).ResponseAsync;
        }

        long Seq(Guid node) => ScalarOf<long>("SELECT seq FROM nodes WHERE account_id = @a AND node_id = @n", ("a", owner.AccountId), ("n", node)).GetAwaiter().GetResult();
        Operation MoveTo(Guid node, Guid parent) => new() { Move = new MoveNode { NodeId = IdOf(node), BaseSeq = (ulong)Seq(node), NewParentId = IdOf(parent), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()) } };
        var made = Guid.CreateVersion7();
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, (await Commit(editorAuth, asEditor, Folder(made, inner))).OutcomeCase);
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, (await Commit(editorAuth, asEditor, MoveTo(made, folder))).OutcomeCase);
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Commit(editorAuth, asEditor, Folder(Guid.CreateVersion7(), outside))));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Commit(editorAuth, asEditor, Folder(Guid.CreateVersion7(), ownerRoot))));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Commit(editorAuth, asEditor, MoveTo(made, outside))));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Commit(editorAuth, asEditor, MoveTo(folder, outside))));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Commit(editorAuth, asEditor, new Operation { Delete = new DeleteNode { NodeId = IdOf(folder), BaseSeq = (ulong)Seq(folder) } })));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Commit(editorAuth, asEditor, new Operation { Rekey = new RekeyNode { NodeId = IdOf(made), BaseSeq = (ulong)Seq(made), NewGeneration = 1, WrappedKey = B(Key()) } })));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Commit(editorAuth, asEditor, new Operation { CreateMount = new CreateMount { NodeId = IdOf(Guid.CreateVersion7()), ParentId = IdOf(inner), EncName = B(Name()), NameIndex = B(Index()), ShareId = IdOf(viewerShare) } })));
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, (await Commit(editorAuth, asEditor, new Operation { Delete = new DeleteNode { NodeId = IdOf(made), BaseSeq = (ulong)Seq(made) } })).OutcomeCase);

        // A version must be signed by the editor as the editor: not passed off as the owner's.
        var forged = new CommitBuilder(owner.AccountId, editor.Keys.Keys.IdentitySigning);
        var seed = (await TestNamespace.AddFileAsync(_db.DataSource, owner.AccountId, inner)).Version;
        var file = Guid.CreateVersion7();
        Operation Copy(CommitBuilder b) => new() { CreateFile = new CreateFile { NodeId = IdOf(file), ParentId = IdOf(inner), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()), NewVersion = ProtoVersion(b.Version(file, seed)) } };
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Commit(editorAuth, asEditor, Copy(forged))));
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, (await Commit(editorAuth, asEditor, Copy(editorBuilder))).OutcomeCase);

        // Viewers can't write at all.
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Commit(viewerAuth, asViewer, Folder(Guid.CreateVersion7(), inner))));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Transfer.BeginUploadAsync(new BeginUploadRequest { Scope = asViewer, NodeId = IdOf(Guid.CreateVersion7()), VersionId = IdOf(Guid.CreateVersion7()) }, viewerAuth, cancellationToken: Ct).ResponseAsync));
        _ = viewerBuilder;

        // An upload the editor started is theirs alone, and only while the share lets them write.
        var (pendingNode, pendingVersion) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var begun = await Transfer.BeginUploadAsync(new BeginUploadRequest { Scope = asEditor, NodeId = IdOf(pendingNode), VersionId = IdOf(pendingVersion) }, editorAuth, cancellationToken: Ct);
        var prepare = new PrepareUploadRequest { UploadId = begun.UploadId };
        prepare.ChunkIds.Add(ByteString.CopyFrom(NewChunk(10).Id));
        var ownerBuilder = new CommitBuilder(owner.AccountId, owner.Keys.Keys.IdentitySigning);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Namespace.CommitAsync(Request(new Operation
        {
            CreateFile = new CreateFile { NodeId = IdOf(pendingNode), ParentId = IdOf(inner), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()), NewVersion = UploadedVersion(ownerBuilder, pendingNode, pendingVersion, begun.UploadId, []) },
        }), ownerAuth, cancellationToken: Ct).ResponseAsync)); // the owner can't commit the editor's upload as their own
        Assert.Equal(StatusCode.NotFound, await Status(() => Transfer.PrepareUploadAsync(prepare, ownerAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Transfer.PrepareUploadAsync(prepare, viewerAuth, cancellationToken: Ct).ResponseAsync));
        await Transfer.PrepareUploadAsync(prepare, editorAuth, cancellationToken: Ct);
        var narrowed = GrantFor(owner, editor, editorShare, folder, GrantRole.Viewer);
        await Sharing.UpdateShareAsync(new UpdateShareRequest { ShareId = IdOf(editorShare), Grant = narrowed }, ownerAuth, cancellationToken: Ct);
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Transfer.PrepareUploadAsync(prepare, editorAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Commit(editorAuth, asEditor, Folder(Guid.CreateVersion7(), inner))));

        // Clients can fetch the grants to check authors themselves: the share's members, for its holders and the owner only.
        var grants = await Sharing.ListShareGrantsAsync(new ListShareGrantsRequest { ShareId = IdOf(viewerShare) }, viewerAuth, cancellationToken: Ct);
        Assert.Equal(2, grants.Grants.Count);
        Assert.Contains(grants.Grants, g => g.Grant == narrowed.Grant && g.Signature == narrowed.Signature);
        Assert.Equal(2, (await Sharing.ListShareGrantsAsync(new ListShareGrantsRequest { ShareId = IdOf(viewerShare) }, ownerAuth, cancellationToken: Ct)).Grants.Count);
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Sharing.ListShareGrantsAsync(new ListShareGrantsRequest { ShareId = IdOf(viewerShare) }, editorAuth, cancellationToken: Ct).ResponseAsync));
    }
}

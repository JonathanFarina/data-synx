extern alias agent;

using System.Text;
using System.Text.Json.Nodes;
using DataSynx.Core.Crypto;
using DataSynx.Keys;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Storage.Registry;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;
using static DataSynx.Testing.CommitBuilder;
using KeyKind = DataSynx.Keys.NodeKind;

namespace DataSynx.Api.Tests;

/// <summary>
/// The sharing end-to-end suite (F-6.8): owner, editor and viewer agents on one server and store; an editor's edits
/// reaching everyone, a viewer refused by the server itself, a password link opened anonymously, a revocation while the
/// editor is writing, and links that expire or are revoked. Then the server must be blind: no name, content or link name
/// from any of it in any table, any stored byte or any server log (encryption.md §7). Re-share rules, invites and the
/// rest of the server's checks are in the sharing, scope, editor-write and link suites.
/// </summary>
public sealed partial class SignInTests
{
    [Fact]
    public async Task Sharing_end_to_end_editors_viewers_links_and_revocation_mid_sync_with_the_server_blind()
    {
        var canary = LogLeakDetector.NewCanary("e2e");
        string C(string s) => $"{s} {canary}";
        var storeRoot = NewStoreDirectory();
        await AddStoreAsync(new StoreSpec("fs-e2e", StoreProvider.FileSystem,
            new JsonObject { ["root"] = storeRoot, ["public_base_url"] = _factory.Server.BaseAddress.ToString() },
            new JsonObject { ["signing_key"] = Convert.ToBase64String(SecureRandom.GetBytes(32)) }));
        async Task<TestAccount> Account(string email)
        {
            var (a, _, _) = await NamespaceUserAsync(email);
            await VerifyEmailAsync(a.AccountId);
            await UseStoreAsync(a.AccountId, "fs-e2e");
            return a;
        }

        var owner = await Account("e2e-owner@example.com");
        var editor = await Account("e2e-editor@example.com");
        var viewer = await Account("e2e-viewer@example.com");
        await using var ownerPc = await DeviceAsync(owner, "owner-pc", sharing: true, withControl: true);
        await using var editorPc = await DeviceAsync(editor, "editor-pc", sharing: true, withControl: true);
        await using var viewerPc = await DeviceAsync(viewer, "viewer-pc", sharing: true, withControl: true);
        var project = C("Project");
        var brief = $"{project}/{C("brief")}.txt";
        ownerPc.Write(brief, C("the brief"));
        ownerPc.Write($"{project}/Notes/{C("idea")}.md", C("an idea"));
        var big = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(C("big") + "\n", 40_000)));
        File.WriteAllBytes(ownerPc.Os($"{project}/{C("big")}.log"), big);
        await ConvergeAsync(ownerPc);

        // Share by address from the owner's agent; accepted into "Shared with me".
        var toEditor = await ownerPc.Shares!.ShareFolderAsync(project, "e2e-editor@example.com", canEdit: true, canReshare: false, 0, Ct);
        var toViewer = await ownerPc.Shares.ShareFolderAsync(project, "e2e-viewer@example.com", canEdit: false, canReshare: false, 0, Ct);
        Guid Id(ByteString b) => new(b.Span, bigEndian: true);
        var mount = await editorPc.Shares!.AcceptAsync(Id(toEditor.ShareId), C("Their project"), Ct);
        var viewed = await viewerPc.Shares!.AcceptAsync(Id(toViewer.ShareId), null, Ct);
        foreach (var d in new[] { ownerPc, editorPc, viewerPc })
        {
            d.Start();
        }

        // Every file at both, before anyone edits: an edit to a file the engine hasn't written yet is a conflict, not an edit.
        await Until(() => new[] { mount, viewed }.All(m => (m == mount ? editorPc : viewerPc) is var d && d.Exists($"{m}/Notes/{C("idea")}.md") && d.Exists($"{m}/{C("big")}.log")
            && d.Read($"{m}/{C("brief")}.txt") == C("the brief")), "the project at both recipients");
        Assert.Equal(big, File.ReadAllBytes(viewerPc.Os($"{viewed}/{C("big")}.log")));

        // The editor's edit reaches the owner and the viewer.
        editorPc.Write($"{mount}/{C("brief")}.txt", C("edited by the editor"));
        await Until(() => ownerPc.Read(brief) == C("edited by the editor") && viewerPc.Read($"{viewed}/{C("brief")}.txt") == C("edited by the editor"), "the editor's edit everywhere", () =>
        {
            string Safe(Func<string> f)
            {
                try
                {
                    return f();
                }
                catch (Exception e)
                {
                    return e.GetType().Name;
                }
            }

            var versions = Count("SELECT count(*) FROM versions v JOIN accounts a ON a.id = v.author_account_id WHERE a.email = 'e2e-editor@example.com'").GetAwaiter().GetResult();
            return $"owner has \"{Safe(() => ownerPc.Read(brief))}\", viewer \"{Safe(() => viewerPc.Read($"{viewed}/{C("brief")}.txt"))}\", editor \"{Safe(() => editorPc.Read($"{mount}/{C("brief")}.txt"))}\"; " +
                $"versions by the editor on the server: {versions}; owner: {ownerPc.Control!.Status}; editor: {editorPc.Control!.Status}; viewer: {viewerPc.Control!.Status}";
        });

        // The viewer is refused by the server itself, not only by its agent.
        Guid projectId;
        lock (ownerPc.Gate)
        {
            projectId = ownerPc.State.GetLocal(project)!.NodeId!.Value;
        }

        var write = new CommitRequest { Scope = new NamespaceScope { ShareId = toViewer.ShareId }, IdempotencyKey = ByteString.CopyFrom(Guid.NewGuid().ToByteArray()) };
        write.Operations.Add(new Operation { CreateFolder = new CreateFolder { NodeId = IdOf(Guid.CreateVersion7()), ParentId = IdOf(projectId), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = ByteString.CopyFrom(new byte[61]) } });
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => viewerPc.Ns.CommitAsync(write, viewerPc.Auth, cancellationToken: Ct).ResponseAsync));

        // A password link to the project, opened anonymously: its key opens the names inside, nothing else does.
        var linkId = Guid.CreateVersion7();
        var kdf = Argon2idParameters.Minimum;
        var (record, secret) = await ownerPc.Engine.WithNodeAsync(project, (node, key) => Task.FromResult(PublicLinks.Create(key, linkId, "open sesame", kdf)), Ct);
        using (var access = PublicLinks.Derive(secret, record, "open sesame"))
        {
            await Links.CreateLinkAsync(new CreateLinkRequest
            {
                LinkId = IdOf(linkId),
                NodeId = IdOf(projectId),
                WrappedNodeKey = ByteString.CopyFrom(record.WrappedNodeKey),
                AuthHash = ByteString.CopyFrom(record.AuthVerifier),
                Password = new LinkPassword { Salt = ByteString.CopyFrom(record.PasswordSalt), MemoryKib = 65536, Iterations = 2, Parallelism = 1 },
                SealedMetadata = ByteString.CopyFrom(PublicLinks.SealMetadata(access, linkId, projectId, true, project)),
            }, ownerPc.Auth, cancellationToken: Ct);
        }

        var info = await Links.GetLinkInfoAsync(new GetLinkInfoRequest { LinkId = IdOf(linkId) }, Anonymous(), cancellationToken: Ct);
        Assert.NotNull(info.Password);
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(linkId, AuthOf(secret, record, "wrong"))));
        var opened = await OpenAsync(linkId, AuthOf(secret, record, "open sesame"));
        using (var access = PublicLinks.Derive(secret, record, "open sesame"))
        using (var key = PublicLinks.OpenNodeKey(access, record with { WrappedNodeKey = opened.WrappedNodeKey.ToByteArray() }, projectId, KeyKind.Folder, (byte)opened.Node.KeyGeneration))
        using (var names = key.DeriveFolderKeys())
        {
            Assert.Equal((true, project), PublicLinks.OpenMetadata(access, linkId, projectId, opened.SealedMetadata.Span));
            var listed = await Links.ListLinkFolderAsync(new ListLinkFolderRequest { LinkSession = opened.LinkSession, FolderId = IdOf(projectId) }, Anonymous(), cancellationToken: Ct);
            Assert.Equal(
                new[] { "Notes", $"{C("big")}.log", $"{C("brief")}.txt" },
                listed.Nodes.Select(n => names.OpenName(Id(n.NodeId), projectId, n.EncName.Span)).Order(StringComparer.Ordinal));
        }

        // Revoked while the editor is writing: the share ends at once, the folder is re-keyed, the viewer carries on with
        // the new key, the link needs a new secret, and the editor's unsent work is kept on their device.
        editorPc.Write($"{mount}/{C("draft")}.txt", C("unsent work"));
        var revoked = await ownerPc.Shares.RevokeAsync(Id(toEditor.ShareId), Ct);
        Assert.Equal((true, 1u), (revoked.Rekeyed, revoked.Renewed));
        await Until(() => !editorPc.Exists(mount), "the revoked mount to leave the editor's tree");
        var draftAtOwner = ownerPc.Exists($"{project}/{C("draft")}.txt");
        var draftInTrash = editorPc.Engine.Trash.List().Any(t => t.OriginalPath == mount);
        Assert.True(draftAtOwner || draftInTrash, "the draft reached the owner or stays in the editor's local trash");
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(linkId, AuthOf(secret, record, "open sesame"))));
        ownerPc.Write($"{project}/{C("after")}.txt", C("after the revocation"));
        await Until(() => viewerPc.Exists($"{viewed}/{C("after")}.txt"), "the viewer to keep syncing with the new key");

        // A link that is revoked, and one that expires (the server's clock moves last: it ends every session).
        Guid notes;
        lock (ownerPc.Gate)
        {
            notes = ownerPc.State.GetLocal($"{project}/Notes")!.NodeId!.Value;
        }

        var (revokedLink, revokedSecret, revokedRecord) = NewLink(notes, folder: true);
        await Links.CreateLinkAsync(revokedLink, ownerPc.Auth, cancellationToken: Ct);
        await OpenAsync(Id(revokedLink.LinkId), AuthOf(revokedSecret, revokedRecord));
        await Links.RevokeLinkAsync(new RevokeLinkRequest { LinkId = revokedLink.LinkId }, ownerPc.Auth, cancellationToken: Ct);
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(Id(revokedLink.LinkId), AuthOf(revokedSecret, revokedRecord))));
        var (expiring, expiringSecret, expiringRecord) = NewLink(notes, folder: true);
        expiring.ExpiresUnixSeconds = Now + 3600;
        await Links.CreateLinkAsync(expiring, ownerPc.Auth, cancellationToken: Ct);
        await OpenAsync(Id(expiring.LinkId), AuthOf(expiringSecret, expiringRecord));
        foreach (var d in new[] { ownerPc, editorPc, viewerPc })
        {
            await d.StopAsync();
        }

        _time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(Id(expiring.LinkId), AuthOf(expiringSecret, expiringRecord))));

        // The server is blind: the canary (in every name, every file and the link's name) is in no table, no stored
        // byte and no server log, in plain text or as hex.
        var needle = Encoding.UTF8.GetBytes(canary);
        var hex = Convert.ToHexString(needle).ToLowerInvariant();
        var tables = new List<string>();
        await using (var cmd = _db.DataSource.CreateCommand("SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE'"))
        await using (var r = await cmd.ExecuteReaderAsync(Ct))
        {
            while (await r.ReadAsync(Ct))
            {
                tables.Add(r.GetString(0));
            }
        }

        Assert.Contains("nodes", tables);
        foreach (var table in tables)
        {
            await using var cmd = _db.DataSource.CreateCommand($"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM \"{table}\" t");
            var text = (string)(await cmd.ExecuteScalarAsync(Ct))!;
            if (table == "accounts")
            {
                Assert.Contains("e2e-owner@example.com", text, StringComparison.Ordinal); // the scan sees what is there (addresses aren't secret)
            }

            Assert.False(text.Contains(canary, StringComparison.Ordinal) || text.Contains(hex, StringComparison.OrdinalIgnoreCase), $"The canary is in table {table}.");
        }

        var stored = Directory.EnumerateFiles(storeRoot, "*", SearchOption.AllDirectories).ToList();
        Assert.NotEmpty(stored);
        foreach (var file in stored)
        {
            Assert.True(File.ReadAllBytes(file).AsSpan().IndexOf(needle) < 0, $"The canary is in stored object {Path.GetFileName(file)}.");
        }

        LogLeakDetector.AssertNoLeaks(_factory.Services.GetFakeLogCollector().GetSnapshot(), [canary, hex], checkEmails: false);
    }
}

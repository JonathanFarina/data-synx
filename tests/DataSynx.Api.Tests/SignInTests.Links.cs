using DataSynx.Core.Crypto;
using DataSynx.Data.Admin;
using DataSynx.Keys;
using DataSynx.Protocol.Admin.V1;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging.Testing;
using NodeKind = DataSynx.Keys.NodeKind;

namespace DataSynx.Api.Tests;

/// <summary>Public links (F-6.7): made by the owner, opened by anyone with the URL, never readable by the server.</summary>
public sealed partial class SignInTests
{
    private LinkService.LinkServiceClient Links => new(_channel);

    private static Metadata Anonymous(string ip = "203.0.113.7") => new() { { "x-test-client-ip", ip }, { "user-agent", "Mozilla/5.0 test" } };

    /// <summary>A link as a client makes one: the secret stays here; the server gets hashes and sealed blobs.</summary>
    private static (CreateLinkRequest Request, LinkSecret Secret, PublicLinkRecord Record) NewLink(Guid node, bool folder, string? password = null)
    {
        var linkId = Guid.CreateVersion7();
        using var key = NodeKey.Create(node, folder ? NodeKind.Folder : NodeKind.File);
        var (record, secret) = PublicLinks.Create(key, linkId, password);
        using var access = PublicLinks.Derive(secret, record, password);
        var request = new CreateLinkRequest
        {
            LinkId = IdOf(linkId),
            NodeId = IdOf(node),
            WrappedNodeKey = ByteString.CopyFrom(record.WrappedNodeKey),
            AuthHash = ByteString.CopyFrom(record.AuthVerifier),
            SealedMetadata = ByteString.CopyFrom(PublicLinks.SealMetadata(access, linkId, node, folder, folder ? "Photos" : "Report.pdf")),
        };
        if (record.PasswordSalt is { } salt)
        {
            request.Password = new LinkPassword { Salt = ByteString.CopyFrom(salt), MemoryKib = (uint)record.PasswordKdf!.MemoryKiB, Iterations = (uint)record.PasswordKdf.Iterations, Parallelism = 1 };
        }

        return (request, secret, record);
    }

    private static byte[] AuthOf(LinkSecret secret, PublicLinkRecord record, string? password = null)
    {
        using var access = PublicLinks.Derive(secret, record, password);
        return access.Auth.ToArray();
    }

    private Task<OpenLinkResponse> OpenAsync(Guid linkId, byte[] auth, string ip = "203.0.113.7") =>
        Links.OpenLinkAsync(new OpenLinkRequest { LinkId = IdOf(linkId), LinkAuth = ByteString.CopyFrom(auth) }, Anonymous(ip), cancellationToken: Ct).ResponseAsync;

    [Fact]
    public async Task A_link_opens_with_its_secret_shows_only_its_subtree_and_ends_when_told()
    {
        var store = await AddFileSystemStoreAsync("fs-links");
        var (owner, ownerAuth, ownerRoot, builder) = await UploaderAsync("link-owner@example.com", store);
        var (_, otherAuth, _) = await NamespaceUserAsync("link-other@example.com");
        var folder = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, ownerRoot);
        var sub = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, folder);
        TestChunk[] chunks = [NewChunk(3000)];
        var inside = await UploadFileAsync(ownerAuth, builder, sub, chunks);
        var outsideFolder = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, ownerRoot);
        TestChunk[] outsideChunks = [NewChunk(1000)];
        var outside = await UploadFileAsync(ownerAuth, builder, outsideFolder, outsideChunks);

        // Creating: shapes are checked; someone else's node isn't found; the root can't be linked.
        var (create, secret, record) = NewLink(folder, folder: true);
        Assert.Equal(StatusCode.NotFound, await Status(() => Links.CreateLinkAsync(create, otherAuth, cancellationToken: Ct).ResponseAsync));
        var bad = create.Clone();
        bad.AuthHash = ByteString.CopyFrom(new byte[31]);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Links.CreateLinkAsync(bad, ownerAuth, cancellationToken: Ct).ResponseAsync));
        bad = create.Clone();
        bad.Password = new LinkPassword { Salt = ByteString.CopyFrom(new byte[16]), MemoryKib = 1024, Iterations = 2, Parallelism = 1 };
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Links.CreateLinkAsync(bad, ownerAuth, cancellationToken: Ct).ResponseAsync)); // under the floor
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Links.CreateLinkAsync(NewLink(ownerRoot, true).Request, ownerAuth, cancellationToken: Ct).ResponseAsync));
        var link = (await Links.CreateLinkAsync(create, ownerAuth, cancellationToken: Ct)).Link;
        Assert.False(link.PasswordProtected);
        Assert.Equal(StatusCode.AlreadyExists, await Status(() => Links.CreateLinkAsync(create, ownerAuth, cancellationToken: Ct).ResponseAsync));
        var linkId = FromId(link.LinkId);

        // Opening: anonymous, with LinkAuth; a wrong one looks exactly like no link at all.
        Assert.Null((await Links.GetLinkInfoAsync(new GetLinkInfoRequest { LinkId = link.LinkId }, Anonymous(), cancellationToken: Ct)).Password);
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(linkId, new byte[32])));
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(Guid.CreateVersion7(), AuthOf(secret, record))));
        var auth = AuthOf(secret, record);
        var opened = await OpenAsync(linkId, auth);
        Assert.Equal((folder, true, true), (FromId(opened.Node.NodeId), opened.Node.ParentId.IsEmpty, opened.Node.EncName.IsEmpty));
        using (var access = PublicLinks.Derive(secret, record, null))
        {
            using var key = PublicLinks.OpenNodeKey(access, record with { WrappedNodeKey = opened.WrappedNodeKey.ToByteArray() }, folder, NodeKind.Folder, 0);
            Assert.Equal((true, "Photos"), PublicLinks.OpenMetadata(access, linkId, folder, opened.SealedMetadata.Span));
        }

        // Browsing: the linked folder and below; nothing beside it, and no other version.
        Task<ListLinkFolderResponse> List(Guid f, string session) => Links.ListLinkFolderAsync(new ListLinkFolderRequest { LinkSession = session, FolderId = IdOf(f) }, Anonymous(), cancellationToken: Ct).ResponseAsync;
        Assert.Equal([sub], (await List(folder, opened.LinkSession)).Nodes.Select(n => FromId(n.NodeId)));
        var listed = (await List(sub, opened.LinkSession)).Nodes.Single();
        Assert.Equal((inside.Node, false), (FromId(listed.NodeId), listed.EncName.IsEmpty));
        Assert.Equal(StatusCode.NotFound, await Status(() => List(outsideFolder, opened.LinkSession)));
        Assert.Equal(StatusCode.NotFound, await Status(() => List(ownerRoot, opened.LinkSession)));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => List(folder, "x")));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => List(folder, new string('A', 43))));

        GetLinkDownloadTicketsRequest Tickets(Guid version, TestChunk chunk, string session)
        {
            var r = new GetLinkDownloadTicketsRequest { LinkSession = session, VersionId = IdOf(version) };
            r.ChunkIds.Add(ByteString.CopyFrom(chunk.Id));
            return r;
        }

        var tickets = await Links.GetLinkDownloadTicketsAsync(Tickets(inside.Version, chunks[0], opened.LinkSession), Anonymous(), cancellationToken: Ct);
        Assert.NotEmpty(tickets.Ranges);
        Assert.NotEmpty(tickets.ManifestRoot);
        Assert.Equal(StatusCode.NotFound, await Status(() => Links.GetLinkDownloadTicketsAsync(Tickets(outside.Version, outsideChunks[0], opened.LinkSession), Anonymous(), cancellationToken: Ct).ResponseAsync));
        var bytes = tickets.Ranges.Sum(r => (long)r.Length);
        Assert.Equal(bytes, await ScalarOf<long>("SELECT link_bytes FROM usage_daily WHERE account_id = @a", ("a", owner.AccountId)));

        // The owner sees opens in the log, coarsely (a network, a kind of client), with the bytes; others see nothing.
        var log = await Links.GetLinkAccessLogAsync(new GetLinkAccessLogRequest { LinkId = link.LinkId }, ownerAuth, cancellationToken: Ct);
        Assert.Equal(("203.0.113.0/24", "browser", (ulong)bytes), (log.Entries.Single().IpPrefix, log.Entries.Single().UserAgentClass, log.Entries.Single().Bytes));
        Assert.Equal(StatusCode.NotFound, await Status(() => Links.GetLinkAccessLogAsync(new GetLinkAccessLogRequest { LinkId = link.LinkId }, otherAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(1UL, (await Links.ListLinksAsync(new ListLinksRequest(), ownerAuth, cancellationToken: Ct)).Links.Single().Opens);
        Assert.Empty((await Links.ListLinksAsync(new ListLinksRequest(), otherAuth, cancellationToken: Ct)).Links);

        // Expiry, then revocation: the link and its sessions stop at once.
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Links.UpdateLinkAsync(new UpdateLinkRequest { LinkId = link.LinkId, ExpiresUnixSeconds = Now - 1 }, ownerAuth, cancellationToken: Ct).ResponseAsync));
        await Links.UpdateLinkAsync(new UpdateLinkRequest { LinkId = link.LinkId, ExpiresUnixSeconds = Now + 60 }, ownerAuth, cancellationToken: Ct);
        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(linkId, auth)));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => List(folder, opened.LinkSession)));
        await Links.UpdateLinkAsync(new UpdateLinkRequest { LinkId = link.LinkId, ExpiresUnixSeconds = 0 }, ownerAuth, cancellationToken: Ct);
        var again = await OpenAsync(linkId, auth);
        Assert.Equal(StatusCode.NotFound, await Status(() => Links.RevokeLinkAsync(new RevokeLinkRequest { LinkId = link.LinkId }, otherAuth, cancellationToken: Ct).ResponseAsync));
        await Links.RevokeLinkAsync(new RevokeLinkRequest { LinkId = link.LinkId }, ownerAuth, cancellationToken: Ct);
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => List(folder, again.LinkSession)));
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(linkId, auth)));
        Assert.Equal(StatusCode.NotFound, await Status(() => Links.GetLinkInfoAsync(new GetLinkInfoRequest { LinkId = link.LinkId }, Anonymous(), cancellationToken: Ct).ResponseAsync));

        // A link to something in trash doesn't open.
        var (fileLink, fileSecret, fileRecord) = NewLink(outside.Node, folder: false);
        await Links.CreateLinkAsync(fileLink, ownerAuth, cancellationToken: Ct);
        await OpenAsync(FromId(fileLink.LinkId), AuthOf(fileSecret, fileRecord));
        var seq = await ScalarOf<long>("SELECT seq FROM nodes WHERE account_id = @a AND node_id = @n", ("a", owner.AccountId), ("n", outside.Node));
        await CommittedAsync(ownerAuth, new Operation { Delete = new DeleteNode { NodeId = IdOf(outside.Node), BaseSeq = (ulong)seq } });
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(FromId(fileLink.LinkId), AuthOf(fileSecret, fileRecord))));

        // LinkAuth, link sessions and the secret never reach the server's logs.
        var records = _factory.Services.GetFakeLogCollector().GetSnapshot();
        LogLeakDetector.AssertNoLeaks(records,
        [
            Convert.ToBase64String(auth), Convert.ToHexString(auth), opened.LinkSession, again.LinkSession, secret.ToFragment().TrimStart('#'),
        ]);
    }

    [Fact]
    public async Task Password_links_publish_their_parameters_guesses_are_limited_and_admins_can_take_links_down()
    {
        var (owner, ownerAuth, ownerRoot) = await NamespaceUserAsync("pw-link@example.com");
        var folder = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, ownerRoot);
        var (create, secret, record) = NewLink(folder, folder: true, password: "correct horse");
        var link = (await Links.CreateLinkAsync(create, ownerAuth, cancellationToken: Ct)).Link;
        var linkId = FromId(link.LinkId);
        Assert.True(link.PasswordProtected);
        var info = await Links.GetLinkInfoAsync(new GetLinkInfoRequest { LinkId = link.LinkId }, Anonymous(), cancellationToken: Ct);
        Assert.Equal((Convert.ToHexString(record.PasswordSalt!), (uint)record.PasswordKdf!.MemoryKiB, 1U), (Convert.ToHexString(info.Password.Salt.Span), info.Password.MemoryKib, info.Password.Parallelism));
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(linkId, AuthOf(secret, record, "wrong horse"))));
        var oldSession = (await OpenAsync(linkId, AuthOf(secret, record, "correct horse"))).LinkSession;

        // Guessing is limited per network (30 a minute) and per link (60 a minute, so many networks can't share the work).
        await using (var limited = Abuse())
        {
            Task<StatusCode> Guess(byte[] auth, string ip) => Status(() => limited.Links.OpenLinkAsync(new OpenLinkRequest { LinkId = link.LinkId, LinkAuth = ByteString.CopyFrom(auth) }, Anonymous(ip), cancellationToken: Ct).ResponseAsync);
            for (var i = 0; i < 29; i++)
            {
                Assert.Equal(StatusCode.NotFound, await Guess(new byte[32], "198.51.100.9"));
            }

            Assert.Equal(StatusCode.NotFound, await Guess(new byte[32], "198.51.100.9"));
            Assert.Equal(StatusCode.ResourceExhausted, await Guess(AuthOf(secret, record, "correct horse"), "198.51.100.9"));
            for (var i = 0; i < 30; i++)
            {
                await Guess(new byte[32], $"198.51.{i}.1");
            }

            Assert.Equal(StatusCode.ResourceExhausted, await Guess(new byte[32], "192.0.2.200"));
        }

        // A new secret (here: the password removed) ends the old URL.
        var (fresh, freshSecret, freshRecord) = NewLink(folder, folder: true);
        using (var key = NodeKey.Create(folder, NodeKind.Folder))
        {
            var (rec, sec) = PublicLinks.Create(key, linkId);
            using var acc = PublicLinks.Derive(sec, rec, null);
            await Links.UpdateLinkAsync(new UpdateLinkRequest
            {
                LinkId = link.LinkId,
                NewSecret = new NewLinkSecret { WrappedNodeKey = ByteString.CopyFrom(rec.WrappedNodeKey), AuthHash = ByteString.CopyFrom(rec.AuthVerifier), SealedMetadata = ByteString.CopyFrom(PublicLinks.SealMetadata(acc, linkId, folder, true, "Photos")) },
            }, ownerAuth, cancellationToken: Ct);
            Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(linkId, AuthOf(secret, record, "correct horse"), "192.0.2.1")));
            Assert.Equal(StatusCode.Unauthenticated, await Status(() => Links.ListLinkFolderAsync(new ListLinkFolderRequest { LinkSession = oldSession, FolderId = link.NodeId }, Anonymous("192.0.2.1"), cancellationToken: Ct).ResponseAsync));
            await OpenAsync(linkId, acc.Auth.ToArray(), "192.0.2.1");
            Assert.Null((await Links.GetLinkInfoAsync(new GetLinkInfoRequest { LinkId = link.LinkId }, Anonymous("192.0.2.1"), cancellationToken: Ct)).Password);

            // An operator takes it down (support can't); the reason is audited; it no longer opens.
            var support = await NewAdminAsync(AdminRole.Support);
            var op = await NewAdminAsync(AdminRole.Operator);
            Assert.Equal(StatusCode.PermissionDenied, await Status(() => Admin.TakedownLinkAsync(new TakedownLinkRequest { LinkId = link.LinkId, Reason = "phishing" }, AdminBearer(support.Session), cancellationToken: Ct).ResponseAsync));
            Assert.Equal(StatusCode.InvalidArgument, await Status(() => Admin.TakedownLinkAsync(new TakedownLinkRequest { LinkId = link.LinkId, Reason = " " }, AdminBearer(op.Session), cancellationToken: Ct).ResponseAsync));
            Assert.Equal(StatusCode.NotFound, await Status(() => Admin.TakedownLinkAsync(new TakedownLinkRequest { LinkId = IdOf(Guid.CreateVersion7()), Reason = "phishing" }, AdminBearer(op.Session), cancellationToken: Ct).ResponseAsync));
            await Admin.TakedownLinkAsync(new TakedownLinkRequest { LinkId = link.LinkId, Reason = "phishing" }, AdminBearer(op.Session), cancellationToken: Ct);
            Assert.Equal(1L, await AuditCount("links.takedown"));
            Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(linkId, acc.Auth.ToArray(), "192.0.2.1")));
            Assert.NotEqual(0L, (await Links.ListLinksAsync(new ListLinksRequest(), ownerAuth, cancellationToken: Ct)).Links.Single().TakenDownUnixSeconds);
        }

        _ = (fresh, freshSecret, freshRecord);
    }
}

/// <summary>Browsers reach the link and admin services over gRPC-Web from the web host's origin, and nothing else (F-6.7, D-55).</summary>
public sealed partial class SignInTests
{
    [Fact]
    public async Task Browsers_reach_links_over_grpc_web_from_the_web_origin_only()
    {
        await using var host = new AbuseHost(Factory(new Dictionary<string, string?> { ["Web:Origins:0"] = "https://web.example.com" }));
        using var http = host.Factory.CreateClient();

        HttpRequestMessage Call(string path, string origin)
        {
            var body = new byte[5 + 18];
            body[4] = 18;
            body[5] = 0x0a;
            body[6] = 16;
            body[7] = 1; // a link ID that doesn't exist
            var r = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = new ByteArrayContent(body) };
            r.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc-web+proto");
            r.Headers.Add("x-grpc-web", "1");
            r.Headers.Add("Origin", origin);
            return r;
        }

        // An unknown link: a gRPC-Web reply whose status is NOT_FOUND, readable by the web origin.
        using (var reply = await http.SendAsync(Call("/datasynx.sharing.v1.LinkService/GetLinkInfo", "https://web.example.com"), Ct))
        {
            Assert.Equal(System.Net.HttpStatusCode.OK, reply.StatusCode);
            Assert.StartsWith("application/grpc-web", reply.Content.Headers.ContentType?.MediaType, StringComparison.Ordinal);
            Assert.Equal("https://web.example.com", reply.Headers.GetValues("Access-Control-Allow-Origin").Single());
            var status = reply.Headers.TryGetValues("grpc-status", out var s) ? s.Single() : System.Text.Encoding.ASCII.GetString(await reply.Content.ReadAsByteArrayAsync(Ct));
            Assert.Contains("5", status, StringComparison.Ordinal);
        }

        // Another origin gets no CORS grant, so its browser can't read the reply.
        using (var reply = await http.SendAsync(Call("/datasynx.sharing.v1.LinkService/GetLinkInfo", "https://evil.example.net"), Ct))
        {
            Assert.False(reply.Headers.Contains("Access-Control-Allow-Origin"));
        }

        // A preflight from the web origin is allowed; the namespace service doesn't speak gRPC-Web at all.
        using var preflight = new HttpRequestMessage(HttpMethod.Options, new Uri("/datasynx.sharing.v1.LinkService/OpenLink", UriKind.Relative));
        preflight.Headers.Add("Origin", "https://web.example.com");
        preflight.Headers.Add("Access-Control-Request-Method", "POST");
        preflight.Headers.Add("Access-Control-Request-Headers", "content-type,x-grpc-web");
        using (var reply = await http.SendAsync(preflight, Ct))
        {
            Assert.Equal("https://web.example.com", reply.Headers.GetValues("Access-Control-Allow-Origin").Single());
        }

        using (var reply = await http.SendAsync(Call("/datasynx.namespace.v1.NamespaceService/GetSnapshot", "https://web.example.com"), Ct))
        {
            Assert.False(reply.IsSuccessStatusCode && reply.Content.Headers.ContentType?.MediaType?.StartsWith("application/grpc-web", StringComparison.Ordinal) == true
                && reply.Headers.Contains("Access-Control-Allow-Origin"));
        }
    }
}

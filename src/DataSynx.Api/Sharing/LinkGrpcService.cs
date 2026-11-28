using System.Globalization;
using DataSynx.Api.Accounts;
using DataSynx.Api.Nodes;
using DataSynx.Api.Transfers;
using DataSynx.Core.Crypto;
using DataSynx.Data.Nodes;
using DataSynx.Data.Transfers;
using DataSynx.Protocol.Sharing.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Npgsql;
using NpgsqlTypes;

namespace DataSynx.Api.Sharing;

/// <summary>
/// gRPC <c>LinkService</c> (F-6.7, encryption.md §6.2). The server keeps SHA-256(LinkAuth), the node key wrapped under
/// LinkKEK and the client-sealed metadata, and can open none of them: each needs the secret in the URL fragment, which
/// browsers never send. Managing links needs an account; opening one is anonymous, rate-limited per network and per link,
/// and gives a short-lived link session for browsing and downloading the linked subtree.
/// <para>
/// Link secrets never reach logs: LinkAuth and link sessions travel only in request bodies (never URLs or headers), and
/// sessions are stored as hashes. Unknown, expired, revoked and taken-down links, and a wrong LinkAuth, all look the same.
/// </para>
/// </summary>
[Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
public sealed partial class LinkGrpcService(NpgsqlDataSource db, RateLimiter limits, TransferCoordinator transfers, TimeProvider time, ILogger<LinkGrpcService> logger, Microsoft.Extensions.Options.IOptions<AppOptions> app) : LinkService.LinkServiceBase
{
    /// <summary>Where links open: the web host (<c>App:PublicBaseUrl</c>), without a trailing slash.</summary>
    private string OpenAddress => app.Value.PublicBaseUrl is { } u ? u.GetLeftPart(UriPartial.Path).TrimEnd('/') : string.Empty;

    /// <summary>How long a link session lasts.</summary>
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(1);

    private const int MaxChunkIds = 10_000;
    private const int MaxPages = 64;

    // ---- Managing links (account) ----

    /// <inheritdoc />
    public override async Task<CreateLinkResponse> CreateLink(CreateLinkRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var ct = context.CancellationToken;
        await limits.HitAsync("link.account", caller.ToString("N"), ct).ConfigureAwait(false);
        var linkId = Ids.Parse(request.LinkId, "link_id");
        var nodeId = Ids.Parse(request.NodeId, "node_id");
        var now = time.GetUtcNow();
        var (owner, via) = (caller, (Guid?)null);
        if (request.Scope is { ShareId.Length: > 0 })
        {
            // A link through a share needs the share's re-share right, and covers only what the share does.
            var shareId = Ids.Parse(request.Scope.ShareId, "scope.share_id");
            await using var share = db.CreateCommand($"SELECT owner_account_id, node_id FROM shares WHERE share_id = @s AND recipient_account_id = @me AND status = 3 AND can_reshare AND (expires_at IS NULL OR expires_at > @now) AND {ShareScopes.NotPaused}");
            share.Parameters.AddWithValue("s", shareId);
            share.Parameters.AddWithValue("me", caller);
            share.Parameters.AddWithValue("now", now);
            await using var r = await share.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false))
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "You can't share that share onward."));
            }

            var access = new NamespaceAccess(r.GetGuid(0), r.GetGuid(1), ScopeRole.Viewer, shareId);
            if (!await ShareScopes.CoversNodeAsync(db, access, nodeId, ct).ConfigureAwait(false))
            {
                throw new RpcException(new Status(StatusCode.NotFound, "No such file or folder."));
            }

            (owner, via) = (access.Owner, shareId);
        }

        var node = await NamespaceReader.NodeAsync(db, owner, nodeId, ct).ConfigureAwait(false);
        if (node is not { Kind: 1 or 2, ParentId: not null })
        {
            throw new RpcException(new Status(node is null ? StatusCode.NotFound : StatusCode.FailedPrecondition, node is null ? "No such file or folder." : "The root folder and mounts can't be linked."));
        }

        var secret = Secret(request.WrappedNodeKey, request.AuthHash, request.Password, request.SealedMetadata);
        var expires = Expiry(request.ExpiresUnixSeconds, now);
        try
        {
            await using var cmd = db.CreateCommand("""
                INSERT INTO links (link_id, owner_account_id, node_id, created_by, via_share_id, wrapped_node_key, key_generation, auth_hash,
                                   password_salt, password_memory_kib, password_iterations, download_only, sealed_metadata, created_at, expires_at)
                VALUES (@l, @o, @n, @me, @via, @key, @g, @auth, @salt, @mem, @it, @dl, @meta, @now, @exp)
                """);
            cmd.Parameters.AddWithValue("l", linkId);
            cmd.Parameters.AddWithValue("o", owner);
            cmd.Parameters.AddWithValue("n", nodeId);
            cmd.Parameters.AddWithValue("me", caller);
            cmd.Parameters.Add(new NpgsqlParameter<Guid?>("via", via) { NpgsqlDbType = NpgsqlDbType.Uuid });
            cmd.Parameters.AddWithValue("g", node.KeyGeneration);
            cmd.Parameters.AddWithValue("dl", request.DownloadOnly);
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("exp", expires) { NpgsqlDbType = NpgsqlDbType.TimestampTz });
            secret.AddTo(cmd);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, "That link ID is taken."));
        }

        return new CreateLinkResponse { Link = await LinkAsync(caller, linkId, ct).ConfigureAwait(false), OpenAddress = OpenAddress };
    }

    /// <inheritdoc />
    public override async Task<ListLinksResponse> ListLinks(ListLinksRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var size = PageSize(request.PageSize, 100, 500);
        var where = "(owner_account_id = @me OR created_by = @me)";
        List<(string, object)> args = [("me", caller), ("limit", size + 1)];
        if (Ids.Optional(request.NodeId, "node_id") is { } node)
        {
            where += " AND node_id = @node";
            args.Add(("node", node));
        }

        if (request.PageToken.Length > 0)
        {
            var (at, after) = ParseToken(request.PageToken, "l1");
            where += " AND (created_at, link_id) < (@at, @after)";
            args.Add(("at", at));
            args.Add(("after", after));
        }

        var page = await LinksAsync(where + " ORDER BY created_at DESC, link_id DESC LIMIT @limit", args, context.CancellationToken).ConfigureAwait(false);
        var response = new ListLinksResponse { OpenAddress = OpenAddress };
        response.Links.AddRange(page.Take(size).Select(l => l.Link));
        if (page.Count > size)
        {
            response.NextPageToken = Token("l1", page[size - 1].CreatedAt, page[size - 1].Id);
        }

        return response;
    }

    /// <inheritdoc />
    public override async Task<UpdateLinkResponse> UpdateLink(UpdateLinkRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var ct = context.CancellationToken;
        var linkId = Ids.Parse(request.LinkId, "link_id");
        await limits.HitAsync("link.account", caller.ToString("N"), ct).ConfigureAwait(false);
        await using var c = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ManagedAsync(c, tx, linkId, caller, ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        if (request.HasExpiresUnixSeconds)
        {
            await ExecAsync(c, tx, "UPDATE links SET expires_at = @exp WHERE link_id = @l", ct, ("l", linkId), ("exp", (object?)Expiry(request.ExpiresUnixSeconds, now) ?? DBNull.Value)).ConfigureAwait(false);
        }

        if (request.HasDownloadOnly)
        {
            await ExecAsync(c, tx, "UPDATE links SET download_only = @dl WHERE link_id = @l", ct, ("l", linkId), ("dl", request.DownloadOnly)).ConfigureAwait(false);
        }

        if (request.NewSecret is { } fresh)
        {
            // A new secret (a password added, changed or removed): the old URL stops working, and so do its sessions.
            var secret = Secret(fresh.WrappedNodeKey, fresh.AuthHash, fresh.Password, fresh.SealedMetadata);
            // The client wraps the node's current key, so the link follows the node's current generation (after a re-key).
            await using (var cmd = new NpgsqlCommand("""
                UPDATE links SET wrapped_node_key = @key, auth_hash = @auth, password_salt = @salt, password_memory_kib = @mem, password_iterations = @it, sealed_metadata = @meta,
                    key_generation = (SELECT n.key_generation FROM nodes n WHERE n.account_id = links.owner_account_id AND n.node_id = links.node_id)
                WHERE link_id = @l
                """, c, tx))
            {
                cmd.Parameters.AddWithValue("l", linkId);
                secret.AddTo(cmd);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await ExecAsync(c, tx, "DELETE FROM link_sessions WHERE link_id = @l", ct, ("l", linkId)).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new UpdateLinkResponse { Link = await LinkAsync(caller, linkId, ct).ConfigureAwait(false) };
    }

    /// <inheritdoc />
    public override async Task<RevokeLinkResponse> RevokeLink(RevokeLinkRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var ct = context.CancellationToken;
        var linkId = Ids.Parse(request.LinkId, "link_id");
        await using var c = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ManagedAsync(c, tx, linkId, caller, ct).ConfigureAwait(false);
        await ExecAsync(c, tx, "UPDATE links SET revoked_at = coalesce(revoked_at, @now) WHERE link_id = @l", ct, ("l", linkId), ("now", time.GetUtcNow())).ConfigureAwait(false);
        await ExecAsync(c, tx, "DELETE FROM link_sessions WHERE link_id = @l", ct, ("l", linkId)).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new RevokeLinkResponse();
    }

    /// <inheritdoc />
    public override async Task<GetLinkAccessLogResponse> GetLinkAccessLog(GetLinkAccessLogRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var ct = context.CancellationToken;
        var linkId = Ids.Parse(request.LinkId, "link_id");
        var size = PageSize(request.PageSize, 100, 500);
        await using (var c = await db.OpenConnectionAsync(ct).ConfigureAwait(false))
        await using (var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            await ManagedAsync(c, tx, linkId, caller, ct).ConfigureAwait(false);
        }

        var where = "link_id = @l";
        List<(string, object)> args = [("l", linkId), ("limit", size + 1)];
        if (request.PageToken.Length > 0)
        {
            var parts = request.PageToken.Split('.');
            if (parts.Length != 2 || parts[0] != "a1" || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var afterId))
            {
                throw Invalid("Bad page_token.");
            }

            where += " AND id < @after";
            args.Add(("after", afterId));
        }

        await using var cmd = db.CreateCommand($"SELECT id, at, ip_prefix, user_agent_class, bytes FROM link_access_log WHERE {where} ORDER BY id DESC LIMIT @limit");
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        var response = new GetLinkAccessLogResponse();
        var ids = new List<long>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(r.GetInt64(0));
            response.Entries.Add(new LinkAccess
            {
                AtUnixSeconds = r.GetFieldValue<DateTimeOffset>(1).ToUnixTimeSeconds(),
                IpPrefix = r.IsDBNull(2) ? string.Empty : r.GetString(2),
                UserAgentClass = r.GetString(3),
                Bytes = (ulong)r.GetInt64(4),
            });
        }

        if (response.Entries.Count > size)
        {
            response.Entries.RemoveAt(size);
            response.NextPageToken = string.Create(CultureInfo.InvariantCulture, $"a1.{ids[size - 1]}");
        }

        return response;
    }

    // ---- Opening links (anonymous) ----

    /// <inheritdoc />
    [AllowAnonymous]
    public override async Task<GetLinkInfoResponse> GetLinkInfo(GetLinkInfoRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ct = context.CancellationToken;
        await limits.HitAsync("link-info.ip", ClientNetwork.LimitKey(ClientNetwork.Address(context.GetHttpContext())), ct).ConfigureAwait(false);
        var linkId = Ids.Parse(request.LinkId, "link_id");
        await using var cmd = db.CreateCommand($"SELECT password_salt, password_memory_kib, password_iterations FROM links l WHERE l.link_id = @l AND {Live}");
        cmd.Parameters.AddWithValue("l", linkId);
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            throw NoSuchLink();
        }

        return r.IsDBNull(0)
            ? new GetLinkInfoResponse()
            : new GetLinkInfoResponse { Password = new LinkPassword { Salt = ByteString.CopyFrom((byte[])r[0]), MemoryKib = (uint)r.GetInt32(1), Iterations = (uint)r.GetInt32(2), Parallelism = 1 } };
    }

    /// <inheritdoc />
    [AllowAnonymous]
    public override async Task<ReportLinkResponse> ReportLink(ReportLinkRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var ct = context.CancellationToken;
        var address = ClientNetwork.Address(context.GetHttpContext());
        await limits.HitAsync("link-report.ip", ClientNetwork.LimitKey(address), ct).ConfigureAwait(false);
        var linkId = Ids.Parse(request.LinkId, "link_id");
        if (request.Reason is < LinkReportReason.Malware or > LinkReportReason.Other)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Choose what's wrong with the link."));
        }

        var details = request.Details.Trim();
        if (details.Length > 1000)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Keep the details to 1000 characters."));
        }

        await limits.HitAsync("link-report.link", linkId.ToString("N"), ct).ConfigureAwait(false);
        await using var cmd = db.CreateCommand("""
            INSERT INTO link_reports (link_id, reason, details, network, created_at)
            SELECT link_id, @r, @d, @ip, @now FROM links WHERE link_id = @l
            """);
        cmd.Parameters.AddWithValue("l", linkId);
        cmd.Parameters.AddWithValue("r", (short)request.Reason);
        cmd.Parameters.AddWithValue("d", details);
        cmd.Parameters.Add(new NpgsqlParameter<string?>("ip", ClientNetwork.AuditPrefix(address)) { NpgsqlDbType = NpgsqlDbType.Text });
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            throw NoSuchLink();
        }

        LogReported(logger, linkId, (int)request.Reason);
        return new ReportLinkResponse();
    }

    /// <inheritdoc />
    [AllowAnonymous]
    public override async Task<OpenLinkResponse> OpenLink(OpenLinkRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ct = context.CancellationToken;
        var http = context.GetHttpContext();
        var address = ClientNetwork.Address(http);
        await limits.HitAsync("link-open.ip", ClientNetwork.LimitKey(address), ct).ConfigureAwait(false);
        var linkId = Ids.Parse(request.LinkId, "link_id");
        await limits.HitAsync("link-open.link", linkId.ToString("N"), ct).ConfigureAwait(false);
        if (request.LinkAuth.Length != 32)
        {
            throw NoSuchLink();
        }

        var now = time.GetUtcNow();
        var presented = Sha256.Hash(request.LinkAuth.Span).AsSpan().ToArray();
        await using var c = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        Guid owner, nodeId;
        byte[] wrapped, metadata;
        bool downloadOnly;
        await using (var cmd = new NpgsqlCommand($"SELECT owner_account_id, node_id, wrapped_node_key, sealed_metadata, download_only, auth_hash FROM links l WHERE l.link_id = @l AND {Live} FOR UPDATE", c, tx))
        {
            cmd.Parameters.AddWithValue("l", linkId);
            cmd.Parameters.AddWithValue("now", now);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false) || !ConstantTime.Equals((byte[])r[5], presented))
            {
                throw NoSuchLink();
            }

            (owner, nodeId, wrapped, metadata, downloadOnly) = (r.GetGuid(0), r.GetGuid(1), (byte[])r[2], (byte[])r[3], r.GetBoolean(4));
        }

        var node = await NamespaceReader.NodeAsync(db, owner, nodeId, ct).ConfigureAwait(false) ?? throw NoSuchLink(); // in trash or gone

        long accessId;
        await using (var log = new NpgsqlCommand("INSERT INTO link_access_log (link_id, at, ip_prefix, user_agent_class) VALUES (@l, @now, @ip, @ua) RETURNING id", c, tx))
        {
            log.Parameters.AddWithValue("l", linkId);
            log.Parameters.AddWithValue("now", now);
            log.Parameters.Add(new NpgsqlParameter<string?>("ip", ClientNetwork.AuditPrefix(address)) { NpgsqlDbType = NpgsqlDbType.Text });
            log.Parameters.AddWithValue("ua", UserAgentClass(http.Request.Headers.UserAgent.ToString()));
            accessId = (long)(await log.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }

        var token = SecureRandom.GetBytes(32);
        await ExecAsync(c, tx, "INSERT INTO link_sessions (token_hash, link_id, access_id, expires_at) VALUES (@h, @l, @a, @exp)", ct,
            ("h", Sha256.Hash(token).AsSpan().ToArray()), ("l", linkId), ("a", accessId), ("exp", now + SessionLifetime)).ConfigureAwait(false);
        await ExecAsync(c, tx, "UPDATE links SET opens = opens + 1 WHERE link_id = @l", ct, ("l", linkId)).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new OpenLinkResponse
        {
            LinkSession = Convert.ToBase64String(token).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            LinkSessionExpiresUnixSeconds = (now + SessionLifetime).ToUnixTimeSeconds(),
            WrappedNodeKey = ByteString.CopyFrom(wrapped),
            SealedMetadata = ByteString.CopyFrom(metadata),
            DownloadOnly = downloadOnly,
            Node = NamespaceGrpcService.ToProto(node with { ParentId = null, EncName = null, NameIndex = null, WrappedKey = null }),
        };
    }

    /// <inheritdoc />
    [AllowAnonymous]
    public override async Task<ListLinkFolderResponse> ListLinkFolder(ListLinkFolderRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ct = context.CancellationToken;
        var session = await SessionAsync(request.LinkSession, context).ConfigureAwait(false);
        var folder = Ids.Parse(request.FolderId, "folder_id");
        var size = PageSize(request.PageSize, 200, 1000);
        if (!await ShareScopes.CoversNodeAsync(db, session.Access, folder, ct).ConfigureAwait(false) || await NamespaceReader.NodeAsync(db, session.Access.Owner, folder, ct).ConfigureAwait(false) is not { Kind: 1 })
        {
            throw new RpcException(new Status(StatusCode.NotFound, "No such folder."));
        }

        Guid? after = null;
        if (request.PageToken.Length > 0)
        {
            after = Guid.TryParseExact(request.PageToken, "N", out var g) ? g : throw Invalid("Bad page_token.");
        }

        var page = await NamespaceReader.ChildrenAsync(db, session.Access.Owner, folder, after, size, ct).ConfigureAwait(false);
        var response = new ListLinkFolderResponse { NextPageToken = page.NextAfter?.ToString("N") ?? string.Empty };
        response.Nodes.AddRange(page.Nodes.Select(NamespaceGrpcService.ToProto));
        return response;
    }

    /// <inheritdoc />
    [AllowAnonymous]
    public override async Task<GetLinkDownloadTicketsResponse> GetLinkDownloadTickets(GetLinkDownloadTicketsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ct = context.CancellationToken;
        var session = await SessionAsync(request.LinkSession, context).ConfigureAwait(false);
        var owner = session.Access.Owner;
        var versionId = Ids.Parse(request.VersionId, "version_id");
        if (request.ChunkIds.Count > MaxChunkIds || request.ManifestPages.Count > MaxPages)
        {
            throw Invalid($"At most {MaxChunkIds} chunks and {MaxPages} manifest pages per call.");
        }

        // Only a current version of a live file inside the link.
        Guid? nodeId;
        await using (var cmd = db.CreateCommand("SELECT node_id FROM nodes WHERE account_id = @a AND current_version_id = @v AND deleted_at IS NULL"))
        {
            cmd.Parameters.AddWithValue("a", owner);
            cmd.Parameters.AddWithValue("v", versionId);
            nodeId = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid?;
        }

        if (nodeId is not { } node || !await ShareScopes.CoversNodeAsync(db, session.Access, node, ct).ConfigureAwait(false))
        {
            throw new RpcException(new Status(StatusCode.NotFound, "No such version."));
        }

        var response = new GetLinkDownloadTicketsResponse
        {
            ManifestRoot = ByteString.CopyFrom(await NamespaceReader.ManifestRootAsync(db, owner, versionId, ct).ConfigureAwait(false) ?? []),
        };
        try
        {
            if (request.ChunkIds.Count > 0)
            {
                var chunks = request.ChunkIds.Select(b => b.Length == 32 ? b.ToByteArray() : throw Invalid("A chunk ID is 32 bytes.")).ToList();
                response.Ranges.AddRange(await transfers.PlanDownloadsAsync(owner, versionId, chunks, ct, throughLink: true).ConfigureAwait(false));
                await ExecAsync(null, null, "UPDATE link_access_log SET bytes = bytes + @b WHERE id = @id", ct, ("b", response.Ranges.Sum(r => (long)r.Length)), ("id", session.AccessId)).ConfigureAwait(false);
            }

            if (request.ManifestPages.Count > 0)
            {
                var wanted = request.ManifestPages.Distinct().Select(i => i <= int.MaxValue ? (int)i : throw Invalid("Page index out of range.")).ToList();
                var pages = await TransferLedger.PagesAsync(db, owner, versionId, wanted, ct).ConfigureAwait(false);
                if (pages.Count != wanted.Count || pages.Any(p => !p.Verified))
                {
                    throw new RpcException(new Status(StatusCode.NotFound, "No such manifest page."));
                }

                foreach (var page in pages)
                {
                    var store = await transfers.StoreAsync(page.StoreId, ct).ConfigureAwait(false);
                    response.ManifestPageTickets.Add(new Protocol.Transfer.V1.ManifestPageTicket { Index = (uint)page.Index, Ticket = await TransferCoordinator.DownloadTicketAsync(store, page.ObjectKey, null, ct).ConfigureAwait(false) });
                }
            }
        }
        catch (TransferRefusedException e)
        {
            throw new RpcException(new Status(e.Reason == TransferRefusal.NotFound ? StatusCode.NotFound : StatusCode.FailedPrecondition, e.Message));
        }
        catch (Storage.Registry.StoreUnavailableException)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Storage is unavailable right now; try again later."));
        }

        return response;
    }

    // ---- Helpers ----

    /// <summary>
    /// A link that can be opened: not expired, revoked or taken down, and whose owner isn't suspended or leaving. Links
    /// are paused, not ended, while their owner or maker (or whoever granted the share a link goes through) waits to be
    /// deleted (F-3.9): keeping the account brings them back.
    /// </summary>
    private const string Live = """
        l.revoked_at IS NULL AND l.taken_down_at IS NULL AND (l.expires_at IS NULL OR l.expires_at > @now)
        AND EXISTS (SELECT 1 FROM accounts o WHERE o.id = l.owner_account_id AND o.suspended_at IS NULL AND o.deletion_requested_at IS NULL)
        AND EXISTS (SELECT 1 FROM accounts m WHERE m.id = l.created_by AND m.deletion_requested_at IS NULL)
        AND (l.via_share_id IS NULL OR EXISTS (SELECT 1 FROM shares s JOIN accounts g ON g.id = s.granter_account_id
                                               WHERE s.share_id = l.via_share_id AND s.status = 3 AND s.can_reshare AND (s.expires_at IS NULL OR s.expires_at > @now)
                                                 AND g.deletion_requested_at IS NULL))
        AND l.key_generation = (SELECT n.key_generation FROM nodes n WHERE n.account_id = l.owner_account_id AND n.node_id = l.node_id)
        """;

    private static RpcException NoSuchLink() => new(new Status(StatusCode.NotFound, "This link doesn't exist or has ended."));

    private sealed record LinkSession(NamespaceAccess Access, long AccessId);

    /// <summary>A live link session: its link must still be live too, so revoking a link ends its sessions at once.</summary>
    private async Task<LinkSession> SessionAsync(string token, ServerCallContext context)
    {
        await limits.HitAsync("link-browse.ip", ClientNetwork.LimitKey(ClientNetwork.Address(context.GetHttpContext())), context.CancellationToken).ConfigureAwait(false);
        byte[] raw;
        try
        {
            raw = token.Length == 43 ? Convert.FromBase64String(token.Replace('-', '+').Replace('_', '/') + "=") : [];
        }
        catch (FormatException)
        {
            raw = [];
        }

        if (raw.Length != 32)
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "The link session has ended: open the link again."));
        }

        await using var cmd = db.CreateCommand($"""
            SELECT l.owner_account_id, l.node_id, s.access_id FROM link_sessions s JOIN links l ON l.link_id = s.link_id
            WHERE s.token_hash = @h AND s.expires_at > @now AND {Live}
            """);
        cmd.Parameters.AddWithValue("h", Sha256.Hash(raw).AsSpan().ToArray());
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        await using var r = await cmd.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(context.CancellationToken).ConfigureAwait(false)
            ? new LinkSession(new NamespaceAccess(r.GetGuid(0), r.GetGuid(1), ScopeRole.Viewer, null), r.GetInt64(2))
            : throw new RpcException(new Status(StatusCode.Unauthenticated, "The link session has ended: open the link again."));
    }

    /// <summary>A link the caller may manage: they own its node, or made it.</summary>
    private static async Task ManagedAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid linkId, Guid caller, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM links WHERE link_id = @l AND (owner_account_id = @me OR created_by = @me) FOR UPDATE", c, tx);
        cmd.Parameters.AddWithValue("l", linkId);
        cmd.Parameters.AddWithValue("me", caller);
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
        {
            throw new RpcException(new Status(StatusCode.NotFound, "No such link."));
        }
    }

    /// <summary>The secret-derived parts of a link, checked for shape (the server can't check more).</summary>
    private sealed record SecretParts(byte[] WrappedKey, byte[] AuthHash, LinkPassword? Password, byte[] Metadata)
    {
        public void AddTo(NpgsqlCommand cmd)
        {
            cmd.Parameters.AddWithValue("key", WrappedKey);
            cmd.Parameters.AddWithValue("auth", AuthHash);
            cmd.Parameters.Add(new NpgsqlParameter<byte[]?>("salt", Password?.Salt.ToByteArray()) { NpgsqlDbType = NpgsqlDbType.Bytea });
            cmd.Parameters.Add(new NpgsqlParameter<int?>("mem", Password is null ? null : (int)Password.MemoryKib) { NpgsqlDbType = NpgsqlDbType.Integer });
            cmd.Parameters.Add(new NpgsqlParameter<int?>("it", Password is null ? null : (int)Password.Iterations) { NpgsqlDbType = NpgsqlDbType.Integer });
            cmd.Parameters.AddWithValue("meta", Metadata);
        }
    }

    private static SecretParts Secret(ByteString wrapped, ByteString authHash, LinkPassword? password, ByteString metadata)
    {
        if (wrapped.Length != 61 || wrapped[0] != 1)
        {
            throw Invalid("wrapped_node_key isn't a key-wrap v1 record.");
        }

        if (authHash.Length != 32)
        {
            throw Invalid("auth_hash must be 32 bytes.");
        }

        if (metadata.Length is < 61 or > 1024 || (metadata.Length - 29) % 32 != 0 || metadata[0] != 1)
        {
            throw Invalid("sealed_metadata isn't link metadata v1.");
        }

        if (password is not null && (password.Salt.Length != 16 || password.MemoryKib is < 65536 or > 1048576 || password.Iterations is < 2 or > 10 || password.Parallelism != 1))
        {
            throw Invalid("Link password parameters: a 16-byte salt, 64 MiB–1 GiB, 2–10 passes, one lane.");
        }

        return new SecretParts(wrapped.ToByteArray(), authHash.ToByteArray(), password, metadata.ToByteArray());
    }

    private static DateTimeOffset? Expiry(long unixSeconds, DateTimeOffset now) => unixSeconds switch
    {
        0 => null,
        _ when unixSeconds > now.ToUnixTimeSeconds() && unixSeconds < 253402300799 => DateTimeOffset.FromUnixTimeSeconds(unixSeconds),
        _ => throw Invalid("A link must expire in the future."),
    };

    /// <summary>A coarse class of client for the access log, never the user-agent string itself.</summary>
    internal static string UserAgentClass(string userAgent) =>
        userAgent.Contains("DataSynx", StringComparison.OrdinalIgnoreCase) ? "desktop app"
        : userAgent.Contains("Mozilla", StringComparison.Ordinal) ? "browser"
        : userAgent.Length == 0 ? "unknown" : "other";

    private sealed record Listed(Link Link, DateTimeOffset CreatedAt, Guid Id);

    private async Task<Link> LinkAsync(Guid caller, Guid linkId, CancellationToken ct) =>
        (await LinksAsync("link_id = @l AND (owner_account_id = @me OR created_by = @me)", [("l", linkId), ("me", caller)], ct).ConfigureAwait(false))[0].Link;

    private async Task<List<Listed>> LinksAsync(string where, IEnumerable<(string Name, object Value)> args, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand($"""
            SELECT link_id, node_id, owner_account_id, password_salt IS NOT NULL, download_only, created_at, expires_at, revoked_at, taken_down_at, opens, sealed_metadata,
                   key_generation <> (SELECT n.key_generation FROM nodes n WHERE n.account_id = links.owner_account_id AND n.node_id = links.node_id)
            FROM links WHERE {where}
            """);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        var list = new List<Listed>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            long Seconds(int i) => r.IsDBNull(i) ? 0 : r.GetFieldValue<DateTimeOffset>(i).ToUnixTimeSeconds();
            var created = r.GetFieldValue<DateTimeOffset>(5);
            list.Add(new Listed(new Link
            {
                LinkId = Ids.Of(r.GetGuid(0)),
                NodeId = Ids.Of(r.GetGuid(1)),
                OwnerAccountId = Ids.Of(r.GetGuid(2)),
                PasswordProtected = r.GetBoolean(3),
                DownloadOnly = r.GetBoolean(4),
                CreatedUnixSeconds = created.ToUnixTimeSeconds(),
                ExpiresUnixSeconds = Seconds(6),
                RevokedUnixSeconds = Seconds(7),
                TakenDownUnixSeconds = Seconds(8),
                Opens = (ulong)r.GetInt64(9),
                SealedMetadata = ByteString.CopyFrom((byte[])r[10]),
                NeedsNewSecret = !r.IsDBNull(11) && r.GetBoolean(11),
            }, created, r.GetGuid(0)));
        }

        return list;
    }

    private async Task ExecAsync(NpgsqlConnection? c, NpgsqlTransaction? tx, string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var cmd = c is null ? db.CreateCommand(sql) : new NpgsqlCommand(sql, c, tx);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static int PageSize(uint requested, int fallback, int max) => requested switch
    {
        0 => fallback,
        _ when requested <= max => (int)requested,
        _ => throw Invalid($"page_size must be 1–{max}."),
    };

    private static string Token(string kind, DateTimeOffset at, Guid id) => string.Create(CultureInfo.InvariantCulture, $"{kind}.{at.UtcTicks}.{id:N}");

    private static (DateTimeOffset At, Guid After) ParseToken(string token, string kind)
    {
        var parts = token.Split('.');
        return parts.Length == 3 && parts[0] == kind && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks <= DateTimeOffset.MaxValue.UtcTicks && Guid.TryParseExact(parts[2], "N", out var id)
            ? (new DateTimeOffset(ticks, TimeSpan.Zero), id)
            : throw Invalid("Bad page_token.");
    }

    private static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));

    [LoggerMessage(EventId = 3410, Level = LogLevel.Information, Message = "Link {LinkId} reported for abuse (reason {Reason})")]
    private static partial void LogReported(ILogger logger, Guid linkId, int reason);
}

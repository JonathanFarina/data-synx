using System.Globalization;
using DataSynx.Api.Accounts;
using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Data.Nodes;
using DataSynx.Mail;
using DataSynx.Protocol.Sharing.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Npgsql;
using NpgsqlTypes;
using GrantRole = DataSynx.Core.Formats.ShareRole;
using WireRole = DataSynx.Protocol.Sharing.V1.ShareRole;

namespace DataSynx.Api.Sharing;

/// <summary>
/// gRPC <c>SharingService</c> (F-6.2): shares between accounts. The owner's client signs a grant and seals the node key to
/// the recipient; the server checks everything about the grant it can (the signature against the granter's current
/// identity key, the node, its kind and key generation, the recipient's current key fingerprint, the time, the limits of
/// a re-share) and stores it, but can't open the key. Invites to addresses with no account carry no grant: the owner's
/// client completes them once the invitee has signed up and confirmed the address.
/// <para>
/// Who may do what: the granter (and for every share of a node, its owner) lists, changes and revokes; the recipient
/// accepts (a mount in their tree) and declines. Ending a share ends every re-share made through it, and the recipients'
/// mounts go to their trash.
/// </para>
/// </summary>
[Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
public sealed class SharingGrpcService(NpgsqlDataSource db, RateLimiter limits, ShareEmails emails, TimeProvider time) : SharingService.SharingServiceBase
{
    /// <summary>How far a grant's creation time may be from the server's clock.</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(10);

    /// <summary>Most shares in one request.</summary>
    public const int MaxSharesPerRequest = 100;

    private const short Invited = 1, Pending = 2, Active = 3, Declined = 4, Revoked = 5;

    /// <inheritdoc />
    public override async Task<CreateSharesResponse> CreateShares(CreateSharesRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var ct = context.CancellationToken;
        await limits.HitAsync("share.account", caller.ToString("N"), ct).ConfigureAwait(false);
        if (request.Shares.Count is 0 or > MaxSharesPerRequest)
        {
            throw Invalid($"Give 1–{MaxSharesPerRequest} shares.");
        }

        var nodeId = Ids.Parse(request.NodeId, "node_id");
        var now = time.GetUtcNow();
        var created = new List<Guid>();
        await using (var c = await db.OpenConnectionAsync(ct).ConfigureAwait(false))
        await using (var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            var via = Ids.Optional(request.Scope?.ShareId ?? ByteString.Empty, "scope.share_id");
            var limit = via is { } parentId ? await ReshareLimitAsync(c, tx, parentId, caller, nodeId, now, ct).ConfigureAwait(false) : Limit.None(caller);
            var node = await NodeAsync(c, tx, limit.Owner, nodeId, ct).ConfigureAwait(false);
            var ownerEmail = await EmailOfAsync(c, tx, limit.Owner, ct).ConfigureAwait(false);
            foreach (var s in request.Shares)
            {
                var shareId = Ids.Parse(s.ShareId, "share_id");
                switch (s.RecipientCase)
                {
                    case NewShare.RecipientOneofCase.Grant:
                        var (grant, recipientEmail) = await CheckGrantAsync(c, tx, s.Grant, shareId, node, caller, limit, null, now, ct).ConfigureAwait(false);
                        await InsertAsync(c, tx, shareId, node, caller, via, grant.RecipientAccountId, recipientEmail, grant.Role, grant.CanReshare, Pending, s.Grant, now, grant.ExpiresAt, ct).ConfigureAwait(false);
                        await EmailOutbox.EnqueueAsync(c, tx, EmailKind.ShareReceived, emails.Received(recipientEmail, ownerEmail, node.Folder), ct).ConfigureAwait(false);
                        break;
                    case NewShare.RecipientOneofCase.Invite:
                        if (via is not null)
                        {
                            throw new RpcException(new Status(StatusCode.PermissionDenied, "A re-share goes to someone who already has an account."));
                        }

                        var (email, role, reshare, expires) = await CheckInviteAsync(c, tx, s.Invite, now, ct).ConfigureAwait(false);
                        await limits.HitAsync("share-invite.account", caller.ToString("N"), ct).ConfigureAwait(false);
                        await InsertAsync(c, tx, shareId, node, caller, null, null, email, role, reshare, Invited, null, now, expires, ct).ConfigureAwait(false);
                        await EmailOutbox.EnqueueAsync(c, tx, EmailKind.ShareInvite, emails.Invite(email, ownerEmail, node.Folder), ct).ConfigureAwait(false);
                        break;
                    default:
                        throw Invalid("Each share needs a grant or an invite.");
                }

                created.Add(shareId);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        var response = new CreateSharesResponse();
        response.Shares.AddRange((await ReadAsync(caller, "s.share_id = ANY(@ids)", [("ids", created.ToArray())], ct).ConfigureAwait(false)).Select(l => l.Share));
        return response;
    }

    /// <inheritdoc />
    public override async Task<ListSharesResponse> ListShares(ListSharesRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var filter = request.Direction switch
        {
            ShareDirection.Owned => "(s.owner_account_id = @me OR s.granter_account_id = @me)",
            ShareDirection.Received => "s.recipient_account_id = @me", // invites have no recipient account yet
            _ => throw Invalid("Say which shares: owned or received."),
        };
        var size = request.PageSize switch
        {
            0 => 100,
            <= 500 => (int)request.PageSize,
            _ => throw Invalid("page_size must be 1–500."),
        };
        List<(string, object)> args = [("me", caller), ("limit", size + 1)];
        if (Ids.Optional(request.NodeId, "node_id") is { } node)
        {
            filter += " AND s.node_id = @node";
            args.Add(("node", node));
        }

        if (request.PageToken.Length > 0)
        {
            var (at, after) = ParseToken(request.PageToken);
            filter += " AND (s.created_at, s.share_id) < (@at, @after)";
            args.Add(("at", at));
            args.Add(("after", after));
        }

        var page = await ReadAsync(caller, filter + " ORDER BY s.created_at DESC, s.share_id DESC LIMIT @limit", args, context.CancellationToken).ConfigureAwait(false);
        var response = new ListSharesResponse();
        response.Shares.AddRange(page.Take(size).Select(l => l.Share));
        if (page.Count > size)
        {
            var last = page[size - 1];
            response.NextPageToken = string.Create(CultureInfo.InvariantCulture, $"s1.{last.CreatedTicks}.{FromWire(last.Share.ShareId):N}");
        }

        return response;
    }

    /// <inheritdoc />
    public override async Task<AcceptShareResponse> AcceptShare(AcceptShareRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var claims = AccessTokenAuthenticationHandler.Claims(context);
        var op = new CreateMountOp(
            Ids.Parse(request.MountNodeId, "mount_node_id"),
            new Placement(Ids.Parse(request.ParentId, "parent_id"), EncName(request.EncName), NameIndex(request.NameIndex), []),
            Ids.Parse(request.ShareId, "share_id"));

        // A retry of the same request returns the first reply; the key is derived from the request so it needs no field.
        var hash = Sha256.Hash([.. "dsx/accept-share\0"u8, .. request.ToByteArray()]).AsSpan().ToArray();
        try
        {
            var (outcome, replay) = await NamespaceCommitter.CommitAsync(
                db, claims.AccountId, claims.DeviceId, hash[..16], hash, [op], o => new AcceptShareResponse { Seq = (ulong)o.Seq }.ToByteArray(), time.GetUtcNow(), context.CancellationToken).ConfigureAwait(false);
            if (replay is not null)
            {
                return AcceptShareResponse.Parser.ParseFrom(replay);
            }

            return outcome!.Conflict switch
            {
                null => new AcceptShareResponse { Seq = (ulong)outcome.Seq },
                { Reason: CommitConflictReason.AlreadyExists } => throw new RpcException(new Status(StatusCode.AlreadyExists, "The share is already in your tree, or that node ID is taken.")),
                { Reason: CommitConflictReason.NameTaken } => throw new RpcException(new Status(StatusCode.AlreadyExists, "Something in that folder already has that name.")),
                { Reason: var why } => throw new RpcException(new Status(StatusCode.FailedPrecondition, $"Can't place it there ({why}).")),
            };
        }
        catch (CommitRefusedException e)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, e.Message));
        }
    }

    /// <inheritdoc />
    public override async Task<DeclineShareResponse> DeclineShare(DeclineShareRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var shareId = Ids.Parse(request.ShareId, "share_id");
        await limits.HitAsync("share.account", caller.ToString("N"), context.CancellationToken).ConfigureAwait(false);
        await EndAsync(shareId, Declined, "s.recipient_account_id = @me AND s.status IN (2, 3)", caller, context.CancellationToken).ConfigureAwait(false);
        return new DeclineShareResponse();
    }

    /// <inheritdoc />
    public override async Task<RevokeShareResponse> RevokeShare(RevokeShareRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var shareId = Ids.Parse(request.ShareId, "share_id");
        await limits.HitAsync("share.account", caller.ToString("N"), context.CancellationToken).ConfigureAwait(false);
        await EndAsync(shareId, Revoked, "(s.owner_account_id = @me OR s.granter_account_id = @me) AND s.status IN (1, 2, 3)", caller, context.CancellationToken).ConfigureAwait(false);
        return new RevokeShareResponse();
    }

    /// <inheritdoc />
    public override async Task<UpdateShareResponse> UpdateShare(UpdateShareRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var ct = context.CancellationToken;
        var shareId = Ids.Parse(request.ShareId, "share_id");
        await limits.HitAsync("share.account", caller.ToString("N"), ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        List<Guid> ended;
        await using (var c = await db.OpenConnectionAsync(ct).ConfigureAwait(false))
        await using (var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            var row = await RowAsync(c, tx, shareId, caller, ct).ConfigureAwait(false);
            GrantRole role;
            bool reshare;
            DateTimeOffset? expires;
            switch (request.ChangeCase)
            {
                case UpdateShareRequest.ChangeOneofCase.Grant when row.Status is Pending or Active:
                    var limit = row.Via is { } parentId ? await ReshareLimitAsync(c, tx, parentId, caller, row.NodeId, now, ct).ConfigureAwait(false) : Limit.None(caller);
                    var node = await NodeAsync(c, tx, row.Owner, row.NodeId, ct).ConfigureAwait(false);
                    var (grant, _) = await CheckGrantAsync(c, tx, request.Grant, shareId, node, caller, limit, row.Recipient, now, ct).ConfigureAwait(false);
                    (role, reshare, expires) = (grant.Role, grant.CanReshare, grant.ExpiresAt);
                    await ExecAsync(c, tx, "UPDATE shares SET grant_bytes = @g, grant_signature = @sig, sealed_node_key = @k WHERE share_id = @s", ct,
                        ("g", request.Grant.Grant.ToByteArray()), ("sig", request.Grant.Signature.ToByteArray()), ("k", request.Grant.SealedNodeKey.ToByteArray()), ("s", shareId)).ConfigureAwait(false);
                    break;
                case UpdateShareRequest.ChangeOneofCase.Invite when row.Status == Invited:
                    if (!string.Equals(EmailAddresses.Normalize(request.Invite.Email), row.RecipientEmail, StringComparison.Ordinal))
                    {
                        throw Invalid("An invite's address can't change: revoke it and invite the new address.");
                    }

                    (role, reshare, expires) = InviteTerms(request.Invite, now);
                    break;
                case UpdateShareRequest.ChangeOneofCase.Grant or UpdateShareRequest.ChangeOneofCase.Invite:
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, row.Status == Invited ? "An invite changes with an invite." : "That share has ended, or needs a new grant."));
                default:
                    throw Invalid("Give the new grant or invite.");
            }

            await ExecAsync(c, tx, "UPDATE shares SET role = @r, can_reshare = @re, expires_at = @e, updated_at = @now WHERE share_id = @s", ct,
                ("r", (short)role), ("re", reshare), ("e", (object?)expires ?? DBNull.Value), ("now", now), ("s", shareId)).ConfigureAwait(false);

            // Re-shares made through this one can't outlast or outrank it: those that now do end.
            ended = await EndCascadeAsync(c, tx, shareId, includeSelf: false, Revoked, now, ct, reshare ? Narrowed : AllChildren, role, expires).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        await TrashMountsAsync(ended, ct).ConfigureAwait(false);
        return new UpdateShareResponse { Share = (await ReadAsync(caller, "s.share_id = @id", [("id", shareId)], ct).ConfigureAwait(false))[0].Share };
    }

    /// <inheritdoc />
    public override async Task<CompletePendingShareResponse> CompletePendingShare(CompletePendingShareRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var ct = context.CancellationToken;
        var shareId = Ids.Parse(request.ShareId, "share_id");
        await limits.HitAsync("share.account", caller.ToString("N"), ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await using (var c = await db.OpenConnectionAsync(ct).ConfigureAwait(false))
        await using (var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            var row = await RowAsync(c, tx, shareId, caller, ct).ConfigureAwait(false);
            if (row.Status != Invited || row.Granter != caller)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Only the person who sent an invite completes it, once."));
            }

            Guid invitee;
            await using (var who = new NpgsqlCommand("SELECT id FROM accounts WHERE email_normalized = @e AND email_verified_at IS NOT NULL AND deletion_requested_at IS NULL", c, tx))
            {
                who.Parameters.AddWithValue("e", row.RecipientEmail);
                invitee = await who.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid?
                    ?? throw new RpcException(new Status(StatusCode.FailedPrecondition, "The invitee hasn't signed up and confirmed their address yet."));
            }

            var node = await NodeAsync(c, tx, row.Owner, row.NodeId, ct).ConfigureAwait(false);
            var (grant, _) = await CheckGrantAsync(c, tx, request.Grant, shareId, node, caller, Limit.None(caller), invitee, now, ct).ConfigureAwait(false);
            if (grant.Role != row.Role || grant.CanReshare != row.CanReshare || grant.ExpiresAt != row.ExpiresAt)
            {
                throw Invalid("The grant must give what the invite promised (role, re-share right and expiry); change the invite first.");
            }

            await ExecAsync(c, tx, "UPDATE shares SET status = 2, recipient_account_id = @r, grant_bytes = @g, grant_signature = @sig, sealed_node_key = @k, updated_at = @now WHERE share_id = @s", ct,
                ("r", invitee), ("g", request.Grant.Grant.ToByteArray()), ("sig", request.Grant.Signature.ToByteArray()), ("k", request.Grant.SealedNodeKey.ToByteArray()), ("now", now), ("s", shareId)).ConfigureAwait(false);
            await EmailOutbox.EnqueueAsync(c, tx, EmailKind.ShareReceived, emails.Received(row.RecipientEmail, await EmailOfAsync(c, tx, row.Owner, ct).ConfigureAwait(false), node.Folder), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        return new CompletePendingShareResponse { Share = (await ReadAsync(caller, "s.share_id = @id", [("id", shareId)], ct).ConfigureAwait(false))[0].Share };
    }

    /// <summary>Most grants <see cref="ListShareGrants"/> returns.</summary>
    public const int MaxGrantsListed = 10_000;

    /// <inheritdoc />
    public override async Task<ListShareGrantsResponse> ListShareGrants(ListShareGrantsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var shareId = Ids.Parse(request.ShareId, "share_id");
        Guid owner, root;
        await using (var who = db.CreateCommand("""
            SELECT owner_account_id, node_id FROM shares WHERE share_id = @s
              AND (owner_account_id = @me OR (recipient_account_id = @me AND status = 3 AND (expires_at IS NULL OR expires_at > @now)))
            """))
        {
            who.Parameters.AddWithValue("s", shareId);
            who.Parameters.AddWithValue("me", caller);
            who.Parameters.AddWithValue("now", time.GetUtcNow());
            await using var r = await who.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(context.CancellationToken).ConfigureAwait(false))
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "No access through that share."));
            }

            (owner, root) = (r.GetGuid(0), r.GetGuid(1));
        }

        await using var cmd = db.CreateCommand($"""
            WITH RECURSIVE up(node_id, parent_id) AS (
                SELECT node_id, parent_id FROM nodes WHERE account_id = @a AND node_id = @root
                UNION ALL
                SELECT p.node_id, p.parent_id FROM nodes p JOIN up ON p.node_id = up.parent_id WHERE p.account_id = @a),
            sub(node_id) AS (
                SELECT node_id FROM nodes WHERE account_id = @a AND node_id = @root
                UNION ALL
                SELECT c.node_id FROM nodes c JOIN sub ON c.parent_id = sub.node_id WHERE c.account_id = @a AND c.kind <> 3)
            SELECT grant_bytes, grant_signature, status, expires_at FROM shares
            WHERE owner_account_id = @a AND grant_bytes IS NOT NULL AND (node_id IN (SELECT node_id FROM up) OR node_id IN (SELECT node_id FROM sub))
            ORDER BY created_at, share_id LIMIT {MaxGrantsListed}
            """);
        cmd.Parameters.AddWithValue("a", owner);
        cmd.Parameters.AddWithValue("root", root);
        var now = time.GetUtcNow();
        var response = new ListShareGrantsResponse();
        await using var rd = await cmd.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false);
        while (await rd.ReadAsync(context.CancellationToken).ConfigureAwait(false))
        {
            var status = rd.GetInt16(2);
            DateTimeOffset? expires = rd.IsDBNull(3) ? null : rd.GetFieldValue<DateTimeOffset>(3);
            response.Grants.Add(new ShareGrantRecord
            {
                Grant = ByteString.CopyFrom((byte[])rd[0]),
                Signature = ByteString.CopyFrom((byte[])rd[1]),
                Status = status is Pending or Active && expires <= now ? ShareStatus.Expired : (ShareStatus)status,
            });
        }

        return response;
    }

    // ---- Checks ----

    /// <summary>What a new grant may give: everything for the owner; no more than the parent share for a re-share.</summary>
    private sealed record Limit(Guid Owner, GrantRole MaxRole, DateTimeOffset? Until, Guid? Parent)
    {
        public static Limit None(Guid owner) => new(owner, GrantRole.Editor, null, null);
    }

    private sealed record NodeInfo(Guid Owner, Guid NodeId, bool Folder, short KeyGeneration);

    /// <summary>
    /// The share a re-share goes through: received by the caller, active, unexpired, with the re-share right, and covering
    /// the node (the node is its root or below it, in the owner's live tree).
    /// </summary>
    private static async Task<Limit> ReshareLimitAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid parentId, Guid caller, Guid nodeId, DateTimeOffset now, CancellationToken ct)
    {
        Guid owner, root;
        GrantRole role;
        DateTimeOffset? until;
        await using (var cmd = new NpgsqlCommand("SELECT owner_account_id, node_id, role, expires_at FROM shares WHERE share_id = @s AND recipient_account_id = @me AND status = 3 AND can_reshare AND (expires_at IS NULL OR expires_at > @now) FOR SHARE", c, tx))
        {
            cmd.Parameters.AddWithValue("s", parentId);
            cmd.Parameters.AddWithValue("me", caller);
            cmd.Parameters.AddWithValue("now", now);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false))
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "You can't share onward through that share."));
            }

            (owner, root, role, until) = (r.GetGuid(0), r.GetGuid(1), (GrantRole)r.GetInt16(2), r.IsDBNull(3) ? null : r.GetFieldValue<DateTimeOffset>(3));
        }

        await using (var under = new NpgsqlCommand("""
            WITH RECURSIVE up AS (
                SELECT node_id, parent_id FROM nodes WHERE account_id = @o AND node_id = @n AND deleted_at IS NULL AND purged_at IS NULL
                UNION ALL
                SELECT p.node_id, p.parent_id FROM nodes p JOIN up ON p.node_id = up.parent_id WHERE p.account_id = @o AND p.deleted_at IS NULL AND up.node_id <> @root)
            SELECT EXISTS (SELECT 1 FROM up WHERE node_id = @root)
            """, c, tx))
        {
            under.Parameters.AddWithValue("o", owner);
            under.Parameters.AddWithValue("n", nodeId);
            under.Parameters.AddWithValue("root", root);
            if (await under.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "That share doesn't cover the node."));
            }
        }

        return new Limit(owner, role, until, parentId);
    }

    /// <summary>A shareable node: live, in the owner's tree, a file or folder (a mount is re-shared through its share), not the root.</summary>
    private static async Task<NodeInfo> NodeAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid owner, Guid nodeId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT kind, key_generation, parent_id IS NULL FROM nodes WHERE account_id = @o AND node_id = @n AND deleted_at IS NULL AND purged_at IS NULL", c, tx);
        cmd.Parameters.AddWithValue("o", owner);
        cmd.Parameters.AddWithValue("n", nodeId);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            throw new RpcException(new Status(StatusCode.NotFound, "No such file or folder."));
        }

        return r.GetInt16(0) is 1 or 2 && !r.GetBoolean(2)
            ? new NodeInfo(owner, nodeId, r.GetInt16(0) == 1, r.GetInt16(1))
            : throw new RpcException(new Status(StatusCode.FailedPrecondition, "The root folder and mounts can't be shared (re-share a mount through its share)."));
    }

    /// <summary>
    /// Checks a sealed grant: shapes; the signature under the caller's current identity key; that it describes this share,
    /// node and granter; the recipient (an account other than the owner and the caller, whose current keys it was made
    /// for); the time; and the re-share limits. Returns it with the recipient's address.
    /// </summary>
    private static async Task<(ShareGrant Grant, string RecipientEmail)> CheckGrantAsync(
        NpgsqlConnection c, NpgsqlTransaction tx, SealedGrant? sealedGrant, Guid shareId, NodeInfo node, Guid caller, Limit limit, Guid? recipient, DateTimeOffset now, CancellationToken ct)
    {
        if (sealedGrant is null || sealedGrant.Grant.Length != ShareGrant.EncodedSize || sealedGrant.Signature.Length != 64 || sealedGrant.SealedNodeKey.Length != 93 || sealedGrant.SealedNodeKey[0] != 1)
        {
            throw Invalid("A grant is 121 bytes, its signature 64 and the sealed node key a 93-byte v1 record.");
        }

        byte[] signingKey;
        await using (var key = new NpgsqlCommand("SELECT identity_ed25519_pub FROM accounts WHERE id = @me", c, tx))
        {
            key.Parameters.AddWithValue("me", caller);
            signingKey = (byte[])(await key.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }

        ShareGrant grant;
        try
        {
            grant = ShareGrant.Verify(signingKey, sealedGrant.Grant.Span, sealedGrant.Signature.Span);
        }
        catch (InvalidDataException e)
        {
            throw Invalid(e.Message);
        }

        if (grant.ShareId != shareId || grant.NodeId != node.NodeId || grant.NodeIsFolder != node.Folder || grant.GranterAccountId != caller)
        {
            throw Invalid("The grant is for another share, node or granter.");
        }

        if (grant.NodeKeyGeneration != node.KeyGeneration)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "The node was re-keyed: seal its current key."));
        }

        if (grant.CreatedAt < now - ClockSkew || grant.CreatedAt > now + ClockSkew || (grant.ExpiresAt is { } e2 && e2 <= now))
        {
            throw Invalid("The grant's time is off, or it has already expired.");
        }

        if (grant.Role > limit.MaxRole || (limit.Until is { } until && (grant.ExpiresAt is not { } exp || exp > until)))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "A re-share can't give more than the share it comes through (role or expiry)."));
        }

        if (grant.RecipientAccountId == node.Owner || grant.RecipientAccountId == caller || (recipient is { } expected && grant.RecipientAccountId != expected))
        {
            throw Invalid("The grant names the wrong recipient.");
        }

        await using var who = new NpgsqlCommand("""
            SELECT a.email_normalized, h.x25519_pub, h.ed25519_pub FROM accounts a
            JOIN identity_key_history h ON h.account_id = a.id AND h.valid_to IS NULL
            WHERE a.id = @r AND a.deletion_requested_at IS NULL
            """, c, tx);
        who.Parameters.AddWithValue("r", grant.RecipientAccountId);
        await using var r = await who.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            throw new RpcException(new Status(StatusCode.NotFound, "No such recipient."));
        }

        if (!ConstantTime.Equals(ShareGrant.IdentityFingerprint((byte[])r[1], (byte[])r[2]), grant.RecipientKeyFingerprint))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "The recipient's keys have changed: check them and seal again."));
        }

        return (grant, r.GetString(0));
    }

    private static async Task<(string Email, GrantRole Role, bool Reshare, DateTimeOffset? Expires)> CheckInviteAsync(NpgsqlConnection c, NpgsqlTransaction tx, Invite invite, DateTimeOffset now, CancellationToken ct)
    {
        var email = EmailAddresses.Normalize(invite.Email) ?? throw Invalid("Not an email address.");
        await using (var exists = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM accounts WHERE email_normalized = @e AND deletion_requested_at IS NULL)", c, tx))
        {
            exists.Parameters.AddWithValue("e", email);
            if (await exists.ExecuteScalarAsync(ct).ConfigureAwait(false) is true)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "That address has an account: share with a grant."));
            }
        }

        var (role, reshare, expires) = InviteTerms(invite, now);
        return (email, role, reshare, expires);
    }

    private static (GrantRole Role, bool Reshare, DateTimeOffset? Expires) InviteTerms(Invite invite, DateTimeOffset now)
    {
        var role = invite.Role switch
        {
            WireRole.Viewer => GrantRole.Viewer,
            WireRole.Editor => GrantRole.Editor,
            _ => throw Invalid("Give the invite a role."),
        };
        DateTimeOffset? expires = invite.ExpiresUnixSeconds switch
        {
            0 => null,
            var s when s > now.ToUnixTimeSeconds() && s < 253402300799 => DateTimeOffset.FromUnixTimeSeconds(s),
            _ => throw Invalid("An invite must expire in the future."),
        };
        return (role, invite.CanReshare, expires);
    }

    // ---- Storage ----

    private static async Task InsertAsync(
        NpgsqlConnection c, NpgsqlTransaction tx, Guid shareId, NodeInfo node, Guid granter, Guid? via, Guid? recipient, string email, GrantRole role, bool reshare, short status,
        SealedGrant? grant, DateTimeOffset now, DateTimeOffset? expires, CancellationToken ct)
    {
        try
        {
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO shares (share_id, owner_account_id, node_id, granter_account_id, via_share_id, recipient_account_id, recipient_email, role, can_reshare, status,
                                    grant_bytes, grant_signature, sealed_node_key, created_at, expires_at, updated_at)
                VALUES (@s, @o, @n, @g, @via, @r, @e, @role, @re, @st, @gb, @sig, @k, @now, @exp, @now)
                """, c, tx);
            cmd.Parameters.AddWithValue("s", shareId);
            cmd.Parameters.AddWithValue("o", node.Owner);
            cmd.Parameters.AddWithValue("n", node.NodeId);
            cmd.Parameters.AddWithValue("g", granter);
            cmd.Parameters.Add(new NpgsqlParameter<Guid?>("via", via) { NpgsqlDbType = NpgsqlDbType.Uuid });
            cmd.Parameters.Add(new NpgsqlParameter<Guid?>("r", recipient) { NpgsqlDbType = NpgsqlDbType.Uuid });
            cmd.Parameters.AddWithValue("e", email);
            cmd.Parameters.AddWithValue("role", (short)role);
            cmd.Parameters.AddWithValue("re", reshare);
            cmd.Parameters.AddWithValue("st", status);
            cmd.Parameters.Add(new NpgsqlParameter<byte[]?>("gb", grant?.Grant.ToByteArray()) { NpgsqlDbType = NpgsqlDbType.Bytea });
            cmd.Parameters.Add(new NpgsqlParameter<byte[]?>("sig", grant?.Signature.ToByteArray()) { NpgsqlDbType = NpgsqlDbType.Bytea });
            cmd.Parameters.Add(new NpgsqlParameter<byte[]?>("k", grant?.SealedNodeKey.ToByteArray()) { NpgsqlDbType = NpgsqlDbType.Bytea });
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("exp", expires) { NpgsqlDbType = NpgsqlDbType.TimestampTz });
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, "That share ID is taken, or the node is already shared with that address."));
        }
    }

    private sealed record ShareRow(Guid Owner, Guid NodeId, Guid Granter, Guid? Via, Guid? Recipient, string RecipientEmail, short Status, GrantRole Role, bool CanReshare, DateTimeOffset? ExpiresAt);

    /// <summary>A share the caller granted or owns, locked for a change.</summary>
    private static async Task<ShareRow> RowAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid shareId, Guid caller, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT owner_account_id, node_id, granter_account_id, via_share_id, recipient_account_id, recipient_email, status, role, can_reshare, expires_at FROM shares WHERE share_id = @s AND (granter_account_id = @me OR owner_account_id = @me) FOR UPDATE", c, tx);
        cmd.Parameters.AddWithValue("s", shareId);
        cmd.Parameters.AddWithValue("me", caller);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            throw new RpcException(new Status(StatusCode.NotFound, "No such share."));
        }

        var row = new ShareRow(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.IsDBNull(3) ? null : r.GetGuid(3), r.IsDBNull(4) ? null : r.GetGuid(4), r.GetString(5), r.GetInt16(6),
            (GrantRole)r.GetInt16(7), r.GetBoolean(8), r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9));
        return row.Granter == caller
            ? row
            : throw new RpcException(new Status(StatusCode.PermissionDenied, "Only the person who granted a share changes it; you can revoke it."));
    }

    /// <summary>Declines or revokes a share and every re-share made through it, then sends their mounts to trash.</summary>
    private async Task EndAsync(Guid shareId, short status, string who, Guid caller, CancellationToken ct)
    {
        List<Guid> ended;
        await using (var c = await db.OpenConnectionAsync(ct).ConfigureAwait(false))
        await using (var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            await using (var check = new NpgsqlCommand($"SELECT 1 FROM shares s WHERE s.share_id = @s AND {who} FOR UPDATE", c, tx))
            {
                check.Parameters.AddWithValue("s", shareId);
                check.Parameters.AddWithValue("me", caller);
                if (await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
                {
                    throw new RpcException(new Status(StatusCode.NotFound, "No such share, or it has already ended."));
                }
            }

            ended = await EndCascadeAsync(c, tx, shareId, includeSelf: true, status, time.GetUtcNow(), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        await TrashMountsAsync(ended, ct).ConfigureAwait(false);
    }

    private const string AllChildren = "true";

    private const string Narrowed = "(c.role > @role OR (CAST(@until AS timestamptz) IS NOT NULL AND (c.expires_at IS NULL OR c.expires_at > @until)))";

    /// <summary>
    /// Ends a share (if <paramref name="includeSelf"/>) and the live re-shares beneath it: all of them, or only the direct
    /// re-shares matching <paramref name="childFilter"/> and everything beneath those. Returns the ended shares.
    /// </summary>
    private static async Task<List<Guid>> EndCascadeAsync(
        NpgsqlConnection c, NpgsqlTransaction tx, Guid shareId, bool includeSelf, short status, DateTimeOffset now, CancellationToken ct,
        string childFilter = AllChildren, GrantRole role = GrantRole.Editor, DateTimeOffset? until = null)
    {
        // Re-shares beneath the start; a re-share ends as revoked whatever ended its parent (its recipient didn't decline).
        await using var cmd = new NpgsqlCommand($"""
            WITH RECURSIVE tree(share_id, top) AS (
                SELECT share_id, true FROM shares WHERE share_id = @s AND @self
                UNION ALL
                SELECT c.share_id, false FROM shares c WHERE c.via_share_id = @s AND c.status IN (1, 2, 3) AND (@self OR {childFilter})
                UNION ALL
                SELECT c.share_id, false FROM shares c JOIN tree t ON c.via_share_id = t.share_id WHERE c.status IN (1, 2, 3) AND c.via_share_id <> @s)
            UPDATE shares x SET status = CASE WHEN t.top THEN @st ELSE {Revoked} END, mount_node_id = NULL, updated_at = @now
            FROM (SELECT DISTINCT share_id, top FROM tree) t WHERE x.share_id = t.share_id
            RETURNING x.share_id
            """, c, tx);
        cmd.Parameters.AddWithValue("s", shareId);
        cmd.Parameters.AddWithValue("self", includeSelf);
        cmd.Parameters.AddWithValue("st", status);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("role", (short)role);
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("until", until) { NpgsqlDbType = NpgsqlDbType.TimestampTz });
        var ended = new List<Guid>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            ended.Add(r.GetGuid(0));
        }

        return ended;
    }

    /// <summary>
    /// Sends the live mounts of ended shares to their recipients' trash, so the change reaches their devices. A mount is
    /// only a pointer (access follows the share's status, which has already changed), so this is best effort after the fact.
    /// </summary>
    private async Task TrashMountsAsync(List<Guid> shares, CancellationToken ct)
    {
        if (shares.Count == 0)
        {
            return;
        }

        var mounts = new List<(Guid Account, Guid Node)>();
        await using (var cmd = db.CreateCommand("SELECT account_id, node_id FROM nodes WHERE kind = 3 AND mount_share_id = ANY(@s) AND deleted_at IS NULL"))
        {
            cmd.Parameters.AddWithValue("s", shares.ToArray());
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                mounts.Add((r.GetGuid(0), r.GetGuid(1)));
            }
        }

        foreach (var (account, node) in mounts)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                await using var seq = db.CreateCommand("SELECT seq FROM nodes WHERE account_id = @a AND node_id = @n AND deleted_at IS NULL");
                seq.Parameters.AddWithValue("a", account);
                seq.Parameters.AddWithValue("n", node);
                if (await seq.ExecuteScalarAsync(ct).ConfigureAwait(false) is not long baseSeq)
                {
                    break; // already in trash
                }

                var key = SecureRandom.GetBytes(32);
                var (outcome, _) = await NamespaceCommitter.CommitAsync(db, account, Guid.Empty, key[..16], key, [new DeleteOp(node, baseSeq)], _ => [], time.GetUtcNow(), ct).ConfigureAwait(false);
                if (outcome is { Committed: true })
                {
                    break;
                }
            }
        }
    }

    private sealed record Listed(Share Share, long CreatedTicks);

    private async Task<List<Listed>> ReadAsync(Guid caller, string where, IEnumerable<(string Name, object Value)> args, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand($"""
            SELECT s.share_id, s.node_id, s.owner_account_id, o.email_normalized, s.granter_account_id, coalesce(s.recipient_account_id, r.id), s.recipient_email,
                   s.role, s.can_reshare, s.status, s.created_at, s.expires_at, s.grant_bytes, s.grant_signature, s.sealed_node_key, s.mount_node_id
            FROM shares s JOIN accounts o ON o.id = s.owner_account_id
            LEFT JOIN accounts r ON s.recipient_account_id IS NULL AND r.email_normalized = s.recipient_email AND r.email_verified_at IS NOT NULL AND r.deletion_requested_at IS NULL
            WHERE {where}
            """);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        var now = time.GetUtcNow();
        var list = new List<Listed>();
        await using var rd = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await rd.ReadAsync(ct).ConfigureAwait(false))
        {
            var status = rd.GetInt16(9);
            var created = rd.GetFieldValue<DateTimeOffset>(10);
            DateTimeOffset? expires = rd.IsDBNull(11) ? null : rd.GetFieldValue<DateTimeOffset>(11);
            Guid? recipient = rd.IsDBNull(5) ? null : rd.GetGuid(5);
            var share = new Share
            {
                ShareId = Ids.Of(rd.GetGuid(0)),
                NodeId = Ids.Of(rd.GetGuid(1)),
                OwnerAccountId = Ids.Of(rd.GetGuid(2)),
                OwnerEmail = rd.GetString(3),
                GranterAccountId = Ids.Of(rd.GetGuid(4)),
                RecipientAccountId = Ids.Of(recipient),
                RecipientEmail = rd.GetString(6),
                Role = (WireRole)rd.GetInt16(7),
                CanReshare = rd.GetBoolean(8),
                Status = status is Pending or Active && expires <= now ? ShareStatus.Expired : (ShareStatus)status,
                CreatedUnixSeconds = created.ToUnixTimeSeconds(),
                ExpiresUnixSeconds = expires?.ToUnixTimeSeconds() ?? 0,

                // Only the recipient's own tree holds the mount.
                MountNodeId = recipient == caller ? Ids.Of(rd.IsDBNull(15) ? null : rd.GetGuid(15)) : ByteString.Empty,
            };
            if (!rd.IsDBNull(12))
            {
                share.Grant = new SealedGrant { Grant = ByteString.CopyFrom((byte[])rd[12]), Signature = ByteString.CopyFrom((byte[])rd[13]), SealedNodeKey = ByteString.CopyFrom((byte[])rd[14]) };
            }

            list.Add(new Listed(share, created.UtcTicks));
        }

        return list;
    }

    private static async Task<string> EmailOfAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid account, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT email_normalized FROM accounts WHERE id = @a", c, tx);
        cmd.Parameters.AddWithValue("a", account);
        return (string)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private static async Task ExecAsync(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static (DateTimeOffset At, Guid After) ParseToken(string token)
    {
        var parts = token.Split('.');
        return parts.Length == 3 && parts[0] == "s1" && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks <= DateTimeOffset.MaxValue.UtcTicks && Guid.TryParseExact(parts[2], "N", out var id)
            ? (new DateTimeOffset(ticks, TimeSpan.Zero), id)
            : throw Invalid("Bad page_token.");
    }

    private static Guid FromWire(ByteString b) => new(b.Span, bigEndian: true);

    /// <summary>EncryptedName v1 (encryption.md §4.4).</summary>
    private static byte[] EncName(ByteString b) =>
        b.Length is >= 61 and <= 285 && (b.Length - 29) % 32 == 0 && b[0] == 1 ? b.ToByteArray() : throw Invalid("enc_name isn't an EncryptedName v1.");

    private static byte[] NameIndex(ByteString b) => b.Length == 32 ? b.ToByteArray() : throw Invalid("name_index must be 32 bytes.");

    private static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));
}

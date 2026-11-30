using System.Globalization;
using DataSynx.Api.Accounts;
using DataSynx.Api.Transfers;
using DataSynx.Data.Transfers;
using DataSynx.Core.Crypto;
using DataSynx.Data.Nodes;
using DataSynx.Protocol.Namespace.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace DataSynx.Api.Nodes;

/// <summary>
/// gRPC <c>NamespaceService</c>: reading the tree (F-4.2), committing changes (F-4.3), manifests (F-4.4) and the watch
/// stream (F-4.5), and version history and trash (F-4.6). Calls through a share (a non-empty scope) arrive with F-6.3.
/// </summary>
[Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
public sealed class NamespaceGrpcService(NpgsqlDataSource db, TransferCoordinator transfers, ChangeNotifier notifier, TimeProvider time) : NamespaceService.NamespaceServiceBase
{
    private const int MaxOperations = 1000;
    private const int MaxManifestRootBytes = 2 * 1024 * 1024;

    private const int DefaultPage = 1000;
    private const int MaxPage = 5000;

    /// <inheritdoc />
    public override async Task<GetSnapshotResponse> GetSnapshot(GetSnapshotRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var access = await AccessAsync(request.Scope, context).ConfigureAwait(false);
        var account = access.Owner;
        var size = PageSize(request.PageSize);
        long position;
        Guid? after = null;
        if (request.PageToken.Length == 0)
        {
            var head = await NamespaceReader.HeadAsync(db, account, context.CancellationToken).ConfigureAwait(false)
                ?? throw new RpcException(new Status(StatusCode.NotFound, "No namespace."));
            position = head.Seq;
        }
        else
        {
            (position, after) = ParsePageToken(request.PageToken);
        }

        var page = access.Root is { } root
            ? await NamespaceReader.SharedSnapshotAsync(db, account, root, after, size, context.CancellationToken).ConfigureAwait(false)
            : await NamespaceReader.SnapshotAsync(db, account, after, size, context.CancellationToken).ConfigureAwait(false);
        var response = new GetSnapshotResponse();
        response.Nodes.AddRange(page.Nodes.Select(ToProto));
        if (page.NextAfter is { } next)
        {
            response.NextPageToken = FormattableString.Invariant($"s1.{position}.{next:N}");
        }
        else
        {
            response.Cursor = await CursorAsync(account, position, null, context.CancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    /// <inheritdoc />
    public override async Task<ListChangesResponse> ListChanges(ListChangesRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var access = await AccessAsync(request.Scope, context).ConfigureAwait(false);
        var account = access.Owner;
        var limit = PageSize(request.Limit);
        var head = await NamespaceReader.HeadAsync(db, account, context.CancellationToken).ConfigureAwait(false)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "No namespace."));

        // A cursor from before the floor (history compacted), or that isn't ours to read, can't be trusted to resume from:
        // the client starts again from a snapshot. One from a history this server doesn't have (past the head, or naming
        // another entry at its position: the database was restored from a backup) is "rewound" too, so the client knows
        // the server may be missing what it synced since, and keeps its own copies (F-9.6, G2.1).
        if (!NamespaceCursor.TryParse(request.Cursor, out var after, out var since, out var fingerprint) || since < head.FloorSeq)
        {
            return new ListChangesResponse { ResetRequired = true };
        }

        if (after > head.Seq || (fingerprint is not null && !await MatchesAsync(account, after, fingerprint, context.CancellationToken).ConfigureAwait(false)))
        {
            return new ListChangesResponse { ResetRequired = true, Rewound = true };
        }

        var batch = access.Root is { } root
            ? await NamespaceReader.SharedChangesAsync(db, account, root, after, since, limit, time.GetUtcNow(), context.CancellationToken).ConfigureAwait(false)
            : await NamespaceReader.ChangesAsync(db, account, after, limit, context.CancellationToken).ConfigureAwait(false);

        // Through a share, a page that isn't the last carries where its paging run started (see SharedChangesAsync).
        var response = new ListChangesResponse
        {
            Cursor = await CursorAsync(account, batch.Position, access.Root is not null && batch.HasMore ? since : null, context.CancellationToken).ConfigureAwait(false),
            HasMore = batch.HasMore,
        };
        response.Changes.AddRange(batch.Nodes.Select(ToProto));

        // Small files come with their download tickets, so the device can fetch them without another round trip
        // (sync-and-transfer.md §2.3).
        if (request.IncludeSmallFileTickets)
        {
            foreach (var node in batch.Nodes.Where(n => n is { Kind: 2, DeletedAt: null, CurrentVersion.SizeBytes: <= SmallFileBytes }).Take(MaxSmallFiles))
            {
                var chunks = await TransferLedger.VersionChunksAsync(db, account, node.CurrentVersion!.VersionId, context.CancellationToken).ConfigureAwait(false);
                if (chunks.Count > 0)
                {
                    try
                    {
                        response.SmallFileDownloads.AddRange(await transfers.PlanDownloadsAsync(account, node.CurrentVersion.VersionId, chunks, context.CancellationToken).ConfigureAwait(false));
                    }
                    catch (Storage.Registry.StoreUnavailableException)
                    {
                        // Optional: the client asks for tickets itself when its store is back.
                    }
                }
            }
        }

        return response;
    }

    /// <inheritdoc />
    public override async Task<CommitResponse> Commit(CommitRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var access = await AccessAsync(request.Scope, context, write: true).ConfigureAwait(false);
        var account = access.Owner;
        var claims = AccessTokenAuthenticationHandler.Claims(context);
        if (request.IdempotencyKey.Length != 16)
        {
            throw Invalid("idempotency_key must be 16 bytes.");
        }

        if (request.Operations.Count is 0 or > MaxOperations)
        {
            throw Invalid($"A commit has 1–{MaxOperations} operations.");
        }

        var ops = request.Operations.Select((op, i) => ToOp(op, i)).ToList();

        // Manifest pages of uploaded versions are confirmed with the store first (the commit itself never calls out).
        foreach (var v in ops.Select(o => o switch { CreateFileOp c => c.Version, UpdateFileOp u => u.Version, _ => null }).OfType<NewVersionSpec>().Where(v => v is { UploadId: not null, ManifestPages: > 0 }))
        {
            try
            {
                await transfers.VerifyPagesAsync(account, v.VersionId, context.CancellationToken).ConfigureAwait(false);
            }
            catch (Storage.Registry.StoreUnavailableException)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "Storage is unavailable right now; try again later."));
            }
        }

        try
        {
            var (outcome, replay) = await NamespaceCommitter.CommitAsync(
                db, account, claims.DeviceId, request.IdempotencyKey.ToByteArray(), Sha256.Hash(request.ToByteArray()).AsSpan().ToArray(), ops,
                o => ToProto(o).ToByteArray(), time.GetUtcNow(), context.CancellationToken,
                access.Root is { } root ? new CommitScope(root, claims.AccountId) : null).ConfigureAwait(false);
            return replay is not null ? CommitResponse.Parser.ParseFrom(replay) : ToProto(outcome!);
        }
        catch (CommitForbiddenException e)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, e.Message));
        }
        catch (CommitRefusedException e)
        {
            throw Invalid(e.Message);
        }
    }

    private static CommitResponse ToProto(CommitOutcome o)
    {
        if (o.Conflict is { } c)
        {
            var conflict = new Conflict { OperationIndex = (uint)c.OperationIndex, Reason = (ConflictReason)(int)c.Reason };
            if (c.Current is { } current)
            {
                conflict.Current = ToProto(current);
            }

            var conflicted = new Conflicted();
            conflicted.Conflicts.Add(conflict);
            return new CommitResponse { Conflicted = conflicted };
        }

        var committed = new Committed { Seq = (ulong)o.Seq };
        committed.Nodes.AddRange(o.Nodes.Select(ToProto));
        return new CommitResponse { Committed = committed };
    }

    // ---- Request validation: shapes and lengths (the committer checks meaning) ----

    private static CommitOp ToOp(Operation op, int i) => op.OpCase switch
    {
        Operation.OpOneofCase.CreateFolder => new CreateFolderOp(NodeId(op.CreateFolder.NodeId, i), Place(op.CreateFolder.ParentId, op.CreateFolder.EncName, op.CreateFolder.NameIndex, op.CreateFolder.WrappedKey, i)),
        Operation.OpOneofCase.CreateFile => new CreateFileOp(NodeId(op.CreateFile.NodeId, i), Place(op.CreateFile.ParentId, op.CreateFile.EncName, op.CreateFile.NameIndex, op.CreateFile.WrappedKey, i), Version(op.CreateFile.NewVersion, i)),
        Operation.OpOneofCase.UpdateFile => new UpdateFileOp(NodeId(op.UpdateFile.NodeId, i), BaseSeq(op.UpdateFile.BaseSeq), Version(op.UpdateFile.NewVersion, i)),
        Operation.OpOneofCase.Move => new MoveOp(NodeId(op.Move.NodeId, i), BaseSeq(op.Move.BaseSeq), Place(op.Move.NewParentId, op.Move.EncName, op.Move.NameIndex, op.Move.WrappedKey, i)),
        Operation.OpOneofCase.Delete => new DeleteOp(NodeId(op.Delete.NodeId, i), BaseSeq(op.Delete.BaseSeq)),
        Operation.OpOneofCase.Undelete => new UndeleteOp(
            NodeId(op.Undelete.NodeId, i),
            BaseSeq(op.Undelete.BaseSeq),
            op.Undelete.NewParentId.IsEmpty && op.Undelete.EncName.IsEmpty && op.Undelete.NameIndex.IsEmpty && op.Undelete.WrappedKey.IsEmpty
                ? null
                : Place(op.Undelete.NewParentId, op.Undelete.EncName, op.Undelete.NameIndex, op.Undelete.WrappedKey, i)),
        Operation.OpOneofCase.Rekey => new RekeyOp(
            NodeId(op.Rekey.NodeId, i),
            BaseSeq(op.Rekey.BaseSeq),
            op.Rekey.NewGeneration is >= 1 and <= 255 ? (short)op.Rekey.NewGeneration : throw Invalid($"Operation {i}: new_generation must be 1–255."),
            WrappedKey(op.Rekey.WrappedKey, i),
            [.. op.Rekey.Children.Select(ch => new Data.Nodes.RewrappedChild(NodeId(ch.NodeId, i), ch.WrappedKey.IsEmpty ? [] : WrappedKey(ch.WrappedKey, i), EncName(ch.EncName, i), NameIndex(ch.NameIndex, i)))]),
        Operation.OpOneofCase.CreateMount => new CreateMountOp(
            NodeId(op.CreateMount.NodeId, i),
            Place(op.CreateMount.ParentId, op.CreateMount.EncName, op.CreateMount.NameIndex, ByteString.Empty, i),
            Uuid(op.CreateMount.ShareId, i, "share_id")),
        _ => throw Invalid($"Operation {i} is empty."),
    };

    private static NewVersionSpec Version(NewVersion? v, int i)
    {
        if (v is null)
        {
            throw Invalid($"Operation {i}: new_version is required.");
        }

        var (upload, from) = v.ChunksCase switch
        {
            NewVersion.ChunksOneofCase.UploadId => ((Guid?)Uuid(v.UploadId, i, "upload_id"), (Guid?)null),
            NewVersion.ChunksOneofCase.FromVersionId => (null, Uuid(v.FromVersionId, i, "from_version_id")),
            _ => throw Invalid($"Operation {i}: new_version needs upload_id or from_version_id."),
        };
        return new NewVersionSpec(
            Uuid(v.VersionId, i, "version_id"),
            v.BaseVersionId.IsEmpty ? null : Uuid(v.BaseVersionId, i, "base_version_id"),
            v.SizeBytes <= long.MaxValue ? (long)v.SizeBytes : throw Invalid($"Operation {i}: size_bytes is too large."),
            Exactly(v.ManifestHash, 32, i, "manifest_hash"),
            v.ManifestRoot.Length is >= 1 and <= MaxManifestRootBytes ? v.ManifestRoot.ToByteArray() : throw Invalid($"Operation {i}: manifest_root must be 1 byte to 2 MiB."),
            v.ManifestPages <= int.MaxValue ? (int)v.ManifestPages : throw Invalid($"Operation {i}: manifest_pages is too large."),
            Exactly(v.VersionMac, 32, i, "version_mac"),
            Exactly(v.AuthorSig, 64, i, "author_sig"),
            v.KeyGeneration <= 255 ? (short)v.KeyGeneration : throw Invalid($"Operation {i}: key_generation must be 0–255."),
            upload,
            from,
            v.ChunkCount <= long.MaxValue ? (long)v.ChunkCount : throw Invalid($"Operation {i}: chunk_count is too large."),
            Exactly(v.ChunkSetDigest, 32, i, "chunk_set_digest"));
    }

    /// <summary>A placement; the wrapped key is empty only for a mount (the committer checks which it is).</summary>
    private static Placement Place(ByteString parent, ByteString encName, ByteString nameIndex, ByteString wrappedKey, int i) =>
        new(Uuid(parent, i, "parent_id"), EncName(encName, i), NameIndex(nameIndex, i), wrappedKey.IsEmpty ? [] : WrappedKey(wrappedKey, i));

    private static Guid NodeId(ByteString b, int i) => Uuid(b, i, "node_id");

    private static long BaseSeq(ulong seq) => seq <= long.MaxValue ? (long)seq : throw Invalid("base_seq is too large.");

    /// <summary>EncryptedName v1: version 1, nonce, a multiple of 32 bytes of ciphertext (1–8 blocks), tag (encryption.md §4.4).</summary>
    private static byte[] EncName(ByteString b, int i) =>
        b.Length is >= 61 and <= 285 && (b.Length - 29) % 32 == 0 && b[0] == 1 ? b.ToByteArray() : throw Invalid($"Operation {i}: enc_name isn't an EncryptedName v1.");

    private static byte[] NameIndex(ByteString b, int i) => Exactly(b, 32, i, "name_index");

    /// <summary>Key-wrap v1: version 1 and 61 bytes (encryption.md §4.6).</summary>
    private static byte[] WrappedKey(ByteString b, int i) =>
        b.Length == 61 && b[0] == 1 ? b.ToByteArray() : throw Invalid($"Operation {i}: wrapped_key isn't a key-wrap v1 record.");

    private static byte[] Exactly(ByteString b, int length, int i, string field) =>
        b.Length == length ? b.ToByteArray() : throw Invalid($"Operation {i}: {field} must be {length} bytes.");

    private static Guid Uuid(ByteString b, int i, string field) =>
        b.Length == 16 && new Guid(b.Span, bigEndian: true) is var g && g != Guid.Empty ? g : throw Invalid($"Operation {i}: {field} must be a 16-byte ID.");

    private static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));

    /// <summary>How often a watch stream checks its access token and lifetime while idle.</summary>
    internal static TimeSpan WatchCheckInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Longest a watch stream goes without checking that the shares it watches still give access.</summary>
    internal static readonly TimeSpan ShareRecheckInterval = TimeSpan.FromSeconds(30);

    /// <summary>Longest a watch stream stays open; the client then reconnects (which spreads streams across instances).</summary>
    internal static readonly TimeSpan MaxWatchLifetime = TimeSpan.FromMinutes(30);

    /// <summary>Most watch streams one account may have open on one instance.</summary>
    internal const int MaxWatchStreams = 64;

    /// <inheritdoc />
    public override async Task WatchChanges(WatchChangesRequest request, IServerStreamWriter<ChangeSignal> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var claims = AccessTokenAuthenticationHandler.Claims(context);
        if (request.Scopes.Count is 0 or > 1000)
        {
            throw Invalid("Watch 1–1000 scopes.");
        }

        // Each scope is the caller's namespace or a share; a share that gives no access (any more) is reported as lost.
        var watched = new List<(NamespaceScope Scope, NamespaceAccess? Access, string Cursor)>();
        foreach (var s in request.Scopes)
        {
            var scope = s.Scope ?? new NamespaceScope();
            NamespaceAccess? access;
            try
            {
                access = await AccessAsync(scope, context).ConfigureAwait(false);
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.PermissionDenied)
            {
                access = null;
            }

            watched.Add((scope, access, s.Cursor));
        }

        if (notifier.SubscriberCount(claims.AccountId) >= MaxWatchStreams)
        {
            throw new RpcException(new Status(StatusCode.ResourceExhausted, "Too many open watch streams for this account."));
        }

        // Subscribe before looking at the heads, so a change in between is never missed.
        using var subscription = notifier.Subscribe(claims.AccountId, [claims.AccountId, .. watched.Where(w => w.Access is not null).Select(w => w.Access!.Owner)]);
        // Each live scope remembers the head position it was last told about, so a late or repeated notification for a
        // position the device already knows of signals nothing.
        var live = new List<(NamespaceScope Scope, NamespaceAccess Access, long Known)>();
        foreach (var (scope, access, cursor) in watched)
        {
            if (access is null)
            {
                await responseStream.WriteAsync(new ChangeSignal { Scope = scope, AccessLost = true }, context.CancellationToken).ConfigureAwait(false);
                continue;
            }

            var head = await NamespaceReader.HeadAsync(db, access.Owner, context.CancellationToken).ConfigureAwait(false)
                ?? throw new RpcException(new Status(StatusCode.NotFound, "No namespace."));
            if (!NamespaceCursor.TryParse(cursor, out var at, out _, out var fingerprint) || at != head.Seq
                || (fingerprint is not null && !await MatchesAsync(access.Owner, at, fingerprint, context.CancellationToken).ConfigureAwait(false)))
            {
                await responseStream.WriteAsync(new ChangeSignal { Scope = scope }, context.CancellationToken).ConfigureAwait(false);
            }

            live.Add((scope, access, head.Seq));
        }

        var ends = time.GetUtcNow() + MaxWatchLifetime;
        var nextShareCheck = time.GetUtcNow() + ShareRecheckInterval;
        while (!context.CancellationToken.IsCancellationRequested)
        {
            var now = time.GetUtcNow();
            if (now >= claims.ExpiresAt)
            {
                throw new RpcException(new Status(StatusCode.Unauthenticated, "The access token expired: refresh it and watch again."));
            }

            if (now >= ends)
            {
                return;
            }

            var changed = await subscription.WaitAsync(WatchCheckInterval, context.CancellationToken).ConfigureAwait(false);

            // Shares are checked again when the caller's own tree changes (ending a share trashes its mount there) and at
            // least every ShareRecheckInterval (expiry): one that ended is reported once and no longer watched (D-54).
            var recheck = changed.Contains(claims.AccountId) || time.GetUtcNow() >= nextShareCheck;
            if (recheck)
            {
                nextShareCheck = time.GetUtcNow() + ShareRecheckInterval;
            }

            for (var i = live.Count - 1; recheck && i >= 0; i--)
            {
                var (scope, access, _) = live[i];
                if (access.ShareId is { } share && await ShareScopes.ResolveAsync(db, claims.AccountId, share, time.GetUtcNow(), context.CancellationToken).ConfigureAwait(false) is null)
                {
                    live.RemoveAt(i);
                    await responseStream.WriteAsync(new ChangeSignal { Scope = scope, AccessLost = true }, context.CancellationToken).ConfigureAwait(false);
                }
            }

            foreach (var owner in changed)
            {
                if (!live.Any(w => w.Access.Owner == owner) || await NamespaceReader.HeadAsync(db, owner, context.CancellationToken).ConfigureAwait(false) is not { } head)
                {
                    continue;
                }

                for (var i = 0; i < live.Count; i++)
                {
                    if (live[i].Access.Owner == owner && head.Seq > live[i].Known)
                    {
                        live[i] = live[i] with { Known = head.Seq };
                        await responseStream.WriteAsync(new ChangeSignal { Scope = live[i].Scope }, context.CancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
    }

    /// <inheritdoc />
    public override async Task<GetManifestResponse> GetManifest(GetManifestRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var access = await AccessAsync(request.Scope, context).ConfigureAwait(false);
        var version = Uuid(request.VersionId, 0, "version_id");
        var root = (await ShareScopes.CoversVersionAsync(db, access, version, context.CancellationToken).ConfigureAwait(false)
            ? await NamespaceReader.ManifestRootAsync(db, access.Owner, version, context.CancellationToken).ConfigureAwait(false)
            : null) ?? throw new RpcException(new Status(StatusCode.NotFound, "No such version."));
        return new GetManifestResponse { ManifestRoot = ByteString.CopyFrom(root) };
    }

    /// <inheritdoc />
    public override async Task<GetVersionsResponse> GetVersions(GetVersionsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var access = await AccessAsync(request.Scope, context).ConfigureAwait(false);
        var account = access.Owner;
        var node = Uuid(request.NodeId, 0, "node_id");
        if (!await ShareScopes.CoversNodeAsync(db, access, node, context.CancellationToken).ConfigureAwait(false))
        {
            throw new RpcException(new Status(StatusCode.NotFound, "No such node."));
        }

        var size = HistoryPageSize(request.PageSize, 100, 500);
        var after = request.PageToken.Length == 0 ? ((DateTimeOffset, Guid)?)null : ParseHistoryToken(request.PageToken, "v1");
        var page = await NamespaceHistory.VersionsAsync(db, account, node, size, after, context.CancellationToken).ConfigureAwait(false)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "No such node."));
        var response = new GetVersionsResponse();
        response.Versions.AddRange(page.Versions.Select(ToProto));
        if (page.Next is { } next)
        {
            response.NextPageToken = HistoryToken("v1", next.CreatedAt, next.VersionId);
        }

        return response;
    }

    /// <inheritdoc />
    public override async Task<ListTrashResponse> ListTrash(ListTrashRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var account = await OwnerOnlyAsync(request.Scope, context, "Trash belongs to the owner.").ConfigureAwait(false);
        var size = HistoryPageSize(request.PageSize, 200, 1000);
        var after = request.PageToken.Length == 0 ? ((DateTimeOffset, Guid)?)null : ParseHistoryToken(request.PageToken, "t1");
        var page = await NamespaceHistory.TrashAsync(db, account, size, after, context.CancellationToken).ConfigureAwait(false);
        var response = new ListTrashResponse();
        response.Nodes.AddRange(page.Nodes.Select(ToProto));
        if (page.Next is { } next)
        {
            response.NextPageToken = HistoryToken("t1", next.DeletedAt, next.NodeId);
        }

        return response;
    }

    private const int MaxPurge = 1000;

    /// <inheritdoc />
    public override async Task<PurgeFromTrashResponse> PurgeFromTrash(PurgeFromTrashRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var account = await OwnerOnlyAsync(request.Scope, context, "Trash belongs to the owner.").ConfigureAwait(false);
        if (request.NodeIds.Count is 0 or > MaxPurge)
        {
            throw Invalid($"Purge 1–{MaxPurge} nodes at a time.");
        }

        var ids = request.NodeIds.Select((b, i) => Uuid(b, i, "node_ids")).ToList();
        try
        {
            var seq = await NamespaceHistory.PurgeAsync(db, account, AccessTokenAuthenticationHandler.Claims(context).DeviceId, ids, time.GetUtcNow(), context.CancellationToken).ConfigureAwait(false);
            return new PurgeFromTrashResponse { Seq = (ulong)seq };
        }
        catch (PurgeRefusedException e)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, e.Message));
        }
    }

    private static int HistoryPageSize(uint requested, int fallback, int max) => requested switch
    {
        0 => fallback,
        _ when requested <= max => (int)requested,
        _ => throw Invalid($"At most {max} per page."),
    };

    // Keyset page tokens: "<kind>.<UTC ticks>.<id>" (PostgreSQL keeps microseconds, so ticks round-trip exactly).
    private static string HistoryToken(string kind, DateTimeOffset at, Guid id) => FormattableString.Invariant($"{kind}.{at.UtcTicks}.{id:N}");

    private static (DateTimeOffset, Guid) ParseHistoryToken(string token, string kind)
    {
        var parts = token.Split('.');
        return parts.Length == 3 && parts[0] == kind
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks <= DateTimeOffset.MaxValue.UtcTicks
            && Guid.TryParseExact(parts[2], "N", out var id)
            ? (new DateTimeOffset(ticks, TimeSpan.Zero), id)
            : throw Invalid("Invalid page token.");
    }

    /// <summary>Files up to this size come with download tickets in the change feed, when asked.</summary>
    internal const long SmallFileBytes = 256 * 1024;

    private const int MaxSmallFiles = 200;

    /// <summary>
    /// What a call may reach (F-6.3): the caller's own namespace, or a share the caller holds, checked on every call (it
    /// must be theirs, active and unexpired). Writing through a share needs the Editor role (F-6.4).
    /// </summary>
    private async Task<NamespaceAccess> AccessAsync(NamespaceScope? scope, ServerCallContext context, bool write = false)
    {
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        if (scope is not { ShareId.Length: > 0 })
        {
            return NamespaceAccess.Own(caller);
        }

        var shareId = Uuid(scope.ShareId, 0, "scope.share_id");
        var access = await ShareScopes.ResolveAsync(db, caller, shareId, time.GetUtcNow(), context.CancellationToken).ConfigureAwait(false)
            ?? throw new RpcException(new Status(StatusCode.PermissionDenied, "No access through that share: it isn't yours, or it has ended."));
        return write && access.Role != ScopeRole.Editor
            ? throw new RpcException(new Status(StatusCode.PermissionDenied, "You can view this share but not change it."))
            : access;
    }

    /// <summary>The caller's own namespace; a call through a share is refused.</summary>
    private async Task<Guid> OwnerOnlyAsync(NamespaceScope? scope, ServerCallContext context, string why)
    {
        var access = await AccessAsync(scope, context).ConfigureAwait(false);
        return access.IsOwn ? access.Owner : throw new RpcException(new Status(StatusCode.PermissionDenied, why));
    }

    private static int PageSize(uint requested) => requested switch
    {
        0 => DefaultPage,
        <= MaxPage => (int)requested,
        _ => throw new RpcException(new Status(StatusCode.InvalidArgument, $"At most {MaxPage} per page.")),
    };

    /// <summary>A cursor at <paramref name="seq"/> in <paramref name="account"/>'s journal (with a paging run's start).</summary>
    private async Task<string> CursorAsync(Guid account, long seq, long? since, CancellationToken cancellationToken)
    {
        if (seq == 0)
        {
            return NamespaceCursor.Format(0, NamespaceCursor.Origin);
        }

        var entry = await NamespaceReader.JournalEntryAsync(db, account, seq, cancellationToken).ConfigureAwait(false)
            ?? throw new RpcException(new Status(StatusCode.Internal, "The journal has no entry at a position it handed out."));
        return NamespaceCursor.Format(seq, NamespaceCursor.Fingerprint(entry.At, entry.NodeId), since);
    }

    /// <summary>Whether the journal entry at <paramref name="seq"/> is the one <paramref name="fingerprint"/> names.</summary>
    private async Task<bool> MatchesAsync(Guid account, long seq, string fingerprint, CancellationToken cancellationToken) =>
        seq == 0
            ? fingerprint == NamespaceCursor.Origin
            : await NamespaceReader.JournalEntryAsync(db, account, seq, cancellationToken).ConfigureAwait(false) is { } entry
              && NamespaceCursor.Fingerprint(entry.At, entry.NodeId) == fingerprint;

    private static (long Position, Guid After) ParsePageToken(string token)
    {
        var parts = token.Split('.');
        return parts.Length == 3 && parts[0] == "s1"
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var position)
            && Guid.TryParseExact(parts[2], "N", out var after)
            ? (position, after)
            : throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid page token."));
    }

    internal static Node ToProto(NodeRecord n)
    {
        var node = new Node
        {
            NodeId = Id(n.NodeId),
            Kind = (NodeKind)n.Kind,
            KeyGeneration = (uint)n.KeyGeneration,
            Seq = (ulong)n.Seq,
            DeletedUnixSeconds = n.DeletedAt?.ToUnixTimeSeconds() ?? 0,
        };
        if (n.ParentId is { } parent)
        {
            node.ParentId = Id(parent);
        }

        if (n.EncName is { } name)
        {
            node.EncName = ByteString.CopyFrom(name);
        }

        if (n.NameIndex is { } index)
        {
            node.NameIndex = ByteString.CopyFrom(index);
        }

        if (n.WrappedKey is { } key)
        {
            node.WrappedKey = ByteString.CopyFrom(key);
        }

        if (n.MountShareId is { } share)
        {
            node.MountShareId = Id(share);
        }

        if (n.CurrentVersion is { } v)
        {
            node.CurrentVersion = ToProto(v);
        }

        return node;
    }

    /// <summary>Roots up to this size go inline in node listings; larger ones are fetched with GetManifest.</summary>
    internal const int InlineManifestBytes = 64 * 1024;

    internal static Protocol.Namespace.V1.Version ToProto(VersionRecord v)
    {
        var version = new Protocol.Namespace.V1.Version
        {
            VersionId = Id(v.VersionId),
            NodeId = Id(v.NodeId),
            SizeBytes = (ulong)v.SizeBytes,
            StoredBytes = (ulong)v.StoredBytes,
            ManifestHash = ByteString.CopyFrom(v.ManifestHash),
            ManifestRootBytes = (uint)v.ManifestRoot.Length,
            ManifestPages = (uint)v.ManifestPages,
            VersionMac = ByteString.CopyFrom(v.VersionMac),
            AuthorAccountId = Id(v.AuthorAccountId),
            AuthorSig = ByteString.CopyFrom(v.AuthorSig),
            KeyGeneration = (uint)v.KeyGeneration,
            CreatedUnixSeconds = v.CreatedAt.ToUnixTimeSeconds(),
            ExpiresUnixSeconds = v.ExpiresAt?.ToUnixTimeSeconds() ?? 0,
        };
        if (v.ManifestRoot.Length <= InlineManifestBytes)
        {
            version.ManifestRoot = ByteString.CopyFrom(v.ManifestRoot);
        }

        if (v.BaseVersionId is { } b)
        {
            version.BaseVersionId = Id(b);
        }

        if (v.DeviceId is { } d)
        {
            version.DeviceId = Id(d);
        }

        return version;
    }

    internal static ByteString Id(Guid g)
    {
        Span<byte> b = stackalloc byte[16];
        _ = g.TryWriteBytes(b, bigEndian: true, out _);
        return ByteString.CopyFrom(b);
    }
}

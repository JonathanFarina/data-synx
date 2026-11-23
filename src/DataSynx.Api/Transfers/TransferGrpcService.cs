using DataSynx.Api.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Data.Nodes;
using DataSynx.Data.Transfers;
using DataSynx.Data.Usage;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Transfer.V1;
using DataSynx.Storage.Registry;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace DataSynx.Api.Transfers;

/// <summary>
/// gRPC <c>TransferService</c> (F-4.4): upload sessions, missing chunks and pack tickets in one round trip, pack
/// confirmation (the server reads and checks each pack's index from the store), coalesced download ranges and manifest
/// pages. Uploading needs a verified email address. Calls through a share (a non-empty scope) arrive with F-6.3.
/// </summary>
[Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
public sealed class TransferGrpcService(NpgsqlDataSource db, TransferCoordinator transfers, Registration registration, TimeProvider time) : TransferService.TransferServiceBase
{
    /// <summary>How long an upload session (and the pins on its chunks) lasts, extended by each call.</summary>
    public static readonly TimeSpan SessionTtl = TimeSpan.FromHours(24);

    private const int MaxChunkIds = 10_000;
    private const int MaxPlans = 64;
    private const int MaxManifestPages = 1_000_000;

    /// <inheritdoc />
    public override async Task<BeginUploadResponse> BeginUpload(BeginUploadRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (account, editor, shareId) = await UploaderAsync(request.Scope, context).ConfigureAwait(false);
        var store = await Run(() => transfers.WriteStoreAsync(account, context.CancellationToken)).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var session = await Run(() => TransferLedger.BeginAsync(
            db, account, AccessTokenAuthenticationHandler.Claims(context).DeviceId, Uuid(request.NodeId, "node_id"), Uuid(request.VersionId, "version_id"), now + SessionTtl, context.CancellationToken, editor, shareId)).ConfigureAwait(false);
        return new BeginUploadResponse
        {
            UploadId = Id(session.UploadId),
            ExpiresUnixSeconds = session.ExpiresAt.ToUnixTimeSeconds(),
            MaxPackBytes = (ulong)store.Capabilities.MaxSingleUploadBytes,
        };
    }

    /// <inheritdoc />
    public override async Task<PrepareUploadResponse> PrepareUpload(PrepareUploadRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var account = await SessionAccountAsync(request.UploadId, context).ConfigureAwait(false);
        var ct = context.CancellationToken;
        if (request.ChunkIds.Count > MaxChunkIds || request.Packs.Count > MaxPlans || request.ManifestPages.Count > MaxPlans)
        {
            throw Invalid($"At most {MaxChunkIds} chunk IDs, {MaxPlans} packs and {MaxPlans} manifest pages per call.");
        }

        var now = time.GetUtcNow();
        var session = await Run(() => TransferLedger.OpenSessionAsync(db, account, Uuid(request.UploadId, "upload_id"), now, ct)).ConfigureAwait(false);
        var pinUntil = now + SessionTtl;
        var response = new PrepareUploadResponse();
        var missing = await TransferLedger.DeclareChunksAsync(db, account, session.UploadId, [.. request.ChunkIds.Select(ChunkId)], pinUntil, ct).ConfigureAwait(false);
        response.MissingChunkIds.AddRange(missing.Select(ByteString.CopyFrom));

        if (request.Packs.Count > 0 || request.ManifestPages.Count > 0)
        {
            var writeStore = await Run(() => transfers.WriteStoreAsync(account, ct)).ConfigureAwait(false);

            // An early quota check (F-4.8), before anything is uploaded: the bytes of the packs ticketed here must fit
            // (on a logical-basis plan, the account must have room left at all). Commit checks again, exactly.
            var quota = request.Packs.Count > 0 ? await Quotas.StatusAsync(db, account, ct).ConfigureAwait(false) : null;
            long ticketed = 0;
            foreach (var plan in request.Packs)
            {
                var ids = plan.ChunkIds.Select(ChunkId).ToList();
                if (ids.Count is 0 or > TransferCoordinator.MaxPackEntries)
                {
                    throw Invalid($"A pack holds 1–{TransferCoordinator.MaxPackEntries} chunks.");
                }

                if (!await TransferLedger.AllDeclaredAsync(db, account, session.UploadId, ids, ct).ConfigureAwait(false))
                {
                    throw Invalid("A planned pack holds chunks this session hasn't declared.");
                }

                // Only packs that store something new get a ticket.
                if ((await TransferLedger.DeclareChunksAsync(db, account, session.UploadId, ids, pinUntil, ct).ConfigureAwait(false)).Count == 0)
                {
                    continue;
                }

                var checksum = Checksum(plan.Checksum);
                var length = Length(plan.Length, writeStore.Capabilities.MaxSingleUploadBytes, "pack");
                var pack = await Run(() => TransferLedger.PlanPackAsync(db, account, session.UploadId, new PlannedPack(Uuid(plan.PackId, "pack_id"), length, checksum.Sha256, checksum.Md5), writeStore.Id.Value, ct)).ConfigureAwait(false);
                if (pack.Stored)
                {
                    continue;
                }

                ticketed += pack.Length;
                if (quota is { QuotaBytes: { } limit } && (quota.Tier.QuotaBasis == QuotaBasis.Physical ? quota.PhysicalBytes + ticketed > limit : quota.LogicalBytes >= limit))
                {
                    throw new RpcException(new Status(StatusCode.ResourceExhausted, "This upload would take you over your storage quota. Free up space or ask for more."));
                }

                var store = await Run(() => transfers.StoreAsync(pack.StoreId, ct)).ConfigureAwait(false);
                response.PackTickets.Add(new PackTicket { PackId = plan.PackId, Ticket = await TransferCoordinator.UploadTicketAsync(store, pack.ObjectKey, pack.Length, checksum, ct).ConfigureAwait(false) });
            }

            foreach (var page in request.ManifestPages)
            {
                if (page.Index >= MaxManifestPages)
                {
                    throw Invalid("Manifest page index out of range.");
                }

                var checksum = Checksum(page.Checksum);
                var length = Length(page.Length, writeStore.Capabilities.MaxSingleUploadBytes, "manifest page");
                var planned = await TransferLedger.PlanPageAsync(db, account, session, (int)page.Index, length, checksum.Sha256, checksum.Md5, writeStore.Id.Value, ct).ConfigureAwait(false);
                var store = await Run(() => transfers.StoreAsync(planned.StoreId, ct)).ConfigureAwait(false);
                response.ManifestPageTickets.Add(new ManifestPageTicket { Index = page.Index, Ticket = await TransferCoordinator.UploadTicketAsync(store, planned.ObjectKey, planned.Length, new BlobChecksum(planned.Sha256, planned.Md5), ct).ConfigureAwait(false) });
            }
        }

        return response;
    }

    /// <inheritdoc />
    public override async Task<ConfirmPackResponse> ConfirmPack(ConfirmPackRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var account = await SessionAccountAsync(request.UploadId, context).ConfigureAwait(false);
        var ct = context.CancellationToken;
        var now = time.GetUtcNow();
        var session = await Run(() => TransferLedger.OpenSessionAsync(db, account, Uuid(request.UploadId, "upload_id"), now, ct)).ConfigureAwait(false);
        var pack = await TransferLedger.PackAsync(db, account, Uuid(request.PackId, "pack_id"), ct).ConfigureAwait(false);
        if (pack is null || pack.UploadId != session.UploadId)
        {
            throw new RpcException(new Status(StatusCode.NotFound, "No such pack in this upload session."));
        }

        if (pack.Stored)
        {
            return new ConfirmPackResponse();
        }

        if (request.IndexHash.Length != 32)
        {
            throw Invalid("index_hash must be 32 bytes.");
        }

        var index = await Run(() => transfers.ReadPackIndexAsync(pack, request.Entries.Count, request.IndexHash.ToByteArray(), ct)).ConfigureAwait(false);
        for (var i = 0; i < index.Entries.Count; i++)
        {
            var (want, got) = (index.Entries[i], request.Entries[i]);
            if (!got.ChunkId.Span.SequenceEqual(want.ChunkId.AsSpan()) || got.Offset != (ulong)want.Offset || got.Length != (uint)want.Length)
            {
                throw Invalid("The reported entries don't match the pack's index.");
            }
        }

        await Run(() => TransferLedger.ConfirmPackAsync(db, account, session.UploadId, pack, index, request.IndexHash.ToByteArray(), now, now + SessionTtl, ct)).ConfigureAwait(false);
        await transfers.RecordUploadAsync(account, pack.Length, ct).ConfigureAwait(false);
        return new ConfirmPackResponse();
    }

    /// <inheritdoc />
    public override async Task<GetDownloadTicketsResponse> GetDownloadTickets(GetDownloadTicketsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var access = await ReaderAsync(request.Scope, context).ConfigureAwait(false);
        var account = access.Owner;
        if (request.ChunkIds.Count is 0 or > MaxChunkIds)
        {
            throw Invalid($"Ask for 1–{MaxChunkIds} chunks.");
        }

        var version = await ReadableVersionAsync(access, request.VersionId, context.CancellationToken).ConfigureAwait(false);
        var response = new GetDownloadTicketsResponse();
        response.Ranges.AddRange(await Run(() => transfers.PlanDownloadsAsync(account, version, [.. request.ChunkIds.Select(ChunkId)], context.CancellationToken)).ConfigureAwait(false));
        return response;
    }

    /// <inheritdoc />
    public override async Task<GetManifestPageTicketsResponse> GetManifestPageTickets(GetManifestPageTicketsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var access = await ReaderAsync(request.Scope, context).ConfigureAwait(false);
        var account = access.Owner;
        if (request.Indexes.Count is 0 or > MaxPlans)
        {
            throw Invalid($"Ask for 1–{MaxPlans} pages.");
        }

        var version = await ReadableVersionAsync(access, request.VersionId, context.CancellationToken).ConfigureAwait(false);
        var wanted = request.Indexes.Distinct().Select(i => i <= int.MaxValue ? (int)i : throw Invalid("Page index out of range.")).ToList();
        var pages = await TransferLedger.PagesAsync(db, account, version, wanted, context.CancellationToken).ConfigureAwait(false);
        if (pages.Count != wanted.Count || pages.Any(p => !p.Verified))
        {
            throw new RpcException(new Status(StatusCode.NotFound, "No such manifest page."));
        }

        var response = new GetManifestPageTicketsResponse();
        foreach (var page in pages)
        {
            var store = await Run(() => transfers.StoreAsync(page.StoreId, context.CancellationToken)).ConfigureAwait(false);
            response.Tickets.Add(new ManifestPageTicket { Index = (uint)page.Index, Ticket = await TransferCoordinator.DownloadTicketAsync(store, page.ObjectKey, null, context.CancellationToken).ConfigureAwait(false) });
        }

        return response;
    }

    // ---- Helpers ----

    /// <summary>
    /// Where the caller may upload: their own account, or through a share as its editor (F-6.4), into the owner's account.
    /// The uploader needs a verified address and an active account, and so does the owner whose storage it uses.
    /// </summary>
    private async Task<(Guid Account, Guid? Editor, Guid? ShareId)> UploaderAsync(NamespaceScope? scope, ServerCallContext context)
    {
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var (account, editor, shareId) = (caller, (Guid?)null, (Guid?)null);
        if (scope is { ShareId.Length: > 0 })
        {
            var access = await ReaderAsync(scope, context).ConfigureAwait(false);
            if (access.Role != ScopeRole.Editor)
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "You can view this share but not change it."));
            }

            (account, editor, shareId) = (access.Owner, caller, access.ShareId);
        }

        return await registration.MayUploadAsync(caller, context.CancellationToken).ConfigureAwait(false)
            && (editor is null || await registration.MayUploadAsync(account, context.CancellationToken).ConfigureAwait(false))
            ? (account, editor, shareId)
            : throw new RpcException(new Status(StatusCode.FailedPrecondition, "Verify your email address before uploading."));
    }

    /// <summary>The account an upload session is in, if it's the caller's to continue (a share it went through must still allow it).</summary>
    private async Task<Guid> SessionAccountAsync(ByteString uploadId, ServerCallContext context)
    {
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        var holder = await TransferLedger.SessionHolderAsync(db, caller, Uuid(uploadId, "upload_id"), context.CancellationToken).ConfigureAwait(false)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "No such upload session."));
        if (holder.ShareId is { } share)
        {
            var access = await ShareScopes.ResolveAsync(db, caller, share, time.GetUtcNow(), context.CancellationToken).ConfigureAwait(false);
            if (access is not { Role: ScopeRole.Editor })
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "The share this upload goes through no longer lets you change it."));
            }
        }
        else if (!await registration.MayUploadAsync(caller, context.CancellationToken).ConfigureAwait(false))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Verify your email address before uploading."));
        }

        return holder.Account;
    }

    /// <summary>What the caller may read: their own namespace, or a share they hold (checked on every call, F-6.3).</summary>
    private async Task<NamespaceAccess> ReaderAsync(NamespaceScope? scope, ServerCallContext context)
    {
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        if (scope is not { ShareId.Length: > 0 })
        {
            return NamespaceAccess.Own(caller);
        }

        return await ShareScopes.ResolveAsync(db, caller, Uuid(scope.ShareId, "scope.share_id"), time.GetUtcNow(), context.CancellationToken).ConfigureAwait(false)
            ?? throw new RpcException(new Status(StatusCode.PermissionDenied, "No access through that share: it isn't yours, or it has ended."));
    }

    /// <summary>A version the access reaches; anything else is NOT_FOUND, whether or not it exists.</summary>
    private async Task<Guid> ReadableVersionAsync(NamespaceAccess access, ByteString versionId, CancellationToken ct)
    {
        var version = Uuid(versionId, "version_id");
        return await TransferLedger.VersionExistsAsync(db, access.Owner, version, ct).ConfigureAwait(false) && await ShareScopes.CoversVersionAsync(db, access, version, ct).ConfigureAwait(false)
            ? version
            : throw new RpcException(new Status(StatusCode.NotFound, "No such version."));
    }

    /// <summary>Runs a call, mapping refusals to status codes. A store that can't be used is UNAVAILABLE (try again later).</summary>
    private static async Task<T> Run<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (TransferRefusedException e)
        {
            throw new RpcException(new Status(
                e.Reason switch
                {
                    TransferRefusal.NotFound => StatusCode.NotFound,
                    TransferRefusal.Conflict => StatusCode.FailedPrecondition,
                    _ => StatusCode.InvalidArgument,
                },
                e.Message));
        }
        catch (StoreUnavailableException)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Storage is unavailable right now; try again later."));
        }
    }

    private static async Task Run(Func<Task> call) => await Run(async () =>
    {
        await call().ConfigureAwait(false);
        return true;
    }).ConfigureAwait(false);

    private static BlobChecksum Checksum(Protocol.Transfer.V1.Checksum? c) =>
        c is { Sha256.Length: 32, Md5.Length: 16 } ? new BlobChecksum(c.Sha256.ToByteArray(), c.Md5.ToByteArray()) : throw Invalid("checksum needs a 32-byte SHA-256 and a 16-byte MD5.");

    private static long Length(ulong length, long max, string what) =>
        length >= 1 && length <= (ulong)max ? (long)length : throw Invalid($"A {what} is 1 byte to {max} bytes.");

    private static byte[] ChunkId(ByteString b) => b.Length == 32 ? b.ToByteArray() : throw Invalid("Chunk IDs are 32 bytes.");

    private static Guid Uuid(ByteString b, string field) =>
        b.Length == 16 && new Guid(b.Span, bigEndian: true) is var g && g != Guid.Empty ? g : throw Invalid($"{field} must be a 16-byte ID.");

    private static ByteString Id(Guid g)
    {
        Span<byte> b = stackalloc byte[16];
        _ = g.TryWriteBytes(b, bigEndian: true, out _);
        return ByteString.CopyFrom(b);
    }

    private static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));
}

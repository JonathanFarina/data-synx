using System.Globalization;
using DataSynx.Api.Accounts;
using DataSynx.Data.Nodes;
using DataSynx.Protocol.Namespace.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace DataSynx.Api.Nodes;

/// <summary>
/// gRPC <c>NamespaceService</c>: reading the tree (F-4.2). Commit is F-4.3, the watch stream F-4.5, versions and trash
/// F-4.6; until then those calls answer UNIMPLEMENTED. Calls through a share (a non-empty scope) arrive with F-6.3.
/// </summary>
[Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
public sealed class NamespaceGrpcService(NpgsqlDataSource db) : NamespaceService.NamespaceServiceBase
{
    private const int DefaultPage = 1000;
    private const int MaxPage = 5000;

    /// <inheritdoc />
    public override async Task<GetSnapshotResponse> GetSnapshot(GetSnapshotRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var account = OwnNamespace(request.Scope, context);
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

        var page = await NamespaceReader.SnapshotAsync(db, account, after, size, context.CancellationToken).ConfigureAwait(false);
        var response = new GetSnapshotResponse();
        response.Nodes.AddRange(page.Nodes.Select(ToProto));
        if (page.NextAfter is { } next)
        {
            response.NextPageToken = FormattableString.Invariant($"s1.{position}.{next:N}");
        }
        else
        {
            response.Cursor = Cursor(position);
        }

        return response;
    }

    /// <inheritdoc />
    public override async Task<ListChangesResponse> ListChanges(ListChangesRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var account = OwnNamespace(request.Scope, context);
        var limit = PageSize(request.Limit);
        var head = await NamespaceReader.HeadAsync(db, account, context.CancellationToken).ConfigureAwait(false)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "No namespace."));

        // A cursor from before the floor (history compacted), from the future, or that isn't ours to read can't be trusted
        // to resume from: the client starts again from a snapshot.
        if (!TryParseCursor(request.Cursor, out var after) || after < head.FloorSeq || after > head.Seq)
        {
            return new ListChangesResponse { ResetRequired = true };
        }

        var batch = await NamespaceReader.ChangesAsync(db, account, after, limit, context.CancellationToken).ConfigureAwait(false);
        var response = new ListChangesResponse { Cursor = Cursor(batch.Position), HasMore = batch.HasMore };
        response.Changes.AddRange(batch.Nodes.Select(ToProto));

        // include_small_file_tickets: inline download tickets arrive with the transfer service (F-4.4). A reply without
        // them is valid: the client fetches tickets itself.
        return response;
    }

    private static Guid OwnNamespace(NamespaceScope? scope, ServerCallContext context)
    {
        if (scope is { ShareId.Length: > 0 })
        {
            throw new RpcException(new Status(StatusCode.Unimplemented, "Shared namespaces arrive with sharing (F-6.3)."));
        }

        return AccessTokenAuthenticationHandler.Claims(context).AccountId;
    }

    private static int PageSize(uint requested) => requested switch
    {
        0 => DefaultPage,
        <= MaxPage => (int)requested,
        _ => throw new RpcException(new Status(StatusCode.InvalidArgument, $"At most {MaxPage} per page.")),
    };

    private static string Cursor(long seq) => FormattableString.Invariant($"c1.{seq}");

    private static bool TryParseCursor(string cursor, out long seq)
    {
        seq = 0;
        return cursor.StartsWith("c1.", StringComparison.Ordinal)
            && long.TryParse(cursor.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out seq);
    }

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

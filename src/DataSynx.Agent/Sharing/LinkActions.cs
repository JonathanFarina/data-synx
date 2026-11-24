using DataSynx.Core.Crypto;
using DataSynx.Agent.Engine;
using DataSynx.Keys;
using DataSynx.Sync.Secrets;
using Google.Protobuf;
using Grpc.Core;
using AgentV1 = DataSynx.Protocol.Agent.V1;
using SharingV1 = DataSynx.Protocol.Sharing.V1;

namespace DataSynx.Agent.Sharing;

/// <summary>
/// Public links to this account's files and folders (F-8.7, encryption.md §6.2). The link's secret is made here and kept
/// only in this device's secret store and the URL's fragment; the server gets the node key wrapped under a key derived from
/// it, the hash of the link's auth key and the sealed name.
/// </summary>
public sealed class LinkActions(SharingV1.LinkService.LinkServiceClient links, SyncEngine engine, SessionStore sessions, string syncRoot, Uri server, Func<Metadata> auth, TimeProvider time)
{
    /// <summary>The shortest password a link may have.</summary>
    public const int MinimumPasswordLength = 8;

    /// <summary>Makes a link to the file or folder at <paramref name="path"/>, returning its URL.</summary>
    /// <exception cref="RpcException">It can't be made (with the reason for the user).</exception>
    public async Task<AgentV1.CreateLinkResponse> CreateAsync(string path, string? password, long expiresUnixSeconds, bool downloadOnly, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        var relative = path.Replace('\\', '/').Trim('/');
        if (relative.Length == 0)
        {
            throw Refused("Choose a file or folder inside your DataSynx folder.");
        }

        password = string.IsNullOrEmpty(password) ? null : password;
        if (password is { Length: < MinimumPasswordLength })
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"Choose a password of at least {MinimumPasswordLength} characters, or none."));
        }

        var linkId = Guid.CreateVersion7();
        try
        {
            return await engine.WithNodeAsync(relative, async (node, key) =>
            {
                var folder = node.Kind == Sync.State.NodeKind.Folder;
                var (record, secret) = PublicLinks.Create(key, linkId, password);
                using (secret)
                {
                    var request = new SharingV1.CreateLinkRequest
                    {
                        LinkId = Id(linkId),
                        NodeId = Id(node.NodeId),
                        WrappedNodeKey = ByteString.CopyFrom(record.WrappedNodeKey),
                        AuthHash = ByteString.CopyFrom(record.AuthVerifier),
                        DownloadOnly = downloadOnly,
                        ExpiresUnixSeconds = expiresUnixSeconds,
                    };
                    using (var access = PublicLinks.Derive(secret, record, password))
                    {
                        request.SealedMetadata = ByteString.CopyFrom(PublicLinks.SealMetadata(access, linkId, node.NodeId, folder, relative.Split('/')[^1]));
                    }

                    if (record is { PasswordSalt: { } salt, PasswordKdf: { } kdf })
                    {
                        request.Password = new SharingV1.LinkPassword { Salt = ByteString.CopyFrom(salt), MemoryKib = (uint)kdf.MemoryKiB, Iterations = (uint)kdf.Iterations, Parallelism = (uint)Argon2idParameters.Parallelism };
                    }

                    var created = await links.CreateLinkAsync(request, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
                    var fragment = secret.ToFragment();
                    sessions.SaveLinkFragment(linkId, fragment);
                    return new AgentV1.CreateLinkResponse { LinkId = Id(linkId), Url = Url(created.OpenAddress, linkId, fragment) };
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw Refused(e.Message);
        }
    }

    /// <summary>This account's links, newest first; the secrets of links that ended are forgotten.</summary>
    public async Task<AgentV1.ListLinksResponse> ListAsync(CancellationToken cancellationToken)
    {
        var all = new List<SharingV1.Link>();
        var address = string.Empty;
        var request = new SharingV1.ListLinksRequest { PageSize = 500 };
        do
        {
            var page = await links.ListLinksAsync(request, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
            all.AddRange(page.Links);
            address = page.OpenAddress;
            request.PageToken = page.NextPageToken;
        }
        while (request.PageToken.Length > 0);

        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var response = new AgentV1.ListLinksResponse();
        foreach (var l in all.OrderByDescending(l => l.CreatedUnixSeconds))
        {
            var linkId = IdOf(l.LinkId);
            var status = l switch
            {
                { RevokedUnixSeconds: > 0 } => AgentV1.LinkStatus.Revoked,
                { TakenDownUnixSeconds: > 0 } => AgentV1.LinkStatus.TakenDown,
                { NeedsNewSecret: true } => AgentV1.LinkStatus.NeedsNewAddress,
                { ExpiresUnixSeconds: > 0 } when l.ExpiresUnixSeconds <= now => AgentV1.LinkStatus.Expired,
                _ => AgentV1.LinkStatus.Active,
            };
            if (status is AgentV1.LinkStatus.Revoked or AgentV1.LinkStatus.TakenDown or AgentV1.LinkStatus.NeedsNewAddress)
            {
                sessions.RemoveLink(linkId); // it opens nothing any more
            }

            var path = engine.LocalPathOf(IdOf(l.NodeId)) ?? string.Empty;
            var fragment = status is AgentV1.LinkStatus.Active or AgentV1.LinkStatus.Expired ? sessions.LinkFragment(linkId) : null;
            response.Links.Add(new AgentV1.PublicLink
            {
                LinkId = l.LinkId,
                Path = path,
                Folder = path.Length > 0 && Directory.Exists(Path.Combine(syncRoot, path)),
                Url = fragment is null ? string.Empty : Url(address, linkId, fragment),
                PasswordProtected = l.PasswordProtected,
                DownloadOnly = l.DownloadOnly,
                CreatedUnixSeconds = l.CreatedUnixSeconds,
                ExpiresUnixSeconds = l.ExpiresUnixSeconds,
                Opens = l.Opens,
                Status = status,
            });
        }

        return response;
    }

    /// <summary>Changes a link's expiry and whether it's download-only (its address stays the same). The server refuses an expiry in the past.</summary>
    public async Task UpdateAsync(Guid linkId, long expiresUnixSeconds, bool downloadOnly, CancellationToken cancellationToken)
    {
        await links.UpdateLinkAsync(new SharingV1.UpdateLinkRequest { LinkId = Id(linkId), ExpiresUnixSeconds = expiresUnixSeconds, DownloadOnly = downloadOnly }, auth(), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Ends a link at once and forgets its secret.</summary>
    public async Task RevokeAsync(Guid linkId, CancellationToken cancellationToken)
    {
        await links.RevokeLinkAsync(new SharingV1.RevokeLinkRequest { LinkId = Id(linkId) }, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
        sessions.RemoveLink(linkId);
    }

    /// <summary>Who opened a link (when, from roughly where, with what), newest first.</summary>
    public async Task<AgentV1.GetLinkAccessLogResponse> AccessLogAsync(Guid linkId, CancellationToken cancellationToken)
    {
        var page = await links.GetLinkAccessLogAsync(new SharingV1.GetLinkAccessLogRequest { LinkId = Id(linkId), PageSize = 100 }, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
        var response = new AgentV1.GetLinkAccessLogResponse();
        response.Entries.AddRange(page.Entries.OrderByDescending(e => e.AtUnixSeconds).Select(e => new AgentV1.LinkAccessEntry
        {
            AtUnixSeconds = e.AtUnixSeconds,
            IpPrefix = e.IpPrefix,
            Client = e.UserAgentClass,
            Bytes = e.Bytes,
        }));
        return response;
    }

    /// <summary><c>https://host/l/id#secret</c>, on the server's web host (or the server itself if it didn't say).</summary>
    private string Url(string openAddress, Guid linkId, string fragment)
    {
        var host = openAddress.Length > 0 ? openAddress.TrimEnd('/') : server.GetLeftPart(UriPartial.Authority);
        return $"{host}/l/{linkId:D}#{fragment}";
    }

    private static RpcException Refused(string message) => new(new Status(StatusCode.FailedPrecondition, message));

    private static ByteString Id(Guid id) => ByteString.CopyFrom(id.ToByteArray(bigEndian: true));

    private static Guid IdOf(ByteString id) => new(id.Span, bigEndian: true);
}

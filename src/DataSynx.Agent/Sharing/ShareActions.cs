using DataSynx.Agent.Engine;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Sync.Sharing;
using Grpc.Core;
using AgentV1 = DataSynx.Protocol.Agent.V1;
using SharingV1 = DataSynx.Protocol.Sharing.V1;

namespace DataSynx.Agent.Sharing;

/// <summary>
/// What the user does with shares given to them, through the local API (F-6.5): list them, accept one (checked first:
/// its granter's keys against the pins, its grant against those keys) into <see cref="SyncEngine.SharedFolderName"/>,
/// decline or leave one, and trust a granter's new keys.
/// </summary>
/// <param name="account">The unlocked account keys.</param>
/// <param name="directory">The server.</param>
/// <param name="engine">The own tree's engine (it places mounts).</param>
/// <param name="mounts">The share engines (woken after a change).</param>
/// <param name="time">The clock.</param>
public sealed class ShareActions(AccountKeys account, IShareDirectory directory, SyncEngine engine, ShareMounts mounts, TimeProvider time)
{
    /// <summary>The shares this account received, newest first.</summary>
    public async Task<AgentV1.ListSharesResponse> ListAsync(CancellationToken cancellationToken)
    {
        var places = mounts.Places().ToDictionary(p => p.ShareId);
        var own = OwnFingerprint();
        var response = new AgentV1.ListSharesResponse();
        foreach (var s in (await directory.ReceivedAsync(cancellationToken).ConfigureAwait(false)).OrderByDescending(s => s.CreatedUnixSeconds))
        {
            var granter = new Guid(s.GranterAccountId.Span, bigEndian: true);
            var folder = s.Grant is { } g && TryDecode(g.Grant.Span) is { } grant ? grant.NodeIsFolder : true;
            if (s.AccountDeletionUnixSeconds > 0)
            {
                // Paused: the owner (or granter) is deleting their account, and the key directory no longer offers it
                // (F-3.9). Listed from what this device pinned, with when it ends.
                var pin = mounts.Pins.Get(granter);
                response.Shares.Add(new AgentV1.ReceivedShare
                {
                    ShareId = s.ShareId,
                    OwnerEmail = s.OwnerEmail,
                    GranterEmail = pin?.Email ?? s.OwnerEmail,
                    CanEdit = s.Role == SharingV1.ShareRole.Editor,
                    CanReshare = s.CanReshare,
                    Status = s.Status == SharingV1.ShareStatus.Pending ? AgentV1.ReceivedShareStatus.Pending : s.Status == SharingV1.ShareStatus.Active ? AgentV1.ReceivedShareStatus.Active : AgentV1.ReceivedShareStatus.Ended,
                    Folder = folder,
                    ExpiresUnixSeconds = s.ExpiresUnixSeconds,
                    MountPath = places.TryGetValue(new Guid(s.ShareId.Span, bigEndian: true), out var paused) ? paused.LocalPath : string.Empty,
                    SafetyNumber = pin is null ? string.Empty : IdentityPins.SafetyNumberWith(account.AccountId, own, pin),
                    Verified = pin?.Verified ?? false,
                    AccountDeletionUnixSeconds = s.AccountDeletionUnixSeconds,
                });
                continue;
            }

            var check = mounts.Pins.Check(await directory.IdentityAsync(granter, cancellationToken).ConfigureAwait(false));
            response.Shares.Add(new AgentV1.ReceivedShare
            {
                ShareId = s.ShareId,
                OwnerEmail = s.OwnerEmail,
                GranterEmail = check.Pin.Email,
                CanEdit = s.Role == SharingV1.ShareRole.Editor,
                CanReshare = s.CanReshare,
                Status = s.Status switch
                {
                    SharingV1.ShareStatus.Pending => AgentV1.ReceivedShareStatus.Pending,
                    SharingV1.ShareStatus.Active => AgentV1.ReceivedShareStatus.Active,
                    _ => AgentV1.ReceivedShareStatus.Ended,
                },
                Folder = folder,
                ExpiresUnixSeconds = s.ExpiresUnixSeconds,
                MountPath = places.TryGetValue(new Guid(s.ShareId.Span, bigEndian: true), out var place) ? place.LocalPath : string.Empty,
                SafetyNumber = IdentityPins.SafetyNumberWith(account.AccountId, own, check.Pin),
                KeysChanged = check.Outcome == PinOutcome.Changed,
                Verified = check.Pin.Verified,
            });
        }

        return response;
    }

    /// <summary>Accepts a share into "Shared with me" as <paramref name="name"/> (default: the owner's address).</summary>
    /// <exception cref="RpcException">The share can't be accepted (with the reason for the user).</exception>
    public async Task<string> AcceptAsync(Guid shareId, string? name, CancellationToken cancellationToken)
    {
        var share = await FindAsync(shareId, cancellationToken).ConfigureAwait(false);
        if (share.Status != SharingV1.ShareStatus.Pending || share.Grant is not { } grant)
        {
            throw Refused(share.Status == SharingV1.ShareStatus.Active ? "That share is already accepted." : "That share can't be accepted any more.");
        }

        var check = mounts.Pins.Check(await directory.IdentityAsync(new Guid(share.GranterAccountId.Span, bigEndian: true), cancellationToken).ConfigureAwait(false));
        if (check.Outcome == PinOutcome.Changed)
        {
            throw Refused($"{check.Pin.Email}'s keys have changed since this device last saw them. Compare safety numbers with them, then trust the new keys.");
        }

        ShareGrant accepted;
        try
        {
            NodeKey key;
            (accepted, key) = ShareSeal.Accept(account, new SealedShare(grant.Grant.ToByteArray(), grant.Signature.ToByteArray(), grant.SealedNodeKey.ToByteArray()),
                check.Pin.SigningPublicKey, time.GetUtcNow());
            key.Dispose();
        }
        catch (Exception e) when (e is InvalidDataException or KeyUnwrapException or ArgumentException)
        {
            throw Refused("The share's grant doesn't check out, so it wasn't accepted.");
        }

        if (accepted.ShareId != shareId)
        {
            throw Refused("The share's grant is for another share, so it wasn't accepted.");
        }

        if (!accepted.NodeIsFolder)
        {
            throw Refused("Shared files can't be synced by this agent yet (only folders).");
        }

        var placed = await engine.PlaceMountAsync(shareId, SyncEngine.SharedFolderName, string.IsNullOrWhiteSpace(name) ? share.OwnerEmail : name,
            (request, ct) => directory.AcceptAsync(request, ct), cancellationToken).ConfigureAwait(false);
        mounts.Wake();
        return placed.LocalPath;
    }

    /// <summary>Declines a pending share, or leaves an accepted one (its folder goes from this tree).</summary>
    public async Task DeclineAsync(Guid shareId, CancellationToken cancellationToken)
    {
        await FindAsync(shareId, cancellationToken).ConfigureAwait(false);
        await directory.DeclineAsync(shareId, cancellationToken).ConfigureAwait(false);
        engine.Wake();
        mounts.Wake();
    }

    /// <summary>Trusts the granter's new keys (the user compared safety numbers). Returns the new safety number.</summary>
    public async Task<string> TrustNewKeysAsync(Guid shareId, CancellationToken cancellationToken)
    {
        var share = await FindAsync(shareId, cancellationToken).ConfigureAwait(false);
        var check = mounts.Pins.Check(await directory.IdentityAsync(new Guid(share.GranterAccountId.Span, bigEndian: true), cancellationToken).ConfigureAwait(false));
        if (check.Outcome != PinOutcome.Changed)
        {
            throw Refused($"{check.Pin.Email}'s keys haven't changed.");
        }

        mounts.Pins.AcceptChange(check);
        mounts.Wake();
        return IdentityPins.SafetyNumberWith(account.AccountId, OwnFingerprint(), check.Published);
    }

    /// <summary>
    /// Shares the folder at <paramref name="path"/> with <paramref name="email"/>: sealed to their pinned keys if they have
    /// an account, otherwise as an invite this agent completes once they sign up.
    /// </summary>
    /// <exception cref="RpcException">It can't be shared (with the reason for the user).</exception>
    public async Task<AgentV1.ShareFolderResponse> ShareFolderAsync(string path, string email, bool canEdit, bool canReshare, long expiresUnixSeconds, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        var role = canEdit ? SharingV1.ShareRole.Editor : SharingV1.ShareRole.Viewer;
        try
        {
            return await engine.WithNodeAsync(path, async (node, key) =>
            {
                if (node.Kind != Sync.State.NodeKind.Folder)
                {
                    throw Refused("Only folders can be shared from the agent for now.");
                }

                var shareId = Guid.CreateVersion7();
                var request = new SharingV1.CreateSharesRequest { NodeId = Id(node.NodeId) };
                var response = new AgentV1.ShareFolderResponse { ShareId = Id(shareId) };
                if (await directory.IdentityByEmailAsync(email.Trim(), cancellationToken).ConfigureAwait(false) is not { } identity)
                {
                    request.Shares.Add(new SharingV1.NewShare
                    {
                        ShareId = Id(shareId),
                        Invite = new SharingV1.Invite { Email = email.Trim(), Role = role, CanReshare = canReshare, ExpiresUnixSeconds = expiresUnixSeconds },
                    });
                    response.Invited = true;
                }
                else
                {
                    var check = mounts.Pins.Check(identity);
                    if (check.Outcome == PinOutcome.Changed)
                    {
                        throw Refused($"{check.Pin.Email}'s keys have changed since this device last saw them. Compare safety numbers with them first.");
                    }

                    request.Shares.Add(new SharingV1.NewShare
                    {
                        ShareId = Id(shareId),
                        Grant = Seal(shareId, node.NodeId, key, role, canReshare, expiresUnixSeconds, check.Pin),
                    });
                    response.SafetyNumber = IdentityPins.SafetyNumberWith(account.AccountId, OwnFingerprint(), check.Pin);
                }

                await directory.CreateAsync(request, cancellationToken).ConfigureAwait(false);
                return response;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw Refused(e.Message);
        }
    }

    /// <summary>The shares of this account's tree, newest first.</summary>
    public async Task<AgentV1.ListOwnedSharesResponse> ListOwnedAsync(CancellationToken cancellationToken)
    {
        var response = new AgentV1.ListOwnedSharesResponse();
        foreach (var s in (await directory.OwnedAsync(cancellationToken).ConfigureAwait(false)).OrderByDescending(s => s.CreatedUnixSeconds))
        {
            response.Shares.Add(new AgentV1.OwnedShare
            {
                ShareId = s.ShareId,
                Path = engine.LocalPathOf(new Guid(s.NodeId.Span, bigEndian: true)) ?? string.Empty,
                RecipientEmail = s.RecipientEmail,
                CanEdit = s.Role == SharingV1.ShareRole.Editor,
                CanReshare = s.CanReshare,
                Status = s.Status switch
                {
                    SharingV1.ShareStatus.Invited => AgentV1.OwnedShareStatus.Invited,
                    SharingV1.ShareStatus.Pending => AgentV1.OwnedShareStatus.Pending,
                    SharingV1.ShareStatus.Active => AgentV1.OwnedShareStatus.Active,
                    _ => AgentV1.OwnedShareStatus.Ended,
                },
                ExpiresUnixSeconds = s.ExpiresUnixSeconds,
                ByMe = new Guid(s.GranterAccountId.Span, bigEndian: true) == account.AccountId,
            });
        }

        return response;
    }

    /// <summary>
    /// Ends a share of this account's tree at once (and what was shared onward from it), then re-keys the folder so the
    /// former recipient can't read what's added later (encryption.md §6.3, D-58). The folder's other shares get grants for
    /// the new key; links to it need new addresses.
    /// </summary>
    public async Task<AgentV1.RevokeShareResponse> RevokeAsync(Guid shareId, CancellationToken cancellationToken)
    {
        var owned = await directory.OwnedAsync(cancellationToken).ConfigureAwait(false);
        var share = owned.FirstOrDefault(s => new Guid(s.ShareId.Span, bigEndian: true) == shareId)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "There's no share with that ID of this account's files."));
        await directory.RevokeAsync(shareId, cancellationToken).ConfigureAwait(false);
        var response = new AgentV1.RevokeShareResponse();
        var nodeId = new Guid(share.NodeId.Span, bigEndian: true);
        if (share.Status is SharingV1.ShareStatus.Invited or SharingV1.ShareStatus.Declined or SharingV1.ShareStatus.Revoked)
        {
            return response; // the recipient never had the key
        }

        if (share.Grant is not { } old || TryDecode(old.Grant.Span) is not { NodeIsFolder: true })
        {
            response.Notes.Add("A shared file keeps its key: what they downloaded stays readable to them, but they can't fetch it any more.");
            return response;
        }

        try
        {
            response.Renewed = await engine.RekeyFolderAsync(nodeId, next => RenewAsync(owned, shareId, nodeId, next, response, cancellationToken), cancellationToken).ConfigureAwait(false);
            response.Rekeyed = true;
        }
        catch (InvalidOperationException e)
        {
            response.Notes.Add($"The share has ended, but the folder wasn't re-keyed: {e.Message}");
            return response;
        }

        var stale = (await directory.LinksAsync(nodeId, cancellationToken).ConfigureAwait(false)).Count(l => l is { RevokedUnixSeconds: 0, TakenDownUnixSeconds: 0, NeedsNewSecret: true });
        if (stale > 0)
        {
            response.Notes.Add($"{stale} public link{(stale == 1 ? string.Empty : "s")} to this folder stopped working with the new key; create {(stale == 1 ? "it" : "them")} again to share the folder by link.");
        }

        return response;
    }

    /// <summary>Gives the folder's other live shares from this account a grant for its new key.</summary>
    private async Task<uint> RenewAsync(IReadOnlyList<SharingV1.Share> owned, Guid revoked, Guid nodeId, NodeKey next, AgentV1.RevokeShareResponse response, CancellationToken cancellationToken)
    {
        uint renewed = 0;
        foreach (var s in owned)
        {
            var id = new Guid(s.ShareId.Span, bigEndian: true);
            if (id == revoked || new Guid(s.NodeId.Span, bigEndian: true) != nodeId || s.Status is not (SharingV1.ShareStatus.Pending or SharingV1.ShareStatus.Active))
            {
                continue;
            }

            if (new Guid(s.GranterAccountId.Span, bigEndian: true) != account.AccountId)
            {
                response.Notes.Add($"{s.RecipientEmail} was given this folder by someone else; it stops opening for them until it's shared with them again.");
                continue;
            }

            var check = mounts.Pins.Check(await directory.IdentityAsync(new Guid(s.RecipientAccountId.Span, bigEndian: true), cancellationToken).ConfigureAwait(false));
            if (check.Outcome == PinOutcome.Changed)
            {
                response.Notes.Add($"{check.Pin.Email}'s keys have changed, so their share wasn't given the new key. Compare safety numbers with them, then share again.");
                continue;
            }

            var expires = s.ExpiresUnixSeconds;
            await directory.UpdateGrantAsync(id, Seal(id, nodeId, next, s.Role, s.CanReshare, expires, check.Pin), cancellationToken).ConfigureAwait(false);
            renewed++;
        }

        return renewed;
    }

    /// <summary>A grant from this account, sealed to <paramref name="recipient"/>'s pinned keys.</summary>
    private SharingV1.SealedGrant Seal(Guid shareId, Guid nodeId, NodeKey key, SharingV1.ShareRole role, bool canReshare, long expiresUnixSeconds, Sync.State.IdentityPin recipient)
    {
        var grant = new ShareGrant(shareId, nodeId, key.Kind == Keys.NodeKind.Folder, key.Generation,
            role == SharingV1.ShareRole.Editor ? Core.Formats.ShareRole.Editor : Core.Formats.ShareRole.Viewer, canReshare, account.AccountId, recipient.AccountId,
            recipient.Fingerprint, DateTimeOffset.FromUnixTimeMilliseconds(time.GetUtcNow().ToUnixTimeMilliseconds()),
            expiresUnixSeconds == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(expiresUnixSeconds));
        var sealedShare = ShareSeal.Create(account.IdentitySigning, key, grant, recipient.AgreementPublicKey, recipient.SigningPublicKey);
        return new SharingV1.SealedGrant
        {
            Grant = Google.Protobuf.ByteString.CopyFrom(sealedShare.Grant),
            Signature = Google.Protobuf.ByteString.CopyFrom(sealedShare.Signature),
            SealedNodeKey = Google.Protobuf.ByteString.CopyFrom(sealedShare.SealedNodeKey),
        };
    }

    private static Google.Protobuf.ByteString Id(Guid id) => Google.Protobuf.ByteString.CopyFrom(id.ToByteArray(bigEndian: true));

    private async Task<SharingV1.Share> FindAsync(Guid shareId, CancellationToken cancellationToken) =>
        (await directory.ReceivedAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(s => new Guid(s.ShareId.Span, bigEndian: true) == shareId)
        ?? throw new RpcException(new Status(StatusCode.NotFound, "There's no share with that ID for this account."));

    private byte[] OwnFingerprint() => ShareGrant.IdentityFingerprint(account.Material.IdentityAgreementPublicKey, account.Material.IdentitySigningPublicKey);

    private static ShareGrant? TryDecode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return ShareGrant.Decode(bytes);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static RpcException Refused(string message) => new(new Status(StatusCode.FailedPrecondition, message));
}

using DataSynx.Core.Formats;
using DataSynx.Sync.Sharing;

namespace DataSynx.Agent.Sharing;

/// <summary>
/// <see cref="IVersionAuthors"/> from signed grants (F-6.5): an author other than this account may have written a version
/// if they are the tree's owner, or <see cref="EditRights"/> finds a chain of Editor grants from the owner to them on the
/// version's node or above it. Every grant is verified with its granter's pinned identity key first, and the author's key
/// is their pinned key: a change of keys is refused until the user accepts it. Grants are cached and fetched again (at most
/// every <see cref="RefetchAfter"/>) when an author isn't covered by the ones held, since a grant may be newer. One
/// fetcher calls it, one version at a time.
/// </summary>
/// <param name="self">This account.</param>
/// <param name="selfSigningKey">This account's identity signing key.</param>
/// <param name="owner">The tree's owner (this account, for its own tree).</param>
/// <param name="grants">Fetches the grants that bear on the tree (signed bytes and signature).</param>
/// <param name="directory">Other accounts' published keys.</param>
/// <param name="pins">This device's pins.</param>
/// <param name="inTree">
/// Through a share: whether a node is in the shared subtree as this device knows it. The server lists grants on the shared
/// node, inside it and above it; a grant on a node outside the subtree is above it (this device can't see the order of
/// nodes up there, so they count as one level). Null for the own tree, where the path goes all the way up.
/// </param>
/// <param name="time">The clock.</param>
public sealed class GrantAuthors(
    Guid self, byte[] selfSigningKey, Guid owner, Func<CancellationToken, Task<IReadOnlyList<(byte[] Grant, byte[] Signature)>>> grants,
    IShareDirectory directory, IdentityPins pins, Func<Guid, bool>? inTree, TimeProvider time) : IVersionAuthors
{
    /// <summary>Stands for every node above a shared subtree.</summary>
    private static readonly Guid Above = new("ffffffff-ffff-7fff-bfff-ffffffffffff");

    private List<ShareGrant>? _grants;
    private DateTimeOffset _fetched = DateTimeOffset.MinValue;

    /// <summary>Shortest time between fetching the grants again.</summary>
    public TimeSpan RefetchAfter { get; init; } = TimeSpan.FromSeconds(5);

    /// <inheritdoc />
    public async Task<byte[]?> SigningKeyAsync(Guid author, IReadOnlyList<Guid> path, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (author == self)
        {
            return selfSigningKey;
        }

        if (author != owner)
        {
            var held = _grants ?? await FetchAsync(cancellationToken).ConfigureAwait(false);
            if (!Covers(held) && time.GetUtcNow() - _fetched >= RefetchAfter)
            {
                held = await FetchAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!Covers(held))
            {
                return null;
            }
        }

        return await PinnedKeyAsync(author, cancellationToken).ConfigureAwait(false);

        bool Covers(List<ShareGrant> held)
        {
            var known = inTree is null ? path : [.. path.Where(inTree), Above];
            return EditRights.MayHaveWritten(owner, author, known, at, inTree is null ? held : [.. held.Select(g => inTree(g.NodeId) ? g : g with { NodeId = Above })]);
        }
    }

    private async Task<List<ShareGrant>> FetchAsync(CancellationToken cancellationToken)
    {
        var verified = new List<ShareGrant>();
        foreach (var (bytes, signature) in await grants(cancellationToken).ConfigureAwait(false))
        {
            ShareGrant claimed;
            try
            {
                claimed = ShareGrant.Decode(bytes);
            }
            catch (InvalidDataException)
            {
                continue;
            }

            if (await PinnedKeyAsync(claimed.GranterAccountId, cancellationToken).ConfigureAwait(false) is not { } granterKey)
            {
                continue;
            }

            try
            {
                verified.Add(ShareGrant.Verify(granterKey, bytes, signature));
            }
            catch (InvalidDataException)
            {
                // not signed by its granter: ignored
            }
        }

        _grants = verified;
        _fetched = time.GetUtcNow();
        return verified;
    }

    /// <summary>An account's identity signing key as pinned on this device (pinned now if first seen); null if it changed.</summary>
    private async Task<byte[]?> PinnedKeyAsync(Guid account, CancellationToken cancellationToken)
    {
        if (account == self)
        {
            return selfSigningKey;
        }

        if (pins.Get(account) is { } pin)
        {
            return pin.SigningPublicKey;
        }

        var check = pins.Check(await directory.IdentityAsync(account, cancellationToken).ConfigureAwait(false));
        return check.Outcome == PinOutcome.Changed ? null : check.Pin.SigningPublicKey;
    }
}

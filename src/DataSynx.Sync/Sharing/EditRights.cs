using DataSynx.Core.Formats;

namespace DataSynx.Sync.Sharing;

/// <summary>
/// Whether the author of a version in someone else's tree had the right to write it (F-6.4, encryption.md §4.5). The
/// server enforces roles, but a client doesn't take its word: it follows the chain of signed grants back to the owner
/// itself. Every grant given here must already be verified against its granter's pinned identity key
/// (<see cref="ShareGrant.Verify"/>). A grant can't show that it was revoked, so this proves the right was given, and
/// the server's refusal of writes after a revocation does the rest.
/// </summary>
public static class EditRights
{
    /// <summary>Longest chain of re-shares followed back to the owner.</summary>
    public const int MaxChain = 8;

    /// <summary>
    /// True if <paramref name="author"/> is the owner, or holds an Editor grant valid at <paramref name="at"/> for the
    /// node or an ancestor, whose granter was the owner, or held when granting an Editor grant with the re-share right
    /// for the same node or one above it, going back to the owner the same way.
    /// </summary>
    /// <param name="owner">The tree's owner.</param>
    /// <param name="author">The version's author (from its signature, already checked).</param>
    /// <param name="path">The version's node, then each ancestor up to the owner's root.</param>
    /// <param name="at">When the version was made.</param>
    /// <param name="verifiedGrants">Grants on that path, each verified with its granter's pinned key.</param>
    public static bool MayHaveWritten(Guid owner, Guid author, IReadOnlyList<Guid> path, DateTimeOffset at, IReadOnlyCollection<ShareGrant> verifiedGrants)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(verifiedGrants);
        return author == owner || Holds(owner, author, path, 0, at, verifiedGrants, needReshare: false, depth: 0);
    }

    /// <summary>Whether <paramref name="who"/> held a qualifying grant at <paramref name="at"/> for path[from] or above.</summary>
    private static bool Holds(Guid owner, Guid who, IReadOnlyList<Guid> path, int from, DateTimeOffset at, IReadOnlyCollection<ShareGrant> grants, bool needReshare, int depth)
    {
        if (depth >= MaxChain)
        {
            return false;
        }

        foreach (var g in grants)
        {
            var place = IndexOf(path, g.NodeId);
            if (place >= from && g.RecipientAccountId == who && g.Role == ShareRole.Editor && (!needReshare || g.CanReshare) && g.CreatedAt <= at && !g.IsExpired(at)
                && (g.GranterAccountId == owner || Holds(owner, g.GranterAccountId, path, place, g.CreatedAt, grants, needReshare: true, depth + 1)))
            {
                return true;
            }
        }

        return false;
    }

    private static int IndexOf(IReadOnlyList<Guid> path, Guid node)
    {
        for (var i = 0; i < path.Count; i++)
        {
            if (path[i] == node)
            {
                return i;
            }
        }

        return -1;
    }
}

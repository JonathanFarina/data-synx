using Npgsql;

namespace DataSynx.Data.Nodes;

/// <summary>A share's role, as the server enforces it (numbers match the grant format).</summary>
public enum ScopeRole : short
{
    /// <summary>Read only.</summary>
    Viewer = 1,

    /// <summary>Read and write.</summary>
    Editor = 2,

    /// <summary>The namespace's owner.</summary>
    Owner = 3,
}

/// <summary>
/// What a call may reach (F-6.3): the caller's own namespace, or, through a share, the subtree under the share's node in
/// its owner's namespace.
/// </summary>
/// <param name="Owner">Whose namespace the call reads (or writes).</param>
/// <param name="Root">The shared node, or null for the caller's own namespace.</param>
/// <param name="Role">What the caller may do there.</param>
/// <param name="ShareId">The share the call goes through, if any.</param>
public sealed record NamespaceAccess(Guid Owner, Guid? Root, ScopeRole Role, Guid? ShareId)
{
    /// <summary>The caller's own namespace.</summary>
    public static NamespaceAccess Own(Guid account) => new(account, null, ScopeRole.Owner, null);

    /// <summary>Whether this is the caller's own namespace.</summary>
    public bool IsOwn => Root is null;
}

/// <summary>
/// Resolves calls through shares and checks that what they touch lies inside the share (F-6.3, D-54). Access follows the
/// share's row: it must be the caller's, active and unexpired, checked on every call.
/// </summary>
public static class ShareScopes
{
    /// <summary>
    /// SQL, on an unaliased <c>shares</c> row: neither its owner nor its granter is waiting to be deleted (F-3.9). A share
    /// is paused while either is: nothing is read, written or shared onward through it.
    /// </summary>
    public const string NotPaused = "NOT EXISTS (SELECT 1 FROM accounts x WHERE x.id IN (shares.owner_account_id, shares.granter_account_id) AND x.deletion_requested_at IS NOT NULL)";

    /// <summary>The subtree under <c>@root</c> in <c>@a</c>'s namespace, trash included; mounts (other people's shares) left out.</summary>
    internal const string Subtree = """
        WITH RECURSIVE sub(node_id) AS (
            SELECT node_id FROM nodes WHERE account_id = @a AND node_id = @root AND purged_at IS NULL
            UNION ALL
            SELECT c.node_id FROM nodes c JOIN sub ON c.parent_id = sub.node_id WHERE c.account_id = @a AND c.kind <> 3)
        """;

    /// <summary>The access a share gives the caller, or null if it gives none (not theirs, not active, expired, or paused).</summary>
    public static async Task<NamespaceAccess?> ResolveAsync(NpgsqlDataSource db, Guid caller, Guid shareId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        // Paused while the owner, or whoever granted it, waits to be deleted (F-3.9): nothing reaches the tree through it.
        await using var cmd = db.CreateCommand("""
            SELECT s.owner_account_id, s.node_id, s.role FROM shares s
            JOIN accounts o ON o.id = s.owner_account_id JOIN accounts g ON g.id = s.granter_account_id
            WHERE s.share_id = @s AND s.recipient_account_id = @me AND s.status = 3 AND (s.expires_at IS NULL OR s.expires_at > @now)
              AND o.deletion_requested_at IS NULL AND g.deletion_requested_at IS NULL
            """);
        cmd.Parameters.AddWithValue("s", shareId);
        cmd.Parameters.AddWithValue("me", caller);
        cmd.Parameters.AddWithValue("now", now);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new NamespaceAccess(r.GetGuid(0), r.GetGuid(1), (ScopeRole)r.GetInt16(2), shareId)
            : null;
    }

    /// <summary>Whether the access reaches a node: always in the own namespace; through a share, the shared node or below it.</summary>
    public static async Task<bool> CoversNodeAsync(NpgsqlDataSource db, NamespaceAccess access, Guid nodeId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(access);
        if (access.Root is not { } root)
        {
            return true;
        }

        await using var cmd = db.CreateCommand("""
            WITH RECURSIVE up(node_id, parent_id, kind) AS (
                SELECT node_id, parent_id, kind FROM nodes WHERE account_id = @a AND node_id = @n AND purged_at IS NULL
                UNION ALL
                SELECT p.node_id, p.parent_id, p.kind FROM nodes p JOIN up ON p.node_id = up.parent_id WHERE p.account_id = @a AND up.node_id <> @root)
            SELECT EXISTS (SELECT 1 FROM up WHERE node_id = @root) AND NOT EXISTS (SELECT 1 FROM up WHERE kind = 3)
            """);
        cmd.Parameters.AddWithValue("a", access.Owner);
        cmd.Parameters.AddWithValue("n", nodeId);
        cmd.Parameters.AddWithValue("root", root);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    /// <summary>Whether the access reaches a version (its node is covered).</summary>
    public static async Task<bool> CoversVersionAsync(NpgsqlDataSource db, NamespaceAccess access, Guid versionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(access);
        await using var cmd = db.CreateCommand("SELECT node_id FROM versions WHERE account_id = @a AND version_id = @v");
        cmd.Parameters.AddWithValue("a", access.Owner);
        cmd.Parameters.AddWithValue("v", versionId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is Guid node && await CoversNodeAsync(db, access, node, cancellationToken).ConfigureAwait(false);
    }
}

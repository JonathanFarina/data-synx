using DataSynx.Core.Crypto;
using Npgsql;
using NpgsqlTypes;
using GrantRole = DataSynx.Core.Formats.ShareRole;

namespace DataSynx.Data.Nodes;

/// <summary>
/// Ending shares (F-6.2, F-6.6), shared by the sharing API (revoke, decline, narrowing a share) and the account purge
/// (F-3.9): a share ends with every live re-share made through it, and the recipients' mounts go to their trash.
/// </summary>
public static class ShareEnding
{
    /// <summary>Status of a revoked share (<c>shares.status</c>).</summary>
    public const short RevokedStatus = 5;

    /// <summary>Every direct re-share (the default child filter).</summary>
    public const string AllChildren = "true";

    /// <summary>
    /// Ends a share (if <paramref name="includeSelf"/>) and the live re-shares beneath it: all of them, or only the direct
    /// re-shares matching <paramref name="childFilter"/> and everything beneath those. Returns the ended shares.
    /// </summary>
    public static async Task<List<Guid>> EndCascadeAsync(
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
            UPDATE shares x SET status = CASE WHEN t.top THEN @st ELSE {RevokedStatus} END, mount_node_id = NULL, updated_at = @now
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
    public static async Task TrashMountsAsync(NpgsqlDataSource db, IReadOnlyList<Guid> shares, TimeProvider time, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(shares);
        ArgumentNullException.ThrowIfNull(time);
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
}

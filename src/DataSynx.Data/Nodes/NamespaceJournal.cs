using Npgsql;
using NpgsqlTypes;

namespace DataSynx.Data.Nodes;

/// <summary>What a journal entry records (stored as numbers; never renumber).</summary>
public enum JournalOp : short
{
    /// <summary>A folder, file or mount was created.</summary>
    Create = 1,

    /// <summary>A file got a new version.</summary>
    Update = 2,

    /// <summary>Renamed and/or moved.</summary>
    Move = 3,

    /// <summary>Moved to trash (with its subtree).</summary>
    Delete = 4,

    /// <summary>Brought back from trash.</summary>
    Undelete = 5,

    /// <summary>Given a new node key.</summary>
    Rekey = 6,

    /// <summary>Removed from trash for good.</summary>
    Purge = 7,
}

/// <summary>One change to record.</summary>
/// <param name="Op">What happened.</param>
/// <param name="NodeId">The node it happened to.</param>
/// <param name="VersionId">The new version, for <see cref="JournalOp.Create"/> of a file and <see cref="JournalOp.Update"/>.</param>
/// <param name="FromParentId">For a move (or an undelete to a new place): the parent it left (F-6.3).</param>
public sealed record JournalEntry(JournalOp Op, Guid NodeId, Guid? VersionId = null, Guid? FromParentId = null);

/// <summary>
/// Hands out journal positions (F-4.2). Positions are per account, gap-free and visible in order: each call updates the
/// account's <c>namespace_heads</c> row inside the caller's transaction, which holds the row lock until commit, so a later
/// position can never become visible before an earlier one, and a rollback gives its positions back. A reader's cursor
/// therefore never skips a change. The caller stamps each changed node with its position (<c>nodes.seq</c>).
/// </summary>
public static class NamespaceJournal
{
    /// <summary>Records <paramref name="entries"/> at the next positions, in order, and returns those positions.</summary>
    /// <exception cref="InvalidOperationException">The account has no namespace.</exception>
    public static async Task<IReadOnlyList<long>> AppendAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid accountId, Guid? deviceId, IReadOnlyList<JournalEntry> entries, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return [];
        }

        long last;
        await using (var head = new NpgsqlCommand("UPDATE namespace_heads SET seq = seq + @n WHERE account_id = @a RETURNING seq", connection, transaction))
        {
            head.Parameters.AddWithValue("n", (long)entries.Count);
            head.Parameters.AddWithValue("a", accountId);
            last = await head.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as long?
                ?? throw new InvalidOperationException("The account has no namespace.");
        }

        var first = last - entries.Count + 1;
        var seqs = new long[entries.Count];
        await using var insert = new NpgsqlCommand("""
            INSERT INTO journal (account_id, seq, op, node_id, version_id, device_id, at, from_parent_id)
            SELECT @a, s, o, n, v, @d, @at, f FROM unnest(@seq, @op, @node, @version, @from) AS e(s, o, n, v, f)
            """, connection, transaction);
        insert.Parameters.AddWithValue("a", accountId);
        insert.Parameters.Add(new NpgsqlParameter<Guid?>("d", deviceId) { NpgsqlDbType = NpgsqlDbType.Uuid });
        insert.Parameters.AddWithValue("at", at);
        for (var i = 0; i < seqs.Length; i++)
        {
            seqs[i] = first + i;
        }

        insert.Parameters.AddWithValue("seq", seqs);
        insert.Parameters.AddWithValue("op", entries.Select(e => (short)e.Op).ToArray());
        insert.Parameters.AddWithValue("node", entries.Select(e => e.NodeId).ToArray());
        insert.Parameters.Add(new NpgsqlParameter("version", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = entries.Select(e => (object?)e.VersionId ?? DBNull.Value).ToArray() });
        insert.Parameters.Add(new NpgsqlParameter("from", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = entries.Select(e => (object?)e.FromParentId ?? DBNull.Value).ToArray() });
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return seqs;
    }
}

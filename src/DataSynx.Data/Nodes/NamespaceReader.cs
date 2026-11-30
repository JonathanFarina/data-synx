using Npgsql;

namespace DataSynx.Data.Nodes;

/// <summary>A node's stored state (sync-and-transfer.md §1.1). Byte fields are opaque to the server.</summary>
public sealed record NodeRecord(
    Guid NodeId,
    Guid? ParentId,
    short Kind,
    byte[]? EncName,
    byte[]? NameIndex,
    byte[]? WrappedKey,
    short KeyGeneration,
    long Seq,
    DateTimeOffset? DeletedAt,
    Guid? MountShareId,
    VersionRecord? CurrentVersion);

/// <summary>An immutable file version (encryption.md §4.3, §4.5).</summary>
public sealed record VersionRecord(
    Guid VersionId,
    Guid NodeId,
    Guid? BaseVersionId,
    long SizeBytes,
    long StoredBytes,
    byte[] ManifestHash,
    byte[] ManifestRoot,
    int ManifestPages,
    byte[] VersionMac,
    Guid AuthorAccountId,
    byte[] AuthorSig,
    Guid? DeviceId,
    short KeyGeneration,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt);

/// <summary>One page of a snapshot.</summary>
/// <param name="Nodes">Live nodes (outside trash), in node-ID order.</param>
/// <param name="NextAfter">The node ID to continue after, or null on the last page.</param>
public sealed record SnapshotPage(IReadOnlyList<NodeRecord> Nodes, Guid? NextAfter);

/// <summary>A batch of changes.</summary>
/// <param name="Nodes">Each changed node's current state, in journal order.</param>
/// <param name="Position">The position after the last node returned (or the cursor, if none).</param>
/// <param name="HasMore">More changes are waiting.</param>
public sealed record ChangeBatch(IReadOnlyList<NodeRecord> Nodes, long Position, bool HasMore);

/// <summary>The namespace's journal head: the latest position, and the oldest a cursor may still resume from.</summary>
public sealed record NamespaceHead(long Seq, long FloorSeq);

/// <summary>
/// Reads an account's namespace (F-4.2): the head, snapshot pages and the change feed. The change feed is state-based: a
/// node changed many times appears once, at its latest position, with its current state. The root's key comes from the
/// account (<c>wrapped_root_folder_key</c>), so it's always the one the account's key changes last wrote.
/// </summary>
public static class NamespaceReader
{
    private const string Columns = """
        n.node_id, n.parent_id, n.kind, n.enc_name, n.name_index,
        CASE WHEN n.parent_id IS NULL THEN a.wrapped_root_folder_key ELSE n.wrapped_key END,
        CASE WHEN n.parent_id IS NULL THEN a.root_folder_generation ELSE n.key_generation END,
        n.seq, n.deleted_at, n.mount_share_id,
        v.version_id, v.base_version_id, v.size_bytes, v.stored_bytes, v.manifest_hash, v.manifest_root, v.manifest_pages,
        v.version_mac, v.author_account_id, v.author_sig, v.device_id, v.key_generation, v.created_at, v.expires_at
        FROM nodes n JOIN accounts a ON a.id = n.account_id
        LEFT JOIN versions v ON v.account_id = n.account_id AND v.version_id = n.current_version_id
        """;

    /// <summary>The account's head, or null if it has no namespace.</summary>
    public static async Task<NamespaceHead?> HeadAsync(NpgsqlDataSource db, Guid accountId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("SELECT seq, floor_seq FROM namespace_heads WHERE account_id = @a");
        cmd.Parameters.AddWithValue("a", accountId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false) ? new NamespaceHead(r.GetInt64(0), r.GetInt64(1)) : null;
    }

    /// <summary>
    /// When the journal entry at <paramref name="seq"/> was written and for which node (F-9.6: a cursor's fingerprint),
    /// or null if there's none. Every position from 1 to the head has an entry.
    /// </summary>
    public static async Task<(DateTimeOffset At, Guid NodeId)?> JournalEntryAsync(NpgsqlDataSource db, Guid accountId, long seq, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("SELECT at, node_id FROM journal WHERE account_id = @a AND seq = @s");
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("s", seq);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false) ? (r.GetFieldValue<DateTimeOffset>(0), r.GetGuid(1)) : null;
    }

    /// <summary>
    /// Live nodes after <paramref name="after"/> in node-ID order. Pages read the current state; a client takes the head
    /// position before the first page and continues with <see cref="ChangesAsync"/> from it, which brings in anything
    /// that changed while it was paging.
    /// </summary>
    public static async Task<SnapshotPage> SnapshotAsync(NpgsqlDataSource db, Guid accountId, Guid? after, int pageSize, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        await using var cmd = db.CreateCommand($"SELECT {Columns} WHERE n.account_id = @a AND n.deleted_at IS NULL AND (@after::uuid IS NULL OR n.node_id > @after) ORDER BY n.node_id LIMIT @limit");
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("after", after) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        cmd.Parameters.AddWithValue("limit", pageSize + 1);
        var nodes = await ReadAsync(cmd, cancellationToken).ConfigureAwait(false);
        var more = nodes.Count > pageSize;
        if (more)
        {
            nodes.RemoveAt(nodes.Count - 1);
        }

        return new SnapshotPage(nodes, more ? nodes[^1].NodeId : null);
    }

    /// <summary>Nodes whose latest change is after <paramref name="afterSeq"/>, oldest first, at most <paramref name="limit"/>.</summary>
    public static async Task<ChangeBatch> ChangesAsync(NpgsqlDataSource db, Guid accountId, long afterSeq, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await using var cmd = db.CreateCommand($"SELECT {Columns} WHERE n.account_id = @a AND n.seq > @after ORDER BY n.seq LIMIT @limit");
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("after", afterSeq);
        cmd.Parameters.AddWithValue("limit", limit + 1);
        var nodes = await ReadAsync(cmd, cancellationToken).ConfigureAwait(false);
        var more = nodes.Count > limit;
        if (more)
        {
            nodes.RemoveAt(nodes.Count - 1);
        }

        return new ChangeBatch(nodes, nodes.Count > 0 ? nodes[^1].Seq : afterSeq, more);
    }

    // ---- Through a share (F-6.3) ----

    /// <summary>
    /// A snapshot page of the subtree under <paramref name="root"/> (live nodes, node-ID order). The shared node itself comes
    /// without parent, name or wrapped key: the recipient's mount supplies its place, and the share its key.
    /// </summary>
    public static async Task<SnapshotPage> SharedSnapshotAsync(NpgsqlDataSource db, Guid owner, Guid root, Guid? after, int pageSize, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        await using var cmd = db.CreateCommand($"{ShareScopes.Subtree} SELECT {Columns} WHERE n.account_id = @a AND n.node_id IN (SELECT node_id FROM sub) AND n.deleted_at IS NULL AND (@after::uuid IS NULL OR n.node_id > @after) ORDER BY n.node_id LIMIT @limit");
        cmd.Parameters.AddWithValue("a", owner);
        cmd.Parameters.AddWithValue("root", root);
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("after", after) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        cmd.Parameters.AddWithValue("limit", pageSize + 1);
        var nodes = (await ReadAsync(cmd, cancellationToken).ConfigureAwait(false)).Select(n => AsTop(n, root)).ToList();
        var more = nodes.Count > pageSize;
        if (more)
        {
            nodes.RemoveAt(nodes.Count - 1);
        }

        return new SnapshotPage(nodes, more ? nodes[^1].NodeId : null);
    }

    /// <summary>
    /// The change feed through a share. It pages through the owner's journal positions like <see cref="ChangesAsync"/>, but
    /// returns only what the share covers, plus what a device that follows the share needs to stay right:
    /// <list type="bullet">
    /// <item>a node moved out of the subtree comes as deleted (only its ID, kind and position);</item>
    /// <item>a folder moved in from outside comes with everything below it, which the device has never seen.</item>
    /// </list>
    /// Moves record the parent they came from (<c>journal.from_parent_id</c>, migration 0021), which is how both are told.
    /// </summary>
    /// <param name="db">The database.</param>
    /// <param name="owner">The tree's owner.</param>
    /// <param name="root">The shared node.</param>
    /// <param name="afterSeq">The cursor.</param>
    /// <param name="windowStart">
    /// Where the paging run this batch belongs to started (the cursor of its first page). Each page carries every changed
    /// node at its latest state, so a node can be left out of an earlier page because it changed again later, and its
    /// earlier moves fall below this page's cursor. Moves in and out are looked for from here instead.
    /// </param>
    /// <param name="limit">The page size.</param>
    /// <param name="now">The time, for nodes reported as gone.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public static async Task<ChangeBatch> SharedChangesAsync(NpgsqlDataSource db, Guid owner, Guid root, long afterSeq, long windowStart, int limit, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(windowStart, afterSeq);
        ArgumentNullException.ThrowIfNull(db);
        var all = await ChangesAsync(db, owner, afterSeq, limit, cancellationToken).ConfigureAwait(false);
        if (all.Nodes.Count == 0)
        {
            return all;
        }

        await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var inside = new HashSet<Guid>();
        await using (var cmd = new NpgsqlCommand($"{ShareScopes.Subtree} SELECT node_id FROM sub WHERE node_id = ANY(@ids)", c))
        {
            cmd.Parameters.AddWithValue("a", owner);
            cmd.Parameters.AddWithValue("root", root);
            cmd.Parameters.AddWithValue("ids", all.Nodes.Select(n => n.NodeId).ToArray());
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                inside.Add(r.GetGuid(0));
            }
        }

        // Since the run started: nodes that left the subtree (moved from a parent inside it), and folders moved into or
        // within it (their contents are sent again).
        var left = new HashSet<Guid>();
        var arrived = new HashSet<Guid>();
        await using (var cmd = new NpgsqlCommand($"""
            {ShareScopes.Subtree}
            SELECT j.node_id, bool_or(j.from_parent_id IN (SELECT node_id FROM sub)), bool_or(j.from_parent_id NOT IN (SELECT node_id FROM sub))
            FROM journal j WHERE j.account_id = @a AND j.seq > @window AND j.node_id = ANY(@ids) AND j.from_parent_id IS NOT NULL
            GROUP BY j.node_id
            """, c))
        {
            cmd.Parameters.AddWithValue("a", owner);
            cmd.Parameters.AddWithValue("root", root);
            cmd.Parameters.AddWithValue("window", windowStart);
            cmd.Parameters.AddWithValue("ids", all.Nodes.Select(n => n.NodeId).ToArray());
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = r.GetGuid(0);
                if (inside.Contains(id))
                {
                    // Any folder moved since the run started, not only one that came from outside: it may have come in
                    // with an ancestor that arrived, and moved again before this device saw it, taking unseen nodes with
                    // it. Sending a moved folder's unchanged contents again costs a little; missing them loses them.
                    if (id != root)
                    {
                        arrived.Add(id);
                    }
                }
                else if (r.GetBoolean(1))
                {
                    left.Add(id);
                }
            }
        }

        var nodes = new List<NodeRecord>();
        foreach (var n in all.Nodes)
        {
            if (inside.Contains(n.NodeId))
            {
                nodes.Add(AsTop(n, root));
                if (arrived.Contains(n.NodeId) && n is { Kind: 1, DeletedAt: null })
                {
                    nodes.AddRange(await DescendantsAsync(c, owner, n.NodeId, afterSeq, cancellationToken).ConfigureAwait(false));
                }
            }
            else if (left.Contains(n.NodeId))
            {
                nodes.Add(new NodeRecord(n.NodeId, null, n.Kind, null, null, null, 0, n.Seq, n.DeletedAt ?? now, null, null));
            }
        }

        // Trash taken above the share: only the trashed folder gets a new position, so the shared node, which went to trash
        // with it, is reported here as deleted.
        await using (var top = new NpgsqlCommand("SELECT kind, seq, deleted_at, trashed_by FROM nodes WHERE account_id = @a AND node_id = @root", c))
        {
            top.Parameters.AddWithValue("a", owner);
            top.Parameters.AddWithValue("root", root);
            await using var r = await top.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await r.ReadAsync(cancellationToken).ConfigureAwait(false) && !r.IsDBNull(3) && r.GetGuid(3) != root && all.Nodes.FirstOrDefault(n => n.NodeId == r.GetGuid(3)) is { } trashed
                && nodes.All(n => n.NodeId != root))
            {
                nodes.Add(new NodeRecord(root, null, r.GetInt16(0), null, null, null, 0, trashed.Seq, r.GetFieldValue<DateTimeOffset>(2), null, null));
            }
        }

        return new ChangeBatch(nodes, all.Position, all.HasMore);
    }

    /// <summary>The live nodes below a folder that a device following the share hasn't seen (unchanged since the cursor), parents first.</summary>
    private static async Task<List<NodeRecord>> DescendantsAsync(NpgsqlConnection c, Guid owner, Guid folder, long afterSeq, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand($"""
            WITH RECURSIVE d(node_id, depth) AS (
                SELECT node_id, 1 FROM nodes WHERE account_id = @a AND parent_id = @f AND deleted_at IS NULL AND kind <> 3
                UNION ALL
                SELECT x.node_id, d.depth + 1 FROM nodes x JOIN d ON x.parent_id = d.node_id WHERE x.account_id = @a AND x.deleted_at IS NULL AND x.kind <> 3)
            SELECT {Columns} JOIN d ON d.node_id = n.node_id WHERE n.account_id = @a AND n.seq <= @after ORDER BY d.depth, n.node_id
            """, c);
        cmd.Parameters.AddWithValue("a", owner);
        cmd.Parameters.AddWithValue("f", folder);
        cmd.Parameters.AddWithValue("after", afterSeq);
        return await ReadAsync(cmd, ct).ConfigureAwait(false);
    }

    /// <summary>The shared node as seen through its share: no parent, name or wrapped key.</summary>
    private static NodeRecord AsTop(NodeRecord n, Guid root) =>
        n.NodeId == root ? n with { ParentId = null, EncName = null, NameIndex = null, WrappedKey = null } : n;

    /// <summary>One live node, or null (public links, F-6.7).</summary>
    public static async Task<NodeRecord?> NodeAsync(NpgsqlDataSource db, Guid accountId, Guid nodeId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand($"SELECT {Columns} WHERE n.account_id = @a AND n.node_id = @n AND n.deleted_at IS NULL");
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("n", nodeId);
        return (await ReadAsync(cmd, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    /// <summary>A folder's live children (not mounts) after <paramref name="after"/> in node-ID order, at most <paramref name="pageSize"/> (public links, F-6.7).</summary>
    public static async Task<SnapshotPage> ChildrenAsync(NpgsqlDataSource db, Guid accountId, Guid folderId, Guid? after, int pageSize, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand($"SELECT {Columns} WHERE n.account_id = @a AND n.parent_id = @f AND n.deleted_at IS NULL AND n.kind <> 3 AND (@after::uuid IS NULL OR n.node_id > @after) ORDER BY n.node_id LIMIT @limit");
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("f", folderId);
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("after", after) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        cmd.Parameters.AddWithValue("limit", pageSize + 1);
        var nodes = await ReadAsync(cmd, cancellationToken).ConfigureAwait(false);
        var more = nodes.Count > pageSize;
        if (more)
        {
            nodes.RemoveAt(nodes.Count - 1);
        }

        return new SnapshotPage(nodes, more ? nodes[^1].NodeId : null);
    }

    /// <summary>A version's sealed root manifest, or null if the account has no such version.</summary>
    public static async Task<byte[]?> ManifestRootAsync(NpgsqlDataSource db, Guid accountId, Guid versionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("SELECT manifest_root FROM versions WHERE account_id = @a AND version_id = @v");
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("v", versionId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as byte[];
    }

    /// <summary>The current state of the given nodes, in the order asked for (inside a transaction; missing IDs skipped).</summary>
    internal static async Task<List<NodeRecord>> NodesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid accountId, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"SELECT {Columns} WHERE n.account_id = @a AND n.node_id = ANY(@ids)", connection, transaction);
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("ids", ids.Distinct().ToArray());
        var byId = (await ReadAsync(cmd, cancellationToken).ConfigureAwait(false)).ToDictionary(n => n.NodeId);
        return [.. ids.Distinct().Where(byId.ContainsKey).Select(id => byId[id])];
    }

    private static async Task<List<NodeRecord>> ReadAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        var list = new List<NodeRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            VersionRecord? version = r.IsDBNull(10) ? null : new VersionRecord(
                r.GetGuid(10), r.GetGuid(0), r.IsDBNull(11) ? null : r.GetGuid(11), r.GetInt64(12), r.GetInt64(13), (byte[])r[14], (byte[])r[15], r.GetInt32(16),
                (byte[])r[17], r.GetGuid(18), (byte[])r[19], r.IsDBNull(20) ? null : r.GetGuid(20), r.GetInt16(21), r.GetFieldValue<DateTimeOffset>(22),
                r.IsDBNull(23) ? null : r.GetFieldValue<DateTimeOffset>(23));
            list.Add(new NodeRecord(
                r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetInt16(2), r.IsDBNull(3) ? null : (byte[])r[3], r.IsDBNull(4) ? null : (byte[])r[4],
                r.IsDBNull(5) ? null : (byte[])r[5], r.GetInt16(6), r.GetInt64(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8),
                r.IsDBNull(9) ? null : r.GetGuid(9), version));
        }

        return list;
    }
}

using System.Security.Cryptography;
using DataSynx.Data.Nodes;
using Npgsql;

namespace DataSynx.Testing;

/// <summary>
/// Writes schema-valid namespace rows through the real journal (positions included), for tests of reads before the
/// commit protocol (F-4.3) exists. Names, keys and manifests are random bytes of the right lengths.
/// </summary>
public static class TestNamespace
{
    /// <summary>The account's root folder.</summary>
    public static async Task<Guid> RootAsync(NpgsqlDataSource db, Guid accountId)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("SELECT root_folder_id FROM accounts WHERE id = @a");
        cmd.Parameters.AddWithValue("a", accountId);
        return (Guid)(await cmd.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    /// <summary>Adds a folder; returns its ID.</summary>
    public static async Task<Guid> AddFolderAsync(NpgsqlDataSource db, Guid accountId, Guid parentId)
    {
        var id = Guid.CreateVersion7();
        await InTransactionAsync(db, accountId, [new JournalEntry(JournalOp.Create, id)], async (c, tx, seqs) =>
        {
            await using var cmd = new NpgsqlCommand("INSERT INTO nodes (account_id, node_id, parent_id, kind, enc_name, name_index, wrapped_key, seq) VALUES (@a, @n, @p, 1, @name, @idx, @key, @seq)", c, tx);
            AddNode(cmd, accountId, id, parentId, seqs[0]);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);
        return id;
    }

    /// <summary>Adds a file with one version; returns their IDs.</summary>
    public static async Task<(Guid Node, Guid Version)> AddFileAsync(NpgsqlDataSource db, Guid accountId, Guid parentId, long sizeBytes = 1234, int manifestBytes = 200)
    {
        var id = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        await InTransactionAsync(db, accountId, [new JournalEntry(JournalOp.Create, id, version)], async (c, tx, seqs) =>
        {
            await using (var v = new NpgsqlCommand("""
                INSERT INTO versions (account_id, version_id, node_id, size_bytes, stored_bytes, manifest_hash, manifest_root, version_mac, author_account_id, author_sig)
                VALUES (@a, @v, @n, @size, @size, @hash, @root, @mac, @a, @sig)
                """, c, tx))
            {
                v.Parameters.AddWithValue("a", accountId);
                v.Parameters.AddWithValue("v", version);
                v.Parameters.AddWithValue("n", id);
                v.Parameters.AddWithValue("size", sizeBytes);
                v.Parameters.AddWithValue("hash", RandomNumberGenerator.GetBytes(32));
                v.Parameters.AddWithValue("root", RandomNumberGenerator.GetBytes(manifestBytes));
                v.Parameters.AddWithValue("mac", RandomNumberGenerator.GetBytes(32));
                v.Parameters.AddWithValue("sig", RandomNumberGenerator.GetBytes(64));
                await v.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            await using var cmd = new NpgsqlCommand("INSERT INTO nodes (account_id, node_id, parent_id, kind, enc_name, name_index, wrapped_key, current_version_id, seq) VALUES (@a, @n, @p, 2, @name, @idx, @key, @v, @seq)", c, tx);
            AddNode(cmd, accountId, id, parentId, seqs[0]);
            cmd.Parameters.AddWithValue("v", version);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);
        return (id, version);
    }

    /// <summary>
    /// Stores <paramref name="chunkIds"/> (one new pack in a test store, each chunk 10 bytes) and makes them part of
    /// <paramref name="versionId"/>'s chunk set, with the reference counts and the version's count and digest to match.
    /// </summary>
    public static async Task StoreChunksAsync(NpgsqlDataSource db, Guid accountId, Guid versionId, IReadOnlyList<byte[]> chunkIds)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(chunkIds);
        var pack = Guid.CreateVersion7();
        await using var cmd = db.CreateCommand("""
            INSERT INTO stores (id, provider, display_name, settings) VALUES ('test-chunks', 4, 'Test chunks', '{}') ON CONFLICT DO NOTHING;
            INSERT INTO packs (account_id, pack_id, upload_id, store_id, object_key, size_bytes, checksum_sha256, checksum_md5, state, index_hash, confirmed_at, live_bytes)
                VALUES (@a, @p, @p, 'test-chunks', 'packs/test/' || @p::text, 10 * cardinality(@c) + 1, @s, @m, 2, @s, now(), 10 * cardinality(@c));
            INSERT INTO chunks (account_id, chunk_id, pack_id, "offset", length, refcount)
                SELECT @a, c, @p, 10 * (o - 1), 10, 1 FROM unnest(@c) WITH ORDINALITY AS t(c, o);
            INSERT INTO version_chunks (account_id, version_id, chunk_id) SELECT @a, @v, unnest(@c);
            UPDATE versions SET chunk_count = cardinality(@c), chunk_set_digest = @d WHERE account_id = @a AND version_id = @v;
            """);
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("p", pack);
        cmd.Parameters.AddWithValue("v", versionId);
        cmd.Parameters.AddWithValue("c", chunkIds.ToArray());
        cmd.Parameters.AddWithValue("s", new byte[32]);
        cmd.Parameters.AddWithValue("m", new byte[16]);
        cmd.Parameters.AddWithValue("d", NamespaceCommitter.ChunkSetDigest(chunkIds));
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>Renames a node in place (a new name, recorded as a move).</summary>
    public static Task RenameAsync(NpgsqlDataSource db, Guid accountId, Guid nodeId) =>
        InTransactionAsync(db, accountId, [new JournalEntry(JournalOp.Move, nodeId)], async (c, tx, seqs) =>
        {
            await using var cmd = new NpgsqlCommand("UPDATE nodes SET enc_name = @name, name_index = @idx, seq = @seq WHERE account_id = @a AND node_id = @n", c, tx);
            cmd.Parameters.AddWithValue("a", accountId);
            cmd.Parameters.AddWithValue("n", nodeId);
            cmd.Parameters.AddWithValue("name", RandomNumberGenerator.GetBytes(61));
            cmd.Parameters.AddWithValue("idx", RandomNumberGenerator.GetBytes(32));
            cmd.Parameters.AddWithValue("seq", seqs[0]);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        });

    /// <summary>Moves a node and its subtree to trash (only the node itself gets a new position).</summary>
    public static Task TrashAsync(NpgsqlDataSource db, Guid accountId, Guid nodeId) =>
        InTransactionAsync(db, accountId, [new JournalEntry(JournalOp.Delete, nodeId)], async (c, tx, seqs) =>
        {
            await using var cmd = new NpgsqlCommand("""
                WITH RECURSIVE sub AS (SELECT node_id FROM nodes WHERE account_id = @a AND node_id = @n
                                       UNION ALL SELECT c.node_id FROM nodes c JOIN sub ON c.parent_id = sub.node_id WHERE c.account_id = @a AND c.deleted_at IS NULL)
                UPDATE nodes SET deleted_at = now(), trashed_by = @n, seq = CASE WHEN node_id = @n THEN @seq ELSE seq END
                WHERE account_id = @a AND node_id IN (SELECT node_id FROM sub)
                """, c, tx);
            cmd.Parameters.AddWithValue("a", accountId);
            cmd.Parameters.AddWithValue("n", nodeId);
            cmd.Parameters.AddWithValue("seq", seqs[0]);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        });

    private static void AddNode(NpgsqlCommand cmd, Guid accountId, Guid id, Guid parentId, long seq)
    {
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("n", id);
        cmd.Parameters.AddWithValue("p", parentId);
        cmd.Parameters.AddWithValue("name", RandomNumberGenerator.GetBytes(61));
        cmd.Parameters.AddWithValue("idx", RandomNumberGenerator.GetBytes(32));
        cmd.Parameters.AddWithValue("key", RandomNumberGenerator.GetBytes(61));
        cmd.Parameters.AddWithValue("seq", seq);
    }

    private static async Task InTransactionAsync(NpgsqlDataSource db, Guid accountId, IReadOnlyList<JournalEntry> entries, Func<NpgsqlConnection, NpgsqlTransaction, IReadOnlyList<long>, Task> write)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var c = await db.OpenConnectionAsync().ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync().ConfigureAwait(false);
        var seqs = await NamespaceJournal.AppendAsync(c, tx, accountId, null, entries, DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false);
        await write(c, tx, seqs).ConfigureAwait(false);
        await tx.CommitAsync().ConfigureAwait(false);
    }
}

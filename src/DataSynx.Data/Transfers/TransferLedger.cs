using System.Globalization;
using DataSynx.Core.Formats;
using Npgsql;
using NpgsqlTypes;

namespace DataSynx.Data.Transfers;

/// <summary>An upload session as stored.</summary>
public sealed record UploadSession(Guid UploadId, Guid NodeId, Guid VersionId, DateTimeOffset ExpiresAt, DateTimeOffset? CommittedAt);

/// <summary>A pack the client will upload: its ID, size and transport checksums.</summary>
public sealed record PlannedPack(Guid PackId, long Length, byte[] Sha256, byte[] Md5);

/// <summary>A pack as stored.</summary>
public sealed record PackRecord(Guid PackId, Guid UploadId, string StoreId, string ObjectKey, long Length, byte[] Sha256, byte[] Md5, bool Stored);

/// <summary>A manifest page as stored.</summary>
public sealed record ManifestPageRecord(int Index, string StoreId, string ObjectKey, long Length, byte[] Sha256, byte[] Md5, bool Verified);

/// <summary>Where a chunk's bytes are: its pack's location and its position in the pack.</summary>
public sealed record ChunkLocation(byte[] ChunkId, Guid PackId, string StoreId, string ObjectKey, long Offset, int Length);

/// <summary>An upload or download request that doesn't fit the stored state. The message is safe to show.</summary>
public sealed class TransferRefusedException(TransferRefusal reason, string message) : Exception(message)
{
    /// <summary>The kind of refusal.</summary>
    public TransferRefusal Reason { get; } = reason;
}

/// <summary>Kinds of refusal.</summary>
public enum TransferRefusal
{
    /// <summary>No such session, pack, version or chunk (in this account).</summary>
    NotFound,

    /// <summary>It conflicts with what's stored (an expired or committed session, a pack ID reused differently…).</summary>
    Conflict,

    /// <summary>The request itself is wrong (chunks the session didn't declare, a pack index that doesn't match…).</summary>
    Invalid,
}

/// <summary>
/// The server's record of uploads and stored bytes (F-4.4): upload sessions and the chunks they declare, packs and
/// where they live, the chunk index, and manifest pages. Callers talk to the stores; this class keeps the database
/// consistent. Chunks are de-duplicated per account; a chunk an open session relies on is pinned until it expires.
/// </summary>
public static class TransferLedger
{
    /// <summary>Object key of a pack.</summary>
    public static string PackKey(Guid accountId, Guid packId) => $"packs/{accountId:N}/{packId:N}";

    /// <summary>Object key of a manifest page.</summary>
    public static string PageKey(Guid accountId, Guid versionId, int index) =>
        string.Create(CultureInfo.InvariantCulture, $"manifests/{accountId:N}/{versionId:N}/{index}");

    /// <summary>
    /// Opens a session for one new version, or returns the open one for the same version and node (a retried call).
    /// </summary>
    public static async Task<UploadSession> BeginAsync(
        NpgsqlDataSource db, Guid accountId, Guid? deviceId, Guid nodeId, Guid versionId, DateTimeOffset expiresAt, CancellationToken cancellationToken, Guid? editor = null, Guid? shareId = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("""
            INSERT INTO upload_sessions (account_id, upload_id, node_id, version_id, device_id, expires_at, uploader_account_id, share_id)
            VALUES (@a, @u, @n, @v, @d, @exp, @editor, @share)
            ON CONFLICT (account_id, version_id) DO UPDATE SET expires_at = greatest(upload_sessions.expires_at, EXCLUDED.expires_at)
                WHERE upload_sessions.node_id = EXCLUDED.node_id AND upload_sessions.committed_at IS NULL
                  AND upload_sessions.uploader_account_id IS NOT DISTINCT FROM EXCLUDED.uploader_account_id
            RETURNING upload_id, node_id, version_id, expires_at, committed_at
            """);
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("u", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("n", nodeId);
        cmd.Parameters.AddWithValue("v", versionId);
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("d", deviceId) { NpgsqlDbType = NpgsqlDbType.Uuid });
        cmd.Parameters.AddWithValue("exp", expiresAt);
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("editor", editor) { NpgsqlDbType = NpgsqlDbType.Uuid });
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("share", shareId) { NpgsqlDbType = NpgsqlDbType.Uuid });
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadSession(r)
            : throw new TransferRefusedException(TransferRefusal.Conflict, "This version already has an upload session (for another file, or already committed).");
    }

    /// <summary>
    /// Whose account an upload session is in, for the caller: their own sessions, and those they started as an editor
    /// through a share (with that share's ID, to check again). Null if the caller has no such session.
    /// </summary>
    public static async Task<(Guid Account, Guid? ShareId)?> SessionHolderAsync(NpgsqlDataSource db, Guid caller, Guid uploadId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("""
            SELECT account_id, share_id FROM upload_sessions
            WHERE upload_id = @u AND ((account_id = @me AND uploader_account_id IS NULL) OR uploader_account_id = @me)
            """);
        cmd.Parameters.AddWithValue("u", uploadId);
        cmd.Parameters.AddWithValue("me", caller);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false) ? (r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1)) : null;
    }

    /// <summary>The session, if it's open (not committed, not expired) in this account.</summary>
    /// <exception cref="TransferRefusedException">Unknown, expired or committed.</exception>
    public static async Task<UploadSession> OpenSessionAsync(NpgsqlDataSource db, Guid accountId, Guid uploadId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("SELECT upload_id, node_id, version_id, expires_at, committed_at FROM upload_sessions WHERE account_id = @a AND upload_id = @u");
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("u", uploadId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new TransferRefusedException(TransferRefusal.NotFound, "No such upload session.");
        }

        var s = ReadSession(r);
        return s.CommittedAt is not null
            ? throw new TransferRefusedException(TransferRefusal.Conflict, "The upload session is already committed.")
            : s.ExpiresAt <= now
                ? throw new TransferRefusedException(TransferRefusal.Conflict, "The upload session has expired; begin a new one.")
                : s;
    }

    /// <summary>
    /// Records chunks the session's version declares, pins those already stored until <paramref name="pinUntil"/> (and
    /// extends the session to then), and returns the ones not stored yet.
    /// </summary>
    public static async Task<IReadOnlyList<byte[]>> DeclareChunksAsync(NpgsqlDataSource db, Guid accountId, Guid uploadId, IReadOnlyList<byte[]> chunkIds, DateTimeOffset pinUntil, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(chunkIds);
        await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var extend = new NpgsqlCommand("UPDATE upload_sessions SET expires_at = greatest(expires_at, @pin) WHERE account_id = @a AND upload_id = @u", c, tx))
        {
            extend.Parameters.AddWithValue("a", accountId);
            extend.Parameters.AddWithValue("u", uploadId);
            extend.Parameters.AddWithValue("pin", pinUntil);
            await extend.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var missing = new List<byte[]>();
        if (chunkIds.Count > 0)
        {
            await using (var declare = new NpgsqlCommand("INSERT INTO upload_session_chunks (account_id, upload_id, chunk_id) SELECT @a, @u, unnest(@ids) ON CONFLICT DO NOTHING", c, tx))
            {
                declare.Parameters.AddWithValue("a", accountId);
                declare.Parameters.AddWithValue("u", uploadId);
                declare.Parameters.AddWithValue("ids", chunkIds.ToArray());
                await declare.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var pin = new NpgsqlCommand("UPDATE chunks SET pinned_until = greatest(coalesce(pinned_until, @pin), @pin) WHERE account_id = @a AND chunk_id = ANY(@ids)", c, tx))
            {
                pin.Parameters.AddWithValue("a", accountId);
                pin.Parameters.AddWithValue("ids", chunkIds.ToArray());
                pin.Parameters.AddWithValue("pin", pinUntil);
                await pin.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var find = new NpgsqlCommand("SELECT id FROM unnest(@ids) AS t(id) WHERE NOT EXISTS (SELECT 1 FROM chunks k WHERE k.account_id = @a AND k.chunk_id = t.id)", c, tx);
            find.Parameters.AddWithValue("a", accountId);
            find.Parameters.AddWithValue("ids", chunkIds.ToArray());
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                missing.Add((byte[])r[0]);
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return missing;
    }

    /// <summary>Which of <paramref name="chunkIds"/> the session has declared.</summary>
    public static async Task<bool> AllDeclaredAsync(NpgsqlDataSource db, Guid accountId, Guid uploadId, IReadOnlyList<byte[]> chunkIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(chunkIds);
        await using var cmd = db.CreateCommand("SELECT count(DISTINCT t.id) FROM unnest(@ids) AS t(id) JOIN upload_session_chunks s ON s.account_id = @a AND s.upload_id = @u AND s.chunk_id = t.id");
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("u", uploadId);
        cmd.Parameters.AddWithValue("ids", chunkIds.ToArray());
        var distinct = chunkIds.Select(Convert.ToHexString).Distinct(StringComparer.Ordinal).Count();
        return (long)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! == distinct;
    }

    /// <summary>
    /// Plans a pack (its home store fixed now), or returns the existing plan for the same pack from the same session (a
    /// retried call, which gets a fresh ticket). A pack ID reused for anything else is refused.
    /// </summary>
    public static async Task<PackRecord> PlanPackAsync(NpgsqlDataSource db, Guid accountId, Guid uploadId, PlannedPack pack, string storeId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(pack);
        await using (var insert = db.CreateCommand("""
            INSERT INTO packs (account_id, pack_id, upload_id, store_id, object_key, size_bytes, checksum_sha256, checksum_md5, state)
            VALUES (@a, @p, @u, @s, @k, @len, @sha, @md5, 1) ON CONFLICT DO NOTHING
            """))
        {
            insert.Parameters.AddWithValue("a", accountId);
            insert.Parameters.AddWithValue("p", pack.PackId);
            insert.Parameters.AddWithValue("u", uploadId);
            insert.Parameters.AddWithValue("s", storeId);
            insert.Parameters.AddWithValue("k", PackKey(accountId, pack.PackId));
            insert.Parameters.AddWithValue("len", pack.Length);
            insert.Parameters.AddWithValue("sha", pack.Sha256);
            insert.Parameters.AddWithValue("md5", pack.Md5);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var existing = await PackAsync(db, accountId, pack.PackId, cancellationToken).ConfigureAwait(false)
            ?? throw new TransferRefusedException(TransferRefusal.Conflict, "The pack couldn't be planned.");
        return existing.UploadId == uploadId && existing.Length == pack.Length && existing.Sha256.AsSpan().SequenceEqual(pack.Sha256) && existing.Md5.AsSpan().SequenceEqual(pack.Md5)
            ? existing
            : throw new TransferRefusedException(TransferRefusal.Conflict, "This pack ID is already used for a different pack.");
    }

    /// <summary>A pack in this account, if any.</summary>
    public static async Task<PackRecord?> PackAsync(NpgsqlDataSource db, Guid accountId, Guid packId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("SELECT pack_id, upload_id, store_id, object_key, size_bytes, checksum_sha256, checksum_md5, state = 2 FROM packs WHERE account_id = @a AND pack_id = @p");
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("p", packId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new PackRecord(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetInt64(4), (byte[])r[5], (byte[])r[6], r.GetBoolean(7))
            : null;
    }

    /// <summary>
    /// Records a confirmed pack: its index (already read from the store and checked by the caller), its chunks (each new
    /// one's home is this pack; one already stored keeps its home), and its location. Every chunk must be declared by the
    /// session. Returns how many chunks were new.
    /// </summary>
    public static async Task<int> ConfirmPackAsync(NpgsqlDataSource db, Guid accountId, Guid uploadId, PackRecord pack, PackIndex index, byte[] indexHash, DateTimeOffset now, DateTimeOffset pinUntil, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(index);
        var ids = index.Entries.Select(e => e.ChunkId.AsSpan().ToArray()).ToArray();
        if (!await AllDeclaredAsync(db, accountId, uploadId, ids, cancellationToken).ConfigureAwait(false))
        {
            throw new TransferRefusedException(TransferRefusal.Invalid, "The pack holds chunks the session didn't declare.");
        }

        await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var mark = new NpgsqlCommand("UPDATE packs SET state = 2, index_hash = @h, confirmed_at = @now WHERE account_id = @a AND pack_id = @p AND state = 1", c, tx))
        {
            mark.Parameters.AddWithValue("a", accountId);
            mark.Parameters.AddWithValue("p", pack.PackId);
            mark.Parameters.AddWithValue("h", indexHash);
            mark.Parameters.AddWithValue("now", now);
            if (await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                // Confirmed already (a retried call): nothing more to record.
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return 0;
            }
        }

        await using (var location = new NpgsqlCommand("INSERT INTO pack_locations (account_id, pack_id, store_id, object_key, verified_at) VALUES (@a, @p, @s, @k, @now)", c, tx))
        {
            location.Parameters.AddWithValue("a", accountId);
            location.Parameters.AddWithValue("p", pack.PackId);
            location.Parameters.AddWithValue("s", pack.StoreId);
            location.Parameters.AddWithValue("k", pack.ObjectKey);
            location.Parameters.AddWithValue("now", now);
            await location.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        int added;
        await using (var chunks = new NpgsqlCommand("""
            INSERT INTO chunks (account_id, chunk_id, pack_id, "offset", length, pinned_until, created_at)
            SELECT @a, id, @p, o, l, @pin, @now FROM unnest(@ids, @offsets, @lengths) AS t(id, o, l)
            ON CONFLICT (account_id, chunk_id) DO UPDATE SET pinned_until = greatest(coalesce(chunks.pinned_until, @pin), @pin)
            RETURNING (xmax = 0)
            """, c, tx))
        {
            chunks.Parameters.AddWithValue("a", accountId);
            chunks.Parameters.AddWithValue("p", pack.PackId);
            chunks.Parameters.AddWithValue("ids", ids);
            chunks.Parameters.AddWithValue("offsets", index.Entries.Select(e => e.Offset).ToArray());
            chunks.Parameters.AddWithValue("lengths", index.Entries.Select(e => e.Length).ToArray());
            chunks.Parameters.AddWithValue("pin", pinUntil);
            chunks.Parameters.AddWithValue("now", now);
            added = 0;
            await using var r = await chunks.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                added += r.GetBoolean(0) ? 1 : 0;
            }
        }

        await using (var live = new NpgsqlCommand("""UPDATE packs SET live_bytes = (SELECT coalesce(sum(length), 0) FROM chunks WHERE account_id = @a AND pack_id = @p) WHERE account_id = @a AND pack_id = @p""", c, tx))
        {
            live.Parameters.AddWithValue("a", accountId);
            live.Parameters.AddWithValue("p", pack.PackId);
            await live.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return added;
    }

    /// <summary>Plans a manifest page (or returns the same plan on a retry). Pages are sealed to their version, so never shared.</summary>
    public static async Task<ManifestPageRecord> PlanPageAsync(NpgsqlDataSource db, Guid accountId, UploadSession session, int index, long length, byte[] sha256, byte[] md5, string storeId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(session);
        await using (var insert = db.CreateCommand("""
            INSERT INTO manifest_pages (account_id, version_id, page_index, upload_id, store_id, object_key, size_bytes, checksum_sha256, checksum_md5)
            VALUES (@a, @v, @i, @u, @s, @k, @len, @sha, @md5)
            ON CONFLICT (account_id, version_id, page_index) DO UPDATE SET size_bytes = @len, checksum_sha256 = @sha, checksum_md5 = @md5, verified_at = NULL
                WHERE manifest_pages.upload_id = @u
            """))
        {
            insert.Parameters.AddWithValue("a", accountId);
            insert.Parameters.AddWithValue("v", session.VersionId);
            insert.Parameters.AddWithValue("i", index);
            insert.Parameters.AddWithValue("u", session.UploadId);
            insert.Parameters.AddWithValue("s", storeId);
            insert.Parameters.AddWithValue("k", PageKey(accountId, session.VersionId, index));
            insert.Parameters.AddWithValue("len", length);
            insert.Parameters.AddWithValue("sha", sha256);
            insert.Parameters.AddWithValue("md5", md5);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return (await PagesAsync(db, accountId, session.VersionId, [index], cancellationToken).ConfigureAwait(false)).Single();
    }

    /// <summary>A version's manifest pages (all, or the given indexes), in index order.</summary>
    public static async Task<IReadOnlyList<ManifestPageRecord>> PagesAsync(NpgsqlDataSource db, Guid accountId, Guid versionId, IReadOnlyList<int>? indexes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("""
            SELECT page_index, store_id, object_key, size_bytes, checksum_sha256, checksum_md5, verified_at IS NOT NULL FROM manifest_pages
            WHERE account_id = @a AND version_id = @v AND (@all OR page_index = ANY(@idx)) ORDER BY page_index
            """);
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("v", versionId);
        cmd.Parameters.AddWithValue("all", indexes is null);
        cmd.Parameters.AddWithValue("idx", (indexes ?? []).ToArray());
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<ManifestPageRecord>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new ManifestPageRecord(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt64(3), (byte[])r[4], (byte[])r[5], r.GetBoolean(6)));
        }

        return list;
    }

    /// <summary>Marks pages the store has confirmed.</summary>
    public static async Task MarkPagesVerifiedAsync(NpgsqlDataSource db, Guid accountId, Guid versionId, IReadOnlyList<int> indexes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("UPDATE manifest_pages SET verified_at = @now WHERE account_id = @a AND version_id = @v AND page_index = ANY(@idx)");
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("v", versionId);
        cmd.Parameters.AddWithValue("idx", indexes.ToArray());
        cmd.Parameters.AddWithValue("now", now);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Where the given chunks of a version are. Every chunk must belong to the version (the caller has checked the
    /// version is readable); one that doesn't is refused, so tickets never reach beyond what the version references.
    /// </summary>
    public static async Task<IReadOnlyList<ChunkLocation>> LocateAsync(NpgsqlDataSource db, Guid accountId, Guid versionId, IReadOnlyList<byte[]> chunkIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(chunkIds);
        await using var cmd = db.CreateCommand("""
            SELECT k.chunk_id, k.pack_id, l.store_id, l.object_key, k."offset", k.length
            FROM unnest(@ids) AS t(id)
            JOIN version_chunks vc ON vc.account_id = @a AND vc.version_id = @v AND vc.chunk_id = t.id
            JOIN chunks k ON k.account_id = @a AND k.chunk_id = t.id
            JOIN LATERAL (SELECT store_id, object_key FROM pack_locations pl WHERE pl.account_id = @a AND pl.pack_id = k.pack_id ORDER BY verified_at DESC NULLS LAST LIMIT 1) l ON true
            """);
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("v", versionId);
        var distinct = chunkIds.Select(Convert.ToHexString).Distinct(StringComparer.Ordinal).Select(Convert.FromHexString).ToArray();
        cmd.Parameters.AddWithValue("ids", distinct);
        var list = new List<ChunkLocation>();
        await using (var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                list.Add(new ChunkLocation((byte[])r[0], r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetInt32(5)));
            }
        }

        return list.Count == distinct.Length ? list : throw new TransferRefusedException(TransferRefusal.NotFound, "Some chunks aren't part of this version.");
    }

    /// <summary>Every chunk of a version (for small files sent with the change feed).</summary>
    public static async Task<IReadOnlyList<byte[]>> VersionChunksAsync(NpgsqlDataSource db, Guid accountId, Guid versionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("SELECT chunk_id FROM version_chunks WHERE account_id = @a AND version_id = @v");
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("v", versionId);
        var list = new List<byte[]>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add((byte[])r[0]);
        }

        return list;
    }

    /// <summary>Whether the version exists in this account (any version, current or in history).</summary>
    public static async Task<bool> VersionExistsAsync(NpgsqlDataSource db, Guid accountId, Guid versionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("SELECT EXISTS (SELECT 1 FROM versions WHERE account_id = @a AND version_id = @v)");
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("v", versionId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static UploadSession ReadSession(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetFieldValue<DateTimeOffset>(3), r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4));
}

using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Core.Transfer;
using DataSynx.Data.Transfers;
using DataSynx.Storage;
using Npgsql;

namespace DataSynx.Maintenance;

/// <summary>What one compaction did.</summary>
/// <param name="OldPack">The sparse pack (retired now, if all its live chunks moved).</param>
/// <param name="NewPack">The pack its live chunks moved to (<see cref="Guid.Empty"/> if none were left to move).</param>
/// <param name="Chunks">Chunks moved.</param>
/// <param name="Bytes">Bytes of chunk envelopes moved.</param>
public sealed record CompactionResult(Guid OldPack, Guid NewPack, int Chunks, long Bytes);

/// <summary>
/// Rewrites sparse packs (F-4.7, storage-and-multicloud.md §1.5): the live chunk envelopes of a pack whose live bytes
/// have fallen below a threshold are copied byte for byte into a new pack (Pack v1, built by <see cref="PackWriter"/>)
/// in the account's write store, the chunk index is switched over in one transaction, and the old pack is retired, so
/// its object is deleted after the grace period (download tickets already issued keep working until then). No keys are
/// needed: envelopes are self-contained and the pack index is plaintext.
/// </summary>
public static class PackCompactor
{
    /// <summary>
    /// Claims one compactable pack (live bytes below <paramref name="threshold"/> of its size) and rewrites it.
    /// Several workers can run this at once: a claim lasts <paramref name="claim"/>.
    /// </summary>
    /// <returns>What was done, or null if no pack needs it.</returns>
    /// <exception cref="Storage.Registry.StoreUnavailableException">A store needed is unavailable (the claim lapses and it's retried later).</exception>
    public static async Task<CompactionResult?> CompactNextAsync(NpgsqlDataSource db, IMaintenanceStores stores, DateTimeOffset now, double threshold, TimeSpan claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(stores);
        Guid account, pack;
        string storeId, key;
        await using (var claimCmd = db.CreateCommand("""
            UPDATE packs p SET compact_until = @until
            WHERE (p.account_id, p.pack_id) = (
                SELECT q.account_id, q.pack_id FROM packs q
                WHERE q.state = 2 AND q.retired_at IS NULL AND q.live_bytes > 0 AND q.live_bytes < q.size_bytes * @threshold
                  AND (q.compact_until IS NULL OR q.compact_until <= @now)
                ORDER BY q.live_bytes::float8 / q.size_bytes
                LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING p.account_id, p.pack_id, p.store_id, p.object_key
            """))
        {
            claimCmd.Parameters.AddWithValue("until", now + claim);
            claimCmd.Parameters.AddWithValue("now", now);
            claimCmd.Parameters.AddWithValue("threshold", threshold);
            await using var r = await claimCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            (account, pack, storeId, key) = (r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3));
        }

        return await RewriteAsync(db, stores, account, pack, storeId, key, now, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<CompactionResult> RewriteAsync(NpgsqlDataSource db, IMaintenanceStores stores, Guid account, Guid oldPack, string sourceStoreId, string sourceKey, DateTimeOffset now, CancellationToken ct)
    {
        // The pack's live chunks as of now. Chunks collected while we copy simply stay behind as dead bytes in the new
        // pack (and nothing can gain a home in the old one: packs only get chunks when they're confirmed).
        var live = new List<(byte[] Id, long Offset, int Length)>();
        await using (var cmd = db.CreateCommand("""SELECT chunk_id, "offset", length FROM chunks WHERE account_id = @a AND pack_id = @p ORDER BY "offset" """))
        {
            cmd.Parameters.AddWithValue("a", account);
            cmd.Parameters.AddWithValue("p", oldPack);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                live.Add(((byte[])r[0], r.GetInt64(1), r.GetInt32(2)));
            }
        }

        if (live.Count == 0)
        {
            // Everything in it was collected since the claim: there's nothing to copy, and retiring empty packs is GC's job.
            await using var release = db.CreateCommand("UPDATE packs SET compact_until = NULL WHERE account_id = @a AND pack_id = @p");
            release.Parameters.AddWithValue("a", account);
            release.Parameters.AddWithValue("p", oldPack);
            await release.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return new CompactionResult(oldPack, Guid.Empty, 0, 0);
        }

        var source = await stores.GetAsync(sourceStoreId, ct).ConfigureAwait(false);
        var target = await stores.WriteStoreAsync(account, ct).ConfigureAwait(false);
        var newPack = Guid.CreateVersion7();
        var newKey = TransferLedger.PackKey(account, newPack);
        var temp = Path.Combine(Path.GetTempPath(), "dsx-compact-" + newPack.ToString("N"));
        try
        {
            IReadOnlyList<PackEntry> entries;
            byte[] indexHash;
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.Asynchronous | FileOptions.DeleteOnClose))
            {
                var writer = new PackWriter(file);
                foreach (var (id, offset, length) in live)
                {
                    var envelope = new byte[length];
                    await using (var s = await source.OpenReadAsync(new BlobKey(sourceKey), new ByteRange(offset, length), ct).ConfigureAwait(false))
                    {
                        await s.ReadExactlyAsync(envelope, ct).ConfigureAwait(false);
                    }

                    await writer.AddAsync(new Hash256(id), envelope, ct).ConfigureAwait(false);
                }

                entries = (await writer.FinishAsync(ct).ConfigureAwait(false)).Entries;
                var trailer = new byte[PackFormat.TrailerSize];
                file.Position = file.Length - PackFormat.TrailerSize;
                await file.ReadExactlyAsync(trailer, ct).ConfigureAwait(false);
                indexHash = trailer.AsSpan(4, Hash256.Size).ToArray();

                file.Position = 0;
                var (checksum, size) = await BlobChecksum.ComputeAsync(file, ct).ConfigureAwait(false);
                file.Position = 0;
                await target.WriteAsync(new BlobKey(newKey), file, size, checksum, ct).ConfigureAwait(false);
                await Data.Transient.RetryAsync(
                    async () =>
                    {
                        await RecordAsync(db, account, oldPack, newPack, target.Id.Value, newKey, size, checksum, indexHash, entries, now, ct).ConfigureAwait(false);
                        return true;
                    },
                    ct).ConfigureAwait(false);
            }

            return new CompactionResult(oldPack, newPack, entries.Count, entries.Sum(e => (long)e.Length));
        }
        finally
        {
            File.Delete(temp); // normally already gone (DeleteOnClose)
        }
    }

    private static async Task RecordAsync(
        NpgsqlDataSource db, Guid account, Guid oldPack, Guid newPack, string storeId, string key, long length, BlobChecksum checksum, byte[] indexHash, IReadOnlyList<PackEntry> entries, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO packs (account_id, pack_id, upload_id, store_id, object_key, size_bytes, checksum_sha256, checksum_md5, state, index_hash, confirmed_at, created_at)
                VALUES (@a, @p, @p, @s, @k, @n, @sha, @md5, 2, @h, @now, @now);
            INSERT INTO pack_locations (account_id, pack_id, store_id, object_key, verified_at) VALUES (@a, @p, @s, @k, @now);
            """, c, tx))
        {
            insert.Parameters.AddWithValue("a", account);
            insert.Parameters.AddWithValue("p", newPack);
            insert.Parameters.AddWithValue("s", storeId);
            insert.Parameters.AddWithValue("k", key);
            insert.Parameters.AddWithValue("n", length);
            insert.Parameters.AddWithValue("sha", checksum.Sha256);
            insert.Parameters.AddWithValue("md5", checksum.Md5);
            insert.Parameters.AddWithValue("h", indexHash);
            insert.Parameters.AddWithValue("now", now);
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // Switch the chunks still homed in the old pack over; then fix both packs' live counts. Chunk rows are locked
        // first, in key order, and pack rows after, the same order as the collector and commits, so they never deadlock.
        await using (var lockChunks = new NpgsqlCommand("""SELECT 1 FROM chunks WHERE account_id = @a AND pack_id = @old ORDER BY chunk_id FOR UPDATE""", c, tx))
        {
            lockChunks.Parameters.AddWithValue("a", account);
            lockChunks.Parameters.AddWithValue("old", oldPack);
            await lockChunks.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var move = new NpgsqlCommand("""
            WITH moved AS (
                UPDATE chunks k SET pack_id = @new, "offset" = m.o FROM unnest(@ids, @offsets) AS m(id, o)
                WHERE k.account_id = @a AND k.pack_id = @old AND k.chunk_id = m.id
                RETURNING k.length),
            total AS (SELECT coalesce(sum(length), 0)::bigint AS bytes FROM moved),
            grow AS (UPDATE packs SET live_bytes = (SELECT bytes FROM total) WHERE account_id = @a AND pack_id = @new)
            UPDATE packs SET live_bytes = live_bytes - (SELECT bytes FROM total), compact_until = NULL,
                             retired_at = CASE WHEN live_bytes - (SELECT bytes FROM total) = 0 THEN @now END
            WHERE account_id = @a AND pack_id = @old
            """, c, tx))
        {
            move.Parameters.AddWithValue("a", account);
            move.Parameters.AddWithValue("old", oldPack);
            move.Parameters.AddWithValue("new", newPack);
            move.Parameters.AddWithValue("ids", entries.Select(e => e.ChunkId.AsSpan().ToArray()).ToArray());
            move.Parameters.AddWithValue("offsets", entries.Select(e => e.Offset).ToArray());
            move.Parameters.AddWithValue("now", now);
            await move.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }
}

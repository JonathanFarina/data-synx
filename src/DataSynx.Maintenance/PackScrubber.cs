using System.Diagnostics.Metrics;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Core.Transfer;
using DataSynx.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DataSynx.Maintenance;

/// <summary>What a scrub found wrong with a pack's stored copy (<c>scrub_findings.problem</c>).</summary>
public enum ScrubProblem : short
{
    /// <summary>The object isn't there.</summary>
    Missing = 1,

    /// <summary>The object's size isn't the pack's.</summary>
    WrongSize = 2,

    /// <summary>The object doesn't end with the pack's index (its trailer's index hash differs).</summary>
    WrongIndex = 3,

    /// <summary>The object's content doesn't match the pack's SHA-256 and MD5.</summary>
    ChecksumMismatch = 4,
}

/// <summary>What one scrub step did.</summary>
/// <param name="Checked">Locations checked (the store answered).</param>
/// <param name="FullChecks">Of those, how many had their whole content checksummed.</param>
/// <param name="Problems">Locations found missing, the wrong size, with the wrong index or the wrong content.</param>
/// <param name="Unreachable">Locations skipped because their store couldn't be used.</param>
public sealed record ScrubResult(int Checked, int FullChecks, int Problems, int Unreachable);

/// <summary>
/// The scrub worker (F-4.9): checks stored packs against the database, a few locations per pass, least recently
/// attempted first, so every copy is visited in turn. Each check confirms the object exists at the recorded size and
/// that its trailer carries the recorded index hash (a ranged read of a few bytes). When the last full check is older
/// than the checksum interval, it also reads the whole object and compares its SHA-256 and MD5 with the pack's. A
/// problem is recorded as an open finding (once per location), logged as an error and counted on the
/// <c>datasynx.scrub.problems</c> metric; a later clean check resolves it. Nothing is ever repaired or deleted here.
/// Safe on several workers at once: each claims its batch.
/// </summary>
public static partial class PackScrubber
{
    private static readonly Meter Meter = new("DataSynx.Maintenance");
    private static readonly Counter<long> CheckedCounter = Meter.CreateCounter<long>("datasynx.scrub.checked", description: "Pack locations checked by the scrub worker.");
    private static readonly Counter<long> ProblemCounter = Meter.CreateCounter<long>("datasynx.scrub.problems", description: "Pack locations the scrub worker found missing, the wrong size or corrupt.");

    /// <summary>Checks up to <paramref name="batch"/> pack locations.</summary>
    public static async Task<ScrubResult> ScrubAsync(NpgsqlDataSource db, IMaintenanceStores stores, DateTimeOffset now, int batch, TimeSpan checksumInterval, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(stores);
        var work = new List<Target>();
        await using (var claim = db.CreateCommand("""
            WITH picked AS (
                SELECT l.account_id, l.pack_id, l.store_id FROM pack_locations l
                JOIN packs p ON p.account_id = l.account_id AND p.pack_id = l.pack_id
                WHERE p.state = 2 AND p.retired_at IS NULL
                ORDER BY l.scrub_attempted_at NULLS FIRST
                LIMIT @batch FOR UPDATE OF l SKIP LOCKED)
            UPDATE pack_locations l SET scrub_attempted_at = @now
            FROM picked, packs p
            WHERE l.account_id = picked.account_id AND l.pack_id = picked.pack_id AND l.store_id = picked.store_id
              AND p.account_id = l.account_id AND p.pack_id = l.pack_id
            RETURNING l.account_id, l.pack_id, l.store_id, l.object_key, p.size_bytes, p.checksum_sha256, p.checksum_md5, p.index_hash,
                      l.checksum_verified_at IS NULL OR l.checksum_verified_at <= @checksum_due
            """))
        {
            claim.Parameters.AddWithValue("batch", batch);
            claim.Parameters.AddWithValue("now", now);
            claim.Parameters.AddWithValue("checksum_due", now - checksumInterval);
            await using var r = await claim.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                work.Add(new Target(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetInt64(4), (byte[])r[5], (byte[])r[6], (byte[])r[7], r.GetBoolean(8)));
            }
        }

        int checkedCount = 0, full = 0, problems = 0, unreachable = 0;
        foreach (var t in work)
        {
            ScrubProblem? problem;
            try
            {
                var store = await stores.GetAsync(t.StoreId, cancellationToken).ConfigureAwait(false);
                try
                {
                    problem = await CheckAsync(store, t, cancellationToken).ConfigureAwait(false);
                }
                catch (BlobNotFoundException)
                {
                    problem = ScrubProblem.Missing; // gone between the size check and the read
                }
                catch (BlobRangeException)
                {
                    problem = ScrubProblem.WrongSize;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The store couldn't answer (down, unknown, throttling): not evidence of a problem with the pack.
                unreachable++;
                LogUnreachable(logger, t.StoreId, e.GetType().Name);
                continue;
            }

            checkedCount++;
            CheckedCounter.Add(1);
            if (problem is null && t.ChecksumDue)
            {
                full++;
            }

            await RecordAsync(db, t, problem, now, cancellationToken).ConfigureAwait(false);
            if (problem is { } p)
            {
                problems++;
                ProblemCounter.Add(1, new KeyValuePair<string, object?>("problem", p.ToString()), new KeyValuePair<string, object?>("store", t.StoreId));
                LogProblem(logger, t.StoreId, t.PackId, t.AccountId, p);
            }
        }

        return new ScrubResult(checkedCount, full, problems, unreachable);
    }

    private static async Task<ScrubProblem?> CheckAsync(IBlobStore store, Target t, CancellationToken ct)
    {
        var key = new BlobKey(t.ObjectKey);
        if (await store.HeadAsync(key, ct).ConfigureAwait(false) is not { } head)
        {
            return ScrubProblem.Missing;
        }

        if (head.Length != t.Size || t.Size < PackFormat.TrailerSize)
        {
            return ScrubProblem.WrongSize;
        }

        var trailer = new byte[PackFormat.TrailerSize];
        await using (var s = await store.OpenReadAsync(key, new ByteRange(t.Size - PackFormat.TrailerSize, PackFormat.TrailerSize), ct).ConfigureAwait(false))
        {
            await s.ReadExactlyAsync(trailer, ct).ConfigureAwait(false);
        }

        if (!trailer.AsSpan(4, Hash256.Size).SequenceEqual(t.IndexHash))
        {
            return ScrubProblem.WrongIndex;
        }

        if (t.ChecksumDue)
        {
            await using var s = await store.OpenReadAsync(key, null, ct).ConfigureAwait(false);
            var (checksum, length) = await BlobChecksum.ComputeAsync(s, ct).ConfigureAwait(false);
            if (length != t.Size || !checksum.Matches(new BlobChecksum(t.Sha256, t.Md5)))
            {
                return ScrubProblem.ChecksumMismatch;
            }
        }

        return null;
    }

    private static async Task RecordAsync(NpgsqlDataSource db, Target t, ScrubProblem? problem, DateTimeOffset now, CancellationToken ct)
    {
        await using var cmd = problem is { } p
            ? db.CreateCommand("""
                INSERT INTO scrub_findings (account_id, pack_id, store_id, problem, found_at, checked_at) VALUES (@a, @p, @s, @problem, @now, @now)
                ON CONFLICT (account_id, pack_id, store_id) WHERE resolved_at IS NULL DO UPDATE SET problem = EXCLUDED.problem, checked_at = EXCLUDED.checked_at
                """)
            : db.CreateCommand("""
                UPDATE pack_locations SET verified_at = @now, checksum_verified_at = CASE WHEN @full THEN @now ELSE checksum_verified_at END
                WHERE account_id = @a AND pack_id = @p AND store_id = @s;
                UPDATE scrub_findings SET resolved_at = @now WHERE account_id = @a AND pack_id = @p AND store_id = @s AND resolved_at IS NULL;
                """);
        cmd.Parameters.AddWithValue("a", t.AccountId);
        cmd.Parameters.AddWithValue("p", t.PackId);
        cmd.Parameters.AddWithValue("s", t.StoreId);
        cmd.Parameters.AddWithValue("now", now);
        if (problem is { } found)
        {
            cmd.Parameters.AddWithValue("problem", (short)found);
        }
        else
        {
            cmd.Parameters.AddWithValue("full", t.ChecksumDue);
        }

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private sealed record Target(Guid AccountId, Guid PackId, string StoreId, string ObjectKey, long Size, byte[] Sha256, byte[] Md5, byte[] IndexHash, bool ChecksumDue);

    [LoggerMessage(EventId = 4205, Level = LogLevel.Error, Message = "Scrub: pack {PackId} of account {AccountId} in store {StoreId} is damaged ({Problem}). Restore it from a replica or backup; see the stores runbook.")]
    private static partial void LogProblem(ILogger logger, string storeId, Guid packId, Guid accountId, ScrubProblem problem);

    [LoggerMessage(EventId = 4206, Level = LogLevel.Warning, Message = "Scrub: store {StoreId} couldn't be checked ({Error}); its packs will be tried again.")]
    private static partial void LogUnreachable(ILogger logger, string storeId, string error);
}

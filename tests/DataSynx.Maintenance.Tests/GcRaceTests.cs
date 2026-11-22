using System.Diagnostics;
using System.Text;
using DataSynx.Core.Crypto;
using DataSynx.Data.Nodes;
using DataSynx.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace DataSynx.Maintenance.Tests;

/// <summary>
/// The F-4.7 criterion: garbage collection and compaction racing commits, deletions, purges and the retention sweep
/// never lose a live chunk. Randomised: every run takes different paths; the seed is printed on failure.
/// </summary>
public sealed class GcRaceTests : IAsyncLifetime
{
    private MaintenanceHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await MaintenanceHarness.CreateAsync();

    public async ValueTask DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task No_live_chunk_is_ever_lost_while_gc_and_compaction_race_commits_and_retention()
    {
        var seed = Environment.TickCount;
        var db = _h.Source;
        var account = _h.Account;
        var root = await TestNamespace.RootAsync(db, account);
        var builder = new CommitBuilder(account, _h.Author);

        // 48 chunks in 8 packs; 12 files whose versions reference random subsets of them.
        var rng = new Random(seed);
        var chunks = new List<byte[]>();
        for (var p = 0; p < 8; p++)
        {
            var batch = Enumerable.Range(0, 6).Select(_ => _h.NewChunk(200 + rng.Next(800))).ToList();
            await _h.StorePackAsync(batch);
            chunks.AddRange(batch.Select(b => b.Id));
        }

        for (var f = 0; f < 12; f++)
        {
            var (_, version) = await TestNamespace.AddFileAsync(db, account, root);
            var subset = chunks.OrderBy(_ => rng.Next()).Take(2 + rng.Next(5)).ToArray();
            await _h.ExecAsync(
                "INSERT INTO version_chunks (account_id, version_id, chunk_id) SELECT @a, @v, unnest(@c); UPDATE chunks SET refcount = refcount + 1 WHERE account_id = @a AND chunk_id = ANY(@c); UPDATE versions SET chunk_count = @n, chunk_set_digest = @d WHERE account_id = @a AND version_id = @v",
                ("a", account), ("v", version), ("c", subset), ("n", (long)subset.Length), ("d", NamespaceCommitter.ChunkSetDigest(subset)));
        }

        // The setup wrote rows directly; from here on, usage counters must follow every change exactly (F-4.8).
        await Data.Usage.Quotas.ReconcileAsync(db, DateTimeOffset.UtcNow, Ct);
        var stop = Stopwatch.StartNew();
        var duration = TimeSpan.FromSeconds(6);
        var stats = new int[6]; // commits, conflicts, purges, swept versions, chunks collected, compactions

        async Task<(Guid Node, long Seq, Guid Version)?> RandomFile(Random r, bool live)
        {
            await using var cmd = db.CreateCommand($"SELECT node_id, seq, current_version_id FROM nodes WHERE account_id = @a AND kind = 2 AND purged_at IS NULL AND {(live ? "deleted_at IS NULL" : "trashed_by = node_id")} ORDER BY random() LIMIT 1");
            cmd.Parameters.AddWithValue("a", account);
            await using var reader = await cmd.ExecuteReaderAsync(Ct);
            return await reader.ReadAsync(Ct) ? (reader.GetGuid(0), reader.GetInt64(1), reader.GetGuid(2)) : null;
        }

        async Task<(Guid Version, long Count, byte[] Digest)?> RandomVersion()
        {
            await using var cmd = db.CreateCommand("SELECT version_id, chunk_count, chunk_set_digest FROM versions WHERE account_id = @a ORDER BY random() LIMIT 1");
            cmd.Parameters.AddWithValue("a", account);
            await using var reader = await cmd.ExecuteReaderAsync(Ct);
            return await reader.ReadAsync(Ct) ? (reader.GetGuid(0), reader.GetInt64(1), (byte[])reader[2]) : null;
        }

        async Task<CommitOutcome> Commit(params CommitOp[] ops) =>
            (await NamespaceCommitter.CommitAsync(db, account, Guid.Empty, SecureRandom.GetBytes(16), SecureRandom.GetBytes(32), ops, _ => Encoding.UTF8.GetBytes("x"), DateTimeOffset.UtcNow, Ct)).Outcome!;

        // Clients: new versions and copies reusing existing versions' chunks (restores), on random files.
        async Task Committer(int id)
        {
            var r = new Random(seed + id);
            while (stop.Elapsed < duration)
            {
                if (await RandomVersion() is not { } source)
                {
                    continue;
                }

                CommitOutcome o;
                if (r.Next(4) == 0 || await RandomFile(r, live: true) is not { } file)
                {
                    var node = Guid.CreateVersion7();
                    o = await Commit(new CreateFileOp(node, CommitBuilder.Place(root), builder.Version(node, source.Version, chunkCount: source.Count, digest: source.Digest)));
                }
                else
                {
                    o = await Commit(new UpdateFileOp(file.Node, file.Seq, builder.Version(file.Node, source.Version, file.Version, chunkCount: source.Count, digest: source.Digest)));
                }

                Interlocked.Increment(ref stats[o.Committed ? 0 : 1]);
            }
        }

        // A user deleting files and emptying the trash.
        async Task Deleter()
        {
            var r = new Random(seed - 1);
            while (stop.Elapsed < duration)
            {
                if (r.Next(2) == 0 && await RandomFile(r, live: true) is { } live)
                {
                    await Commit(new DeleteOp(live.Node, live.Seq));
                }
                else if (await RandomFile(r, live: false) is { } trashed)
                {
                    try
                    {
                        await NamespaceHistory.PurgeAsync(db, account, null, [trashed.Node], DateTimeOffset.UtcNow, Ct);
                        Interlocked.Increment(ref stats[2]);
                    }
                    catch (PurgeRefusedException)
                    {
                        // restored or purged by someone else meanwhile
                    }
                }

                await Task.Delay(r.Next(20), Ct);
            }
        }

        // Retention: every superseded version is past its expiry from the sweep's point of view.
        async Task Sweeper()
        {
            while (stop.Elapsed < duration)
            {
                var (v, _) = await NamespaceHistory.SweepAsync(db, DateTimeOffset.UtcNow.AddDays(31), 5, Ct);
                Interlocked.Add(ref stats[3], v);
                await Task.Delay(5, Ct);
            }
        }

        // GC and compaction as aggressive as possible: pins long past, compaction at 90% live, no grace for old packs.
        async Task Collector()
        {
            while (stop.Elapsed < duration)
            {
                var now = DateTimeOffset.UtcNow.AddDays(2);
                Interlocked.Add(ref stats[4], await StorageCollector.CollectChunksAsync(db, now, 4, Ct));
                await StorageCollector.RetireEmptyPacksAsync(db, now, 10, Ct);
                try
                {
                    if (await PackCompactor.CompactNextAsync(db, _h, now, 0.9, TimeSpan.FromMinutes(1), Ct) is not null)
                    {
                        Interlocked.Increment(ref stats[5]);
                    }
                }
                catch (Storage.BlobNotFoundException)
                {
                    // the pack emptied, retired and was deleted while being copied: nothing live was in it
                }

                await StorageCollector.ForgetRetiredPacksAsync(db, now, TimeSpan.Zero, 10, Ct);
                await StorageCollector.DeleteQueuedObjectsAsync(db, _h, 10, NullLogger.Instance, Ct);
            }
        }

        await Task.WhenAll([.. Enumerable.Range(0, 3).Select(Committer), Deleter(), Sweeper(), Collector(), Collector()]);
        var context = $"seed {seed}; commits {stats[0]}, conflicts {stats[1]}, purges {stats[2]}, versions swept {stats[3]}, chunks collected {stats[4]}, compactions {stats[5]}";
        Assert.True(stats[0] > 20 && stats[4] > 0 && stats[5] > 0, "The race didn't exercise enough: " + context);

        // Every chunk a version references is indexed, counted exactly, homed in a live pack with a location, and reads
        // back from the store byte for byte; every pack's live count matches what it holds.
        Assert.Equal(0L, await _h.ScalarAsync<long>("SELECT count(*) FROM version_chunks vc WHERE vc.account_id = @a AND NOT EXISTS (SELECT 1 FROM chunks k WHERE k.account_id = vc.account_id AND k.chunk_id = vc.chunk_id)", ("a", account)));
        Assert.Equal(0L, await _h.ScalarAsync<long>("SELECT count(*) FROM chunks k WHERE k.account_id = @a AND k.refcount <> (SELECT count(*) FROM version_chunks vc WHERE vc.account_id = k.account_id AND vc.chunk_id = k.chunk_id)", ("a", account)));
        Assert.Equal(0L, await _h.ScalarAsync<long>("SELECT count(*) FROM chunks k JOIN packs p ON p.account_id = k.account_id AND p.pack_id = k.pack_id WHERE k.account_id = @a AND p.retired_at IS NOT NULL", ("a", account)));
        Assert.Equal(0L, await _h.ScalarAsync<long>("SELECT count(*) FROM packs p WHERE p.account_id = @a AND p.state = 2 AND p.live_bytes <> (SELECT coalesce(sum(length), 0) FROM chunks k WHERE k.account_id = p.account_id AND k.pack_id = p.pack_id)", ("a", account)));
        var live = new List<byte[]>();
        await using (var cmd = db.CreateCommand("SELECT DISTINCT chunk_id FROM version_chunks WHERE account_id = @a"))
        {
            cmd.Parameters.AddWithValue("a", account);
            await using var r = await cmd.ExecuteReaderAsync(Ct);
            while (await r.ReadAsync(Ct))
            {
                live.Add((byte[])r[0]);
            }
        }

        Assert.NotEmpty(live);
        Assert.Equal(0, (await Data.Usage.Quotas.ReconcileAsync(db, DateTimeOffset.UtcNow, Ct)).Corrected); // usage counters exact after the race
        foreach (var chunk in live)
        {
            var stored = await _h.ReadChunkAsync(chunk);
            Assert.True(_h.EnvelopeOf(chunk).AsSpan().SequenceEqual(stored), "A live chunk's bytes changed: " + context);
        }
    }
}

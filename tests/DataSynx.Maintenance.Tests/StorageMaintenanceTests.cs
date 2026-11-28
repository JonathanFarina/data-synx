using DataSynx.Core.Formats;
using DataSynx.Core.Transfer;
using DataSynx.Data.Transfers;
using DataSynx.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataSynx.Maintenance.Tests;

/// <summary>Garbage collection, compaction and the upload janitor (F-4.7) on PostgreSQL and a real file-system store.</summary>
public sealed class StorageMaintenanceTests : IAsyncLifetime
{
    private static readonly TimeSpan Grace = TimeSpan.FromDays(7);
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private MaintenanceHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await MaintenanceHarness.CreateAsync();

    public async ValueTask DisposeAsync() => await _h.DisposeAsync();

    private Task<int> Collect(DateTimeOffset? at = null) => StorageCollector.CollectChunksAsync(_h.Source, at ?? _now, 100, Ct);

    private async Task<long> PackLive(Guid pack) => await _h.ScalarAsync<long>("SELECT live_bytes FROM packs WHERE account_id = @a AND pack_id = @p", ("a", _h.Account), ("p", pack));

    private async Task<bool> PackRetired(Guid pack) => await _h.ScalarAsync<bool>("SELECT retired_at IS NOT NULL FROM packs WHERE account_id = @a AND pack_id = @p", ("a", _h.Account), ("p", pack));

    private async Task<long> Queued() => await _h.ScalarAsync<long>("SELECT count(*) FROM object_deletions");

    private async Task<Guid> Session(DateTimeOffset expires, DateTimeOffset? committed = null, params byte[][] chunks)
    {
        var upload = Guid.CreateVersion7();
        await _h.ExecAsync(
            """
            INSERT INTO upload_sessions (account_id, upload_id, node_id, version_id, expires_at, committed_at, created_at) VALUES (@a, @u, @n, @v, @e, @c, @e - interval '1 day');
            INSERT INTO upload_session_chunks (account_id, upload_id, chunk_id) SELECT @a, @u, unnest(@ids);
            """,
            ("a", _h.Account), ("u", upload), ("n", Guid.CreateVersion7()), ("v", Guid.CreateVersion7()), ("e", expires), ("c", committed is { } c ? c : DBNull.Value), ("ids", chunks));
        return upload;
    }

    [Fact]
    public async Task Only_unreferenced_unpinned_chunks_no_open_upload_needs_are_collected()
    {
        var referenced = _h.NewChunk();
        var pinned = _h.NewChunk();
        var uploading = _h.NewChunk();
        var pinExpired = _h.NewChunk();
        var abandoned = _h.NewChunk();
        var plain = _h.NewChunk();
        var pack = await _h.StorePackAsync([referenced, uploading, abandoned, plain]);
        var pinnedPack = await _h.StorePackAsync([pinned], _now.AddHours(1));
        var expiredPinPack = await _h.StorePackAsync([pinExpired], _now.AddSeconds(-1));
        await _h.ReferenceAsync(referenced.Id);
        await Session(_now.AddMinutes(90), null, uploading.Id); // open: its chunks stay
        await Session(_now.AddHours(-1), null, abandoned.Id);  // expired: no protection
        var before = await PackLive(pack);

        Assert.Equal(3, await Collect());

        Assert.True(await _h.ChunkExistsAsync(referenced.Id));
        Assert.True(await _h.ChunkExistsAsync(pinned.Id));
        Assert.True(await _h.ChunkExistsAsync(uploading.Id));
        Assert.False(await _h.ChunkExistsAsync(pinExpired.Id));
        Assert.False(await _h.ChunkExistsAsync(abandoned.Id));
        Assert.False(await _h.ChunkExistsAsync(plain.Id));
        Assert.Equal(before - abandoned.Envelope.Length - plain.Envelope.Length, await PackLive(pack));
        Assert.Equal(0, await PackLive(expiredPinPack));
        Assert.Equal(pinned.Envelope.Length, await PackLive(pinnedPack));

        // Once the pin passes, the pinned chunk goes too, and so does the upload's once its session expires.
        Assert.Equal(0, await Collect());
        Assert.Equal(1, await Collect(_now.AddMinutes(61)));
        Assert.False(await _h.ChunkExistsAsync(pinned.Id));
        Assert.True(await _h.ChunkExistsAsync(uploading.Id));
        Assert.Equal(1, await Collect(_now.AddHours(2)));
        Assert.False(await _h.ChunkExistsAsync(uploading.Id));
        Assert.True(await _h.ChunkExistsAsync(referenced.Id));
    }

    [Fact]
    public async Task Empty_packs_are_retired_then_deleted_from_the_store_after_the_grace_period()
    {
        var chunk = _h.NewChunk();
        var pack = await _h.StorePackAsync([chunk]);
        var key = TransferLedger.PackKey(_h.Account, pack);

        // A second copy of it elsewhere (as store migration or replicas will make): every copy is deleted.
        var replica = new BlobKey("replicas/" + pack.ToString("N"));
        await _h.OtherStore.WriteAsync(replica, new MemoryStream([9]), 1, Core.Crypto.BlobChecksum.Compute([9]), Ct);
        await _h.ExecAsync("INSERT INTO pack_locations (account_id, pack_id, store_id, object_key) VALUES (@a, @p, @s, @k)", ("a", _h.Account), ("p", pack), ("s", MaintenanceHarness.OtherStoreName), ("k", replica.Value));
        var kept = await _h.StorePackAsync([_h.NewChunk()]);
        await _h.ReferenceAsync((await _h.ScalarAsync<byte[]>("SELECT chunk_id FROM chunks WHERE pack_id = @p", ("p", kept))));

        // A pack still being uploaded (planned, no chunks yet) is never retired.
        await _h.ExecAsync(
            "INSERT INTO packs (account_id, pack_id, upload_id, store_id, object_key, size_bytes, checksum_sha256, checksum_md5, state) VALUES (@a, @p, @p, @s, 'k', 3, @sha, @md5, 1)",
            ("a", _h.Account), ("p", Guid.CreateVersion7()), ("s", MaintenanceHarness.StoreName), ("sha", new byte[32]), ("md5", new byte[16]));
        Assert.Equal(0, await StorageCollector.RetireEmptyPacksAsync(_h.Source, _now, 100, Ct)); // its chunk still exists
        await Collect();
        Assert.Equal(1, await StorageCollector.RetireEmptyPacksAsync(_h.Source, _now, 100, Ct));
        Assert.True(await PackRetired(pack));
        Assert.False(await PackRetired(kept));

        // Kept for the grace period (tickets already issued may still read it), then queued and deleted.
        Assert.Equal(0, await StorageCollector.ForgetRetiredPacksAsync(_h.Source, _now.Add(Grace).AddSeconds(-1), Grace, 100, Ct));
        Assert.True(await _h.ObjectExistsAsync(key));
        Assert.Equal(1, await StorageCollector.ForgetRetiredPacksAsync(_h.Source, _now.Add(Grace), Grace, 100, Ct));
        Assert.Equal(0L, await _h.ScalarAsync<long>("SELECT count(*) FROM packs WHERE pack_id = @p", ("p", pack)));
        Assert.Equal(0L, await _h.ScalarAsync<long>("SELECT count(*) FROM pack_locations WHERE pack_id = @p", ("p", pack)));
        Assert.Equal(2L, await Queued());
        Assert.True(await _h.ObjectExistsAsync(key)); // only queued so far

        Assert.Equal((2, 0), await StorageCollector.DeleteQueuedObjectsAsync(_h.Source, _h, 100, NullLogger.Instance, Ct));
        Assert.False(await _h.ObjectExistsAsync(key));
        Assert.Null(await _h.OtherStore.HeadAsync(replica, Ct));
        Assert.Equal(0L, await Queued());
        Assert.True(await _h.ObjectExistsAsync(TransferLedger.PackKey(_h.Account, kept)));
    }

    [Fact]
    public async Task Sparse_packs_are_rewritten_byte_for_byte_and_the_old_pack_retired()
    {
        var chunks = Enumerable.Range(0, 6).Select(_ => _h.NewChunk(500)).ToList();
        var pack = await _h.StorePackAsync(chunks);
        var dense = await _h.StorePackAsync([_h.NewChunk(), _h.NewChunk()]);
        await _h.ReferenceAsync(chunks[1].Id, chunks[4].Id);
        await _h.ExecAsync("UPDATE chunks SET refcount = 1 WHERE pack_id = @p", ("p", dense));
        Assert.Null(await PackCompactor.CompactNextAsync(_h.Source, _h, _now, 0.5, TimeSpan.FromMinutes(30), Ct)); // nothing sparse yet

        Assert.Equal(4, await Collect());
        var result = await PackCompactor.CompactNextAsync(_h.Source, _h, _now, 0.5, TimeSpan.FromMinutes(30), Ct);

        Assert.NotNull(result);
        Assert.Equal((pack, 2, (long)(chunks[1].Envelope.Length + chunks[4].Envelope.Length)), (result!.OldPack, result.Chunks, result.Bytes));
        Assert.True(await PackRetired(pack));
        Assert.Equal(0, await PackLive(pack));
        Assert.Equal(result.Bytes, await PackLive(result.NewPack));

        // The moved chunks read back identically from the new pack, which is a valid Pack v1 holding exactly them.
        foreach (var c in new[] { chunks[1], chunks[4] })
        {
            Assert.Equal(c.Envelope, await _h.ReadChunkAsync(c.Id));
            Assert.Equal(result.NewPack, await _h.ScalarAsync<Guid>("SELECT pack_id FROM chunks WHERE chunk_id = @c", ("c", c.Id)));
        }

        var key = new BlobKey(TransferLedger.PackKey(_h.Account, result.NewPack));
        var head = await _h.Store.HeadAsync(key, Ct);
        var index = await PackReader.ReadIndexAsync(new StoreReader(_h.Store, key, head!.Length), Ct);
        Assert.Equal(2, index.Entries.Count);
        Assert.Equal(head.Length, await _h.ScalarAsync<long>("SELECT size_bytes FROM packs WHERE pack_id = @p", ("p", result.NewPack)));

        // Dense packs and freshly rewritten ones aren't touched; the old object goes after the grace period.
        Assert.Null(await PackCompactor.CompactNextAsync(_h.Source, _h, _now, 0.5, TimeSpan.FromMinutes(30), Ct));
        Assert.Equal(1, await StorageCollector.ForgetRetiredPacksAsync(_h.Source, _now.Add(Grace), Grace, 100, Ct));
        await StorageCollector.DeleteQueuedObjectsAsync(_h.Source, _h, 100, NullLogger.Instance, Ct);
        Assert.False(await _h.ObjectExistsAsync(TransferLedger.PackKey(_h.Account, pack)));
        Assert.Equal(chunks[4].Envelope, await _h.ReadChunkAsync(chunks[4].Id));
    }

    [Fact]
    public async Task A_pack_whose_last_chunks_go_while_it_is_claimed_is_released_not_rewritten()
    {
        // GC can collect every live chunk between a compactor's claim and its copy; the claim is let go and the empty
        // pack is retired by GC as usual.
        var pack = await _h.StorePackAsync([_h.NewChunk(500), _h.NewChunk(500)]);
        await _h.ExecAsync("DELETE FROM chunks WHERE pack_id = @p; UPDATE packs SET live_bytes = 1 WHERE pack_id = @p", ("p", pack)); // as if just collected

        var result = await PackCompactor.CompactNextAsync(_h.Source, _h, _now, 0.5, TimeSpan.FromMinutes(30), Ct);

        Assert.Equal(new CompactionResult(pack, Guid.Empty, 0, 0), result);
        Assert.True(await _h.ScalarAsync<bool>("SELECT compact_until IS NULL FROM packs WHERE pack_id = @p", ("p", pack)));
        Assert.Equal(1L, await _h.ScalarAsync<long>("SELECT count(*) FROM packs")); // no new pack
    }

    [Fact]
    public async Task A_claimed_pack_is_left_to_its_worker_until_the_claim_lapses()
    {
        var keep = _h.NewChunk(500);
        var pack = await _h.StorePackAsync([keep, _h.NewChunk(500), _h.NewChunk(500)]);
        await _h.ReferenceAsync(keep.Id);
        await Collect();
        await _h.ExecAsync("UPDATE packs SET compact_until = @t WHERE pack_id = @p", ("t", _now.AddMinutes(10)), ("p", pack));

        Assert.Null(await PackCompactor.CompactNextAsync(_h.Source, _h, _now, 0.5, TimeSpan.FromMinutes(30), Ct));
        Assert.NotNull(await PackCompactor.CompactNextAsync(_h.Source, _h, _now.AddMinutes(10), 0.5, TimeSpan.FromMinutes(30), Ct));
        Assert.Equal(keep.Envelope, await _h.ReadChunkAsync(keep.Id));
    }

    [Fact]
    public async Task Abandoned_uploads_expired_sessions_and_old_idempotency_keys_are_cleared()
    {
        async Task<Guid> Planned(Guid upload, DateTimeOffset created)
        {
            var pack = Guid.CreateVersion7();
            var key = TransferLedger.PackKey(_h.Account, pack);
            await _h.Store.WriteAsync(new BlobKey(key), new MemoryStream([1, 2, 3]), 3, Core.Crypto.BlobChecksum.Compute([1, 2, 3]), Ct); // the client uploaded it
            await _h.ExecAsync(
                "INSERT INTO packs (account_id, pack_id, upload_id, store_id, object_key, size_bytes, checksum_sha256, checksum_md5, state, created_at) VALUES (@a, @p, @u, @s, @k, 3, @sha, @md5, 1, @c)",
                ("a", _h.Account), ("p", pack), ("u", upload), ("s", MaintenanceHarness.StoreName), ("k", key), ("sha", new byte[32]), ("md5", new byte[16]), ("c", created));
            return pack;
        }

        var open = await Session(_now.AddHours(2));
        var expired = await Session(_now.AddMinutes(-1));
        _ = await Session(_now.AddDays(-8), _now.AddDays(-8));
        var committedRecently = await Session(_now.AddDays(-1), _now.AddDays(-1));
        var young = await Planned(open, _now.AddHours(-1));
        var stale = await Planned(open, _now.AddHours(-25));
        var orphan = await Planned(expired, _now.AddHours(-1));
        await _h.ExecAsync(
            "INSERT INTO commit_requests (account_id, idempotency_key, request_hash, response, created_at) VALUES (@a, @k1, @h, @r, @old), (@a, @k2, @h, @r, @new)",
            ("a", _h.Account), ("k1", new byte[16]), ("k2", Enumerable.Repeat((byte)1, 16).ToArray()), ("h", new byte[32]), ("r", new byte[] { 1 }), ("old", _now.AddDays(-8)), ("new", _now.AddDays(-6)));

        var (packs, sessions, keys) = await StorageCollector.SweepUploadsAsync(_h.Source, _now, TimeSpan.FromHours(24), TimeSpan.FromDays(7), TimeSpan.FromDays(7), 100, Ct);

        Assert.Equal((2, 2, 1), (packs, sessions, keys));
        Assert.Equal([young], await PackIds());
        Assert.Equal(new[] { open, committedRecently }.Order(), (await SessionIds()).Order());
        Assert.Equal(2L, await Queued());
        await StorageCollector.DeleteQueuedObjectsAsync(_h.Source, _h, 100, NullLogger.Instance, Ct);
        Assert.False(await _h.ObjectExistsAsync(TransferLedger.PackKey(_h.Account, stale)));
        Assert.False(await _h.ObjectExistsAsync(TransferLedger.PackKey(_h.Account, orphan)));
        Assert.True(await _h.ObjectExistsAsync(TransferLedger.PackKey(_h.Account, young)));
        Assert.Equal(1L, await _h.ScalarAsync<long>("SELECT count(*) FROM commit_requests"));

        // A planned pack confirmed in time is never touched.
        await _h.ExecAsync("UPDATE packs SET state = 2, index_hash = @h, confirmed_at = now() WHERE pack_id = @p", ("h", new byte[32]), ("p", young));
        // Three days on: the open session has expired and the newer key is old enough; the committed session isn't.
        Assert.Equal((0, 1, 1), await StorageCollector.SweepUploadsAsync(_h.Source, _now.AddDays(3), TimeSpan.FromHours(24), TimeSpan.FromDays(7), TimeSpan.FromDays(7), 100, Ct));
        Assert.Equal([young], await PackIds());
        Assert.Equal([committedRecently], await SessionIds());
    }

    [Fact]
    public async Task Manifest_pages_go_once_no_version_or_open_upload_needs_them()
    {
        var (_, liveVersion) = await Testing.TestNamespace.AddFileAsync(_h.Source, _h.Account, await Testing.TestNamespace.RootAsync(_h.Source, _h.Account));
        var open = await Session(_now.AddHours(1));
        var expired = await Session(_now.AddHours(-1));
        var committed = await Session(_now.AddHours(-1), _now.AddHours(-2));

        async Task<string> Page(Guid version, Guid upload)
        {
            var key = TransferLedger.PageKey(_h.Account, version, 0);
            await _h.Store.WriteAsync(new BlobKey(key), new MemoryStream([7]), 1, Core.Crypto.BlobChecksum.Compute([7]), Ct);
            await _h.ExecAsync(
                "INSERT INTO manifest_pages (account_id, version_id, page_index, upload_id, store_id, object_key, size_bytes, checksum_sha256, checksum_md5) VALUES (@a, @v, 0, @u, @s, @k, 1, @sha, @md5)",
                ("a", _h.Account), ("v", version), ("u", upload), ("s", MaintenanceHarness.StoreName), ("k", key), ("sha", new byte[32]), ("md5", new byte[16]));
            return key;
        }

        var ofLive = await Page(liveVersion, committed);                 // its version exists
        var uploading = await Page(Guid.CreateVersion7(), open);         // not committed yet, still uploading
        var abandoned = await Page(Guid.CreateVersion7(), expired);      // never committed
        var ofDeleted = await Page(Guid.CreateVersion7(), committed);    // its version was purged or expired

        Assert.Equal(2, await StorageCollector.CollectManifestPagesAsync(_h.Source, _now, 100, Ct));
        await StorageCollector.DeleteQueuedObjectsAsync(_h.Source, _h, 100, NullLogger.Instance, Ct);
        Assert.True(await _h.ObjectExistsAsync(ofLive));
        Assert.True(await _h.ObjectExistsAsync(uploading));
        Assert.False(await _h.ObjectExistsAsync(abandoned));
        Assert.False(await _h.ObjectExistsAsync(ofDeleted));
        Assert.Equal(2L, await _h.ScalarAsync<long>("SELECT count(*) FROM manifest_pages"));
    }

    [Fact]
    public async Task Failed_deletes_stay_queued_and_are_retried_without_holding_up_others()
    {
        await _h.ExecAsync("INSERT INTO stores (id, provider, display_name, settings) VALUES ('unknown', 4, 'Not loaded', '{}')");
        var key = "packs/x/" + Guid.NewGuid().ToString("N");
        await _h.Store.WriteAsync(new BlobKey(key), new MemoryStream([1]), 1, Core.Crypto.BlobChecksum.Compute([1]), Ct);
        await _h.ExecAsync(
            "INSERT INTO object_deletions (store_id, object_key, reason, queued_at) VALUES ('unknown', 'k1', 1, now()), (@s, @k, 1, now())",
            ("s", MaintenanceHarness.StoreName), ("k", key));

        // The bad store's entry fails; the other is deleted anyway.
        Assert.Equal((1, 1), await StorageCollector.DeleteQueuedObjectsAsync(_h.Source, _h, 100, NullLogger.Instance, Ct));
        Assert.False(await _h.ObjectExistsAsync(key));
        Assert.Equal((1, "StoreUnavailableException"), (await _h.ScalarAsync<int>("SELECT attempts FROM object_deletions"), await _h.ScalarAsync<string>("SELECT last_error FROM object_deletions")));

        // A store that's down for a while: its entries wait (fewest attempts first), then go once it's back.
        var later = "packs/y/" + Guid.NewGuid().ToString("N");
        await _h.Store.WriteAsync(new BlobKey(later), new MemoryStream([2]), 1, Core.Crypto.BlobChecksum.Compute([2]), Ct);
        await _h.ExecAsync("INSERT INTO object_deletions (store_id, object_key, reason, queued_at) VALUES (@s, @k, 3, now())", ("s", MaintenanceHarness.StoreName), ("k", later));
        _h.Broken.Add(MaintenanceHarness.StoreName);
        Assert.Equal((0, 2), await StorageCollector.DeleteQueuedObjectsAsync(_h.Source, _h, 100, NullLogger.Instance, Ct));
        Assert.True(await _h.ObjectExistsAsync(later));
        _h.Broken.Clear();
        Assert.Equal((1, 1), await StorageCollector.DeleteQueuedObjectsAsync(_h.Source, _h, 100, NullLogger.Instance, Ct));
        Assert.False(await _h.ObjectExistsAsync(later));
        Assert.Equal(3, await _h.ScalarAsync<int>("SELECT attempts FROM object_deletions"));
    }

    [Fact]
    public async Task The_service_runs_every_step_in_batches_until_nothing_is_left()
    {
        // Seven dead chunks in two packs (one left sparse), and one queued delete per forgotten object.
        var keep = _h.NewChunk(2000);
        var a = await _h.StorePackAsync([keep, .. Enumerable.Range(0, 4).Select(_ => _h.NewChunk(2000))]);
        var b = await _h.StorePackAsync([.. Enumerable.Range(0, 3).Select(_ => _h.NewChunk())]);
        await _h.ReferenceAsync(keep.Id);
        var time = new Testing.ManualTime();
        var options = new MaintenanceOptions { BatchSize = 2, PackGracePeriod = TimeSpan.Zero, ScrubBatchSize = 0, ExportBatchSize = 0 };
        var service = new MaintenanceService(_h.Source, _h, _h.Protector, options, new DataSynx.Mail.AccountDeletionEmails(new Uri("https://datasynx.test")), time, NullLogger<MaintenanceService>.Instance);

        var pass = await service.RunOnceAsync(Ct);

        Assert.Equal(7, pass.Chunks);
        Assert.Equal(1, pass.Compactions);   // pack a: one live chunk in five
        Assert.Equal(2, pass.PacksForgotten); // b emptied, a retired by its compaction
        Assert.Equal(2, pass.ObjectsDeleted);
        Assert.False(await _h.ObjectExistsAsync(TransferLedger.PackKey(_h.Account, a)));
        Assert.False(await _h.ObjectExistsAsync(TransferLedger.PackKey(_h.Account, b)));
        Assert.Equal(keep.Envelope, await _h.ReadChunkAsync(keep.Id));
        Assert.Equal(new MaintenancePass(0, 0, 0, 0, 0, 0, 0, 0, 0, 0), await service.RunOnceAsync(Ct));
    }

    private async Task<List<Guid>> PackIds()
    {
        var list = new List<Guid>();
        await using var cmd = _h.Source.CreateCommand("SELECT pack_id FROM packs ORDER BY pack_id");
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        while (await r.ReadAsync(Ct))
        {
            list.Add(r.GetGuid(0));
        }

        return list;
    }

    private async Task<List<Guid>> SessionIds()
    {
        var list = new List<Guid>();
        await using var cmd = _h.Source.CreateCommand("SELECT upload_id FROM upload_sessions");
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        while (await r.ReadAsync(Ct))
        {
            list.Add(r.GetGuid(0));
        }

        return list;
    }

    /// <summary>Random access to a stored object.</summary>
    private sealed class StoreReader(IBlobStore store, BlobKey key, long length) : IRangeReader
    {
        public long Length => length;

        public async ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            await using var s = await store.OpenReadAsync(key, new ByteRange(offset, destination.Length), cancellationToken);
            await s.ReadExactlyAsync(destination, cancellationToken);
        }
    }
}

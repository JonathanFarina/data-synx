using DataSynx.Data.Transfers;
using DataSynx.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace DataSynx.Maintenance.Tests;

/// <summary>The scrub worker (F-4.9) against a real file-system store holding real packs.</summary>
public sealed class ScrubTests : IAsyncLifetime
{
    private static readonly TimeSpan Monthly = TimeSpan.FromDays(30);
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly FakeLogCollector _logs = new();
    private MaintenanceHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await MaintenanceHarness.CreateAsync();

    public async ValueTask DisposeAsync() => await _h.DisposeAsync();

    private Task<ScrubResult> Scrub(DateTimeOffset? at = null, int batch = 100) =>
        PackScrubber.ScrubAsync(_h.Source, _h, at ?? _now, batch, Monthly, new FakeLogger(_logs), Ct);

    private async Task<Guid> Pack() => await _h.StorePackAsync([_h.NewChunk(), _h.NewChunk(700)]);

    private BlobKey Key(Guid pack) => new(TransferLedger.PackKey(_h.Account, pack));

    private async Task<byte[]> Read(Guid pack)
    {
        await using var s = await _h.Store.OpenReadAsync(Key(pack), null, Ct);
        using var m = new MemoryStream();
        await s.CopyToAsync(m, Ct);
        return m.ToArray();
    }

    private async Task Overwrite(Guid pack, byte[] bytes)
    {
        await _h.Store.DeleteAsync(Key(pack), Ct);
        await _h.Store.WriteAsync(Key(pack), new MemoryStream(bytes), bytes.Length, Core.Crypto.BlobChecksum.Compute(bytes), Ct);
    }

    private async Task<List<(Guid Pack, ScrubProblem Problem, bool Open)>> Findings()
    {
        var list = new List<(Guid, ScrubProblem, bool)>();
        await using var cmd = _h.Source.CreateCommand("SELECT pack_id, problem, resolved_at IS NULL FROM scrub_findings ORDER BY id");
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        while (await r.ReadAsync(Ct))
        {
            list.Add((r.GetGuid(0), (ScrubProblem)r.GetInt16(1), r.GetBoolean(2)));
        }

        return list;
    }

    [Fact]
    public async Task Healthy_packs_are_verified_in_full_and_nothing_is_reported()
    {
        var a = await Pack();
        var b = await Pack();

        Assert.Equal(new ScrubResult(2, 2, 0, 0), await Scrub());

        Assert.Empty(await Findings());
        Assert.Equal(2L, await _h.ScalarAsync<long>("SELECT count(*) FROM pack_locations WHERE verified_at = @t AND checksum_verified_at = @t", ("t", _now)));
        Assert.DoesNotContain(_logs.GetSnapshot(), l => l.Level >= LogLevel.Warning);
        _ = (a, b);
    }

    [Fact]
    public async Task Missing_resized_reindexed_and_corrupt_copies_are_each_found_and_alerted()
    {
        var missing = await Pack();
        var resized = await Pack();
        var reindexed = await Pack();
        var corrupt = await Pack();
        var fine = await Pack();
        var grown = await Pack();
        await _h.Store.DeleteAsync(Key(missing), Ct);
        await Overwrite(grown, [.. await Read(grown), 0, 0, 0]); // bytes appended: the trailer is no longer at the end
        var bytes = await Read(resized);
        await Overwrite(resized, bytes[..^1]);
        await _h.ExecAsync("UPDATE packs SET index_hash = @h WHERE pack_id = @p", ("h", new byte[32]), ("p", reindexed));
        bytes = await Read(corrupt);
        bytes[10] ^= 0xFF; // inside the first envelope: same size, same trailer
        await Overwrite(corrupt, bytes);

        var result = await Scrub();

        Assert.Equal(new ScrubResult(6, 1, 5, 0), result);
        Assert.Equal(
            new[] { (missing, ScrubProblem.Missing), (resized, ScrubProblem.WrongSize), (grown, ScrubProblem.WrongSize), (reindexed, ScrubProblem.WrongIndex), (corrupt, ScrubProblem.ChecksumMismatch) }.OrderBy(f => f.Item1),
            (await Findings()).Select(f => (f.Pack, f.Problem)).OrderBy(f => f.Pack));
        var alerts = _logs.GetSnapshot().Where(l => l.Level == LogLevel.Error && l.Id.Id == 4205).ToList();
        Assert.Equal(5, alerts.Count);
        Assert.Contains(alerts, l => l.Message.Contains(corrupt.ToString(), StringComparison.Ordinal) && l.Message.Contains(nameof(ScrubProblem.ChecksumMismatch), StringComparison.Ordinal));
        Assert.All(alerts, l => Assert.DoesNotContain("packs/", l.Message, StringComparison.Ordinal)); // no object keys in logs
        Assert.True(await _h.ScalarAsync<bool>("SELECT checksum_verified_at IS NULL AND verified_at <> @t FROM pack_locations WHERE pack_id = @p", ("p", corrupt), ("t", _now))); // not marked verified
        _ = fine;
    }

    [Fact]
    public async Task A_finding_is_recorded_once_and_resolved_by_a_clean_check()
    {
        var pack = await Pack();
        var good = await Read(pack);
        await _h.Store.DeleteAsync(Key(pack), Ct);

        await Scrub();
        await Scrub(_now.AddMinutes(1));
        var open = Assert.Single(await Findings());
        Assert.Equal((pack, ScrubProblem.Missing, true), open);
        Assert.True(await _h.ScalarAsync<bool>("SELECT checked_at = @t FROM scrub_findings", ("t", _now.AddMinutes(1))));

        // Restored (from a replica or backup): the next check resolves it.
        await _h.Store.WriteAsync(Key(pack), new MemoryStream(good), good.Length, Core.Crypto.BlobChecksum.Compute(good), Ct);
        Assert.Equal(new ScrubResult(1, 1, 0, 0), await Scrub(_now.AddMinutes(2)));
        Assert.Equal((pack, ScrubProblem.Missing, false), Assert.Single(await Findings()));
    }

    [Fact]
    public async Task Whole_content_is_checksummed_only_when_due_and_cheap_checks_run_every_time()
    {
        var pack = await Pack();
        Assert.Equal(new ScrubResult(1, 1, 0, 0), await Scrub());

        // Quietly corrupted afterwards (same size and trailer): only a full check can tell.
        var bytes = await Read(pack);
        bytes[5] ^= 0x01;
        await Overwrite(pack, bytes);
        Assert.Equal(new ScrubResult(1, 0, 0, 0), await Scrub(_now.AddDays(29)));
        Assert.Empty(await Findings());
        Assert.Equal(new ScrubResult(1, 0, 1, 0), await Scrub(_now.AddDays(30)));
        Assert.Equal(ScrubProblem.ChecksumMismatch, Assert.Single(await Findings()).Problem);
    }

    [Fact]
    public async Task The_maintenance_pass_scrubs_a_batch()
    {
        await Pack();
        var damaged = await Pack();
        await _h.Store.DeleteAsync(Key(damaged), Ct);
        await _h.ExecAsync("UPDATE chunks SET refcount = 1"); // live content, so GC earlier in the pass leaves it alone
        var service = new MaintenanceService(_h.Source, _h, _h.Protector, new MaintenanceOptions { ExportBatchSize = 0 }, new DataSynx.Mail.AccountDeletionEmails(new Uri("https://datasynx.test")), new Testing.ManualTime(), new FakeLogger<MaintenanceService>(_logs));

        var pass = await service.RunOnceAsync(Ct);

        Assert.Equal((2, 1), (pass.Scrubbed, pass.ScrubProblems));
        Assert.Equal(damaged, Assert.Single(await Findings()).Pack);
    }

    [Fact]
    public async Task Each_pass_takes_the_least_recently_checked_copies_and_an_unreachable_store_is_no_finding()
    {
        var packs = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            packs.Add(await Pack());
        }

        var replica = new BlobKey("replicas/" + packs[0].ToString("N"));
        var copy = await Read(packs[0]);
        await _h.OtherStore.WriteAsync(replica, new MemoryStream(copy), copy.Length, Core.Crypto.BlobChecksum.Compute(copy), Ct);
        await _h.ExecAsync("INSERT INTO pack_locations (account_id, pack_id, store_id, object_key) VALUES (@a, @p, @s, @k)", ("a", _h.Account), ("p", packs[0]), ("s", MaintenanceHarness.OtherStoreName), ("k", replica.Value));
        _h.Broken.Add(MaintenanceHarness.OtherStoreName);

        // Six copies, two per pass: three passes cover every one, and the unreachable copy is skipped, not reported.
        var results = new List<ScrubResult>();
        for (var i = 0; i < 3; i++)
        {
            results.Add(await Scrub(_now.AddMinutes(i), batch: 2));
        }

        Assert.Equal(5, results.Sum(r => r.Checked));
        Assert.Equal(1, results.Sum(r => r.Unreachable));
        Assert.Empty(await Findings());
        Assert.Equal(6L, await _h.ScalarAsync<long>("SELECT count(*) FROM pack_locations WHERE scrub_attempted_at IS NOT NULL"));
        Assert.True(await _h.ScalarAsync<bool>("SELECT verified_at IS NULL FROM pack_locations WHERE store_id = @s", ("s", MaintenanceHarness.OtherStoreName)));
        Assert.Contains(_logs.GetSnapshot(), l => l.Id.Id == 4206);

        // Retired packs aren't scrubbed (their objects are on their way out).
        await _h.ExecAsync("UPDATE packs SET retired_at = now() WHERE pack_id = @p", ("p", packs[1]));
        _h.Broken.Clear();
        var later = await Scrub(_now.AddDays(1));
        Assert.Equal(5, later.Checked); // six copies, less the retired pack's one
    }
}

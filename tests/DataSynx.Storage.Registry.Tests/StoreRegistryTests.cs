using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;
using DataSynx.Storage.FileSystem;
using DataSynx.Testing;
using Microsoft.Extensions.Logging.Testing;

namespace DataSynx.Storage.Registry.Tests;

/// <summary>The registry and its administration against a real database (F-2.7).</summary>
public sealed class StoreRegistryTests : IAsyncLifetime
{
    private RegistryHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await RegistryHarness.CreateAsync();

    public async ValueTask DisposeAsync() => await _h.DisposeAsync();

    private static async Task<BlobKey> WriteAsync(IBlobStore store, string key, byte[] data)
    {
        var k = new BlobKey(key);
        using var s = new MemoryStream(data);
        await store.WriteAsync(k, s, data.Length, BlobChecksum.Compute(data), Ct);
        return k;
    }

    private static async Task<byte[]> ReadAsync(IBlobStore store, BlobKey key)
    {
        await using var s = await store.OpenReadAsync(key, null, Ct);
        using var m = new MemoryStream();
        await s.CopyToAsync(m, Ct);
        return m.ToArray();
    }

    private async Task<string> SigningKeyInDatabaseAsync(string id)
    {
        var (settings, creds) = await RowAsync(id);
        var spec = await StoreRegistry.SpecAsync(_h.Protector, id, StoreProvider.FileSystem, settings, creds, Ct);
        return spec.Credentials!["signing_key"]!.GetValue<string>();
    }

    private async Task<(string Settings, byte[]? Credentials)> RowAsync(string id)
    {
        await using var cmd = _h.Db.DataSource.CreateCommand("SELECT settings::text, credentials_enc FROM stores WHERE id = @id");
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct));
        return (r.GetString(0), r.IsDBNull(1) ? null : (byte[])r[1]);
    }

    private async Task<int> VersionAsync(string id) => await _h.ScalarAsync<int>("SELECT version FROM stores WHERE id = @id", ("id", id));

    // ---- Adding ----

    [Fact]
    public async Task Adding_probes_saves_and_keeps_credentials_encrypted_and_unlisted()
    {
        var key = RegistryHarness.NewSigningKey();
        var spec = _h.FileSystemSpec("fs-a", key);
        var (probe, saved) = await _h.Admin.AddAsync(spec, "  Primary  ", null, Ct);

        Assert.True(saved);
        Assert.Equal(["write", "head", "read", "list", "tickets", "delete"], probe.Steps.Select(s => s.Name));
        Assert.All(probe.Steps, s => Assert.True(s.Ok, s.Error));
        Assert.Null(probe.FirstError);

        // The row: settings in clear, credentials only as an envelope that contains neither form of the key.
        var (settings, creds) = await RowAsync("fs-a");
        Assert.DoesNotContain(key, settings, StringComparison.Ordinal);
        Assert.NotNull(creds);
        Assert.DoesNotContain(key, Encoding.Latin1.GetString(creds), StringComparison.Ordinal);
        Assert.False(creds.AsSpan().IndexOf(Convert.FromBase64String(key)) >= 0);
        Assert.Equal(key, await SigningKeyInDatabaseAsync("fs-a"));

        // The listing names the credentials but never shows them.
        var listed = Assert.Single(await _h.Admin.ListAsync(Ct));
        Assert.Equal(("fs-a", StoreProvider.FileSystem, "Primary", 1, false, true), (listed.Id, listed.Provider, listed.DisplayName, listed.Version, listed.Disabled, listed.LastProbeOk));
        Assert.Equal(["signing_key"], listed.CredentialKeys);
        Assert.Null(listed.LoadError);
        Assert.NotNull(listed.LastProbeAt);
        Assert.DoesNotContain(key, listed.Settings.ToJsonString(), StringComparison.Ordinal);

        // The probe cleaned up after itself, and the registry serves the store.
        var store = await _h.Registry.GetAsync("fs-a", Ct);
        await foreach (var leftover in store.ListAsync(StoreProbe.Prefix, Ct))
        {
            Assert.Fail("Probe object left behind: " + leftover.Key);
        }

        Assert.Same(store, _h.Registry.Find("fs-a"));
        LogLeakDetector.AssertNoLeaks(_h.Logs.GetSnapshot(), [key]);
    }

    [Fact]
    public async Task A_failed_probe_saves_nothing_and_says_which_step_failed()
    {
        var file = Path.Combine(_h.NewDirectory(), "not-a-directory");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "x", Ct);

        var (probe, saved) = await _h.Admin.AddAsync(_h.FileSystemSpec("fs-bad", root: file), "Bad", null, Ct);

        Assert.False(saved);
        Assert.False(probe.Ok);
        var step = Assert.Single(probe.Steps);
        Assert.Equal("open", step.Name);
        Assert.False(step.Ok);
        Assert.False(string.IsNullOrEmpty(step.Error));
        Assert.StartsWith("open: the store couldn't be opened", probe.FirstError, StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("SELECT count(*) FROM stores"));
        await Assert.ThrowsAsync<StoreUnavailableException>(() => _h.Registry.GetAsync("fs-bad", Ct));
    }

    [Fact]
    public async Task Invalid_definitions_and_duplicate_ids_are_refused_before_probing()
    {
        await _h.AddAsync(_h.FileSystemSpec("fs-a"));
        var dup = await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.AddAsync(_h.FileSystemSpec("fs-a"), "Again", null, Ct));
        Assert.Equal(StoreAdminRefusal.Conflict, dup.Reason);

        var bad = _h.FileSystemSpec("fs-b") with { Settings = new JsonObject { ["root"] = "/tmp/x" } };
        await Assert.ThrowsAsync<StoreConfigurationException>(() => _h.Admin.AddAsync(bad, "B", null, Ct));
        await Assert.ThrowsAsync<StoreConfigurationException>(() => _h.Admin.AddAsync(_h.FileSystemSpec("fs-c"), "   ", null, Ct));
        await Assert.ThrowsAsync<StoreConfigurationException>(() => _h.Admin.AddAsync(_h.FileSystemSpec("fs-c"), new string('n', 101), null, Ct));
        Assert.Equal(1L, await _h.ScalarAsync<long>("SELECT count(*) FROM stores"));
    }

    [Fact]
    public async Task Probing_a_saved_store_records_the_outcome()
    {
        var root = _h.NewDirectory();
        await _h.AddAsync(_h.FileSystemSpec("fs-a", root: root));
        Assert.True((await _h.Admin.ProbeAsync("fs-a", Ct)).Ok);

        // Break it underneath: the root becomes a file.
        Directory.Delete(root, recursive: true);
        await File.WriteAllTextAsync(root, "x", Ct);
        var probe = await _h.Admin.ProbeAsync("fs-a", Ct);
        Assert.False(probe.Ok);
        Assert.False(await _h.ScalarAsync<bool>("SELECT last_probe_ok FROM stores WHERE id = 'fs-a'"));
        File.Delete(root);

        var missing = await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.ProbeAsync("nope", Ct));
        Assert.Equal(StoreAdminRefusal.NotFound, missing.Reason);
    }

    // ---- Updating ----

    [Fact]
    public async Task Renaming_needs_no_probe_and_keeps_the_definition()
    {
        var key = RegistryHarness.NewSigningKey();
        await _h.AddAsync(_h.FileSystemSpec("fs-a", key));
        var before = await _h.Registry.GetAsync("fs-a", Ct);

        var (probe, saved) = await _h.Admin.UpdateAsync("fs-a", "Renamed", null, null, null, Ct);

        Assert.True(saved);
        Assert.Null(probe);
        Assert.Equal("Renamed", Assert.Single(await _h.Admin.ListAsync(Ct)).DisplayName);
        Assert.Equal(1, await VersionAsync("fs-a"));
        Assert.Equal(key, await SigningKeyInDatabaseAsync("fs-a"));
        Assert.Same(before, await _h.Registry.GetAsync("fs-a", Ct));
    }

    [Fact]
    public async Task Changing_settings_probes_keeps_credentials_and_rebuilds_the_store()
    {
        var key = RegistryHarness.NewSigningKey();
        await _h.AddAsync(_h.FileSystemSpec("fs-a", key));
        var before = await _h.Registry.GetAsync("fs-a", Ct);
        var newRoot = _h.NewDirectory();

        var (probe, saved) = await _h.Admin.UpdateAsync("fs-a", null, new JsonObject { ["root"] = newRoot, ["public_base_url"] = "http://127.0.0.1:9/" }, null, null, Ct);

        Assert.True(saved);
        Assert.True(probe!.Ok);
        Assert.Equal(2, await VersionAsync("fs-a"));
        Assert.Equal(key, await SigningKeyInDatabaseAsync("fs-a"));
        var after = await _h.Registry.GetAsync("fs-a", Ct);
        Assert.NotSame(before, after);
        await WriteAsync(after, "x/y", [1, 2, 3]);
        Assert.True(Directory.EnumerateFiles(newRoot, "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task Changing_credentials_replaces_them_and_a_failing_change_saves_nothing()
    {
        await _h.AddAsync(_h.FileSystemSpec("fs-a"));
        var newKey = RegistryHarness.NewSigningKey();
        var (_, saved) = await _h.Admin.UpdateAsync("fs-a", null, null, new JsonObject { ["signing_key"] = newKey }, null, Ct);
        Assert.True(saved);
        Assert.Equal(newKey, await SigningKeyInDatabaseAsync("fs-a"));
        Assert.Equal(2, await VersionAsync("fs-a"));

        // A change whose probe fails leaves everything as it was.
        var file = Path.Combine(_h.NewDirectory(), "f");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "x", Ct);
        var (probe, saved2) = await _h.Admin.UpdateAsync("fs-a", "Nope", new JsonObject { ["root"] = file, ["public_base_url"] = "http://127.0.0.1:9/" }, null, null, Ct);
        Assert.False(saved2);
        Assert.False(probe!.Ok);
        Assert.Equal(2, await VersionAsync("fs-a"));
        Assert.Equal("Store fs-a", Assert.Single(await _h.Admin.ListAsync(Ct)).DisplayName);

        // So does an invalid one, and an unknown store is NotFound.
        await Assert.ThrowsAsync<StoreConfigurationException>(() => _h.Admin.UpdateAsync("fs-a", null, null, new JsonObject { ["signing_key"] = "c2hvcnQ=" }, null, Ct));
        var missing = await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.UpdateAsync("nope", "X", null, null, null, Ct));
        Assert.Equal(StoreAdminRefusal.NotFound, missing.Reason);
    }

    // ---- Other instances ----

    [Fact]
    public async Task Other_instances_pick_up_changes_from_the_notification_without_a_restart()
    {
        var other = _h.NewRegistry();
        using var listener = new StoreRegistryListener(other, _h.Db.DataSource, new FakeLogger<StoreRegistryListener>(_h.Logs));
        await listener.StartAsync(Ct);
        try
        {
            await listener.Listening.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            var sw = Stopwatch.StartNew();
            await _h.AddAsync(_h.FileSystemSpec("fs-a"));
            await Eventually(() => other.Find("fs-a") is not null, "a new store");
            var first = other.Find("fs-a");

            await _h.Admin.UpdateAsync("fs-a", null, null, new JsonObject { ["signing_key"] = RegistryHarness.NewSigningKey() }, null, Ct);
            await Eventually(() => other.Find("fs-a") is { } s && !ReferenceEquals(s, first), "a changed store");

            // Disabling is seen too: writes are refused there, reads still work.
            await _h.Admin.UpsertProfileAsync("main", "Main", "fs-a", true, Ct);
            await _h.AddAsync(_h.FileSystemSpec("fs-b"));
            await _h.Admin.UpsertProfileAsync("main", "Main", "fs-b", true, Ct);
            await _h.Admin.UpsertProfileAsync("old", "Old", "fs-a", false, Ct);
            var account = await TestAccounts.InsertAsync(_h.Db.DataSource);
            await _h.Admin.SetAccountProfileAsync(account, "old", Ct);
            await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.SetDisabledAsync("fs-a", true, null, Ct));
            await _h.ExecAsync("UPDATE stores SET disabled_at = now() WHERE id = 'fs-a'"); // as if a profile were repointed in a race
            var refused = false;
            for (var i = 0; i < 100 && !refused; i++)
            {
                try
                {
                    await other.ResolveWriteStoreAsync(account, Ct);
                    await Task.Delay(50, Ct);
                }
                catch (StoreUnavailableException e)
                {
                    Assert.Contains("disabled", e.Message, StringComparison.Ordinal);
                    refused = true;
                }
            }

            Assert.True(refused, "the other instance never saw the store disabled");
            Assert.NotNull(await other.GetAsync("fs-a", Ct));

            // All of it well inside the minute a missed notification would take.
            Assert.True(sw.Elapsed < StoreRegistryListener.Interval / 2, $"took {sw.Elapsed}");
        }
        finally
        {
            await listener.StopAsync(CancellationToken.None);
        }
    }

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for " + what);
            await Task.Delay(25, Ct);
        }
    }

    // ---- Disabling ----

    [Fact]
    public async Task A_disabled_store_takes_no_new_writes_but_its_data_stays_readable()
    {
        await _h.AddAsync(_h.FileSystemSpec("fs-a"));
        await _h.AddAsync(_h.FileSystemSpec("fs-b"));
        await _h.Admin.UpsertProfileAsync("main", "Main", "fs-a", true, Ct);
        var account = await TestAccounts.InsertAsync(_h.Db.DataSource);
        var a = await _h.Registry.ResolveWriteStoreAsync(account, Ct);
        var key = await WriteAsync(a, "data/one", [9, 8, 7]);

        // While a profile writes to it, it can't be disabled.
        var inUse = await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.SetDisabledAsync("fs-a", true, null, Ct));
        Assert.Equal(StoreAdminRefusal.Conflict, inUse.Reason);
        Assert.Contains("main", inUse.Message, StringComparison.Ordinal);

        await _h.Admin.UpsertProfileAsync("main", "Main", "fs-b", true, Ct);
        await _h.Admin.SetDisabledAsync("fs-a", true, null, Ct);
        await _h.Admin.SetDisabledAsync("fs-a", true, null, Ct); // idempotent

        Assert.Equal("fs-b", (await _h.Registry.ResolveWriteStoreAsync(account, Ct)).Id.Value);
        Assert.Equal([9, 8, 7], await ReadAsync(await _h.Registry.GetAsync("fs-a", Ct), key));
        Assert.True((await _h.Admin.ListAsync(Ct)).Single(s => s.Id == "fs-a").Disabled);

        // No profile may be pointed at it now.
        var refused = await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.UpsertProfileAsync("main", "Main", "fs-a", true, Ct));
        Assert.Equal(StoreAdminRefusal.Conflict, refused.Reason);

        // Should a profile still end up writing to a disabled store, resolving refuses rather than writing there.
        await _h.ExecAsync("UPDATE storage_profiles SET write_store_id = 'fs-a' WHERE id = 'main'");
        var e = await Assert.ThrowsAsync<StoreUnavailableException>(() => _h.Registry.ResolveWriteStoreAsync(account, Ct));
        Assert.Contains("disabled", e.Message, StringComparison.Ordinal);

        // Re-enabling makes it writable again.
        await _h.Admin.SetDisabledAsync("fs-a", false, null, Ct);
        Assert.Equal("fs-a", (await _h.Registry.ResolveWriteStoreAsync(account, Ct)).Id.Value);
        Assert.False((await _h.Admin.ListAsync(Ct)).Single(s => s.Id == "fs-a").Disabled);

        var missing = await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.SetDisabledAsync("nope", true, null, Ct));
        Assert.Equal(StoreAdminRefusal.NotFound, missing.Reason);
    }

    // ---- Profiles ----

    [Fact]
    public async Task The_account_profile_wins_over_the_tier_which_wins_over_the_default()
    {
        var account = await TestAccounts.InsertAsync(_h.Db.DataSource);
        Assert.Null(await StoreRegistry.ResolveProfileAsync(_h.Db.DataSource, account, Ct));
        await Assert.ThrowsAsync<StoreUnavailableException>(() => _h.Registry.ResolveWriteStoreAsync(account, Ct));

        foreach (var id in new[] { "fs-d", "fs-t", "fs-u" })
        {
            await _h.AddAsync(_h.FileSystemSpec(id));
        }

        await _h.Admin.UpsertProfileAsync("p-default", "Default", "fs-d", true, Ct);
        await _h.Admin.UpsertProfileAsync("p-tier", "Tier", "fs-t", false, Ct);
        await _h.Admin.UpsertProfileAsync("p-user", "Residency", "fs-u", false, Ct);
        Assert.Equal(("p-default", "fs-d", "default"), await StoreRegistry.ResolveProfileAsync(_h.Db.DataSource, account, Ct));

        await _h.Admin.SetTierProfileAsync("default", "p-tier", Ct);
        Assert.Equal(("p-tier", "fs-t", "tier"), await StoreRegistry.ResolveProfileAsync(_h.Db.DataSource, account, Ct));

        await _h.Admin.SetAccountProfileAsync(account, "p-user", Ct);
        Assert.Equal(("p-user", "fs-u", "account"), await StoreRegistry.ResolveProfileAsync(_h.Db.DataSource, account, Ct));
        Assert.Equal("fs-u", (await _h.Registry.ResolveWriteStoreAsync(account, Ct)).Id.Value);

        var counts = (await _h.Admin.ListProfilesAsync(Ct)).ToDictionary(p => p.Id);
        Assert.Equal((0L, 0L, true), (counts["p-default"].Tiers, counts["p-default"].Accounts, counts["p-default"].IsDefault));
        Assert.Equal((1L, 0L), (counts["p-tier"].Tiers, counts["p-tier"].Accounts));
        Assert.Equal((0L, 1L, "fs-u", "Residency"), (counts["p-user"].Tiers, counts["p-user"].Accounts, counts["p-user"].WriteStoreId, counts["p-user"].DisplayName));

        // Another account on the same tier follows the tier.
        var other = await TestAccounts.InsertAsync(_h.Db.DataSource);
        Assert.Equal("fs-t", (await _h.Registry.ResolveWriteStoreAsync(other, Ct)).Id.Value);

        await _h.Admin.SetAccountProfileAsync(account, null, Ct);
        Assert.Equal("tier", (await StoreRegistry.ResolveProfileAsync(_h.Db.DataSource, account, Ct))!.Value.Source);
        await _h.Admin.SetTierProfileAsync("default", null, Ct);
        Assert.Equal("default", (await StoreRegistry.ResolveProfileAsync(_h.Db.DataSource, account, Ct))!.Value.Source);
    }

    [Fact]
    public async Task There_is_one_default_and_profiles_in_use_cannot_be_deleted()
    {
        await _h.AddAsync(_h.FileSystemSpec("fs-a"));
        await _h.Admin.UpsertProfileAsync("one", "One", "fs-a", true, Ct);
        await _h.Admin.UpsertProfileAsync("two", "Two", "fs-a", false, Ct);
        await _h.Admin.UpsertProfileAsync("one", "One renamed", "fs-a", true, Ct); // re-saving the default keeps it

        // Making another the default un-defaults the first; un-defaulting the default directly is refused.
        await _h.Admin.UpsertProfileAsync("two", "Two", "fs-a", true, Ct);
        var profiles = await _h.Admin.ListProfilesAsync(Ct);
        Assert.Equal(["two"], profiles.Where(p => p.IsDefault).Select(p => p.Id));
        Assert.Equal("One renamed", profiles.Single(p => p.Id == "one").DisplayName);
        var undefault = await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.UpsertProfileAsync("two", "Two", "fs-a", false, Ct));
        Assert.Equal(StoreAdminRefusal.Conflict, undefault.Reason);

        // Deleting: not the default, not one a tier or account uses.
        await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.DeleteProfileAsync("two", Ct));
        await _h.Admin.SetTierProfileAsync("default", "one", Ct);
        await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.DeleteProfileAsync("one", Ct));
        await _h.Admin.SetTierProfileAsync("default", null, Ct);
        var account = await TestAccounts.InsertAsync(_h.Db.DataSource);
        await _h.Admin.SetAccountProfileAsync(account, "one", Ct);
        await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.DeleteProfileAsync("one", Ct));
        await _h.Admin.SetAccountProfileAsync(account, null, Ct);
        await _h.Admin.DeleteProfileAsync("one", Ct);
        Assert.Equal(["two"], (await _h.Admin.ListProfilesAsync(Ct)).Select(p => p.Id));
        await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.DeleteProfileAsync("one", Ct));
    }

    [Fact]
    public async Task Profile_changes_refer_only_to_things_that_exist()
    {
        await _h.AddAsync(_h.FileSystemSpec("fs-a"));
        var account = await TestAccounts.InsertAsync(_h.Db.DataSource);

        Assert.Equal(StoreAdminRefusal.NotFound, (await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.UpsertProfileAsync("p", "P", "nope", false, Ct))).Reason);
        await Assert.ThrowsAsync<StoreConfigurationException>(() => _h.Admin.UpsertProfileAsync("Bad Id", "P", "fs-a", false, Ct));
        await Assert.ThrowsAsync<StoreConfigurationException>(() => _h.Admin.UpsertProfileAsync("p", "", "fs-a", false, Ct));
        Assert.Equal(StoreAdminRefusal.NotFound, (await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.SetTierProfileAsync("default", "nope", Ct))).Reason);
        Assert.Equal(StoreAdminRefusal.NotFound, (await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.SetAccountProfileAsync(account, "nope", Ct))).Reason);

        await _h.Admin.UpsertProfileAsync("p", "P", "fs-a", false, Ct);
        Assert.Equal(StoreAdminRefusal.NotFound, (await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.SetTierProfileAsync("no-such-tier", "p", Ct))).Reason);
        Assert.Equal(StoreAdminRefusal.NotFound, (await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.SetAccountProfileAsync(Guid.NewGuid(), "p", Ct))).Reason);
        Assert.DoesNotContain(await _h.Admin.ListProfilesAsync(Ct), p => p.Tiers + p.Accounts > 0);
    }

    // ---- Damage ----

    [Fact]
    public async Task A_store_whose_credentials_no_longer_decrypt_fails_alone_and_can_be_repaired()
    {
        var key = RegistryHarness.NewSigningKey();
        await _h.AddAsync(_h.FileSystemSpec("fs-a", key));
        await _h.AddAsync(_h.FileSystemSpec("fs-b"));
        await _h.ExecAsync("UPDATE stores SET credentials_enc = set_byte(credentials_enc, length(credentials_enc) - 1, get_byte(credentials_enc, length(credentials_enc) - 1) # 1) WHERE id = 'fs-a'");

        // A fresh instance loads the healthy store and reports the damaged one.
        var fresh = _h.NewRegistry();
        var e = await Assert.ThrowsAsync<StoreUnavailableException>(() => fresh.GetAsync("fs-a", Ct));
        Assert.Contains("decrypted", e.Message, StringComparison.Ordinal);
        Assert.NotNull(await fresh.GetAsync("fs-b", Ct));
        Assert.Null(fresh.Find("fs-a"));
        Assert.Contains(_h.Logs.GetSnapshot(), r => r.Id.Id == 5002);

        // Admins still see it listed, with the reason, and can repair it with new credentials (not by renaming or probing).
        var listed = (await _h.Admin.ListAsync(Ct)).Single(s => s.Id == "fs-a");
        Assert.Empty(listed.CredentialKeys);
        Assert.Contains("decrypted", listed.LoadError, StringComparison.Ordinal);
        Assert.Equal(StoreAdminRefusal.Conflict, (await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.ProbeAsync("fs-a", Ct))).Reason);
        Assert.Equal(StoreAdminRefusal.Conflict, (await Assert.ThrowsAsync<StoreAdminException>(() => _h.Admin.UpdateAsync("fs-a", null, new JsonObject { ["root"] = _h.NewDirectory(), ["public_base_url"] = "http://127.0.0.1:9/" }, null, null, Ct))).Reason);
        var (probe, saved) = await _h.Admin.UpdateAsync("fs-a", null, null, new JsonObject { ["signing_key"] = key }, null, Ct);
        Assert.True(saved, probe?.FirstError);
        await fresh.ReloadAsync(Ct);
        Assert.NotNull(await fresh.GetAsync("fs-a", Ct));
        Assert.Null((await _h.Admin.ListAsync(Ct)).Single(s => s.Id == "fs-a").LoadError);
        LogLeakDetector.AssertNoLeaks(_h.Logs.GetSnapshot(), [key]);
    }

    [Fact]
    public async Task A_store_that_failed_to_load_is_retried_on_the_next_reload_without_any_change()
    {
        var root = _h.NewDirectory();
        await _h.AddAsync(_h.FileSystemSpec("fs-a", root: root));
        Directory.Delete(root, recursive: true);
        await File.WriteAllTextAsync(root, "x", Ct); // e.g. a volume that isn't mounted yet

        var fresh = _h.NewRegistry();
        var e = await Assert.ThrowsAsync<StoreUnavailableException>(() => fresh.GetAsync("fs-a", Ct));
        Assert.Contains("couldn't be opened", e.Message, StringComparison.Ordinal);

        File.Delete(root);
        await fresh.ReloadAsync(Ct);
        Assert.NotNull(await fresh.GetAsync("fs-a", Ct));
        Assert.Equal(1, await VersionAsync("fs-a"));
    }

    [Fact]
    public async Task A_replaced_store_instance_is_disposed_only_after_calls_in_flight_have_had_time_to_finish()
    {
        var time = new ManualTime();
        await using var h = await RegistryHarness.CreateAsync(time);
        await h.AddAsync(h.FileSystemSpec("fs-a"));
        await h.AddAsync(h.FileSystemSpec("fs-b"));
        var built = new List<TrackingStore>();
        var registry = h.NewRegistry(r => new StoreRegistry(h.Db.DataSource, h.Protector, time, new FakeLogger<StoreRegistry>(h.Logs))
        {
            Factory = (spec, t) =>
            {
                var s = new TrackingStore(StoreFactory.Build(spec, t));
                built.Add(s);
                return s;
            },
        });

        await registry.EnsureLoadedAsync(Ct);
        var first = (TrackingStore)await registry.GetAsync("fs-a", Ct);
        Assert.Equal(2, built.Count);

        // Reloading with nothing changed rebuilds nothing.
        await registry.ReloadAsync(Ct);
        Assert.Equal(2, built.Count);

        await h.Admin.UpdateAsync("fs-a", null, null, new JsonObject { ["signing_key"] = RegistryHarness.NewSigningKey() }, null, Ct);
        await registry.ReloadAsync(Ct);
        Assert.Equal(3, built.Count);
        Assert.NotSame(first, await registry.GetAsync("fs-a", Ct));

        // The old instance survives later reloads until the grace period is over, then it's disposed.
        time.Advance(TimeSpan.FromMinutes(2));
        await registry.ReloadAsync(Ct);
        Assert.False(first.Disposed);
        time.Advance(TimeSpan.FromMinutes(1.5));
        await registry.ReloadAsync(Ct);
        Assert.True(first.Disposed);
        Assert.Equal(1, built.Count(s => s.Disposed));

        // A removed store's instance is retired the same way; disposing the registry disposes everything.
        await h.ExecAsync("DELETE FROM stores WHERE id = 'fs-b'");
        await registry.ReloadAsync(Ct);
        await Assert.ThrowsAsync<StoreUnavailableException>(() => registry.GetAsync("fs-b", Ct));
        Assert.False(built[1].Disposed);
        registry.Dispose();
        Assert.All(built, s => Assert.True(s.Disposed));
    }

    /// <summary>Delegates to a real store and records disposal.</summary>
    private sealed class TrackingStore(IBlobStore inner) : DelegatingStore(inner), IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            Disposed = true;
            (Inner as IDisposable)?.Dispose();
        }
    }
}

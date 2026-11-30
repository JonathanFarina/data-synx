using System.Text;
using DataSynx.Core.Crypto;
using DataSynx.Data;
using DataSynx.Data.Nodes;
using DataSynx.Secrets;
using DataSynx.Storage;
using DataSynx.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static DataSynx.Testing.CommitBuilder;

namespace DataSynx.Maintenance.Tests;

/// <summary>Encrypted namespace exports for disaster recovery (F-4.10).</summary>
public sealed class ExportTests : IAsyncLifetime
{
    private static readonly string[] Tables =
        ["accounts", "identity_key_history", "devices", "mfa_totp", "mfa_backup_codes", "namespace_heads", "usage_current", "nodes", "versions", "journal", "version_chunks", "packs", "pack_locations", "chunks", "manifest_pages"];

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private MaintenanceHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await MaintenanceHarness.CreateAsync();

    public async ValueTask DisposeAsync() => await _h.DisposeAsync();

    /// <summary>A namespace with a bit of everything: folders, files with history, a purged file, chunks in packs, a device.</summary>
    private async Task BuildAsync(int manifestBytes = 200, int bigFiles = 0)
    {
        var db = _h.Source;
        var root = await TestNamespace.RootAsync(db, _h.Account);
        for (var i = 0; i < bigFiles; i++)
        {
            await TestNamespace.AddFileAsync(db, _h.Account, root, manifestBytes: 2 * 1024 * 1024); // incompressible manifests
        }

        var builder = new CommitBuilder(_h.Account, _h.Author);
        var (_, source) = await TestNamespace.AddFileAsync(db, _h.Account, root, manifestBytes: manifestBytes);
        var chunks = new[] { _h.NewChunk(), _h.NewChunk(), _h.NewChunk() };
        await _h.StorePackAsync(chunks);
        await _h.ExecAsync(
            "INSERT INTO version_chunks (account_id, version_id, chunk_id) SELECT @a, @v, unnest(@c); UPDATE chunks SET refcount = 1 WHERE account_id = @a; UPDATE versions SET chunk_count = 3, chunk_set_digest = @d WHERE version_id = @v",
            ("a", _h.Account), ("v", source), ("c", chunks.Select(c => c.Id).ToArray()), ("d", NamespaceCommitter.ChunkSetDigest(chunks.Select(c => c.Id))));
        await _h.ExecAsync(
            "INSERT INTO devices (id, account_id, enc_name, platform, x25519_pub, ed25519_pub, approved_at) VALUES (@d, @a, @n, 1, @x, @e, now())",
            ("d", Guid.CreateVersion7()), ("a", _h.Account), ("n", SecureRandom.GetBytes(40)), ("x", SecureRandom.GetBytes(32)), ("e", SecureRandom.GetBytes(32)));

        async Task<CommitOutcome> Commit(params CommitOp[] ops)
        {
            var o = (await NamespaceCommitter.CommitAsync(db, _h.Account, Guid.CreateVersion7(), SecureRandom.GetBytes(16), SecureRandom.GetBytes(32), ops, _ => Encoding.UTF8.GetBytes("x"), _now, Ct)).Outcome!;
            Assert.True(o.Committed, o.Conflict?.Reason.ToString());
            return o;
        }

        var folder = Guid.CreateVersion7();
        var sub = Guid.CreateVersion7();
        await Commit(new CreateFolderOp(folder, Place(root)), new CreateFolderOp(sub, Place(folder)));
        var file = Guid.CreateVersion7();
        var first = builder.Version(file, source, chunkCount: 3, digest: NamespaceCommitter.ChunkSetDigest(chunks.Select(c => c.Id)));
        var created = await Commit(new CreateFileOp(file, Place(sub), first));
        var second = builder.Version(file, source, first.VersionId, chunkCount: 3, digest: first.ChunkSetDigest);
        await Commit(new UpdateFileOp(file, created.Seq, second));
        var doomed = Guid.CreateVersion7();
        var d = await Commit(new CreateFileOp(doomed, Place(folder), builder.Version(doomed, source, chunkCount: 3, digest: first.ChunkSetDigest)));
        await Commit(new DeleteOp(doomed, d.Seq));
        await NamespaceHistory.PurgeAsync(db, _h.Account, null, [doomed], _now, Ct);
        await Data.Usage.Quotas.ReconcileAsync(db, _now, Ct); // the rows written directly above bypassed the usage counters
    }

    /// <summary>Every exported table's rows for the account, canonically ordered, as JSON.</summary>
    private async Task<Dictionary<string, string>> DumpAsync(NpgsqlDataSource db)
    {
        var dump = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var table in Tables)
        {
            var key = table == "accounts" ? "id" : "account_id";
            await using var cmd = db.CreateCommand($"SELECT coalesce(json_agg(row_to_json(t)::text ORDER BY row_to_json(t)::text), '[]')::text FROM {table} t WHERE t.{key} = @a");
            cmd.Parameters.AddWithValue("a", _h.Account);
            dump[table] = (string)(await cmd.ExecuteScalarAsync(Ct))!;
        }

        return dump;
    }

    private async Task<(byte[] Bytes, ExportSummary Summary)> ExportAsync()
    {
        using var output = new MemoryStream();
        var summary = await NamespaceExporter.ExportAsync(_h.Source, _h.Protector, _h.Account, output, _now, Ct);
        return (output.ToArray(), summary);
    }

    private static async Task<PostgresTestDatabase> FreshDatabaseAsync()
    {
        var db = await PostgresTestDatabase.CreateAsync();
        await new MigrationRunner(db.DataSource, NullLogger<MigrationRunner>.Instance).MigrateAsync(Ct);
        await using var stores = db.DataSource.CreateCommand($"INSERT INTO stores (id, provider, display_name, settings) VALUES ('{MaintenanceHarness.StoreName}', 4, 'GC test', '{{}}'), ('{MaintenanceHarness.OtherStoreName}', 4, 'GC test 2', '{{}}')");
        await stores.ExecuteNonQueryAsync(Ct);
        return db;
    }

    [Fact]
    public async Task An_account_restores_from_its_export_into_a_new_database_exactly()
    {
        await BuildAsync();
        var before = await DumpAsync(_h.Source);
        var (bytes, summary) = await ExportAsync();
        Assert.True(summary.Rows > 20);

        await using var fresh = await FreshDatabaseAsync();
        var restored = await NamespaceExporter.RestoreAsync(fresh.DataSource, _h.Protector, new MemoryStream(bytes), Ct);

        Assert.Equal(summary, restored);
        Assert.Equal(before, await DumpAsync(fresh.DataSource));

        // And it works there: the change feed and the namespace read back as before.
        var head = (await NamespaceReader.HeadAsync(fresh.DataSource, _h.Account, Ct))!;
        Assert.Equal(summary.Seq, head.Seq);
        Assert.Equal(0, (await Data.Usage.Quotas.ReconcileAsync(fresh.DataSource, _now, Ct)).Corrected);
    }

    [Fact]
    public async Task A_lost_account_restores_into_the_same_database_and_large_exports_span_many_frames()
    {
        await BuildAsync(manifestBytes: 2 * 1024 * 1024); // incompressible, larger than one frame
        var before = await DumpAsync(_h.Source);
        var (bytes, _) = await ExportAsync();
        Assert.True(bytes.Length > 2 * ExportCipher.FrameSize / 1.1);

        await _h.ExecAsync("DELETE FROM manifest_pages WHERE account_id = @a; DELETE FROM accounts WHERE id = @a", ("a", _h.Account));
        Assert.Equal(0L, await _h.ScalarAsync<long>("SELECT count(*) FROM nodes WHERE account_id = @a", ("a", _h.Account)));
        await NamespaceExporter.RestoreAsync(_h.Source, _h.Protector, new MemoryStream(bytes), Ct);

        Assert.Equal(before, await DumpAsync(_h.Source));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NamespaceExporter.RestoreAsync(_h.Source, _h.Protector, new MemoryStream(bytes), Ct)); // it exists now
    }

    [Fact]
    public async Task Exports_are_opaque_and_any_tampering_wrong_keyring_or_schema_is_refused()
    {
        await BuildAsync(bigFiles: 3);
        var (bytes, _) = await ExportAsync();
        await using var fresh = await FreshDatabaseAsync();
        Task Restore(byte[] b, ServerSecretProtector? protector = null) =>
            NamespaceExporter.RestoreAsync(fresh.DataSource, protector ?? _h.Protector, new MemoryStream(b), Ct);

        // Nothing readable: not the email, not a key, not a chunk ID.
        var email = await _h.ScalarAsync<string>("SELECT email FROM accounts WHERE id = @a", ("a", _h.Account));
        var chunk = await _h.ScalarAsync<byte[]>("SELECT chunk_id FROM chunks WHERE account_id = @a LIMIT 1", ("a", _h.Account));
        Assert.DoesNotContain(Encoding.UTF8.GetBytes(email), bytes);
        Assert.DoesNotContain(Encoding.ASCII.GetBytes(Convert.ToHexString(chunk).ToLowerInvariant()), bytes);
        Assert.False(bytes.AsSpan().IndexOf(chunk) >= 0);

        // Another keyring can't open it.
        var other = new ServerSecretProtector(LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("k1")));
        await Assert.ThrowsAsync<InvalidDataException>(() => Restore(bytes, other));

        // A flipped bit anywhere in the frames, a dropped final frame, an extra byte, frames swapped, or a header
        // claiming another account.
        var flipped = (byte[])bytes.Clone();
        flipped[bytes.Length / 2] ^= 0x01;
        await Assert.ThrowsAsync<InvalidDataException>(() => Restore(flipped));
        var lastFrame = LastFrameStart(bytes);
        Assert.Contains("truncated", (await Assert.ThrowsAsync<InvalidDataException>(() => Restore(bytes[..lastFrame]))).Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidDataException>(() => Restore([.. bytes, 0]));
        var swapped = SwapFirstTwoFrames(bytes);
        Assert.Contains("failed authentication", (await Assert.ThrowsAsync<InvalidDataException>(() => Restore(swapped))).Message, StringComparison.Ordinal);
        var otherAccount = (byte[])bytes.Clone();
        Guid.CreateVersion7().TryWriteBytes(otherAccount.AsSpan(5, 16), bigEndian: true, out _);
        await Assert.ThrowsAsync<InvalidDataException>(() => Restore(otherAccount));
        await Assert.ThrowsAsync<InvalidDataException>(() => Restore(Encoding.ASCII.GetBytes("not an export at all")));
        Assert.Equal(0L, await CountAsync(fresh.DataSource, "SELECT count(*) FROM accounts")); // nothing half-restored

        // A database at another schema version is refused (restore at the same version, then migrate).
        await using (var cmd = fresh.DataSource.CreateCommand("DELETE FROM schema_migrations WHERE version = (SELECT max(version) FROM schema_migrations)"))
        {
            await cmd.ExecuteNonQueryAsync(Ct);
        }

        var e = await Assert.ThrowsAsync<InvalidDataException>(() => Restore(bytes));
        Assert.Contains("schema version", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changed_accounts_are_exported_daily_to_the_store_and_only_the_newest_are_kept()
    {
        await BuildAsync();
        var quiet = await TestAccounts.InsertAsync(_h.Source);
        var options = new MaintenanceOptions { ExportsKept = 2, ExportStoreId = MaintenanceHarness.OtherStoreName };
        var logs = new Microsoft.Extensions.Logging.Testing.FakeLogCollector();
        Task<int> Export(DateTimeOffset at) => ExportScheduler.ExportDueAsync(_h.Source, _h.Protector, _h, options, at, new Microsoft.Extensions.Logging.Testing.FakeLogger(logs), Ct);
        var firstRun = await Export(_now);
        Assert.True(firstRun == 2, string.Join("; ", logs.GetSnapshot().Select(l => l.Message)));

        Assert.Equal(0, await Export(_now.AddHours(1)));            // nothing due yet
        await TestNamespace.AddFolderAsync(_h.Source, _h.Account, await TestNamespace.RootAsync(_h.Source, _h.Account));
        Assert.Equal(0, await Export(_now.AddHours(23)));           // changed, but its last export is less than a day old
        Assert.Equal(1, await Export(_now.AddDays(1)));             // a day on: the changed account, not the quiet one
        Assert.Equal(0, await Export(_now.AddDays(2)));             // due, but unchanged since

        // Each day the account changes, it's exported again; older exports beyond two are queued for deletion.
        var root = await TestNamespace.RootAsync(_h.Source, _h.Account);
        for (var day = 1; day <= 3; day++)
        {
            await TestNamespace.AddFolderAsync(_h.Source, _h.Account, root);
            Assert.Equal(1, await Export(_now.AddDays(2 + day)));
        }

        Assert.Equal(2L, await _h.ScalarAsync<long>("SELECT count(*) FROM namespace_exports WHERE account_id = @a", ("a", _h.Account)));
        Assert.Equal(1L, await _h.ScalarAsync<long>("SELECT count(*) FROM namespace_exports WHERE account_id = @a", ("a", quiet)));
        Assert.Equal(3L, await _h.ScalarAsync<long>("SELECT count(*) FROM object_deletions WHERE reason = 4"));
        var keys = new List<string>();
        await foreach (var o in _h.OtherStore.ListAsync($"exports/{_h.Account:N}/", Ct))
        {
            keys.Add(o.Key.Value);
        }

        Assert.Equal(5, keys.Count);
        await StorageCollector.DeleteQueuedObjectsAsync(_h.Source, _h, 100, NullLogger.Instance, Ct);
        keys.Clear();
        await foreach (var o in _h.OtherStore.ListAsync($"exports/{_h.Account:N}/", Ct))
        {
            keys.Add(o.Key.Value);
        }

        Assert.Equal(2, keys.Count);

        // The newest one in the store restores the account as it is now.
        var latest = await _h.ScalarAsync<string>("SELECT object_key FROM namespace_exports WHERE account_id = @a ORDER BY created_at DESC LIMIT 1", ("a", _h.Account));
        Assert.Equal(latest, keys.Max(StringComparer.Ordinal)); // keys sort by time, so the store alone finds the newest
        var before = await DumpAsync(_h.Source);
        await using var fresh = await FreshDatabaseAsync();
        await using (var s = await _h.OtherStore.OpenReadAsync(new BlobKey(latest), null, Ct))
        {
            await NamespaceExporter.RestoreAsync(fresh.DataSource, _h.Protector, s, Ct);
        }

        Assert.Equal(before, await DumpAsync(fresh.DataSource));
    }

    [Fact]
    public async Task The_maintenance_pass_writes_due_exports()
    {
        var service = new MaintenanceService(_h.Source, _h, _h.Protector, new MaintenanceOptions { ScrubBatchSize = 0 }, new DataSynx.Mail.AccountDeletionEmails(new Uri("https://datasynx.test")), new ManualTime(), NullLogger<MaintenanceService>.Instance);
        Assert.Equal(1, (await service.RunOnceAsync(Ct)).Exports);
        Assert.Equal(0, (await service.RunOnceAsync(Ct)).Exports);
    }

    private static async Task<long> CountAsync(NpgsqlDataSource db, string sql)
    {
        await using var cmd = db.CreateCommand(sql);
        return (long)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    private static List<(int Start, int Length)> Frames(byte[] bytes)
    {
        var envelope = BitConverter.ToInt32(bytes, 21);
        var at = 25 + envelope;
        var frames = new List<(int, int)>();
        while (at < bytes.Length)
        {
            var length = BitConverter.ToInt32(bytes, at);
            frames.Add((at, 4 + length));
            at += 4 + length;
        }

        return frames;
    }

    private static int LastFrameStart(byte[] bytes) => Frames(bytes)[^1].Start;

    private static byte[] SwapFirstTwoFrames(byte[] bytes)
    {
        var f = Frames(bytes);
        Assert.True(f.Count >= 3, "The export needs at least two frames before the last.");
        var a = bytes.AsSpan(f[0].Start, f[0].Length).ToArray();
        var b = bytes.AsSpan(f[1].Start, f[1].Length).ToArray();
        return [.. bytes[..f[0].Start], .. b, .. a, .. bytes[(f[1].Start + f[1].Length)..]];
    }

    // ---- F-9.6: the server's secrets travel with each export ----

    private async Task PutSecretAsync(NpgsqlDataSource db, string purpose, byte[] value)
    {
        await using var cmd = db.CreateCommand("INSERT INTO server_secrets (purpose, envelope) VALUES (@p, @e) ON CONFLICT (purpose) DO UPDATE SET envelope = EXCLUDED.envelope");
        cmd.Parameters.AddWithValue("p", purpose);
        cmd.Parameters.AddWithValue("e", await _h.Protector.ProtectAsync(purpose, (byte[])value.Clone(), Ct));
        await cmd.ExecuteNonQueryAsync(Ct);
    }

    private async Task<byte[]?> SecretAsync(NpgsqlDataSource db, string purpose)
    {
        await using var cmd = db.CreateCommand("SELECT envelope FROM server_secrets WHERE purpose = @p");
        cmd.Parameters.AddWithValue("p", purpose);
        if (await cmd.ExecuteScalarAsync(Ct) is not byte[] envelope)
        {
            return null;
        }

        using var opened = await _h.Protector.UnprotectAsync(purpose, envelope, Ct);
        return opened.Span.ToArray();
    }

    [Fact]
    public async Task The_servers_secrets_travel_with_the_export_and_replace_those_a_fresh_database_made()
    {
        // Without the auth pepper the export was made with, the restored password verifiers are useless (drill 2, F-9.6).
        await BuildAsync();
        var pepper = SecureRandom.GetBytes(32);
        await PutSecretAsync(_h.Source, "auth-pepper", pepper);
        var (bytes, _) = await ExportAsync();

        await using var fresh = await FreshDatabaseAsync();
        await PutSecretAsync(fresh.DataSource, "auth-pepper", SecureRandom.GetBytes(32)); // made by the fresh server on start
        await NamespaceExporter.RestoreAsync(fresh.DataSource, _h.Protector, new MemoryStream(bytes), Ct);
        Assert.Equal(pepper, await SecretAsync(fresh.DataSource, "auth-pepper"));

        // The same secret, already here (a second account's export from the same server): accepted as it is.
        await using (var drop = fresh.DataSource.CreateCommand("DELETE FROM accounts WHERE id = @a"))
        {
            drop.Parameters.AddWithValue("a", _h.Account);
            await drop.ExecuteNonQueryAsync(Ct);
        }

        await NamespaceExporter.RestoreAsync(fresh.DataSource, _h.Protector, new MemoryStream(bytes), Ct);
        Assert.Equal(pepper, await SecretAsync(fresh.DataSource, "auth-pepper"));
    }

    [Fact]
    public async Task A_database_whose_accounts_depend_on_other_secrets_refuses_the_export_and_changes_nothing()
    {
        await BuildAsync();
        await PutSecretAsync(_h.Source, "auth-pepper", SecureRandom.GetBytes(32));
        var (bytes, _) = await ExportAsync();

        await using var other = await FreshDatabaseAsync();
        await NamespaceExporter.RestoreAsync(other.DataSource, _h.Protector, new MemoryStream(bytes), Ct);
        // Another server: an account of its own (a copy under a new ID), its own pepper, and not this account.
        await using (var cmd = other.DataSource.CreateCommand("""
            INSERT INTO accounts SELECT * FROM jsonb_populate_record(NULL::accounts,
              (SELECT to_jsonb(a) || jsonb_build_object('id', gen_random_uuid(), 'root_folder_id', gen_random_uuid(), 'email', 'other@example.com', 'email_normalized', 'other@example.com') FROM accounts a WHERE a.id = @a));
            DELETE FROM accounts WHERE id = @a;
            """))
        {
            cmd.Parameters.AddWithValue("a", _h.Account);
            await cmd.ExecuteNonQueryAsync(Ct);
        }

        var theirs = SecureRandom.GetBytes(32);
        await PutSecretAsync(other.DataSource, "auth-pepper", theirs);
        var e = await Assert.ThrowsAsync<InvalidDataException>(() => NamespaceExporter.RestoreAsync(other.DataSource, _h.Protector, new MemoryStream(bytes), Ct));
        Assert.Contains("auth-pepper", e.Message, StringComparison.Ordinal);
        Assert.Equal(theirs, await SecretAsync(other.DataSource, "auth-pepper"));
        Assert.Equal(1L, await CountAsync(other.DataSource, "SELECT count(*) FROM accounts")); // nothing half-restored
    }

    [Fact]
    public async Task Format_1_exports_without_the_servers_secrets_still_restore()
    {
        // G1.11: a reader for every format written. Format 1 is format 2 without the server_secrets rows.
        await BuildAsync();
        await PutSecretAsync(_h.Source, "auth-pepper", SecureRandom.GetBytes(32));
        var before = await DumpAsync(_h.Source);
        var (v2, _) = await ExportAsync();

        var input = new MemoryStream(v2);
        var (account, wrapped) = await ExportCipher.ReadHeaderAsync(input, Ct);
        using var key = await _h.Protector.UnprotectAsync(ExportCipher.Purpose(account), wrapped, Ct);
        var lines = new List<string>();
        using (var reader = new StreamReader(new System.IO.Compression.GZipStream(ExportCipher.Decrypt(input, account, key), System.IO.Compression.CompressionMode.Decompress)))
        {
            while (await reader.ReadLineAsync(Ct) is { } line)
            {
                lines.Add(line);
            }
        }

        var kept = lines.Where(l => !l.StartsWith("{\"t\":\"server_secrets\"", StringComparison.Ordinal)).ToList();
        Assert.Equal(1, lines.Count - kept.Count);
        kept[0] = kept[0].Replace("\"format\":2", "\"format\":1", StringComparison.Ordinal);
        var rows = kept.Count - 2;
        kept[^1] = "{\"t\":\"end\",\"r\":{\"rows\":" + rows + "}}";
        async Task<byte[]> EncodeAsync(IEnumerable<string> content)
        {
            var output = new MemoryStream();
            await using (var encrypted = await ExportCipher.EncryptAsync(output, account, key, wrapped, Ct))
            await using (var gzip = new System.IO.Compression.GZipStream(encrypted, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            await using (var writer = new StreamWriter(gzip, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" })
            {
                foreach (var line in content)
                {
                    await writer.WriteLineAsync(line);
                }
            }

            return output.ToArray();
        }

        var v1 = new MemoryStream(await EncodeAsync(kept));
        await using var fresh = await FreshDatabaseAsync();
        var restored = await NamespaceExporter.RestoreAsync(fresh.DataSource, _h.Protector, new MemoryStream(v1.ToArray()), Ct);
        Assert.Equal(rows, restored.Rows);
        Assert.Equal(before, await DumpAsync(fresh.DataSource));
        Assert.Null(await SecretAsync(fresh.DataSource, "auth-pepper")); // format 1 never carried it

        // A format 1 export carrying server secrets isn't one this server wrote: refused, nothing restored.
        var forged = lines.Select((l, i) => i == 0 ? l.Replace("\"format\":2", "\"format\":1", StringComparison.Ordinal) : l).ToList();
        await using var other = await FreshDatabaseAsync();
        await Assert.ThrowsAsync<InvalidDataException>(async () => await NamespaceExporter.RestoreAsync(other.DataSource, _h.Protector, new MemoryStream(await EncodeAsync(forged)), Ct));
        Assert.Equal(0L, await CountAsync(other.DataSource, "SELECT count(*) FROM accounts"));
    }
}

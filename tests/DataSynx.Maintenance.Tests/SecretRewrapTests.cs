using DataSynx.Core.Crypto;
using DataSynx.Data;
using DataSynx.Secrets;
using DataSynx.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataSynx.Maintenance.Tests;

/// <summary>Moving every stored server secret onto another master key or provider (F-2.6 rotation, F-2.10 moves).</summary>
public sealed class SecretRewrapTests : IAsyncLifetime
{
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly Guid _admin = Guid.NewGuid();
    private MaintenanceHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await MaintenanceHarness.CreateAsync();

    public async ValueTask DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task Every_column_that_holds_a_server_secret_is_rewrapped()
    {
        // Envelope columns are named "envelope" or "…_enc" (and only they are); a new one has to be added to the step.
        var columns = new List<string>();
        await using (var cmd = _h.Source.CreateCommand("""
            SELECT table_name || '.' || column_name FROM information_schema.columns
            WHERE table_schema = 'public' AND data_type = 'bytea' AND (column_name = 'envelope' OR column_name LIKE '%\_enc')
            ORDER BY 1
            """))
        await using (var r = await cmd.ExecuteReaderAsync(Ct))
        {
            while (await r.ReadAsync(Ct))
            {
                columns.Add(r.GetString(0));
            }
        }

        Assert.Equal(columns, SecretRewrapper.Columns.Select(c => $"{c.Table}.{c.Column}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Moving_to_another_provider_rewraps_every_envelope_and_export_and_then_the_old_one_can_go()
    {
        var old = _h.Protector;
        await SeedAsync(old);
        await TestNamespace.RootAsync(_h.Source, _h.Account);
        Assert.Equal(1, await ExportScheduler.ExportDueAsync(_h.Source, old, _h, new MaintenanceOptions(), _now, NullLogger.Instance, Ct));
        var originalExport = await _h.ScalarAsync<string>("SELECT object_key FROM namespace_exports");
        Assert.Equal(("local", "k1"), (await _h.ScalarAsync<string>("SELECT key_provider FROM namespace_exports"), await _h.ScalarAsync<string>("SELECT key_id FROM namespace_exports")));

        // An export from before migration 0027 doesn't say which key it's on.
        await _h.ExecAsync("UPDATE namespace_exports SET key_provider = NULL, key_id = NULL");

        // The new provider, with the old one kept for the move. Nothing is current yet.
        using var kms = new OtherProvider();
        var moving = new ServerSecretProtector(kms, previous: old.Provider);
        Assert.Equal(5, await SecretRewrapper.LeftAsync(_h.Source, moving, Ct));

        // One of each a pass: three passes, and nothing is left.
        var total = 0;
        for (var pass = 0; pass < 3; pass++)
        {
            var r = await SecretRewrapper.RewrapAsync(_h.Source, moving, _h, batch: 1, _now, NullLogger.Instance, Ct);
            Assert.Equal(0, r.Failed);
            total += r.Rewrapped;
        }

        Assert.Equal(5, total);
        Assert.Equal(0, await SecretRewrapper.LeftAsync(_h.Source, moving, Ct));
        Assert.Equal(new RewrapResult(0, 0, 0), await SecretRewrapper.RewrapAsync(_h.Source, moving, _h, 10, _now, NullLogger.Instance, Ct));

        // The old provider is removed: every secret opens with the new one alone, and the export restores with it.
        var after = new ServerSecretProtector(kms);
        await AssertSecretsOpenAsync(after);
        var export = await _h.ScalarAsync<string>("SELECT object_key FROM namespace_exports");
        Assert.NotEqual(originalExport, export);
        Assert.StartsWith(originalExport[..^5] + "-rw", export, StringComparison.Ordinal);
        Assert.Equal(("test-kms", kms.ActiveKeyId), (await _h.ScalarAsync<string>("SELECT key_provider FROM namespace_exports"), await _h.ScalarAsync<string>("SELECT key_id FROM namespace_exports")));
        Assert.Equal(await _h.ScalarAsync<long>("SELECT size_bytes FROM namespace_exports"), (await _h.Store.HeadAsync(new Storage.BlobKey(export), Ct))!.Length);
        await using (var bytes = await _h.Store.OpenReadAsync(new Storage.BlobKey(export), null, Ct))
        {
            var copy = new MemoryStream();
            await bytes.CopyToAsync(copy, Ct);
            await _h.ExecAsync("DELETE FROM manifest_pages WHERE account_id = @a; DELETE FROM accounts WHERE id = @a", ("a", _h.Account));
            copy.Position = 0;
            await NamespaceExporter.RestoreAsync(_h.Source, after, copy, Ct);
        }

        // What the export holds is as it was when it was made: its two-step secret is still under the old key. With the
        // old provider gone, that user signs in with a backup code (their hashes' key is a server secret, which moved).
        Assert.Equal(1, await SecretRewrapper.LeftAsync(_h.Source, after, Ct));
        await Assert.ThrowsAsync<ServerSecretException>(async () => await after.UnprotectStringAsync(SecretPurposes.TotpSecret(_h.Account), await _h.ScalarAsync<byte[]>("SELECT secret_enc FROM mfa_totp"), Ct));

        // The original export is queued for deletion; the old provider can no longer open anything.
        Assert.Equal(1L, await _h.ScalarAsync<long>("SELECT count(*) FROM object_deletions WHERE object_key = @k AND reason = 4", ("k", originalExport)));
        var pepper = await _h.ScalarAsync<byte[]>("SELECT envelope FROM server_secrets WHERE purpose = 'auth-pepper'");
        await Assert.ThrowsAsync<ServerSecretException>(async () => await old.UnprotectStringAsync("auth-pepper", pepper, Ct));
    }

    [Fact]
    public async Task Rotating_the_local_keyring_rewraps_the_same_way()
    {
        var ring = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonObject>(LocalKeyringProvider.NewKeyringJson("k2"))!;
        var k1 = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonObject>(LocalKeyringProviderJson())!["Keys"]!["k1"]!.GetValue<string>();
        await SeedAsync(_h.Protector);
        ring["Keys"]!["k1"] = k1;
        using var both = LocalKeyringProvider.FromJson(ring.ToJsonString());
        var rotated = new ServerSecretProtector(both);
        Assert.Equal(4, await SecretRewrapper.LeftAsync(_h.Source, rotated, Ct));
        Assert.Equal(4, (await SecretRewrapper.RewrapAsync(_h.Source, rotated, _h, 10, _now, NullLogger.Instance, Ct)).Rewrapped);

        ((System.Text.Json.Nodes.JsonObject)ring["Keys"]!).Remove("k1");
        using var k2Only = LocalKeyringProvider.FromJson(ring.ToJsonString());
        await AssertSecretsOpenAsync(new ServerSecretProtector(k2Only));
    }

    [Fact]
    public async Task A_secret_that_cant_be_opened_is_counted_and_left_and_the_rest_still_move()
    {
        await SeedAsync(_h.Protector);
        using var stranger = LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("unknown"));
        var lost = await new ServerSecretProtector(stranger).ProtectAsync("recovery-decoy-key", "x", Ct);
        await _h.ExecAsync("INSERT INTO server_secrets (purpose, envelope) VALUES ('recovery-decoy-key', @e)", ("e", lost));

        using var kms = new OtherProvider();
        var moving = new ServerSecretProtector(kms, previous: _h.Protector.Provider);
        var r = await SecretRewrapper.RewrapAsync(_h.Source, moving, _h, 10, _now, NullLogger.Instance, Ct);
        Assert.Equal(new RewrapResult(4, 1, 1), r);
        Assert.Equal(lost, await _h.ScalarAsync<byte[]>("SELECT envelope FROM server_secrets WHERE purpose = 'recovery-decoy-key'"));
    }

    // One secret in each envelope column.
    private async Task SeedAsync(ServerSecretProtector p)
    {
        await _h.ExecAsync("INSERT INTO server_secrets (purpose, envelope) VALUES ('auth-pepper', @e)", ("e", await p.ProtectAsync("auth-pepper", "pepper", Ct)));
        await _h.ExecAsync("INSERT INTO mfa_totp (account_id, secret_enc) VALUES (@a, @e)", ("a", _h.Account), ("e", await p.ProtectAsync(SecretPurposes.TotpSecret(_h.Account), "totp", Ct)));
        await _h.ExecAsync("INSERT INTO admins (id, email_normalized, display_name, role, totp_secret_enc) VALUES (@id, 'ops@example.com', 'Ops', 1, @e)", ("id", _admin), ("e", await p.ProtectAsync(SecretPurposes.AdminTotpSecret(_admin), "admin-totp", Ct)));
        await _h.ExecAsync("UPDATE stores SET credentials_enc = @e WHERE id = @s", ("s", MaintenanceHarness.StoreName), ("e", await p.ProtectAsync(SecretPurposes.StoreCredentials(MaintenanceHarness.StoreName), "{\"key\":\"v\"}", Ct)));
    }

    private async Task AssertSecretsOpenAsync(ServerSecretProtector p)
    {
        Assert.Equal("pepper", await p.UnprotectStringAsync("auth-pepper", await _h.ScalarAsync<byte[]>("SELECT envelope FROM server_secrets WHERE purpose = 'auth-pepper'"), Ct));
        Assert.Equal("totp", await p.UnprotectStringAsync(SecretPurposes.TotpSecret(_h.Account), await _h.ScalarAsync<byte[]>("SELECT secret_enc FROM mfa_totp"), Ct));
        Assert.Equal("admin-totp", await p.UnprotectStringAsync(SecretPurposes.AdminTotpSecret(_admin), await _h.ScalarAsync<byte[]>("SELECT totp_secret_enc FROM admins"), Ct));
        Assert.Equal("{\"key\":\"v\"}", await p.UnprotectStringAsync(SecretPurposes.StoreCredentials(MaintenanceHarness.StoreName), await _h.ScalarAsync<byte[]>("SELECT credentials_enc FROM stores WHERE id = @s", ("s", MaintenanceHarness.StoreName)), Ct));
    }

    private string LocalKeyringProviderJson() => _h.KeyringJson;

    /// <summary>A provider under another name (as a KMS adapter is), with its own key.</summary>
    private sealed class OtherProvider : IServerKeyProvider, IDisposable
    {
        private readonly LocalKeyringProvider _inner = LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("kms-key-1"));

        public string Name => "test-kms";

        public string ActiveKeyId => _inner.ActiveKeyId;

        public bool Owns(string keyId) => _inner.Owns(keyId);

        public ValueTask<WrappedDataKey> WrapAsync(SecretBytes dataKey, string context, CancellationToken cancellationToken) => _inner.WrapAsync(dataKey, context, cancellationToken);

        public ValueTask<SecretBytes> UnwrapAsync(WrappedDataKey wrapped, string context, CancellationToken cancellationToken) => _inner.UnwrapAsync(wrapped, context, cancellationToken);

        public void Dispose() => _inner.Dispose();
    }
}

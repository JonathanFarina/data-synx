using DataSynx.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace DataSynx.Data.Tests;

/// <summary>The database itself refuses malformed account and key material (defence in depth behind the API).</summary>
public sealed class SchemaConstraintTests : IAsyncLifetime
{
    private PostgresTestDatabase _db = null!;

    public async ValueTask InitializeAsync()
    {
        _db = await PostgresTestDatabase.CreateAsync();
        await new MigrationRunner(_db.DataSource, NullLogger<MigrationRunner>.Instance).MigrateAsync();
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    private static byte[] B(int n) => new byte[n];

    private async Task<Guid> InsertAccount(Dictionary<string, object?>? overrides = null)
    {
        var id = Guid.CreateVersion7();
        var values = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["email"] = $"User.{id:N}@Example.com",
            ["email_normalized"] = $"user.{id:N}@example.com",
            ["kdf_salt"] = B(16),
            ["kdf_memory_kib"] = 131072,
            ["kdf_iterations"] = 3,
            ["auth_verifier"] = B(32),
            ["auth_pepper_id"] = "p1",
            ["wrapped_amk_password"] = B(61),
            ["wrapped_amk_recovery"] = B(61),
            ["identity_x25519_pub"] = B(32),
            ["identity_ed25519_pub"] = B(32),
            ["wrapped_identity_x25519"] = B(61),
            ["wrapped_identity_ed25519"] = B(61),
            ["root_folder_id"] = Guid.CreateVersion7(),
            ["root_folder_generation"] = (short)0,
            ["wrapped_root_folder_key"] = B(61),
        };
        foreach (var (k, v) in overrides ?? [])
        {
            values[k] = v;
        }

        await using var cmd = _db.DataSource.CreateCommand(
            $"INSERT INTO accounts ({string.Join(", ", values.Keys)}) VALUES ({string.Join(", ", values.Keys.Select(k => "@" + k))})");
        foreach (var (k, v) in values)
        {
            cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        }

        await cmd.ExecuteNonQueryAsync();
        return (Guid)values["id"]!;
    }

    private async Task Exec(string sql, params (string, object)[] p)
    {
        await using var cmd = _db.DataSource.CreateCommand(sql);
        foreach (var (k, v) in p)
        {
            cmd.Parameters.AddWithValue(k, v);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> Count(string table, Guid account)
    {
        await using var cmd = _db.DataSource.CreateCommand($"SELECT count(*) FROM {table} WHERE account_id = @a");
        cmd.Parameters.AddWithValue("a", account);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task A_well_formed_account_is_accepted() => await InsertAccount();

    public static TheoryData<string, object?> Malformed() => new()
    {
        { "email_normalized", "Upper@Example.com" },
        { "kdf_salt", new byte[15] },
        { "kdf_memory_kib", 32768 },          // below the D-34 floor
        { "kdf_memory_kib", 2 * 1048576 },    // above the cap
        { "kdf_iterations", 1 },
        { "auth_verifier", new byte[31] },
        { "identity_x25519_pub", new byte[33] },
        { "identity_ed25519_pub", new byte[31] },
        { "wrapped_amk_password", new byte[8] },
        { "root_folder_generation", (short)256 },
        { "quota_bytes_override", -1L },
        { "kdf_algorithm", (short)2 },
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task Malformed_account_material_is_refused(string column, object? value)
    {
        var e = await Assert.ThrowsAsync<PostgresException>(() => InsertAccount(new() { [column] = value }));
        Assert.Equal(PostgresErrorCodes.CheckViolation, e.SqlState);
    }

    [Fact]
    public async Task Emails_are_unique_after_normalisation()
    {
        var shared = "jon@example.com";
        await InsertAccount(new() { ["email"] = "Jon@Example.com", ["email_normalized"] = shared });
        var e = await Assert.ThrowsAsync<PostgresException>(() => InsertAccount(new() { ["email"] = "JON@EXAMPLE.COM", ["email_normalized"] = shared }));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, e.SqlState);
    }

    [Fact]
    public async Task Deleting_an_account_removes_everything_hanging_off_it()
    {
        var a = await InsertAccount();
        var device = Guid.CreateVersion7();
        await Exec("INSERT INTO devices (id, account_id, enc_name, platform, x25519_pub, ed25519_pub) VALUES (@d, @a, @n, 1, @x, @e)", ("d", device), ("a", a), ("n", B(40)), ("x", B(32)), ("e", B(32)));
        await Exec("INSERT INTO sessions (id, account_id, device_id, family_id, refresh_hash, expires_at) VALUES (@s, @a, @d, @f, @h, now() + interval '30 days')", ("s", Guid.CreateVersion7()), ("a", a), ("d", device), ("f", Guid.CreateVersion7()), ("h", new byte[32].Select((_, i) => (byte)i).ToArray()));
        await Exec("INSERT INTO identity_key_history (account_id, x25519_pub, ed25519_pub) VALUES (@a, @x, @e)", ("a", a), ("x", B(32)), ("e", B(32)));
        await Exec("INSERT INTO mfa_totp (account_id, secret_enc) VALUES (@a, @s)", ("a", a), ("s", B(100)));
        await Exec("INSERT INTO mfa_backup_codes (account_id, code_hash) VALUES (@a, @h)", ("a", a), ("h", B(32)));
        await Exec("INSERT INTO audit_log (account_id, event, ip_prefix) VALUES (@a, 1, '203.0.113.0/24')", ("a", a));

        await Exec("DELETE FROM accounts WHERE id = @a", ("a", a));
        foreach (var table in new[] { "devices", "sessions", "identity_key_history", "mfa_totp", "mfa_backup_codes", "audit_log" })
        {
            Assert.Equal(0, await Count(table, a));
        }
    }

    [Fact]
    public async Task Refresh_token_hashes_are_unique_and_sessions_must_expire_after_creation()
    {
        var a = await InsertAccount();
        var device = Guid.CreateVersion7();
        await Exec("INSERT INTO devices (id, account_id, enc_name, platform, x25519_pub, ed25519_pub) VALUES (@d, @a, @n, 2, @x, @e)", ("d", device), ("a", a), ("n", B(40)), ("x", B(32)), ("e", B(32)));
        var hash = new byte[32];
        hash[0] = 7;
        await Exec("INSERT INTO sessions (id, account_id, device_id, family_id, refresh_hash, expires_at) VALUES (@s, @a, @d, @f, @h, now() + interval '1 day')", ("s", Guid.CreateVersion7()), ("a", a), ("d", device), ("f", Guid.CreateVersion7()), ("h", hash));
        var dup = await Assert.ThrowsAsync<PostgresException>(() => Exec("INSERT INTO sessions (id, account_id, device_id, family_id, refresh_hash, expires_at) VALUES (@s, @a, @d, @f, @h, now() + interval '1 day')", ("s", Guid.CreateVersion7()), ("a", a), ("d", device), ("f", Guid.CreateVersion7()), ("h", hash)));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, dup.SqlState);
        hash[0] = 8;
        var past = await Assert.ThrowsAsync<PostgresException>(() => Exec("INSERT INTO sessions (id, account_id, device_id, family_id, refresh_hash, expires_at) VALUES (@s, @a, @d, @f, @h, now() - interval '1 second')", ("s", Guid.CreateVersion7()), ("a", a), ("d", device), ("f", Guid.CreateVersion7()), ("h", hash)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, past.SqlState);
    }

    [Fact]
    public async Task Devices_need_a_known_platform_and_32_byte_keys()
    {
        var a = await InsertAccount();
        var bad = await Assert.ThrowsAsync<PostgresException>(() => Exec("INSERT INTO devices (id, account_id, enc_name, platform, x25519_pub, ed25519_pub) VALUES (@d, @a, @n, 9, @x, @e)", ("d", Guid.CreateVersion7()), ("a", a), ("n", B(40)), ("x", B(32)), ("e", B(32))));
        Assert.Equal(PostgresErrorCodes.CheckViolation, bad.SqlState);
        var key = await Assert.ThrowsAsync<PostgresException>(() => Exec("INSERT INTO devices (id, account_id, enc_name, platform, x25519_pub, ed25519_pub) VALUES (@d, @a, @n, 1, @x, @e)", ("d", Guid.CreateVersion7()), ("a", a), ("n", B(40)), ("x", B(31)), ("e", B(32))));
        Assert.Equal(PostgresErrorCodes.CheckViolation, key.SqlState);
    }
}

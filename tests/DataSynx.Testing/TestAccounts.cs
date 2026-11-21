using Npgsql;

namespace DataSynx.Testing;

/// <summary>Inserts schema-valid account rows directly (for data-layer tests that don't go through the API).</summary>
public static class TestAccounts
{
    /// <summary>Inserts an account; <paramref name="overrides"/> replace or add columns. Returns its ID.</summary>
    public static async Task<Guid> InsertAsync(NpgsqlDataSource db, Dictionary<string, object?>? overrides = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        var id = Guid.CreateVersion7();
        var values = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["email"] = $"User.{id:N}@Example.com",
            ["email_normalized"] = $"user.{id:N}@example.com",
            ["kdf_salt"] = new byte[16],
            ["kdf_memory_kib"] = 131072,
            ["kdf_iterations"] = 3,
            ["auth_verifier"] = new byte[32],
            ["auth_pepper_id"] = "p1",
            ["wrapped_amk_password"] = new byte[61],
            ["wrapped_amk_recovery"] = new byte[61],
            ["identity_x25519_pub"] = new byte[32],
            ["identity_ed25519_pub"] = new byte[32],
            ["wrapped_identity_x25519"] = new byte[61],
            ["wrapped_identity_ed25519"] = new byte[61],
            ["root_folder_id"] = Guid.CreateVersion7(),
            ["root_folder_generation"] = (short)0,
            ["wrapped_root_folder_key"] = new byte[61],
        };
        foreach (var (k, v) in overrides ?? [])
        {
            values[k] = v;
        }

        await using var cmd = db.CreateCommand($"INSERT INTO accounts ({string.Join(", ", values.Keys)}) VALUES ({string.Join(", ", values.Keys.Select(k => "@" + k))})");
        foreach (var (k, v) in values)
        {
            cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        }

        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        return (Guid)values["id"]!;
    }
}

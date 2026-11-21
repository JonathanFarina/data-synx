using Npgsql;

namespace DataSynx.Api.Admin;

/// <summary>A flag admins can flip, and where its default comes from.</summary>
public sealed record FeatureFlagInfo(string Key, string Description, bool Enabled, bool Overridden, DateTimeOffset? UpdatedAt);

/// <summary>
/// Feature flags (F-3.10): runtime switches stored in <c>feature_flags</c>. A stored value wins; without one, the
/// flag's configured default applies. Only known flags can be set, so a typo can't create a dead switch.
/// </summary>
public sealed class FeatureFlags(NpgsqlDataSource db, Accounts.RegistrationOptions registration)
{
    /// <summary>Open sign-up (D-19). Default: <c>Registration:Open</c>.</summary>
    public const string RegistrationOpen = "registration.open";

    private readonly Dictionary<string, (string Description, Func<bool> Default)> _known = new(StringComparer.Ordinal)
    {
        [RegistrationOpen] = ("Anyone can sign up (otherwise registration is refused).", () => registration.Open),
    };

    private Dictionary<string, (string Description, Func<bool> Default)> Known => _known;

    /// <summary>Whether a known flag is on.</summary>
    public async Task<bool> IsEnabledAsync(string key, CancellationToken cancellationToken)
    {
        var (_, @default) = Known.TryGetValue(key, out var k) ? k : throw new ArgumentException("Unknown feature flag: " + key, nameof(key));
        await using var cmd = db.CreateCommand("SELECT enabled FROM feature_flags WHERE key = @k");
        cmd.Parameters.AddWithValue("k", key);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is bool b ? b : @default();
    }

    /// <summary>Every known flag with its current value.</summary>
    public async Task<IReadOnlyList<FeatureFlagInfo>> ListAsync(CancellationToken cancellationToken)
    {
        var stored = new Dictionary<string, (bool, DateTimeOffset)>(StringComparer.Ordinal);
        await using (var cmd = db.CreateCommand("SELECT key, enabled, updated_at FROM feature_flags"))
        await using (var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                stored[r.GetString(0)] = (r.GetBoolean(1), r.GetFieldValue<DateTimeOffset>(2));
            }
        }

        return [.. Known.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => stored.TryGetValue(k.Key, out var s)
            ? new FeatureFlagInfo(k.Key, k.Value.Description, s.Item1, true, s.Item2)
            : new FeatureFlagInfo(k.Key, k.Value.Description, k.Value.Default(), false, null))];
    }

    /// <summary>Sets a known flag (or, with null, removes the override so the default applies). Returns false for an unknown key.</summary>
    public async Task<bool> SetAsync(string key, bool? enabled, Guid adminId, CancellationToken cancellationToken)
    {
        if (!Known.ContainsKey(key))
        {
            return false;
        }

        await using var cmd = enabled is { } on
            ? db.CreateCommand("INSERT INTO feature_flags (key, enabled, updated_at, updated_by) VALUES (@k, @e, now(), @by) ON CONFLICT (key) DO UPDATE SET enabled = @e, updated_at = now(), updated_by = @by")
            : db.CreateCommand("DELETE FROM feature_flags WHERE key = @k");
        cmd.Parameters.AddWithValue("k", key);
        if (enabled is { } value)
        {
            cmd.Parameters.AddWithValue("e", value);
            cmd.Parameters.AddWithValue("by", adminId);
        }

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}

using System.Text;
using System.Text.Json.Nodes;
using DataSynx.Secrets;
using Npgsql;

namespace DataSynx.Storage.Registry;

/// <summary>Why a registry change was refused. Messages are safe to show admins (no secrets).</summary>
public sealed class StoreAdminException(StoreAdminRefusal reason, string message) : Exception(message)
{
    /// <summary>The reason.</summary>
    public StoreAdminRefusal Reason { get; } = reason;
}

/// <summary>Kinds of refusal.</summary>
public enum StoreAdminRefusal
{
    /// <summary>No such store, profile, tier or account.</summary>
    NotFound,

    /// <summary>It would break something (a duplicate ID, a disabled write store, a profile still in use…).</summary>
    Conflict,
}

/// <summary>
/// A store as admins see it. Credentials are never returned, only which ones are set. <paramref name="LoadError"/> says
/// why the definition can't be read (e.g. credentials that no longer decrypt), so it can be repaired.
/// </summary>
public sealed record StoreRecord(
    string Id, StoreProvider Provider, string DisplayName, JsonObject Settings, IReadOnlyList<string> CredentialKeys, int Version,
    bool Disabled, DateTimeOffset? LastProbeAt, bool? LastProbeOk, DateTimeOffset UpdatedAt, string? LoadError = null);

/// <summary>A storage profile.</summary>
public sealed record ProfileRecord(string Id, string DisplayName, string WriteStoreId, bool IsDefault, long Tiers, long Accounts);

/// <summary>
/// Registry changes for the admin API (F-2.7). Every new or changed definition is probed before it's saved; a failed
/// probe saves nothing and returns the probe's steps. Credentials are encrypted under the master key (F-2.6) and
/// never returned. After each change the local registry reloads at once; other instances follow on the notification.
/// </summary>
public sealed class StoreAdministration(NpgsqlDataSource db, ServerSecretProtector protector, StoreRegistry registry, TimeProvider time)
{
    /// <summary>Adds a store if its probe passes.</summary>
    /// <returns>The probe result, and whether the store was saved.</returns>
    public async Task<(ProbeResult Probe, bool Saved)> AddAsync(StoreSpec spec, string displayName, Guid? adminId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        displayName = CheckName(displayName);
        StoreFactory.Validate(spec);
        await using (var exists = db.CreateCommand("SELECT EXISTS (SELECT 1 FROM stores WHERE id = @id)"))
        {
            exists.Parameters.AddWithValue("id", spec.Id);
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
            {
                throw new StoreAdminException(StoreAdminRefusal.Conflict, $"A store '{spec.Id}' already exists.");
            }
        }

        var (probe, final) = await ProbeWithDiscoveryAsync(spec, cancellationToken).ConfigureAwait(false);
        if (!probe.Ok)
        {
            return (probe, false);
        }

        var envelope = await ProtectAsync(final, cancellationToken).ConfigureAwait(false);
        try
        {
            await using var insert = db.CreateCommand("""
                INSERT INTO stores (id, provider, display_name, settings, credentials_enc, last_probe_at, last_probe_ok, updated_by)
                VALUES (@id, @p, @n, @s::jsonb, @c, @now, true, @by)
                """);
            insert.Parameters.AddWithValue("id", final.Id);
            insert.Parameters.AddWithValue("p", (short)final.Provider);
            insert.Parameters.AddWithValue("n", displayName);
            insert.Parameters.AddWithValue("s", final.Settings.ToJsonString());
            insert.Parameters.Add(new NpgsqlParameter<byte[]?>("c", envelope) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bytea });
            insert.Parameters.AddWithValue("now", time.GetUtcNow());
            insert.Parameters.Add(new NpgsqlParameter<Guid?>("by", adminId) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new StoreAdminException(StoreAdminRefusal.Conflict, $"A store '{spec.Id}' already exists.");
        }

        await registry.ReloadAsync(cancellationToken).ConfigureAwait(false);
        return (probe, true);
    }

    /// <summary>
    /// Changes a store's name, settings or credentials (each optional; null keeps the current value). The provider can't
    /// change. A changed definition is probed first; nothing is saved unless it passes. New credentials replace the old
    /// ones without reading them, so a store whose credentials no longer decrypt can be repaired.
    /// </summary>
    public async Task<(ProbeResult? Probe, bool Saved)> UpdateAsync(string id, string? displayName, JsonObject? settings, JsonObject? credentials, Guid? adminId, CancellationToken cancellationToken)
    {
        var name = displayName is null ? null : CheckName(displayName);
        var definitionChanges = settings is not null || credentials is not null;
        var current = await LoadSpecAsync(id, cancellationToken, decryptCredentials: settings is not null && credentials is null).ConfigureAwait(false);
        ProbeResult? probe = null;
        var final = current;
        if (definitionChanges)
        {
            var proposed = current with { Settings = settings ?? current.Settings, Credentials = credentials ?? current.Credentials };
            StoreFactory.Validate(proposed);
            (probe, final) = await ProbeWithDiscoveryAsync(proposed, cancellationToken).ConfigureAwait(false);
            if (!probe.Ok)
            {
                return (probe, false);
            }
        }

        var envelope = definitionChanges ? await ProtectAsync(final, cancellationToken).ConfigureAwait(false) : null;
        await using var update = db.CreateCommand("""
            UPDATE stores SET display_name = coalesce(@n, display_name), settings = @s::jsonb,
                   credentials_enc = CASE WHEN @changed THEN @c ELSE credentials_enc END, version = version + CASE WHEN @changed THEN 1 ELSE 0 END,
                   last_probe_at = coalesce(@probed, last_probe_at), last_probe_ok = coalesce(@ok, last_probe_ok), updated_at = @now, updated_by = @by
            WHERE id = @id
            """);
        update.Parameters.Add(new NpgsqlParameter<string?>("n", name) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        update.Parameters.AddWithValue("s", final.Settings.ToJsonString());
        update.Parameters.Add(new NpgsqlParameter<byte[]?>("c", envelope) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bytea });
        update.Parameters.AddWithValue("changed", definitionChanges);
        update.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("probed", probe is null ? null : time.GetUtcNow()) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
        update.Parameters.Add(new NpgsqlParameter<bool?>("ok", probe is null ? null : true) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Boolean });
        update.Parameters.AddWithValue("now", time.GetUtcNow());
        update.Parameters.Add(new NpgsqlParameter<Guid?>("by", adminId) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        update.Parameters.AddWithValue("id", id);
        await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await registry.ReloadAsync(cancellationToken).ConfigureAwait(false);
        return (probe, true);
    }

    /// <summary>Probes a saved store as it's configured now, and records the outcome.</summary>
    public async Task<ProbeResult> ProbeAsync(string id, CancellationToken cancellationToken)
    {
        var spec = await LoadSpecAsync(id, cancellationToken).ConfigureAwait(false);
        var probe = await ProbeOnceAsync(spec, cancellationToken).ConfigureAwait(false);

        await using var record = db.CreateCommand("UPDATE stores SET last_probe_at = @now, last_probe_ok = @ok WHERE id = @id");
        record.Parameters.AddWithValue("now", time.GetUtcNow());
        record.Parameters.AddWithValue("ok", probe.Ok);
        record.Parameters.AddWithValue("id", id);
        await record.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return probe;
    }

    /// <summary>
    /// Stops (or resumes) new writes to a store. Existing data stays readable. A store a profile writes to can't be
    /// disabled: point the profile elsewhere first.
    /// </summary>
    public async Task SetDisabledAsync(string id, bool disabled, Guid? adminId, CancellationToken cancellationToken)
    {
        await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (disabled)
        {
            await using var used = new NpgsqlCommand("SELECT string_agg(id, ', ' ORDER BY id) FROM storage_profiles WHERE write_store_id = @id", c, tx);
            used.Parameters.AddWithValue("id", id);
            if (await used.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string profiles)
            {
                throw new StoreAdminException(StoreAdminRefusal.Conflict, $"Profiles still write to this store ({profiles}); point them at another store first.");
            }
        }

        await using var update = new NpgsqlCommand($"UPDATE stores SET disabled_at = {(disabled ? "coalesce(disabled_at, @now)" : "NULL")}, updated_at = @now, updated_by = @by WHERE id = @id", c, tx);
        update.Parameters.AddWithValue("now", time.GetUtcNow());
        update.Parameters.Add(new NpgsqlParameter<Guid?>("by", adminId) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        update.Parameters.AddWithValue("id", id);
        if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new StoreAdminException(StoreAdminRefusal.NotFound, $"No store '{id}'.");
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        await registry.ReloadAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>All stores (credentials never included).</summary>
    public async Task<IReadOnlyList<StoreRecord>> ListAsync(CancellationToken cancellationToken)
    {
        var rows = new List<(string, StoreProvider, string, string, byte[]?, int, bool, DateTimeOffset?, bool?, DateTimeOffset)>();
        await using (var cmd = db.CreateCommand("SELECT id, provider, display_name, settings::text, credentials_enc, version, disabled_at IS NOT NULL, last_probe_at, last_probe_ok, updated_at FROM stores ORDER BY id"))
        await using (var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((r.GetString(0), (StoreProvider)r.GetInt16(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : (byte[])r[4], r.GetInt32(5), r.GetBoolean(6),
                    r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7), r.IsDBNull(8) ? null : r.GetBoolean(8), r.GetFieldValue<DateTimeOffset>(9)));
            }
        }

        var list = new List<StoreRecord>(rows.Count);
        foreach (var (id, provider, name, settings, creds, version, disabled, probedAt, probeOk, updated) in rows)
        {
            StoreSpec spec;
            string? error = null;
            try
            {
                spec = await StoreRegistry.SpecAsync(protector, id, provider, settings, creds, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (StoreRegistry.IsLoadFailure(e))
            {
                // Still list it (settings only), so an admin can see what's wrong and set new credentials.
                spec = new StoreSpec(id, provider, JsonNode.Parse(settings) as JsonObject ?? [], null);
                error = StoreRegistry.LoadFailureMessage(e);
            }

            list.Add(new StoreRecord(id, provider, name, spec.Settings, [.. (spec.Credentials ?? []).Select(p => p.Key).Order(StringComparer.Ordinal)], version, disabled, probedAt, probeOk, updated, error));
        }

        return list;
    }

    // ---- Profiles ----

    /// <summary>All profiles, with how many tiers and accounts use each.</summary>
    public async Task<IReadOnlyList<ProfileRecord>> ListProfilesAsync(CancellationToken cancellationToken)
    {
        await using var cmd = db.CreateCommand("""
            SELECT p.id, p.display_name, p.write_store_id, p.is_default,
                   (SELECT count(*) FROM tiers t WHERE t.storage_profile_id = p.id), (SELECT count(*) FROM accounts a WHERE a.storage_profile_id = p.id)
            FROM storage_profiles p ORDER BY p.id
            """);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<ProfileRecord>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new ProfileRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetInt64(4), r.GetInt64(5)));
        }

        return list;
    }

    /// <summary>
    /// Creates or changes a profile. Its write store must exist and be enabled. Making it the default un-defaults the
    /// previous one (there's always at most one); the current default can't be un-defaulted directly, only replaced.
    /// </summary>
    public async Task UpsertProfileAsync(string id, string displayName, string writeStoreId, bool isDefault, CancellationToken cancellationToken)
    {
        try
        {
            _ = new StoreId(id);
        }
        catch (ArgumentException)
        {
            throw new StoreConfigurationException("Profile IDs are 1–63 characters: a–z, 0–9 and '-', starting with a letter.");
        }

        displayName = CheckName(displayName);
        await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var store = new NpgsqlCommand("SELECT disabled_at IS NULL FROM stores WHERE id = @s", c, tx))
        {
            store.Parameters.AddWithValue("s", writeStoreId);
            switch (await store.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))
            {
                case null:
                    throw new StoreAdminException(StoreAdminRefusal.NotFound, $"No store '{writeStoreId}'.");
                case false:
                    throw new StoreAdminException(StoreAdminRefusal.Conflict, $"Store '{writeStoreId}' is disabled.");
            }
        }

        await using (var wasDefault = new NpgsqlCommand("SELECT is_default FROM storage_profiles WHERE id = @id FOR UPDATE", c, tx))
        {
            wasDefault.Parameters.AddWithValue("id", id);
            if (await wasDefault.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true && !isDefault)
            {
                throw new StoreAdminException(StoreAdminRefusal.Conflict, "This is the default profile; make another profile the default instead.");
            }
        }

        if (isDefault)
        {
            await using var clear = new NpgsqlCommand("UPDATE storage_profiles SET is_default = false, updated_at = now() WHERE is_default AND id <> @id", c, tx);
            clear.Parameters.AddWithValue("id", id);
            await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var upsert = new NpgsqlCommand("""
            INSERT INTO storage_profiles (id, display_name, write_store_id, is_default) VALUES (@id, @n, @s, @d)
            ON CONFLICT (id) DO UPDATE SET display_name = @n, write_store_id = @s, is_default = @d, updated_at = now()
            """, c, tx))
        {
            upsert.Parameters.AddWithValue("id", id);
            upsert.Parameters.AddWithValue("n", displayName);
            upsert.Parameters.AddWithValue("s", writeStoreId);
            upsert.Parameters.AddWithValue("d", isDefault);
            await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a profile nobody uses (not the default, no tier, no account).</summary>
    public async Task DeleteProfileAsync(string id, CancellationToken cancellationToken)
    {
        await using var cmd = db.CreateCommand("""
            DELETE FROM storage_profiles p WHERE p.id = @id AND NOT p.is_default
              AND NOT EXISTS (SELECT 1 FROM tiers t WHERE t.storage_profile_id = p.id) AND NOT EXISTS (SELECT 1 FROM accounts a WHERE a.storage_profile_id = p.id)
            """);
        cmd.Parameters.AddWithValue("id", id);
        if (await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new StoreAdminException(StoreAdminRefusal.Conflict, "Only a profile that isn't the default and that no tier or account uses can be deleted.");
        }
    }

    /// <summary>Sets (or with null, clears) the profile a tier's accounts use.</summary>
    public Task SetTierProfileAsync(string tierId, string? profileId, CancellationToken cancellationToken) =>
        AssignAsync("UPDATE tiers SET storage_profile_id = @p, updated_at = now() WHERE id = @k", tierId, profileId, "tier", cancellationToken);

    /// <summary>Sets (or with null, clears) an account's own profile (e.g. data residency).</summary>
    public Task SetAccountProfileAsync(Guid accountId, string? profileId, CancellationToken cancellationToken) =>
        AssignAsync("UPDATE accounts SET storage_profile_id = @p WHERE id = @k", accountId, profileId, "account", cancellationToken);

    private async Task AssignAsync(string sql, object key, string? profileId, string what, CancellationToken ct)
    {
        try
        {
            await using var cmd = db.CreateCommand(sql);
            cmd.Parameters.Add(new NpgsqlParameter<string?>("p", profileId) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
            cmd.Parameters.AddWithValue("k", key);
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            {
                throw new StoreAdminException(StoreAdminRefusal.NotFound, $"No such {what}.");
            }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw new StoreAdminException(StoreAdminRefusal.NotFound, $"No profile '{profileId}'.");
        }
    }

    private static string CheckName(string? name)
    {
        var n = (name ?? string.Empty).Trim();
        return n.Length is >= 1 and <= 100 ? n : throw new StoreConfigurationException("The display name must be 1–100 characters.");
    }

    private async Task<StoreSpec> LoadSpecAsync(string id, CancellationToken ct, bool decryptCredentials = true)
    {
        await using var cmd = db.CreateCommand("SELECT provider, settings::text, credentials_enc FROM stores WHERE id = @id");
        cmd.Parameters.AddWithValue("id", id);
        StoreProvider provider;
        string settings;
        byte[]? creds;

        // Disposed once, here: a second dispose of a data-source command's reader acts on a pooled connection that may
        // already belong to another call.
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await r.ReadAsync(ct).ConfigureAwait(false))
            {
                throw new StoreAdminException(StoreAdminRefusal.NotFound, $"No store '{id}'.");
            }

            (provider, settings, creds) = ((StoreProvider)r.GetInt16(0), r.GetString(1), r.IsDBNull(2) ? null : (byte[])r[2]);
        }

        try
        {
            return await StoreRegistry.SpecAsync(protector, id, provider, settings, decryptCredentials ? creds : null, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (StoreRegistry.IsLoadFailure(e))
        {
            throw new StoreAdminException(StoreAdminRefusal.Conflict, $"Store '{id}' can't be read ({StoreRegistry.LoadFailureMessage(e)}); set new credentials to repair it.");
        }
    }

    private async Task<byte[]?> ProtectAsync(StoreSpec spec, CancellationToken ct) =>
        spec.Credentials is { Count: > 0 } c
            ? await protector.ProtectAsync(SecretPurposes.StoreCredentials(spec.Id), Encoding.UTF8.GetBytes(c.ToJsonString()), ct).ConfigureAwait(false)
            : null;

    /// <summary>
    /// Probes a definition. For an S3-compatible store that doesn't say whether it supports SHA-256 upload checksums,
    /// first tries with them on and records whichever setting worked (AWS always supports them).
    /// </summary>
    private async Task<(ProbeResult Probe, StoreSpec Final)> ProbeWithDiscoveryAsync(StoreSpec spec, CancellationToken ct)
    {
        if (spec.Provider == StoreProvider.S3 && spec.Settings["service_url"] is not null && spec.Settings["use_sha256_checksum"] is null)
        {
            var withSha = spec with { Settings = Clone(spec.Settings, s => s["use_sha256_checksum"] = true) };
            var first = await ProbeOnceAsync(withSha, ct).ConfigureAwait(false);
            if (first.Ok)
            {
                return (first, withSha);
            }

            var withoutSha = spec with { Settings = Clone(spec.Settings, s => s["use_sha256_checksum"] = false) };
            return (await ProbeOnceAsync(withoutSha, ct).ConfigureAwait(false), withoutSha);
        }

        return (await ProbeOnceAsync(spec, ct).ConfigureAwait(false), spec);
    }

    private async Task<ProbeResult> ProbeOnceAsync(StoreSpec spec, CancellationToken ct)
    {
        var store = TryBuild(spec, out var failed);
        if (store is null)
        {
            return failed!;
        }

        try
        {
            return await StoreProbe.RunAsync(store, ct).ConfigureAwait(false);
        }
        finally
        {
            (store as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Builds a store to probe. A definition the provider rejects is a configuration error (thrown); a store that
    /// can't be opened (e.g. an unusable directory) is a failed "open" step, like any other probe failure.
    /// </summary>
    private IBlobStore? TryBuild(StoreSpec spec, out ProbeResult? failed)
    {
        failed = null;
        try
        {
            return StoreFactory.Build(spec, time);
        }
        catch (Exception e) when (e is not StoreConfigurationException && StoreRegistry.IsLoadFailure(e))
        {
            failed = new ProbeResult([new ProbeStep("open", false, 0, StoreRegistry.LoadFailureMessage(e))]);
            return null;
        }
    }

    private static JsonObject Clone(JsonObject o, Action<JsonObject> change)
    {
        var copy = (JsonObject)o.DeepClone();
        change(copy);
        return copy;
    }
}

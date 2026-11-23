using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

namespace DataSynx.Storage.Registry;

/// <summary>
/// The server-side store commands (<c>DataSynx.Workers add-store | set-default-profile</c>), for setting up a deployment
/// before the admin console exists (runbook: stores-and-profiles.md). They do what the admin API's <c>AddStore</c> and
/// <c>UpsertStorageProfile</c> do (probe first, credentials encrypted under the server master key) and record each change
/// in the admin audit trail. Settings and credentials are read from JSON files, never from the command line, so secrets
/// don't end up in shell history or process listings.
/// </summary>
public static class StoreCommandLine
{
    /// <summary>The commands' usage.</summary>
    public const string Usage = """
        add-store --id <id> --provider s3|azure|gcs|filesystem --name "<display name>" --settings <file.json> [--credentials <file.json>]
        set-default-profile --id <profile id> --store <store id> [--name "<display name>"]
        """;

    /// <summary>Runs <paramref name="args"/> (the command name first). Returns the process exit code.</summary>
    public static async Task<int> RunAsync(string[] args, StoreAdministration admin, NpgsqlDataSource db, TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(admin);
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        string? Opt(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        try
        {
            switch (args.FirstOrDefault())
            {
                case "add-store":
                {
                    var provider = Opt("--provider") switch
                    {
                        "s3" => StoreProvider.S3,
                        "azure" => StoreProvider.AzureBlob,
                        "gcs" => StoreProvider.Gcs,
                        "filesystem" => StoreProvider.FileSystem,
                        _ => (StoreProvider?)null,
                    };
                    if (Opt("--id") is not { } id || provider is null || Opt("--name") is not { } name || Opt("--settings") is not { } settingsFile)
                    {
                        await error.WriteLineAsync(Usage).ConfigureAwait(false);
                        return 2;
                    }

                    var settings = await ReadObjectAsync(settingsFile, cancellationToken).ConfigureAwait(false);
                    var credentials = Opt("--credentials") is { } credentialsFile ? await ReadObjectAsync(credentialsFile, cancellationToken).ConfigureAwait(false) : null;
                    var (probe, saved) = await admin.AddAsync(new StoreSpec(id, provider.Value, settings, credentials), name, null, cancellationToken).ConfigureAwait(false);
                    foreach (var step in probe.Steps)
                    {
                        await output.WriteLineAsync($"  {(step.Ok ? "ok  " : "FAIL")} {step.Name} ({step.Milliseconds} ms){(step.Error is null ? string.Empty : ": " + step.Error)}").ConfigureAwait(false);
                    }

                    await AuditAsync(db, "stores.add", "store:" + id, saved, new { provider = provider.Value.ToString(), credential_keys = credentials?.Select(k => k.Key).ToArray(), probe = probe.FirstError },
                        cancellationToken).ConfigureAwait(false);
                    if (!saved)
                    {
                        await error.WriteLineAsync($"Not saved: {probe.FirstError}").ConfigureAwait(false);
                        return 1;
                    }

                    await output.WriteLineAsync($"Store {id} saved.").ConfigureAwait(false);
                    return 0;
                }

                case "set-default-profile":
                {
                    if (Opt("--id") is not { } id || Opt("--store") is not { } store)
                    {
                        await error.WriteLineAsync(Usage).ConfigureAwait(false);
                        return 2;
                    }

                    await admin.UpsertProfileAsync(id, Opt("--name") ?? id, store, isDefault: true, cancellationToken).ConfigureAwait(false);
                    await AuditAsync(db, "profiles.upsert", "profile:" + id, true, new { write_store = store, is_default = true }, cancellationToken).ConfigureAwait(false);
                    await output.WriteLineAsync($"Profile {id} writes to {store} and is the default.").ConfigureAwait(false);
                    return 0;
                }

                default:
                    await error.WriteLineAsync(Usage).ConfigureAwait(false);
                    return 2;
            }
        }
        catch (Exception e) when (e is StoreAdminException or InvalidDataException or IOException or ArgumentException)
        {
            await error.WriteLineAsync(e.Message).ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task<JsonObject> ReadObjectAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return JsonNode.Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)) as JsonObject
                ?? throw new InvalidDataException($"{path} must hold a JSON object.");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{path} isn't valid JSON: {e.Message}", e);
        }
    }

    /// <summary>Records the change in the admin audit trail (no admin: done on the server). Never with secret values.</summary>
    private static async Task AuditAsync(NpgsqlDataSource db, string action, string target, bool ok, object details, CancellationToken cancellationToken)
    {
        await using var audit = db.CreateCommand("INSERT INTO admin_audit (admin_id, action, target, outcome, details) VALUES (NULL, @a, @t, @o, @d::jsonb)");
        audit.Parameters.AddWithValue("a", action);
        audit.Parameters.AddWithValue("t", target);
        audit.Parameters.AddWithValue("o", (short)(ok ? 1 : 3)); // ok or failed
        audit.Parameters.AddWithValue("d", JsonSerializer.Serialize(new { via = "command line", details }));
        await audit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

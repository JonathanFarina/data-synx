using DataSynx.Data;
using DataSynx.Data.Nodes;
using DataSynx.Data.Usage;
using DataSynx.Hosting;
using DataSynx.Mail;
using DataSynx.Maintenance;
using DataSynx.Secrets;
using DataSynx.Secrets.Adapters.Aws;
using DataSynx.Secrets.Adapters.Azure;
using DataSynx.Secrets.Adapters.Gcp;
using DataSynx.Storage.Registry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

// `DataSynx.Workers export-usage --from 2026-11-01 --to 2026-11-30 [--format csv|json] [--account <id>] [--out <file>]`
// writes the daily usage records (D-31) and exits, using the same configuration as the service.
if (args.Length > 0 && args[0] == "export-usage")
{
    return await UsageExportCommand.RunAsync(args[1..]).ConfigureAwait(false);
}

// `DataSynx.Workers create-admin --email <address> --name "<display name>" [--role owner|operator|support]` creates an
// admin and prints a one-time setup token (24 h). This is how the first owner is created; later admins can be created
// by an owner through the admin API.
if (args.Length > 0 && args[0] == "create-admin")
{
    return await CreateAdminCommand.RunAsync(args[1..]).ConfigureAwait(false);
}

// `DataSynx.Workers restore-namespace (--file <path> | --store <id> (--key <key> | --all))` restores an account (with --all,
// every account's newest export in a store) from an encrypted
// disaster-recovery export (F-4.10) into this database, which must not have the account and must be at the export's
// schema version. Uses the same configuration (database, keyring, stores) as the service.
if (args.Length > 0 && args[0] == "restore-namespace")
{
    return await RestoreNamespaceCommand.RunAsync(args[1..]).ConfigureAwait(false);
}

// `DataSynx.Workers add-store ...` and `set-default-profile ...` set up stores and the default storage profile on the
// server, as the admin API's AddStore and UpsertStorageProfile do (probe first; recorded in the admin audit trail).
if (args.Length > 0 && args[0] is "add-store" or "set-default-profile")
{
    var storeBuilder = Host.CreateApplicationBuilder([]);
    storeBuilder.Services.AddDataSynxDatabase(storeBuilder.Configuration.GetSection("Database"));
    storeBuilder.Services.AddServerSecrets(storeBuilder.Configuration.GetSection("ServerKeys"))
        .AddAwsKmsKeyProvider().AddAzureKeyVaultKeyProvider().AddGcpKmsKeyProvider(); // the optional cloud KMS adapters (F-2.10)
    storeBuilder.Services.AddStoreRegistry();
    using var storeHost = storeBuilder.Build();
    return await StoreCommandLine.RunAsync(args, storeHost.Services.GetRequiredService<StoreAdministration>(), storeHost.Services.GetRequiredService<Npgsql.NpgsqlDataSource>(),
        Console.Out, Console.Error).ConfigureAwait(false);
}

var builder = Host.CreateApplicationBuilder(args);
builder.AddDataSynxDefaults("datasynx-workers");

// Background work: sending queued email (F-3.2), usage metering (F-3.8), the retention sweep (F-4.6) and storage
// maintenance (F-4.7: garbage collection, compaction, the upload janitor). Scrub joins later.
builder.Services.AddDataSynxDatabase(builder.Configuration.GetSection("Database"));
builder.Services.AddDataSynxMail(builder.Configuration.GetSection("Email"), runDispatcher: true);
builder.Services.AddDataSynxUsageMetering(builder.Configuration.GetSection("Usage"), runSnapshots: true);
builder.Services.AddDataSynxRetention(builder.Configuration.GetSection("Retention"));
builder.Services.AddServerSecrets(builder.Configuration.GetSection("ServerKeys"))
    .AddAwsKmsKeyProvider().AddAzureKeyVaultKeyProvider().AddGcpKmsKeyProvider(); // the optional cloud KMS adapters (F-2.10)
builder.Services.AddStoreRegistry(); // the same stores as the API, hot-reloaded (F-2.7)
builder.Services.AddDataSynxMaintenance(builder.Configuration.GetSection("Maintenance"));

using var host = builder.Build();
await host.RunAsync().ConfigureAwait(false);
return 0;

/// <summary>The <c>export-usage</c> command.</summary>
internal static class UsageExportCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? Opt(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        if (!DateOnly.TryParseExact(Opt("--from"), "yyyy-MM-dd", out var from) || !DateOnly.TryParseExact(Opt("--to"), "yyyy-MM-dd", out var to))
        {
            await Console.Error.WriteLineAsync("Usage: export-usage --from YYYY-MM-DD --to YYYY-MM-DD [--format csv|json] [--account <uuid>] [--out <file>]").ConfigureAwait(false);
            return 2;
        }

        var format = (Opt("--format") ?? "csv") switch
        {
            "csv" => UsageExportFormat.Csv,
            "json" => UsageExportFormat.Json,
            _ => (UsageExportFormat?)null,
        };
        Guid? account = Opt("--account") is { } a ? (Guid.TryParse(a, out var g) ? g : Guid.Empty) : null;
        if (format is null || account == Guid.Empty)
        {
            await Console.Error.WriteLineAsync("--format must be csv or json, and --account a UUID.").ConfigureAwait(false);
            return 2;
        }

        var builder = Host.CreateApplicationBuilder([]);
        builder.Services.AddDataSynxDatabase(builder.Configuration.GetSection("Database"));
        builder.Services.AddDataSynxUsageMetering(builder.Configuration.GetSection("Usage"), runSnapshots: false);
        using var host = builder.Build();
        var meter = host.Services.GetRequiredService<UsageMeter>();
        var outPath = Opt("--out");
        await using var output = outPath is null ? Console.OpenStandardOutput() : File.Create(outPath);
        await meter.ExportAsync(from, to, account, format.Value, output, CancellationToken.None).ConfigureAwait(false);
        return 0;
    }
}

/// <summary>The <c>create-admin</c> command.</summary>
internal static class CreateAdminCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? Opt(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        var role = (Opt("--role") ?? "owner") switch
        {
            "owner" => DataSynx.Data.Admin.AdminRole.Owner,
            "operator" => DataSynx.Data.Admin.AdminRole.Operator,
            "support" => DataSynx.Data.Admin.AdminRole.Support,
            _ => (DataSynx.Data.Admin.AdminRole?)null,
        };
        if (Opt("--email") is not { } email || Opt("--name") is not { } name || role is null)
        {
            await Console.Error.WriteLineAsync("Usage: create-admin --email <address> --name \"<display name>\" [--role owner|operator|support]").ConfigureAwait(false);
            return 2;
        }

        var builder = Host.CreateApplicationBuilder([]);
        builder.Services.AddDataSynxDatabase(builder.Configuration.GetSection("Database"));
        using var host = builder.Build();
        var db = host.Services.GetRequiredService<Npgsql.NpgsqlDataSource>();
        try
        {
            var created = await DataSynx.Data.Admin.AdminProvisioning.CreateAsync(db, email, name, role.Value, null, TimeProvider.System, CancellationToken.None).ConfigureAwait(false);
            await using (var audit = db.CreateCommand("INSERT INTO admin_audit (admin_id, action, target, outcome, details) VALUES (NULL, 'admins.create', @t, 1, @d::jsonb)"))
            {
                audit.Parameters.AddWithValue("t", "admin:" + created.AdminId.ToString("D"));
                audit.Parameters.AddWithValue("d", "{\"via\":\"create-admin command\",\"role\":\"" + role.Value.ToString().ToLowerInvariant() + "\"}");
                await audit.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            // The token goes to stdout only (never to logs): pass it to the new admin through a trusted channel.
            Console.WriteLine($"Admin {created.AdminId} created ({role.Value.ToString().ToLowerInvariant()}).");
            Console.WriteLine($"Setup token (valid until {created.ExpiresAt:u}, shown once):");
            Console.WriteLine(created.Token);
            return 0;
        }
        catch (DataSynx.Data.Admin.AdminProvisioningException e)
        {
            await Console.Error.WriteLineAsync(e.Message).ConfigureAwait(false);
            return 1;
        }
    }
}

/// <summary>The <c>restore-namespace</c> command.</summary>
internal static class RestoreNamespaceCommand
{
    /// <summary>
    /// Every account's newest export in the store (F-9.6: after losing the database, nobody knows the account IDs). An
    /// account that's already here is skipped, so it can run again after a partial failure. Exit code 1 if any failed.
    /// </summary>
    private static async Task<int> RestoreAllAsync(IHost host, Npgsql.NpgsqlDataSource db, ServerSecretProtector protector, string storeId)
    {
        var store = await host.Services.GetRequiredService<StoreRegistry>().GetAsync(storeId, CancellationToken.None).ConfigureAwait(false);
        var keys = new List<string>();
        await foreach (var blob in store.ListAsync(DataSynx.Maintenance.ExportCatalog.Prefix, CancellationToken.None).ConfigureAwait(false))
        {
            keys.Add(blob.Key.Value);
        }

        var newest = DataSynx.Maintenance.ExportCatalog.NewestPerAccount(keys);
        var (restored, skipped, failed) = (0, 0, 0);
        foreach (var (account, exportKey) in newest.OrderBy(e => e.Value, StringComparer.Ordinal))
        {
            try
            {
                await using var input = await store.OpenReadAsync(new DataSynx.Storage.BlobKey(exportKey), null, CancellationToken.None).ConfigureAwait(false);
                var summary = await NamespaceExporter.RestoreAsync(db, protector, input, CancellationToken.None).ConfigureAwait(false);
                Console.WriteLine($"Restored account {summary.AccountId} at journal position {summary.Seq} ({summary.Rows} rows) from {exportKey}.");
                restored++;
            }
            catch (InvalidOperationException)
            {
                Console.WriteLine($"Skipped account {account}: it's already here.");
                skipped++;
            }
            catch (Exception e) when (e is InvalidDataException or ServerSecretException or DataSynx.Storage.BlobStoreException or IOException)
            {
                await Console.Error.WriteLineAsync($"Account {account} ({exportKey}): {e.Message}").ConfigureAwait(false);
                failed++;
            }
        }

        Console.WriteLine($"{newest.Count} account(s) found: {restored} restored, {skipped} already here, {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    public static async Task<int> RunAsync(string[] args)
    {
        string? Opt(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        var path = Opt("--file");
        var (storeId, key) = (Opt("--store"), Opt("--key"));
        var all = args.Contains("--all");
        if (path is not null ? storeId is not null || all : storeId is null || (key is null) == !all)
        {
            await Console.Error.WriteLineAsync("Usage: restore-namespace (--file <path> | --store <store id> (--key <object key> | --all))").ConfigureAwait(false);
            return 2;
        }

        var builder = Host.CreateApplicationBuilder([]);
        builder.Services.AddDataSynxDatabase(builder.Configuration.GetSection("Database"));
        builder.Services.AddServerSecrets(builder.Configuration.GetSection("ServerKeys"))
            .AddAwsKmsKeyProvider().AddAzureKeyVaultKeyProvider().AddGcpKmsKeyProvider(); // the optional cloud KMS adapters (F-2.10)
        builder.Services.AddStoreRegistry();
        using var host = builder.Build();
        var db = host.Services.GetRequiredService<Npgsql.NpgsqlDataSource>();
        var protector = host.Services.GetRequiredService<ServerSecretProtector>();
        if (all)
        {
            return await RestoreAllAsync(host, db, protector, storeId!).ConfigureAwait(false);
        }

        try
        {
            await using var input = path is not null
                ? File.OpenRead(path)
                : await (await host.Services.GetRequiredService<StoreRegistry>().GetAsync(storeId!, CancellationToken.None).ConfigureAwait(false))
                    .OpenReadAsync(new DataSynx.Storage.BlobKey(key!), null, CancellationToken.None).ConfigureAwait(false);
            var restored = await NamespaceExporter.RestoreAsync(db, protector, input, CancellationToken.None).ConfigureAwait(false);
            Console.WriteLine($"Restored account {restored.AccountId} at journal position {restored.Seq} ({restored.Rows} rows).");
            return 0;
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or ServerSecretException or StoreUnavailableException or DataSynx.Storage.BlobStoreException or IOException)
        {
            await Console.Error.WriteLineAsync(e.Message).ConfigureAwait(false);
            return 1;
        }
    }
}

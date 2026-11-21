using DataSynx.Data;
using DataSynx.Data.Usage;
using DataSynx.Hosting;
using DataSynx.Mail;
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

var builder = Host.CreateApplicationBuilder(args);
builder.AddDataSynxDefaults("datasynx-workers");

// Background work: sending queued email (F-3.2) and usage metering (F-3.8). GC, compaction and scrub join later.
builder.Services.AddDataSynxDatabase(builder.Configuration.GetSection("Database"));
builder.Services.AddDataSynxMail(builder.Configuration.GetSection("Email"), runDispatcher: true);
builder.Services.AddDataSynxUsageMetering(builder.Configuration.GetSection("Usage"), runSnapshots: true);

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

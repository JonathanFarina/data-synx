using DataSynx.Data;
using DataSynx.Secrets;
using DataSynx.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DataSynx.Api.Tests;

/// <summary>
/// The configuration every API test host needs (a throwaway master keyring, public URL, SMTP relay and database).
/// Without a database, the start-up schema check is removed, so tests that don't touch the database run everywhere
/// (including macOS and Windows CI, which have no PostgreSQL).
/// </summary>
internal static class ApiTestHost
{
    public static void Configure(IWebHostBuilder web, PostgresTestDatabase? db = null, int smtpPort = 2525, string? keyringJson = null)
    {
        web.UseEnvironment("Test");
        web.ConfigureAppConfiguration((_, config) =>
        {
            // Added first, so a test's own settings override these.
            var sources = config.Sources.ToList();
            config.Sources.Clear();
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServerKeys:KeyringJson"] = keyringJson ?? LocalKeyringProvider.NewKeyringJson("test"), // instances sharing a database must share this, as in production
                ["App:PublicBaseUrl"] = "https://datasynx.test",
                ["Email:Smtp:Host"] = "127.0.0.1",
                ["Email:Smtp:Port"] = smtpPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Email:Smtp:Security"] = "None",
                ["Email:Smtp:From"] = "DataSynx <no-reply@datasynx.test>",
                ["Database:ConnectionString"] = db?.ConnectionString ?? "Host=127.0.0.1;Port=1;Database=unused;Timeout=1",
                ["Database:MigrateOnStartup"] = db is null ? "false" : "true",
                ["Registration:Open"] = "true",

                // Most tests make many calls from one (unknown) address: abuse controls are off unless a test turns them on.
                ["Abuse:RateLimitsEnabled"] = "false",
                ["Abuse:LockoutEnabled"] = "false",

                // The lowest admin password KDF the server accepts, to keep tests quick.
                ["Admin:PasswordKdfMemoryKiB"] = "65536",
                ["Admin:PasswordKdfIterations"] = "2",
            });
            foreach (var s in sources)
            {
                config.Sources.Add(s);
            }
        });
        if (db is null)
        {
            web.ConfigureTestServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IHostedService) && (d.ImplementationType == typeof(DatabaseStartupCheck) || d.ImplementationType == typeof(DataSynx.Storage.Registry.StoreRegistryListener) || d.ImplementationType == typeof(DataSynx.Api.Nodes.ChangeListener))).ToList())
                {
                    services.Remove(d);
                }
            });
        }
    }
}

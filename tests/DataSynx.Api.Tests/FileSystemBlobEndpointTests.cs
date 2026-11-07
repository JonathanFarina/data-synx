using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;
using DataSynx.Storage;
using DataSynx.Storage.FileSystem;
using DataSynx.Testing;
using DataSynx.Transfer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace DataSynx.Api.Tests;

/// <summary>The API serves file-system tickets configured under Storage:FileSystem.</summary>
public sealed class FileSystemBlobEndpointTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dsx-api-fs-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private WebApplicationFactory<Program> Factory(string signingKey) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            ApiTestHost.Configure(web);
            web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:FileSystem:0:Id"] = "local-dev",
                ["Storage:FileSystem:0:Root"] = _root,
                ["Storage:FileSystem:0:PublicBaseUrl"] = "http://localhost",
                ["Storage:FileSystem:0:SigningKey"] = signingKey,

                // Worst case: an operator turns framework logging all the way up (appsettings.json says Warning).
                ["Logging:LogLevel:Default"] = "Trace",
                ["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace",
            }));
            web.ConfigureLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Trace); // worst case: every framework log, including request URLs
                logging.AddFilter(_ => true);
                logging.AddFakeLogging();
            });
        });

    [Fact]
    public async Task Upload_and_download_through_the_api_without_leaking_tokens_or_keys()
    {
        var signingKey = Convert.ToBase64String(SecureRandom.GetBytes(32));
        await using var factory = Factory(signingKey);
        using var http = factory.CreateClient();
        var store = factory.Services.GetRequiredService<FileSystemStoreCatalog>().Find("local-dev")!;
        var executor = new TicketExecutor(http);

        var data = new byte[700_000];
        new Random(1).NextBytes(data);
        var key = new BlobKey("p/api-test");
        var up = await store.CreateUploadTicketAsync(key, data.Length, BlobChecksum.Compute(data), TimeSpan.FromMinutes(5), Ct);
        await executor.UploadAsync(up, new MemoryStream(data), data.Length, Ct);
        var down = await store.CreateDownloadTicketAsync(key, new ByteRange(100, 50), TimeSpan.FromMinutes(5), Ct);
        using var ms = new MemoryStream();
        await executor.DownloadToAsync(down, ms, Ct);
        Assert.Equal(data.AsSpan(100, 50).ToArray(), ms.ToArray());

        var records = factory.Services.GetFakeLogCollector().GetSnapshot();
        // Request URLs were logged (so a token in the URL would have leaked), yet no token or key appears.
        Assert.Contains(records, r => r.Category == "Microsoft.AspNetCore.Hosting.Diagnostics" && r.Message.Contains("/blob/fs/local-dev", StringComparison.Ordinal));
        var tokens = new[] { up, down }.Select(t => t.Headers["Authorization"]["DataSynx-Ticket ".Length..]);
        LogLeakDetector.AssertNoLeaks(records, [.. tokens, signingKey]);
    }

    [Fact]
    public async Task Requests_without_a_valid_ticket_are_refused()
    {
        await using var factory = Factory(Convert.ToBase64String(SecureRandom.GetBytes(32)));
        using var http = factory.CreateClient();
        using var response = await http.GetAsync(new Uri("/blob/fs/local-dev", UriKind.Relative), Ct);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Invalid_store_settings_stop_the_api_starting()
    {
        await using var factory = Factory(Convert.ToBase64String(new byte[8])); // key too short
        var e = Record.Exception(() => factory.Services); // starts the host
        Assert.NotNull(e);
    }
}

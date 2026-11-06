using DataSynx.Hosting;
using DataSynx.Storage.FileSystem;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.AddDataSynxDefaults("datasynx-api", tracing => tracing.AddAspNetCoreInstrumentation());

// File-system stores (development and self-hosting) from configuration. The admin-managed store
// registry (F-2.7) replaces this for production stores.
builder.Services.AddFileSystemBlobStores(builder.Configuration.GetSection("Storage:FileSystem"));

var app = builder.Build();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapFileSystemBlobEndpoints();

await app.RunAsync().ConfigureAwait(false);

/// <summary>Entry point type, exposed for integration tests (WebApplicationFactory).</summary>
public partial class Program;

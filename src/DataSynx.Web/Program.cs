using DataSynx.Hosting;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.AddDataSynxDefaults("datasynx-web", tracing => tracing.AddAspNetCoreInstrumentation());

var app = builder.Build();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

await app.RunAsync().ConfigureAwait(false);

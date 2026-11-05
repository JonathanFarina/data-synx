using DataSynx.Hosting;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.AddDataSynxDefaults("datasynx-agent");
using var host = builder.Build();
await host.RunAsync().ConfigureAwait(false);

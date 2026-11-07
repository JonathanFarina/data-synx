using DataSynx.Data;
using DataSynx.Hosting;
using DataSynx.Mail;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.AddDataSynxDefaults("datasynx-workers");

// Background work: sending queued email (F-3.2). GC, compaction, scrub and usage snapshots join in later phases.
builder.Services.AddDataSynxDatabase(builder.Configuration.GetSection("Database"));
builder.Services.AddDataSynxMail(builder.Configuration.GetSection("Email"), runDispatcher: true);

using var host = builder.Build();
await host.RunAsync().ConfigureAwait(false);

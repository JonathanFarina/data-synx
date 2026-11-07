using DataSynx.Api.Accounts;
using DataSynx.Data;
using DataSynx.Hosting;
using DataSynx.Mail;
using DataSynx.Secrets;
using DataSynx.Storage.FileSystem;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.AddDataSynxDefaults("datasynx-api", tracing => tracing.AddAspNetCoreInstrumentation());

// Infrastructure: PostgreSQL (F-3.1), server secrets under the master key (F-2.6), email via the outbox (F-3.2). The
// Workers host sends queued email; set Email:DispatchInProcess for a single-host install.
builder.Services.AddDataSynxDatabase(builder.Configuration.GetSection("Database"));
builder.Services.AddServerSecrets(builder.Configuration.GetSection("ServerKeys"));
builder.Services.AddDataSynxMail(builder.Configuration.GetSection("Email"), runDispatcher: () => builder.Configuration.GetValue<bool>("Email:DispatchInProcess"));

// File-system stores (development and self-hosting) from configuration. The admin-managed store
// registry (F-2.7) replaces this for production stores.
builder.Services.AddFileSystemBlobStores(builder.Configuration.GetSection("Storage:FileSystem"));

// Accounts.
builder.Services.AddOptions<RegistrationOptions>().Bind(builder.Configuration.GetSection("Registration"));
builder.Services.AddOptions<AppOptions>().Bind(builder.Configuration.GetSection("App"))
    .Validate(o => o.PublicBaseUrl is { IsAbsoluteUri: true } u && u.Scheme is "https" or "http", "App:PublicBaseUrl must be an absolute http(s) URL (it's used in email links).")
    .ValidateOnStart();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ServerSecretStore>();
builder.Services.AddSingleton<AuthPepper>();
builder.Services.AddSingleton(sp => new Registration(
    sp.GetRequiredService<Npgsql.NpgsqlDataSource>(),
    sp.GetRequiredService<AuthPepper>(),
    sp.GetRequiredService<IOptions<RegistrationOptions>>().Value,
    sp.GetRequiredService<IOptions<AppOptions>>().Value,
    sp.GetRequiredService<TimeProvider>()));

// Sign-in and sessions (F-3.3).
builder.Services.AddOptions<AuthOptions>().Bind(builder.Configuration.GetSection("Auth"))
    .Validate(o => o.AccessTokenLifetime > TimeSpan.Zero && o.AccessTokenLifetime <= TimeSpan.FromHours(1), "Auth:AccessTokenLifetime must be between 0 and 1 hour.")
    .Validate(o => o.RefreshIdleLifetime > o.AccessTokenLifetime, "Auth:RefreshIdleLifetime must exceed the access-token lifetime.")
    .Validate(o => o.RefreshReuseGrace >= TimeSpan.Zero && o.RefreshReuseGrace <= TimeSpan.FromMinutes(5), "Auth:RefreshReuseGrace must be 0–5 minutes.")
    .Validate(o => o.ProofClockSkew > TimeSpan.Zero && o.ProofClockSkew <= TimeSpan.FromMinutes(15), "Auth:ProofClockSkew must be up to 15 minutes.")
    .Validate(o => !string.IsNullOrWhiteSpace(o.Issuer), "Auth:Issuer is required.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<AuthOptions>>().Value);
builder.Services.AddSingleton<TokenSigningKeys>();
builder.Services.AddSingleton<AccessTokens>();
builder.Services.AddSingleton<Mfa>();
builder.Services.AddSingleton<SignIn>();
builder.Services.AddSingleton<AccountKeyChanges>();
builder.Services.AddSingleton<DeviceManagement>();
builder.Services.AddAuthentication(AccessTokenAuthenticationHandler.SchemeName)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, AccessTokenAuthenticationHandler>(AccessTokenAuthenticationHandler.SchemeName, null);
builder.Services.AddAuthorization();
builder.Services.AddGrpc();

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapFileSystemBlobEndpoints();
app.MapVerifyEmailEndpoints();
app.MapGrpcService<AccountGrpcService>();
app.MapGrpcService<DeviceGrpcService>();

await app.RunAsync().ConfigureAwait(false);

/// <summary>Entry point type, exposed for integration tests (WebApplicationFactory).</summary>
public partial class Program;

using DataSynx.Api.Accounts;
using DataSynx.Api.Admin;
using DataSynx.Data;
using DataSynx.Data.Usage;
using DataSynx.Hosting;
using DataSynx.Mail;
using DataSynx.Secrets;
using DataSynx.Secrets.Adapters.Aws;
using DataSynx.Secrets.Adapters.Azure;
using DataSynx.Secrets.Adapters.Gcp;
using DataSynx.Storage.FileSystem;
using DataSynx.Storage.Registry;
using Grpc.AspNetCore.Web;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.AddDataSynxDefaults("datasynx-api", tracing => tracing.AddAspNetCoreInstrumentation());

// Infrastructure: PostgreSQL (F-3.1), server secrets under the master key (F-2.6), email via the outbox (F-3.2). The
// Workers host sends queued email; set Email:DispatchInProcess for a single-host install.
builder.Services.AddDataSynxDatabase(builder.Configuration.GetSection("Database"));
builder.Services.AddServerSecrets(builder.Configuration.GetSection("ServerKeys"))
    .AddAwsKmsKeyProvider().AddAzureKeyVaultKeyProvider().AddGcpKmsKeyProvider(); // the optional cloud KMS adapters (F-2.10)
builder.Services.AddDataSynxMail(builder.Configuration.GetSection("Email"), runDispatcher: () => builder.Configuration.GetValue<bool>("Email:DispatchInProcess"));

// File-system stores (development and self-hosting) from configuration. The admin-managed store
// registry (F-2.7) replaces this for production stores.
builder.Services.AddFileSystemBlobStores(builder.Configuration.GetSection("Storage:FileSystem"));
builder.Services.AddStoreRegistry(); // admin-managed stores and profiles (F-2.7), hot-reloaded on every instance

// Accounts.
builder.Services.AddOptions<RegistrationOptions>().Bind(builder.Configuration.GetSection("Registration"));
builder.Services.AddOptions<AppOptions>().Bind(builder.Configuration.GetSection("App"))
    .Validate(o => o.PublicBaseUrl is { IsAbsoluteUri: true } u && u.Scheme is "https" or "http", "App:PublicBaseUrl must be an absolute http(s) URL (it's used in email links).")
    .ValidateOnStart();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ServerSecretStore>();
builder.Services.AddSingleton<AuthPepper>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<AuditLog>();
builder.Services.AddSingleton(sp => new DataSynx.Api.Sharing.ShareEmails(sp.GetRequiredService<IOptions<AppOptions>>().Value));

// Abuse controls (F-3.7).
builder.Services.AddOptions<AbuseOptions>().Bind(builder.Configuration.GetSection("Abuse"))
    .Validate(o => o.LockoutThreshold >= 1 && o.LockoutBase > TimeSpan.Zero && o.LockoutMax >= o.LockoutBase, "Abuse lockout settings are inconsistent.")
    .Validate(o => o.Rules.Keys.All(RateLimiter.DefaultRules.ContainsKey), "Abuse:Rules names an unknown rate-limit scope.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<AbuseOptions>>().Value);
builder.Services.AddSingleton<RateLimiter>();
builder.Services.AddSingleton<LoginLockout>();
builder.Services.AddSingleton<AbuseInterceptor>();

// Behind a reverse proxy, the client address comes from X-Forwarded-For, but only from proxies listed in
// Network:TrustedProxies (read when first needed, so settings added after start-up still count). With none listed,
// forwarded headers are ignored: not even localhost is trusted by default.
builder.Services.AddOptions<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>().Configure<IConfiguration>((o, configuration) =>
{
    o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
    o.ForwardLimit = 1;
    o.KnownProxies.Clear();
    o.KnownIPNetworks.Clear();
    foreach (var network in configuration.GetSection("Network:TrustedProxies").Get<string[]>() ?? [])
    {
        o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network.Contains('/', StringComparison.Ordinal) ? network : network + (network.Contains(':', StringComparison.Ordinal) ? "/128" : "/32")));
    }
});
builder.Services.AddSingleton(sp => new FeatureFlags(sp.GetRequiredService<Npgsql.NpgsqlDataSource>(), sp.GetRequiredService<IOptions<RegistrationOptions>>().Value));
builder.Services.AddSingleton(sp => new Registration(
    sp.GetRequiredService<Npgsql.NpgsqlDataSource>(),
    sp.GetRequiredService<AuthPepper>(),
    sp.GetRequiredService<AuditLog>(),
    sp.GetRequiredService<FeatureFlags>(),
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
builder.Services.AddSingleton(sp => new DataSynx.Mail.AccountDeletionEmails(sp.GetRequiredService<IOptions<AppOptions>>().Value.PublicBaseUrl));
builder.Services.AddSingleton<AccountDeletion>();
builder.Services.AddSingleton<SignIn>();
builder.Services.AddSingleton<AccountKeyChanges>();
builder.Services.AddSingleton<DeviceManagement>();
builder.Services.AddSingleton<DataSynx.Api.Transfers.TransferCoordinator>();
builder.Services.AddSingleton<DataSynx.Api.Nodes.ChangeNotifier>();
builder.Services.AddHostedService<DataSynx.Api.Nodes.ChangeListener>();
builder.Services.AddDataSynxUsageMetering(builder.Configuration.GetSection("Usage"), runSnapshots: false);

// Admins (F-3.10): separate principals, sessions, roles and audit trail.
builder.Services.AddOptions<AdminOptions>().Bind(builder.Configuration.GetSection("Admin"))
    .Validate(o => o.SessionIdleTimeout > TimeSpan.Zero && o.SessionMaxLifetime >= o.SessionIdleTimeout, "Admin session timeouts are inconsistent.")
    .Validate(o => o.AllowedNetworks.All(n => System.Net.IPNetwork.TryParse(n, out _)), "Admin:AllowedNetworks must be CIDR ranges.")
    .Validate(o => o.PasswordKdfMemoryKiB >= 64 * 1024 && o.PasswordKdfIterations >= 2, "Admin password KDF settings are below the floor.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<AdminOptions>>().Value);
builder.Services.AddSingleton<AdminAudit>();
builder.Services.AddSingleton<AdminAuth>();
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, AdminDenialAuditor>();

builder.Services.AddAuthentication(AccessTokenAuthenticationHandler.SchemeName)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, AccessTokenAuthenticationHandler>(AccessTokenAuthenticationHandler.SchemeName, null)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, AdminAuthenticationHandler>(AdminAuthenticationHandler.SchemeName, null);
builder.Services.AddAuthorization(AdminPolicies.Add);
builder.Services.AddGrpc(o => o.Interceptors.Add<AbuseInterceptor>());

// Browsers reach the link viewer and the admin console's services over gRPC-Web, from the web host's origins only (D-55).
builder.Services.AddCors();
builder.Services.AddOptions<Microsoft.AspNetCore.Cors.Infrastructure.CorsOptions>().Configure<IConfiguration>((o, config) => o.AddPolicy("web", p => p
    .WithOrigins(config.GetSection("Web:Origins").Get<string[]>() ?? []).WithMethods("POST")
    .WithHeaders("content-type", "x-grpc-web", "x-user-agent", "grpc-timeout", "authorization")
    .WithExposedHeaders("grpc-status", "grpc-message", "grpc-status-details-bin")));

var app = builder.Build();

app.UseForwardedHeaders();

app.UseGrpcWeb(new GrpcWebOptions { DefaultEnabled = false });
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapFileSystemBlobEndpoints();
app.MapVerifyEmailEndpoints();
app.MapGrpcService<AccountGrpcService>();
app.MapGrpcService<DeviceGrpcService>();
app.MapGrpcService<QuotaGrpcService>();
app.MapGrpcService<DataSynx.Api.Nodes.NamespaceGrpcService>();
app.MapGrpcService<DataSynx.Api.Transfers.TransferGrpcService>();
app.MapGrpcService<AdminGrpcService>().EnableGrpcWeb().RequireCors("web");
app.MapGrpcService<DataSynx.Api.Sharing.KeyDirectoryGrpcService>();
app.MapGrpcService<DataSynx.Api.Sharing.SharingGrpcService>();
app.MapGrpcService<DataSynx.Api.Sharing.LinkGrpcService>().EnableGrpcWeb().RequireCors("web");
app.MapGrpcService<DataSynx.Api.Diagnostics.DiagnosticsGrpcService>();

await app.RunAsync().ConfigureAwait(false);

/// <summary>Entry point type, exposed for integration tests (WebApplicationFactory).</summary>
public partial class Program;

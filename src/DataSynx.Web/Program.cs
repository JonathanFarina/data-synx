using DataSynx.Hosting;
using DataSynx.Web;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.AddDataSynxDefaults("datasynx-web", tracing => tracing.AddAspNetCoreInstrumentation());

var app = builder.Build();
var api = WebSite.ApiOrigin(app.Configuration);

// The files served are exactly the build's, as listed with their hashes in asset-hashes.json (F-7.4). The pages carry
// Subresource Integrity for their script and stylesheet, so a changed file doesn't run even if this check is bypassed.
WebSite.VerifyAssets(app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot"));

// Every response: a strict policy (only this origin's own scripts and styles, the API for calls, the stores the
// tickets point at for downloads), no framing, no referrer, no sniffing (F-7.2; hardened further in F-7.4).
app.Use(async (context, next) =>
{
    WebSite.SecurityHeaders(context.Response.Headers, api, app.Configuration.GetSection("Web:StorageOrigins").Get<string[]>() ?? []);
    if (context.Request.IsHttps)
    {
        context.Response.Headers.StrictTransportSecurity = "max-age=31536000; includeSubDomains";
    }
    await next(context).ConfigureAwait(false);
});

app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = ctx.File.Name is "sw.js" or WebSite.AssetHashesFile ? "no-cache" : "public, max-age=300",
});

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapGet("/config.json", () => Results.Json(new { api }));

// /l/<linkId>#<secret>: the fragment never reaches here, so this page is the same for every link.
app.MapGet("/l/{linkId:guid}", (IWebHostEnvironment env) => Results.File(Path.Combine(env.WebRootPath ?? "wwwroot", "link.html"), "text/html; charset=utf-8"));

// The admin console (F-7.3): one page; its routes are in the fragment. It only talks to the API's AdminService.
app.MapGet("/admin", (HttpContext context, IWebHostEnvironment env) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return Results.File(Path.Combine(env.WebRootPath ?? "wwwroot", "admin.html"), "text/html; charset=utf-8");
});

// /verify-email#<token> (F-7.5): where the sign-up email's link opens. The token is in the fragment, so this page is the
// same for everyone; its script posts the token to the API's /api/verify-email.
app.MapGet("/verify-email", (HttpContext context, IWebHostEnvironment env) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return Results.File(Path.Combine(env.WebRootPath ?? "wwwroot", "verify.html"), "text/html; charset=utf-8");
});

await app.RunAsync().ConfigureAwait(false);

/// <summary>Entry point (public so tests can host it).</summary>
public partial class Program;

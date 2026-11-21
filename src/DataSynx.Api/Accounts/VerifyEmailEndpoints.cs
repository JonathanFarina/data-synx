namespace DataSynx.Api.Accounts;

/// <summary>
/// The browser side of email verification (REST, per server-and-ops.md §1). The emailed link is
/// <c>/verify-email#&lt;token&gt;</c>: the fragment never reaches the server, so the page's script reads it,
/// removes it from the address bar and POSTs it to <c>/api/verify-email</c>.
/// </summary>
public static class VerifyEmailEndpoints
{
    private const string Csp = "default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private const string Page = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="referrer" content="no-referrer"><title>Confirm your email · DataSynx</title>
        <link rel="stylesheet" href="/verify-email.css"></head>
        <body><main><h1>DataSynx</h1><p id="status">Confirming your email address…</p></main>
        <script src="/verify-email.js"></script></body></html>
        """;

    private const string Script = """
        (async () => {
          const status = document.getElementById("status");
          const token = location.hash.slice(1);
          history.replaceState(null, "", location.pathname);
          if (!token) { status.textContent = "This link is incomplete. Open the link from your email again."; return; }
          try {
            const r = await fetch("/api/verify-email", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ token }) });
            status.textContent = r.ok ? "Your email address is confirmed. You can close this page and start using DataSynx."
                                      : "This link is invalid or has expired. Ask the app to send a new one.";
          } catch { status.textContent = "Couldn't reach DataSynx. Check your connection and reload this page."; }
        })();
        """;

    private const string Style = "body{font-family:system-ui,sans-serif;margin:0;display:grid;place-items:center;min-height:100vh;background:#f6f7f9;color:#1b1f24}main{max-width:32rem;padding:2rem;background:#fff;border-radius:12px;box-shadow:0 1px 4px #0002}h1{font-size:1.25rem;margin-top:0}";

    /// <summary>Maps the page, its assets and the POST endpoint.</summary>
    public static void MapVerifyEmailEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/verify-email", (HttpContext c) => Static(c, Page, "text/html; charset=utf-8"));
        app.MapGet("/verify-email.js", (HttpContext c) => Static(c, Script, "text/javascript; charset=utf-8"));
        app.MapGet("/verify-email.css", (HttpContext c) => Static(c, Style, "text/css; charset=utf-8"));
        app.MapPost("/api/verify-email", async (VerifyEmailBody body, Registration registration, RateLimiter limits, HttpContext c) =>
        {
            c.Response.Headers.CacheControl = "no-store";
            try
            {
                await limits.HitAsync("verify-email.ip", ClientNetwork.LimitKey(ClientNetwork.Address(c)), c.RequestAborted).ConfigureAwait(false);
            }
            catch (RateLimitedException e)
            {
                c.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(e.RetryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            }

            return await registration.VerifyEmailAsync(body?.Token, c.RequestAborted).ConfigureAwait(false)
                ? Results.NoContent()
                : Results.BadRequest(new { error = "invalid_or_expired" });
        });
    }

    private static IResult Static(HttpContext c, string content, string type)
    {
        c.Response.Headers.ContentSecurityPolicy = Csp;
        c.Response.Headers.XContentTypeOptions = "nosniff";
        c.Response.Headers["Referrer-Policy"] = "no-referrer";
        c.Response.Headers.CacheControl = "no-store";
        return Results.Content(content, type);
    }

    /// <summary>POST body.</summary>
    /// <param name="Token">The token from the link's fragment.</param>
    public sealed record VerifyEmailBody(string? Token);
}

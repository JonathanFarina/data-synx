namespace DataSynx.Api.Accounts;

/// <summary>
/// The browser side of email verification (REST, per server-and-ops.md §1). The emailed link is
/// <c>{App:PublicBaseUrl}/verify-email#&lt;token&gt;</c>, a page on the web host (F-7.5). The fragment never reaches a server,
/// so the page's script reads it and POSTs it here, cross-origin from the web host's origins only (<c>Web:Origins</c>).
/// </summary>
public static class VerifyEmailEndpoints
{
    /// <summary>Maps the POST endpoint.</summary>
    public static void MapVerifyEmailEndpoints(this IEndpointRouteBuilder app)
    {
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
        }).RequireCors("web");
    }

    /// <summary>POST body.</summary>
    /// <param name="Token">The token from the link's fragment.</param>
    public sealed record VerifyEmailBody(string? Token);
}

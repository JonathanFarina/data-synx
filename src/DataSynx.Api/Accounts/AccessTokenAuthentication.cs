using System.Security.Claims;
using System.Text.Encodings.Web;
using Grpc.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace DataSynx.Api.Accounts;

/// <summary>
/// Authenticates <c>Authorization: Bearer &lt;access token&gt;</c>: the token must validate (<see cref="AccessTokens"/>)
/// and its session must still be live (<see cref="SignIn.IsSessionActiveAsync"/>), so sign-out, device revocation and
/// suspension take effect on the next call rather than when the token expires. Failure messages never contain the token.
/// </summary>
public sealed class AccessTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AccessTokens tokens,
    SignIn signIn) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    /// <summary>The scheme name.</summary>
    public const string SchemeName = "DataSynxAccessToken";

    private const string ClaimsItem = "dsx.access-token-claims";

    /// <summary>The validated claims of the current call (only inside an <c>[Authorize]</c> method).</summary>
    public static AccessTokenClaims Claims(ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.GetHttpContext().Items[ClaimsItem] as AccessTokenClaims
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Sign in first."));
    }

    /// <inheritdoc />
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? header = Request.Headers.Authorization;
        if (string.IsNullOrEmpty(header))
        {
            return AuthenticateResult.NoResult();
        }

        if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return AuthenticateResult.Fail("Unsupported authorization scheme.");
        }

        var claims = await tokens.ValidateAsync(header["Bearer ".Length..].Trim(), Context.RequestAborted).ConfigureAwait(false);
        if (claims is null)
        {
            return AuthenticateResult.Fail("Invalid or expired access token.");
        }

        if (!await signIn.IsSessionActiveAsync(claims, Context.RequestAborted).ConfigureAwait(false))
        {
            return AuthenticateResult.Fail("This session has ended.");
        }

        Context.Items[ClaimsItem] = claims;
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, claims.AccountId.ToString("D")),
                new Claim("did", claims.DeviceId.ToString("D")),
                new Claim("sid", claims.SessionFamilyId.ToString("D")),
            ],
            SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}

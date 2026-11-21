using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using DataSynx.Api.Accounts;
using DataSynx.Data.Admin;
using Grpc.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.Options;

namespace DataSynx.Api.Admin;

/// <summary>
/// Authenticates admin calls: <c>Authorization: Bearer dsx_adm_…</c>, checked against the database on every call
/// (<see cref="AdminAuth.ValidateSessionAsync"/>), and, if <c>Admin:AllowedNetworks</c> is set, only from those
/// networks. End-user access tokens are never accepted here, and admin tokens never work on the user APIs.
/// </summary>
public sealed class AdminAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AdminAuth auth,
    AdminOptions adminOptions) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    /// <summary>The scheme name.</summary>
    public const string SchemeName = "DataSynxAdmin";

    /// <summary>Role claim type.</summary>
    public const string RoleClaim = "dsx_admin_role";

    private const string PrincipalItem = "dsx.admin-principal";

    /// <summary>The signed-in admin of the current call.</summary>
    public static AdminPrincipal Principal(ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.GetHttpContext().Items[PrincipalItem] as AdminPrincipal
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Sign in as an admin first."));
    }

    /// <summary>The raw session token of the current call (for sign-out).</summary>
    public static string Token(ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string? h = context.GetHttpContext().Request.Headers.Authorization;
        return h is not null && h.StartsWith("Bearer ", StringComparison.Ordinal) ? h["Bearer ".Length..].Trim() : string.Empty;
    }

    /// <summary>Whether <paramref name="address"/> may make admin calls under <paramref name="allowed"/> (empty: any).</summary>
    public static bool NetworkAllowed(IPAddress? address, IReadOnlyCollection<string> allowed) =>
        allowed.Count == 0 || (address is not null && allowed.Any(n => IPNetwork.TryParse(n, out var net) && net.Contains(address)));

    /// <inheritdoc />
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? header = Request.Headers.Authorization;
        if (string.IsNullOrEmpty(header) || !header.StartsWith("Bearer " + AdminAuth.SessionPrefix, StringComparison.Ordinal))
        {
            return AuthenticateResult.NoResult();
        }

        if (!NetworkAllowed(ClientNetwork.Address(Context), adminOptions.AllowedNetworks))
        {
            return AuthenticateResult.Fail("Admin calls aren't accepted from this network.");
        }

        var principal = await auth.ValidateSessionAsync(header["Bearer ".Length..].Trim(), Context.RequestAborted).ConfigureAwait(false);
        if (principal is null)
        {
            return AuthenticateResult.Fail("Invalid or expired admin session.");
        }

        Context.Items[PrincipalItem] = principal;
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, principal.AdminId.ToString("D")), new Claim(RoleClaim, ((short)principal.Role).ToString(System.Globalization.CultureInfo.InvariantCulture))],
            SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}

/// <summary>Role policies. Each role can do everything the roles below it can.</summary>
public static class AdminPolicies
{
    /// <summary>Owner only.</summary>
    public const string Owner = "admin.owner";

    /// <summary>Owner or operator.</summary>
    public const string Operator = "admin.operator";

    /// <summary>Any admin.</summary>
    public const string Support = "admin.support";

    /// <summary>Registers the policies.</summary>
    public static void Add(AuthorizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        void Policy(string name, AdminRole lowest) => options.AddPolicy(name, p => p
            .AddAuthenticationSchemes(AdminAuthenticationHandler.SchemeName)
            .RequireAuthenticatedUser()
            .RequireAssertion(c => c.User.FindFirst(AdminAuthenticationHandler.RoleClaim)?.Value is { } v && short.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var role) && role >= 1 && role <= (short)lowest));
        Policy(Owner, AdminRole.Owner);
        Policy(Operator, AdminRole.Operator);
        Policy(Support, AdminRole.Support);
    }
}

/// <summary>Audits admin calls refused for lack of role or session, then lets the default handling answer.</summary>
public sealed class AdminDenialAuditor(AdminAudit audit) : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    /// <inheritdoc />
    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authorizeResult);
        if (!authorizeResult.Succeeded && context.Request.Path.StartsWithSegments("/datasynx.admin.v1.AdminService", StringComparison.Ordinal))
        {
            Guid? adminId = Guid.TryParse(context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) ? id : null;
            var method = context.Request.Path.Value?.Split('/').LastOrDefault() ?? "unknown";
            await audit.WriteAsync(adminId, "denied." + ToSnake(method), null, AdminAudit.Outcome.Denied, null, context.RequestAborted).ConfigureAwait(false);
        }

        await _default.HandleAsync(next, context, policy, authorizeResult).ConfigureAwait(false);
    }

    internal static string ToSnake(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length + 8);
        foreach (var ch in name)
        {
            if (char.IsUpper(ch) && sb.Length > 0)
            {
                sb.Append('_');
            }

            sb.Append(char.ToLowerInvariant(ch));
        }

        return sb.ToString();
    }
}

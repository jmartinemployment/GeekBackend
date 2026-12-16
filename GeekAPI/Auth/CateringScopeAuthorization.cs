using Microsoft.AspNetCore.Authorization;

namespace GeekAPI.Auth;

/// <summary>
/// A person's Geek-Cater memberships, read from the validated access token's repeated <c>catering_membership</c> claims
/// (<c>{businessId:D}:{scope}</c>, issued by GeekOAuth). GeekAPI never calls GeekOAuth for them: a suspended or removed membership
/// is gone from the next token, at most 15 minutes later. A malformed claim is ignored.
/// </summary>
public static class CateringMemberships
{
    public const string Claim = "catering_membership";

    public static IReadOnlyDictionary<Guid, IReadOnlySet<string>> From(System.Security.Claims.ClaimsPrincipal user)
    {
        var map = new Dictionary<Guid, HashSet<string>>();
        foreach (var claim in user.FindAll(Claim))
        {
            var colon = claim.Value.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || !Guid.TryParse(claim.Value.AsSpan(0, colon), out var business) || business == Guid.Empty) continue;
            var scope = claim.Value[(colon + 1)..];
            if (scope.Length == 0) continue;
            if (!map.TryGetValue(business, out var scopes)) map[business] = scopes = new HashSet<string>(StringComparer.Ordinal);
            scopes.Add(scope);
        }
        return map.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<string>)kv.Value);
    }

    /// <summary>True when the signed-in caller holds the GeekOAuth platform superuser (or admin) role.</summary>
    public static bool IsSuperUser(System.Security.Claims.ClaimsPrincipal user) =>
        user.FindAll("role")
            .Concat(user.FindAll(System.Security.Claims.ClaimTypes.Role))
            .Any(c => string.Equals(c.Value, CateringAuthConstants.SuperUserRole, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(c.Value, CateringAuthConstants.PlatformAdminRole, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The business the request acts for: the X-Catering-Business header when sent, otherwise the token's only business.
    /// Null when the header is malformed, or absent while the token holds no business or several.
    /// </summary>
    public static Guid? ActiveBusiness(string? header, IReadOnlyDictionary<Guid, IReadOnlySet<string>> memberships)
    {
        if (!string.IsNullOrWhiteSpace(header))
            return Guid.TryParse(header, out var named) && named != Guid.Empty ? named : null;
        return memberships.Count == 1 ? memberships.Keys.Single() : null;
    }

    /// <summary>
    /// True when the person holds one of <paramref name="required"/> in that business. catering.admin satisfies the staff roles; the client
    /// role is asked for on its own, and admin does not stand in for it, since a client acts as their account.
    /// </summary>
    public static bool Allows(IReadOnlyDictionary<Guid, IReadOnlySet<string>> memberships, Guid business, IReadOnlyCollection<string> required) =>
        memberships.TryGetValue(business, out var scopes)
        && (required.Any(scopes.Contains)
            || (scopes.Contains(CateringAuthConstants.AdminScope) && required.Any(r => r != CateringAuthConstants.ClientScope)));
}

/// <summary>The business the current request acts for, set once its caller's membership has been verified.</summary>
public interface ICateringBusinessContext
{
    Guid? BusinessId { get; }
}

public sealed class CateringBusinessContext : ICateringBusinessContext
{
    public Guid? BusinessId { get; set; }
}

/// <summary>Passes when the token grants one of <paramref name="Scopes"/>, or catering.admin, in the active business. Otherwise 403.</summary>
public sealed record CateringScopeRequirement(params string[] Scopes) : IAuthorizationRequirement;

public sealed class CateringScopeHandler(IHttpContextAccessor http, CateringBusinessContext business) : AuthorizationHandler<CateringScopeRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, CateringScopeRequirement requirement)
    {
        var memberships = CateringMemberships.From(context.User);
        var header = http.HttpContext?.Request.Headers[CateringAuthConstants.BusinessHeader].ToString();
        if (CateringMemberships.ActiveBusiness(header, memberships) is { } active)
        {
            var isStaffPolicy = requirement.Scopes.Any(s => s != CateringAuthConstants.ClientScope);
            if (CateringMemberships.Allows(memberships, active, requirement.Scopes)
                || (isStaffPolicy && CateringMemberships.IsSuperUser(context.User)))
            {
                business.BusinessId = active;
                context.Succeed(requirement);
            }
        }
        return Task.CompletedTask;
    }
}

/// <summary>
/// Adds the verified business to every GeekRepository catering call, where it drives the EF Core query filter and the transaction-local
/// set_config('app.business_id', .., true). A message handler lives in the HttpClientFactory's own scope, so the request's business is
/// read through the HttpContext, not injected.
/// </summary>
public sealed class CateringBusinessHeaderHandler(IHttpContextAccessor http) : DelegatingHandler
{
    public const string AuthorIdHeader = "X-Catering-Author-Id";
    public const string AuthorNameHeader = "X-Catering-Author-Name";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var business = http.HttpContext?.RequestServices.GetService<CateringBusinessContext>()?.BusinessId;
        if (business is { } id && request.RequestUri?.AbsolutePath.StartsWith("/repo/catering", StringComparison.OrdinalIgnoreCase) == true)
        {
            request.Headers.Remove(CateringAuthConstants.BusinessHeader);
            request.Headers.TryAddWithoutValidation(CateringAuthConstants.BusinessHeader, id.ToString());

            // Sprint 3.1: who is acting, so GeekRepository can record the author of a revision. A guest request has no subject.
            request.Headers.Remove(AuthorIdHeader);
            request.Headers.Remove(AuthorNameHeader);
            var user = http.HttpContext?.User;
            if (user?.Identity?.IsAuthenticated == true && user.FindFirst("sub")?.Value is { Length: > 0 and <= 200 } subject)
            {
                request.Headers.TryAddWithoutValidation(AuthorIdHeader, subject);
                var name = user.FindFirst("name")?.Value ?? user.FindFirst("preferred_username")?.Value ?? user.FindFirst("email")?.Value;
                if (!string.IsNullOrWhiteSpace(name))
                    request.Headers.TryAddWithoutValidation(AuthorNameHeader, Uri.EscapeDataString(name.Trim().Length > 160 ? name.Trim()[..160] : name.Trim()));
            }
        }
        return base.SendAsync(request, ct);
    }
}

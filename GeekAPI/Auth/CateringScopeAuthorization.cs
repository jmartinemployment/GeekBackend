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

    /// <summary>True when the person holds one of <paramref name="required"/> in that business; catering.admin satisfies all four.</summary>
    public static bool Allows(IReadOnlyDictionary<Guid, IReadOnlySet<string>> memberships, Guid business, IReadOnlyCollection<string> required) =>
        memberships.TryGetValue(business, out var scopes)
        && (scopes.Contains(CateringAuthConstants.AdminScope) || required.Any(scopes.Contains));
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
        if (CateringMemberships.ActiveBusiness(header, memberships) is { } active
            && CateringMemberships.Allows(memberships, active, requirement.Scopes))
        {
            business.BusinessId = active;
            context.Succeed(requirement);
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
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var business = http.HttpContext?.RequestServices.GetService<CateringBusinessContext>()?.BusinessId;
        if (business is { } id && request.RequestUri?.AbsolutePath.StartsWith("/repo/catering", StringComparison.OrdinalIgnoreCase) == true)
        {
            request.Headers.Remove(CateringAuthConstants.BusinessHeader);
            request.Headers.TryAddWithoutValidation(CateringAuthConstants.BusinessHeader, id.ToString());
        }
        return base.SendAsync(request, ct);
    }
}

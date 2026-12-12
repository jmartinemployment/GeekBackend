using System.Security.Claims;
using GeekAPI.Auth;
using Microsoft.Extensions.Logging;

namespace GeekAPI.Middleware;

public class ApiKeyMiddleware
{
    private static readonly HashSet<string> PublicPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/health",
        "/Health",
        "/hello",
        "/favicon.ico",
        "/robots.txt",
        "/api/case-studies",
        "/api/departments",
        "/api/use-cases",
        // GeekSocial's webhook endpoint. Meta cannot send our API key, so the delivery's own
        // X-Hub-Signature-256 is what authenticates it (SocialWebhooksController / MetaEngagementReader).
        "/api/social/webhooks/meta",
        // LinkedIn Standard-tier webhook challenge and delivery: authenticated by X-LI-Signature HMAC.
        "/api/publishing/webhooks/linkedin",
        // Meta's deauthorize and data-deletion callbacks and the status page it shows a person. Each POST carries a
        // signed_request that MetaSignedRequest checks against the app secret; the status page answers only a code
        // GeekSocial issued and shows no one's id, tenant or name.
        "/api/social/webhooks/meta/deauthorize",
        "/api/social/webhooks/meta/data-deletion",
        "/api/social/webhooks/meta/data-deletion-status",
    };

    private readonly RequestDelegate _next;
    private readonly bool _allowLegacyBearer;
    private readonly ILogger<ApiKeyMiddleware> _logger;
    private const string ApiKeyHeader = "X-API-Key";

    public ApiKeyMiddleware(RequestDelegate next, IHostEnvironment environment, ILogger<ApiKeyMiddleware> logger)
    {
        _next = next;
        _allowLegacyBearer = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var normalizedPath = NormalizePath(context.Request.Path.Value);
        if (PublicPaths.Contains(normalizedPath) || IsPublicBlogRead(context) || IsPublicCatering(normalizedPath) || IsPublicPublishingReview(normalizedPath) || IsPublicVideoTheme(context, normalizedPath))
        {
            await _next(context);
            return;
        }

        // Twilio's webhooks for a tenant's number. Twilio cannot send our API key; TenantCallController checks X-Twilio-Signature
        // against the tenant's subaccount auth token and refuses (403) anything it does not match, or answers 503 when it cannot check.
        if (normalizedPath.StartsWith("/" + GeekAPI.Controllers.Voice.TenantCallController.RoutePrefix + "/", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        // SignalR hubs (e.g. /hubs/workflow-realtime) authenticate via JWT bearer + [Authorize] on
        // the hub itself — the WebSocket handshake can't carry X-API-Key/Authorization headers,
        // so this middleware steps aside for /hubs/* and lets the auth pipeline handle it.
        if (normalizedPath.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        if (IsInternalApiPath(normalizedPath))
        {
            if (TryAuthenticateSeoInternal(context))
            {
                await _next(context);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { success = false, error = "Authentication required for internal API." }, context.RequestAborted);
            return;
        }

        // JwtBearer runs before this middleware. Only a cryptographically validated principal is
        // accepted in production; direct UUID/unsigned payload compatibility is test/dev-only.
        if (context.User.Identity?.IsAuthenticated == true)
        {
            await _next(context);
            return;
        }

        if (context.Request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            var authValue = authHeader.ToString();
            if (authValue.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var token = authValue["Bearer ".Length..].Trim();
                if (_allowLegacyBearer && TryAuthenticateBearer(context, token))
                {
                    await _next(context);
                    return;
                }
            }
        }

        // Fall back to X-API-Key authentication (for internal services)
        if (!context.Request.Headers.TryGetValue(ApiKeyHeader, out var extractedApiKey))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { success = false, error = "API key is missing" }, context.RequestAborted);
            return;
        }

        var caller = AuthenticateCaller(context, extractedApiKey.ToString());
        if (caller is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { success = false, error = "Invalid API key" }, context.RequestAborted);
            return;
        }

        // Said once, here, so a route that must tell a trusted server from a signed-in user (Geek-CRM) never has to guess.
        context.Items[GeekAPI.Auth.CrmAuthConstants.VerifiedApiKeyItem] = true;

        if (context.Request.Headers.TryGetValue("X-Geek-User-Id", out var userIdHeader)
            && Guid.TryParse(userIdHeader, out var userId))
        {
            var identity = new ClaimsIdentity("ApiKey");
            identity.AddClaim(new Claim("sub", userId.ToString()));
            identity.AddClaim(new Claim("geek_user_id", userId.ToString()));
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, userId.ToString()));
            context.User = new ClaimsPrincipal(identity);
        }

        await _next(context);
    }

    private static bool IsInternalApiPath(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 3
            && segments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
            && segments[2].Equals("internal", StringComparison.OrdinalIgnoreCase);
    }

    private bool TryAuthenticateBearer(HttpContext context, string token)
    {
        try
        {
            // For development: accept any non-empty token as valid
            // In production, validate JWT signature using a key
            if (string.IsNullOrWhiteSpace(token))
                return false;

            // Try to parse as direct UUID first (for testing)
            if (Guid.TryParse(token, out var directUserId))
            {
                ApplyBearerAuth(context, directUserId);
                return true;
            }

            // Try to parse JWT to extract claims
            var parts = token.Split('.');
            if (parts.Length != 3)
            {
                return false;
            }

            // For simplicity in dev, extract sub claim from JWT payload
            // This is NOT secure for production - you need proper JWT validation
            try
            {
                var payload = parts[1];
                // JWT uses base64url (-/_); Convert.FromBase64String needs standard base64
                var stdPayload = payload.Replace('-', '+').Replace('_', '/');
                var paddedPayload = stdPayload.Length % 4 == 0
                    ? stdPayload
                    : stdPayload + new string('=', 4 - stdPayload.Length % 4);
                var decodedBytes = Convert.FromBase64String(paddedPayload);
                var json = System.Text.Encoding.UTF8.GetString(decodedBytes);

                // Simple JSON parsing to extract sub
                if (json.Contains("\"sub\""))
                {
                    var subMatch = System.Text.RegularExpressions.Regex.Match(json, @"""sub""\s*:\s*""([^""]+)""", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(2));
                    if (subMatch.Success && Guid.TryParse(subMatch.Groups[1].Value, out var userId))
                    {
                        ApplyBearerAuth(context, userId);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "A development bearer token could not be decoded; the request is refused as unauthenticated.");
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A development bearer token could not be read; the request is refused as unauthenticated.");
            return false;
        }
    }

    private static void ApplyBearerAuth(HttpContext context, Guid userId)
    {
        var identity = new ClaimsIdentity("Bearer");
        identity.AddClaim(new Claim("sub", userId.ToString()));
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, userId.ToString()));
        context.User = new ClaimsPrincipal(identity);
    }

    private bool TryAuthenticateSeoInternal(HttpContext context)
    {
        if (!context.Request.Headers.TryGetValue(ApiKeyHeader, out var extractedApiKey))
            return false;

        if (AuthenticateCaller(context, extractedApiKey.ToString()) is null)
            return false;

        ApplyUserFromHeaders(context);
        return true;
    }

    /// <summary>
    /// Checks the presented key against every caller's key (<see cref="ApiCallerKeys"/>) and, when one matches, records only the caller's
    /// name on the request and in the log. The old shared key still matches, as <c>legacy</c>, and each use of it is a warning: it is
    /// removed once those warnings stop.
    /// </summary>
    private string? AuthenticateCaller(HttpContext context, string presented)
    {
        var caller = ApiCallerKeys.Authenticate(presented);
        if (caller is null) return null;

        context.Items[ApiCallerKeys.CallerItem] = caller;
        if (caller == ApiCallerKeys.LegacyCaller)
            _logger.LogWarning("API key accepted for the shared legacy key on {Path}; this caller has no key of its own yet.", context.Request.Path.Value);
        else
            _logger.LogDebug("API key accepted for caller {Caller} on {Path}.", caller, context.Request.Path.Value);
        return caller;
    }

    private static void ApplyUserFromHeaders(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue("X-Geek-User-Id", out var userIdHeader)
            && Guid.TryParse(userIdHeader, out var userId))
        {
            var identity = new ClaimsIdentity("SeoInternal");
            identity.AddClaim(new Claim("sub", userId.ToString()));
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, userId.ToString()));
            context.User = new ClaimsPrincipal(identity);
        }
    }

    private static bool IsPublicCatering(string path) =>
        path.StartsWith("/api/catering/public/", StringComparison.OrdinalIgnoreCase);

    // Public external client review magic links: strictly validated by SHA-256 token hash in PublicClientReviewController.
    private static bool IsPublicPublishingReview(string path) =>
        path.StartsWith("/api/publishing/review/", StringComparison.OrdinalIgnoreCase);

    // Pre-login white-label tenant theme and public logo/favicon lookup:
    // - GET /api/geek-video/public/theme returns only safe PublicTenantThemeDto fields via SECURITY DEFINER SQL function.
    // - GET /api/geek-video/public/media/{mediaId} mints a signed fetch URL strictly for that host's logoMediaId or faviconMediaId.
    private static bool IsPublicVideoTheme(HttpContext context, string path)
    {
        if (!HttpMethods.IsGet(context.Request.Method))
            return false;

        if (path.Equals("/api/geek-video/public/theme", StringComparison.OrdinalIgnoreCase))
            return true;

        const string publicMediaPrefix = "/api/geek-video/public/media/";
        if (path.StartsWith(publicMediaPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var remainder = path[publicMediaPrefix.Length..];
            return remainder.Length > 0
                && !remainder.Contains('/')
                && Guid.TryParse(remainder, out _);
        }

        return false;
    }

    private static bool IsPublicBlogRead(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method)) return false;
        var path = NormalizePath(context.Request.Path.Value);
        if (!path.StartsWith("/api/blog/", StringComparison.OrdinalIgnoreCase)) return false;
        if (path.Equals("/api/blog/all", StringComparison.OrdinalIgnoreCase))
        {
            // Published catalog only — used by geekatyourspot SSG/ISR at build and runtime.
            return string.Equals(
                context.Request.Query["status"],
                "published",
                StringComparison.OrdinalIgnoreCase);
        }
        if (path.StartsWith("/api/blog/by-id/", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    // Trims trailing slashes so /favicon.ico/ matches /favicon.ico in PublicPaths.
    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        var p = path;
        while (p.Length > 1 && p.EndsWith('/'))
        {
            p = p[..^1];
        }

        return p;
    }
}

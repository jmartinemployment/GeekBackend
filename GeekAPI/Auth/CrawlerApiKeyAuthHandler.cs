using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace GeekAPI.Auth;

/// <summary>
/// Authenticates external Geek-Crawler-v2 SignalR connections to <c>/hubs/geek-crawler-realtime</c>
/// using the shared service key (<c>X-API-Key: GEEK_BACKEND_API_KEY</c>).
/// Fails closed with 401 when the key is missing or mismatched; never authenticates any other route.
/// </summary>
public sealed class CrawlerApiKeyAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "CrawlerApiKey";
    public const string CallerClaimType = "caller";
    public const string CrawlerServiceCaller = "crawler_service";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-API-Key", out var providedValues))
            return Task.FromResult(AuthenticateResult.NoResult());

        var provided = providedValues.ToString().Trim();
        if (string.IsNullOrEmpty(provided))
            return Task.FromResult(AuthenticateResult.Fail("API key is empty."));

        var configured = Environment.GetEnvironmentVariable("GEEK_BACKEND_API_KEY")?.Trim();
        if (string.IsNullOrEmpty(configured))
            return Task.FromResult(AuthenticateResult.Fail("GEEK_BACKEND_API_KEY is not configured."));

        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var configuredBytes = Encoding.UTF8.GetBytes(configured);
        if (providedBytes.Length != configuredBytes.Length
            || !CryptographicOperations.FixedTimeEquals(providedBytes, configuredBytes))
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid API key."));
        }

        var claims = new[]
        {
            new Claim(CallerClaimType, CrawlerServiceCaller),
            new Claim(ClaimTypes.Name, CrawlerServiceCaller),
        };
        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}

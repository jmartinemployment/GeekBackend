using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// One account a login offers: the platform's id for it, its name, and the tokens that reach it. A token never leaves GeekAPI except
/// sealed: to GeekRepository by <see cref="PublishingTokenProtector"/> for a connected account, or by <see cref="ConnectChoiceSealer"/>
/// for an offer held while the person chooses. It never reaches the browser.
/// </summary>
public sealed record ConnectOffer(
    string Platform,
    string PlatformAccountId,
    string DisplayName,
    SocialToken AccessToken,
    SocialToken? RefreshToken,
    string? PlatformUserId = null);

/// <summary>What a login offers, and what it left out and the person should know, in words.</summary>
public sealed record ConnectOffers(IReadOnlyList<ConnectOffer> Offers, IReadOnlyList<string> Notices);

/// <summary>A renewed access token, and the refresh token the platform answered with when it answered one.</summary>
public sealed record RenewedTokens(SocialToken AccessToken, SocialToken? RefreshToken);

/// <summary>
/// Connects one platform's accounts for Geek-Social-v2: the platform's sign-in address, then the code traded for the accounts the
/// login reaches. Slimmer than GeekSocial's <c>ISocialAccountConnector</c>: no webhooks, no token check, no business, and each asks
/// only for the permissions publishing needs. Failures carry <see cref="SocialFailureCodes"/> values and never a token.
/// </summary>
public interface IPlatformConnector
{
    /// <summary>The account platform (<c>SocialAccountPlatforms</c>) this connects.</summary>
    string Platform { get; }

    /// <summary>Whether the sign-in uses PKCE, so a challenge goes with the address and the verifier with the code.</summary>
    bool UsesPkce { get; }

    /// <summary>Why the platform's app is not set up, naming the variables, or null when it is.</summary>
    string? Missing();

    Result<Uri> AuthorizationUrl(string state, Uri redirectUri, string? codeChallenge);

    Task<Result<ConnectOffers>> ExchangeAsync(string code, Uri redirectUri, string? codeVerifier, CancellationToken ct);
}

/// <summary>A platform whose access token is renewed with a refresh token. A refusal is token_invalid or forbidden; anything else is not one.</summary>
public interface IPlatformTokenRenewer
{
    string Platform { get; }

    Task<Result<RenewedTokens>> RenewAsync(SocialToken refreshToken, CancellationToken ct);
}

/// <summary>A platform that can be told to withdraw Geek-Social-v2's access when an account is disconnected (Google, as GeekSocial does).</summary>
public interface IPlatformAccessRevoker
{
    string Platform { get; }

    Task<Result<bool>> RevokeAsync(SocialToken token, CancellationToken ct);
}

/// <summary>Every platform's connector, renewer and revoker, found by the platform's name.</summary>
public sealed class PlatformConnectors(
    IEnumerable<IPlatformConnector> connectors, IEnumerable<IPlatformTokenRenewer> renewers, IEnumerable<IPlatformAccessRevoker> revokers)
{
    private readonly IReadOnlyList<IPlatformConnector> _connectors = connectors.ToList();
    private readonly IReadOnlyList<IPlatformTokenRenewer> _renewers = renewers.ToList();
    private readonly IReadOnlyList<IPlatformAccessRevoker> _revokers = revokers.ToList();

    public IReadOnlyList<IPlatformConnector> All => _connectors;

    public IPlatformConnector? For(string? platform) => _connectors.FirstOrDefault(c => c.Platform == platform);

    public IPlatformTokenRenewer? RenewerFor(string? platform) => _renewers.FirstOrDefault(r => r.Platform == platform);

    public IPlatformAccessRevoker? RevokerFor(string? platform) => _revokers.FirstOrDefault(r => r.Platform == platform);
}

/// <summary>Reading a platform's JSON answers: a property that is a string with something in it, and a positive number of seconds.</summary>
internal static class PlatformAnswers
{
    public static string? StringOf(System.Text.Json.JsonElement element, string name) =>
        element.ValueKind == System.Text.Json.JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == System.Text.Json.JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    public static long? SecondsOf(System.Text.Json.JsonElement element, string name) =>
        element.ValueKind == System.Text.Json.JsonValueKind.Object
        && element.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.Number
        && value.TryGetInt64(out var seconds) && seconds > 0
            ? seconds
            : null;

    public static string Pair(string name, string value) => $"{Uri.EscapeDataString(name)}={Uri.EscapeDataString(value)}";

    /// <summary>The same check GeekSocial's connectors make: an absolute https address, or a loopback one while developing.</summary>
    public static bool IsRedirect(Uri redirectUri) =>
        redirectUri.IsAbsoluteUri && (redirectUri.Scheme == Uri.UriSchemeHttps || redirectUri.IsLoopback);
}

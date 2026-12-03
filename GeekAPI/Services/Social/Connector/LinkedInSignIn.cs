using System.Text.Json;
using GeekAPI.Services.Social.LinkedIn;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Connector;

/// <summary>
/// What LinkedIn gave for a sign-in's code: the person's token, the scopes granted (null when LinkedIn named none), and the refresh
/// token LinkedIn returns to an app it has enabled for programmatic refresh (null when it returned none), with the expiry LinkedIn gave
/// it in <c>refresh_token_expires_in</c>, or none when it gave none. GeekSocial does not keep the refresh token; Geek-Social-v2 does.
/// </summary>
public sealed record LinkedInGrant(SocialToken Token, IReadOnlyList<string>? Scopes, SocialToken? RefreshToken = null);

/// <summary>
/// LinkedIn's sign-in, the same for a company Page and for a profile: its own screen at
/// <c>https://www.linkedin.com/oauth/v2/authorization</c>, then the code traded at the token endpoint. Which app signs in
/// and which scopes it asks for are <see cref="LinkedInApp"/>'s.
/// </summary>
public sealed class LinkedInSignIn
{
    private readonly LinkedInApp _app;
    private readonly LinkedInClient _linkedIn;
    private readonly TimeProvider _clock;

    public LinkedInSignIn(LinkedInApp app, LinkedInClient linkedIn, TimeProvider clock)
    {
        _app = app;
        _linkedIn = linkedIn;
        _clock = clock;
    }

    public Result<Uri> AuthorizationUrl(string state, Uri redirectUri)
    {
        if (_app.Missing() is { } missing)
            return Result<Uri>.Failure(missing, SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(state))
            return Result<Uri>.Failure("A state value is required.", SocialFailureCodes.InvalidRequest);
        if (!redirectUri.IsAbsoluteUri || redirectUri.Scheme != Uri.UriSchemeHttps && !redirectUri.IsLoopback)
            return Result<Uri>.Failure("The redirect address must be an absolute https address.", SocialFailureCodes.InvalidRequest);

        // Scopes are one space-delimited value; EscapeDataString writes each space as %20, as LinkedIn's example does.
        var query = string.Join('&', new[]
        {
            Pair("response_type", "code"),
            Pair("client_id", _app.ClientId!),
            Pair("redirect_uri", redirectUri.ToString()),
            Pair("state", state),
            Pair("scope", string.Join(' ', _app.AskedScopes)),
        });
        return Result<Uri>.Success(new Uri($"https://www.linkedin.com/oauth/v2/authorization?{query}"));
    }

    public async Task<Result<LinkedInGrant>> ExchangeAsync(string code, Uri redirectUri, CancellationToken ct)
    {
        if (_app.Missing() is { } missing)
            return Result<LinkedInGrant>.Failure(missing, SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(code))
            return Result<LinkedInGrant>.Failure("LinkedIn sent no code.", SocialFailureCodes.InvalidRequest);

        var exchanged = await _linkedIn.TokenAsync(new[]
        {
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new("code", code),
            new("client_id", _app.ClientId!),
            new("client_secret", _app.ClientSecret!),
            new("redirect_uri", redirectUri.ToString()),
        }, ct).ConfigureAwait(false);
        if (!exchanged.IsSuccess)
            return Result<LinkedInGrant>.Failure($"LinkedIn did not accept the sign-in. {exchanged.Error}", exchanged.ErrorCode!);

        var accessToken = StringOf(exchanged.Value, "access_token");
        if (accessToken is null)
            return Result<LinkedInGrant>.Failure("LinkedIn accepted the sign-in and returned no token.", SocialFailureCodes.PlatformRejected);

        if (!(exchanged.Value.TryGetProperty("expires_in", out var expiresIn) && expiresIn.ValueKind == JsonValueKind.Number
              && expiresIn.TryGetInt64(out var seconds) && seconds > 0))
            return Result<LinkedInGrant>.Failure("LinkedIn returned a token without saying how long it lasts.", SocialFailureCodes.PlatformRejected);

        var scopes = StringOf(exchanged.Value, "scope")
            ?.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var now = _clock.GetUtcNow().UtcDateTime;
        return Result<LinkedInGrant>.Success(
            new LinkedInGrant(new SocialToken(accessToken, now.AddSeconds(seconds)), scopes, RefreshTokenOf(exchanged.Value, now)));
    }

    /// <summary>
    /// The refresh token in a token answer, or null when there is none. Its expiry is <c>refresh_token_expires_in</c> seconds from
    /// <paramref name="now"/> when LinkedIn gives that as a positive number, and none otherwise: a refresh token is never refused for
    /// a lifetime LinkedIn left out, because the access token beside it is the grant and stands on its own.
    /// </summary>
    public static SocialToken? RefreshTokenOf(JsonElement answer, DateTime now)
    {
        if (StringOf(answer, "refresh_token") is not { } refreshToken)
            return null;

        DateTime? expiresAt = answer.TryGetProperty("refresh_token_expires_in", out var lifetime) && lifetime.ValueKind == JsonValueKind.Number
            && lifetime.TryGetInt64(out var seconds) && seconds > 0
                ? now.AddSeconds(seconds)
                : null;
        return new SocialToken(refreshToken, expiresAt);
    }

    /// <summary>A property that is a string with something in it, or null.</summary>
    public static string? StringOf(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static string Pair(string name, string value) => $"{Uri.EscapeDataString(name)}={Uri.EscapeDataString(value)}";
}

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using static GeekAPI.Services.Publishing.Accounts.PlatformAnswers;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// Connects the Google Business Profile locations a Google login owns or manages (9 Dec 2026). The first GeekSocial app never connected
/// Google Business Profile, so nothing here is copied from it; it is built like <see cref="YouTubeChannelConnector"/>:
/// <list type="bullet">
/// <item>The sign-in is the same Google OAuth client as YouTube's (<see cref="YouTubeOptions"/>, <c>GEEK_SOCIAL_YOUTUBE_CLIENT_ID</c> and
/// <c>_SECRET</c>), in GeekSocial's Google Cloud project, so it returns to the address that client already has registered,
/// <c>/connect/youtube/callback</c> (<see cref="PublishingPlatformSettings.CallbackOf"/>): the signed state says which of the two was
/// started, as Meta's one callback serves Facebook and Instagram. Nothing new is registered with Google.</item>
/// <item>It asks for <c>business.manage</c> alone, the one scope Google's Business Profile APIs take for reading and writing, with
/// <c>access_type=offline</c> and <c>prompt=consent</c> so Google returns a refresh token every time, and PKCE (S256).</item>
/// <item>Every location of every account the login reaches is offered (Account Management API <c>accounts.list</c>, then Business
/// Information API <c>accounts.locations.list</c>), and the person picks which to connect. An account is stored as the location's v4
/// name, <c>accounts/{account}/locations/{location}</c>, the parent a local post is made under. A location reached through two accounts
/// is offered once.</item>
/// <item>The access token is kept beside the refresh token and renewed from it, and the access is withdrawn at Google on disconnect.</item>
/// </list>
/// Not proven against Google: GeekSocial's Google Cloud project must first have Google's approval for Business Profile API access (its
/// quota is 0 until then) and the Business Profile APIs enabled. Until both, the sign-in itself works but listing the locations is refused,
/// and the failure says which of the two Google named.
/// </summary>
public sealed partial class GoogleBusinessConnector(YouTubeOptions options, YouTubeClient google, GoogleBusinessClient business, TimeProvider clock)
    : IPlatformConnector, IPlatformTokenRenewer, IPlatformAccessRevoker
{
    /// <summary>"Manage your Business Profile on Google": every Business Profile API call, read or write, takes it.</summary>
    public const string Scope = "https://www.googleapis.com/auth/business.manage";

    /// <summary>accounts.list allows at most 20 a page; locations.list at most 100. The most pages read before the connect stops and says so.</summary>
    private const int AccountPageSize = 20;
    private const int LocationPageSize = 100;
    private const int MostPages = 10;

    public string Platform => SocialAccountPlatforms.GoogleBusiness;

    public bool UsesPkce => true;

    /// <summary>Why the connect cannot start: the Google OAuth client YouTube uses is not set. Null when it is.</summary>
    public string? Missing()
    {
        var missing = new List<string>();
        if (options.ClientId is null) missing.Add(YouTubeOptions.ClientIdVariable);
        if (options.ClientSecret is null) missing.Add(YouTubeOptions.ClientSecretVariable);
        return missing.Count == 0
            ? null
            : $"Google Business Profile is not configured: it signs in through GeekSocial's Google OAuth client, and {string.Join(", ", missing)} {(missing.Count == 1 ? "is" : "are")} not set.";
    }

    /// <summary>Whether <paramref name="id"/> is a location's v4 name, <c>accounts/{digits}/locations/{digits}</c>, as an account is stored.</summary>
    public static bool IsLocationName(string? id) => id is not null && LocationName().IsMatch(id);

    public Result<Uri> AuthorizationUrl(string state, Uri redirectUri, string? codeChallenge)
    {
        if (Missing() is { } missing)
            return Result<Uri>.Failure(missing, SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(state))
            return Result<Uri>.Failure("A state value is required.", SocialFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(codeChallenge))
            return Result<Uri>.Failure("A PKCE challenge is required.", SocialFailureCodes.InvalidRequest);
        if (!IsRedirect(redirectUri))
            return Result<Uri>.Failure("The redirect address must be an absolute https address.", SocialFailureCodes.InvalidRequest);

        var query = string.Join('&', new[]
        {
            Pair("client_id", options.ClientId!),
            Pair("redirect_uri", redirectUri.ToString()),
            Pair("response_type", "code"),
            Pair("scope", Scope),
            Pair("access_type", "offline"),
            Pair("prompt", "consent"),
            Pair("state", state),
            Pair("code_challenge", codeChallenge),
            Pair("code_challenge_method", "S256"),
        });
        return Result<Uri>.Success(new Uri($"{YouTubeChannelConnector.AuthorizationEndpoint}?{query}"));
    }

    public async Task<Result<ConnectOffers>> ExchangeAsync(string code, Uri redirectUri, string? codeVerifier, CancellationToken ct)
    {
        if (Missing() is { } missing)
            return Result<ConnectOffers>.Failure(missing, SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(code))
            return Result<ConnectOffers>.Failure("Google sent no code.", SocialFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(codeVerifier))
            return Result<ConnectOffers>.Failure("The PKCE verifier is required.", SocialFailureCodes.InvalidRequest);

        var exchanged = await google.TokenAsync(new[]
        {
            new KeyValuePair<string, string>("code", code),
            new("client_id", options.ClientId!),
            new("client_secret", options.ClientSecret!),
            new("redirect_uri", redirectUri.ToString()),
            new("grant_type", "authorization_code"),
            new("code_verifier", codeVerifier),
        }, ct).ConfigureAwait(false);
        if (!exchanged.IsSuccess)
            return Result<ConnectOffers>.Failure($"Google did not accept the sign-in. {exchanged.Error}", exchanged.ErrorCode!);

        var accessToken = AccessTokenFrom(exchanged.Value);
        if (!accessToken.IsSuccess)
            return Result<ConnectOffers>.Failure(accessToken.Error!, accessToken.ErrorCode!);

        // Google lets the person untick a scope on its screen and names what was granted in the token answer.
        if (StringOf(exchanged.Value, "scope") is { } granted
            && !granted.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(Scope, StringComparer.Ordinal))
        {
            return Result<ConnectOffers>.Failure(
                "The Google sign-in did not grant permission to manage the Business Profile, so nothing was connected. Connect again and allow it.",
                SocialFailureCodes.Forbidden);
        }

        var refreshToken = RefreshTokenFrom(exchanged.Value);
        if (!refreshToken.IsSuccess)
            return Result<ConnectOffers>.Failure(refreshToken.Error!, refreshToken.ErrorCode!);

        var accounts = await AccountsAsync(accessToken.Value!, ct).ConfigureAwait(false);
        if (!accounts.IsSuccess)
            return Result<ConnectOffers>.Failure(accounts.Error!, accounts.ErrorCode!);
        if (accounts.Value!.Count == 0)
        {
            return Result<ConnectOffers>.Failure(
                "Google lists no Business Profile account for this Google login, so nothing was connected. Sign in with a Google account that owns or manages the Business Profile.",
                SocialFailureCodes.Forbidden);
        }

        var offers = new List<ConnectOffer>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var account in accounts.Value)
        {
            var locations = await LocationsAsync(account, accessToken.Value!, ct).ConfigureAwait(false);
            if (!locations.IsSuccess)
                return Result<ConnectOffers>.Failure(locations.Error!, locations.ErrorCode!);

            foreach (var (locationId, title) in locations.Value!)
            {
                if (!seen.Add(locationId)) continue;
                offers.Add(new ConnectOffer(Platform, $"{account}/locations/{locationId}", title, accessToken.Value!, refreshToken.Value));
            }
        }

        if (offers.Count == 0)
        {
            return Result<ConnectOffers>.Failure(
                "Google lists no Business Profile location for this Google login, so nothing was connected. Sign in with a Google account that owns or manages the location.",
                SocialFailureCodes.Forbidden);
        }

        return Result<ConnectOffers>.Success(new ConnectOffers(offers, []));
    }

    /// <summary>
    /// Trades the refresh token for a new access token at Google's token endpoint, as <see cref="YouTubeChannelConnector.RenewAsync"/>
    /// does: <c>invalid_grant</c> is token_invalid, a wrong client id or secret is not_configured, and a new refresh token is kept when
    /// Google answers one.
    /// </summary>
    public async Task<Result<RenewedTokens>> RenewAsync(SocialToken refreshToken, CancellationToken ct)
    {
        if (Missing() is { } missing)
            return Result<RenewedTokens>.Failure(missing, SocialFailureCodes.NotConfigured);

        var traded = await google.TokenAsync(new[]
        {
            new KeyValuePair<string, string>("client_id", options.ClientId!),
            new("client_secret", options.ClientSecret!),
            new("refresh_token", refreshToken.Reveal()),
            new("grant_type", "refresh_token"),
        }, ct).ConfigureAwait(false);
        if (!traded.IsSuccess)
            return Result<RenewedTokens>.Failure($"Google did not renew the Business Profile's sign-in. {traded.Error}", traded.ErrorCode!);

        var accessToken = AccessTokenFrom(traded.Value);
        if (!accessToken.IsSuccess)
            return Result<RenewedTokens>.Failure(accessToken.Error!, accessToken.ErrorCode!);

        SocialToken? renewedRefresh = null;
        if (StringOf(traded.Value, "refresh_token") is not null)
        {
            var read = RefreshTokenFrom(traded.Value);
            if (!read.IsSuccess)
                return Result<RenewedTokens>.Failure(read.Error!, read.ErrorCode!);
            renewedRefresh = read.Value;
        }

        return Result<RenewedTokens>.Success(new RenewedTokens(accessToken.Value!, renewedRefresh));
    }

    /// <summary>Revokes a token at Google's revocation endpoint, which removes every scope the person granted this Google OAuth client.</summary>
    public async Task<Result<bool>> RevokeAsync(SocialToken token, CancellationToken ct)
    {
        var revoked = await google.RevokeAsync(token, ct).ConfigureAwait(false);
        return revoked.IsSuccess
            ? Result<bool>.Success(true)
            : Result<bool>.Failure($"Google did not confirm Geek-Social-v2's access was withdrawn. {revoked.Error}", revoked.ErrorCode!);
    }

    /// <summary>The accounts the login owns or manages, as their names (<c>accounts/{digits}</c>), read page by page.</summary>
    private async Task<Result<List<string>>> AccountsAsync(SocialToken token, CancellationToken ct)
    {
        var accounts = new List<string>();
        string? pageToken = null;
        for (var page = 0; page < MostPages; page++)
        {
            var path = $"v1/accounts?pageSize={AccountPageSize.ToString(CultureInfo.InvariantCulture)}"
                + (pageToken is null ? string.Empty : $"&pageToken={Uri.EscapeDataString(pageToken)}");
            var answer = await business.GetAsync(GoogleBusinessClient.Address(GoogleBusinessClient.AccountManagementHost, path), token, ct).ConfigureAwait(false);
            if (!answer.IsSuccess)
                return Result<List<string>>.Failure(Refused("list the Business Profile accounts", answer), answer.ErrorCode!);

            // A login with no account may come back with no list at all; that is an empty list, said by the caller.
            if (answer.Value.ValueKind != JsonValueKind.Object)
                return Result<List<string>>.Failure("Google answered the account list without a list.", SocialFailureCodes.PlatformRejected);
            if (answer.Value.TryGetProperty("accounts", out var items))
            {
                if (items.ValueKind != JsonValueKind.Array)
                    return Result<List<string>>.Failure("Google answered the account list without a list.", SocialFailureCodes.PlatformRejected);
                foreach (var item in items.EnumerateArray())
                {
                    var name = StringOf(item, "name");
                    if (name is null || !AccountName().IsMatch(name))
                        return Result<List<string>>.Failure("Google listed a Business Profile account without a name it could be read by.", SocialFailureCodes.PlatformRejected);
                    if (!accounts.Contains(name, StringComparer.Ordinal)) accounts.Add(name);
                }
            }

            pageToken = StringOf(answer.Value, "nextPageToken");
            if (pageToken is null)
                return Result<List<string>>.Success(accounts);
        }

        return Result<List<string>>.Failure(
            $"This Google login reaches more than {MostPages * AccountPageSize} Business Profile accounts; Geek-Social-v2 stopped reading the list, so none was connected.",
            SocialFailureCodes.InvalidRequest);
    }

    /// <summary>An account's locations, as (location id, name to show), read page by page. The name is the title, with the town when Google gives it.</summary>
    private async Task<Result<List<(string Id, string Title)>>> LocationsAsync(string account, SocialToken token, CancellationToken ct)
    {
        var locations = new List<(string Id, string Title)>();
        string? pageToken = null;
        for (var page = 0; page < MostPages; page++)
        {
            var path = $"v1/{account}/locations?readMask=name,title,storefrontAddress&pageSize={LocationPageSize.ToString(CultureInfo.InvariantCulture)}"
                + (pageToken is null ? string.Empty : $"&pageToken={Uri.EscapeDataString(pageToken)}");
            var answer = await business.GetAsync(GoogleBusinessClient.Address(GoogleBusinessClient.BusinessInformationHost, path), token, ct).ConfigureAwait(false);
            if (!answer.IsSuccess)
                return Result<List<(string, string)>>.Failure(Refused("list the Business Profile's locations", answer), answer.ErrorCode!);

            if (answer.Value.ValueKind != JsonValueKind.Object)
                return Result<List<(string, string)>>.Failure("Google answered the location list without a list.", SocialFailureCodes.PlatformRejected);
            if (answer.Value.TryGetProperty("locations", out var items))
            {
                if (items.ValueKind != JsonValueKind.Array)
                    return Result<List<(string, string)>>.Failure("Google answered the location list without a list.", SocialFailureCodes.PlatformRejected);
                foreach (var item in items.EnumerateArray())
                {
                    var name = StringOf(item, "name");
                    var match = name is null ? Match.Empty : LocationOnly().Match(name);
                    if (!match.Success)
                        return Result<List<(string, string)>>.Failure("Google listed a location without a name it could be read by.", SocialFailureCodes.PlatformRejected);
                    var title = StringOf(item, "title");
                    if (title is null)
                    {
                        return Result<List<(string, string)>>.Failure(
                            $"Google described location {match.Groups[1].Value} without its business name, so nothing was connected.", SocialFailureCodes.PlatformRejected);
                    }

                    var town = item.TryGetProperty("storefrontAddress", out var address) ? StringOf(address, "locality") : null;
                    locations.Add((match.Groups[1].Value, town is null ? title.Trim() : $"{title.Trim()} ({town.Trim()})"));
                }
            }

            pageToken = StringOf(answer.Value, "nextPageToken");
            if (pageToken is null)
                return Result<List<(string, string)>>.Success(locations);
        }

        return Result<List<(string, string)>>.Failure(
            $"A Business Profile account of this login has more than {MostPages * LocationPageSize} locations; Geek-Social-v2 stopped reading the list, so none was connected.",
            SocialFailureCodes.InvalidRequest);
    }

    /// <summary>
    /// Why Google refused a listing, in words that say what to do: an API not enabled, or a quota of 0, which is what a project gets until
    /// Google approves its Business Profile API access. Google's own fixed word is kept at the end.
    /// </summary>
    internal static string Refused<T>(string what, Result<T> answer) => answer.ErrorCode switch
    {
        SocialFailureCodes.NotConfigured =>
            $"Google would not {what}: the Business Profile APIs are not enabled in GeekSocial's Google Cloud project, the project GEEK_SOCIAL_YOUTUBE_CLIENT_ID belongs to. Nothing was connected. {answer.Error}",
        SocialFailureCodes.RateLimited =>
            $"Google would not {what} because of the project's quota. Until Google approves Business Profile API access for GeekSocial's Google Cloud project its quota is 0, and every call is refused this way. Nothing was connected. {answer.Error}",
        _ => $"Google would not {what}. Nothing was connected. {answer.Error}",
    };

    private Result<SocialToken> AccessTokenFrom(JsonElement answer)
    {
        var accessToken = StringOf(answer, "access_token");
        if (accessToken is null)
            return Result<SocialToken>.Failure("Google accepted the sign-in and returned no access token.", SocialFailureCodes.PlatformRejected);

        if (SecondsOf(answer, "expires_in") is not { } seconds)
            return Result<SocialToken>.Failure("Google returned an access token without saying how long it lasts.", SocialFailureCodes.PlatformRejected);

        return Result<SocialToken>.Success(new SocialToken(accessToken, clock.GetUtcNow().UtcDateTime.AddSeconds(seconds)));
    }

    private Result<SocialToken> RefreshTokenFrom(JsonElement answer)
    {
        var refreshToken = StringOf(answer, "refresh_token");
        if (refreshToken is null)
        {
            return Result<SocialToken>.Failure(
                "Google returned no lasting permission (refresh token) for this sign-in, so nothing was connected. Remove Geek-Social-v2's access in your Google account settings and connect again.",
                SocialFailureCodes.PlatformRejected);
        }

        DateTime? expiresAt = SecondsOf(answer, "refresh_token_expires_in") is { } seconds
            ? clock.GetUtcNow().UtcDateTime.AddSeconds(seconds)
            : null;
        return Result<SocialToken>.Success(new SocialToken(refreshToken, expiresAt));
    }

    [GeneratedRegex(@"\Aaccounts/[0-9]{1,32}\z")]
    private static partial Regex AccountName();

    [GeneratedRegex(@"\Alocations/([0-9]{1,32})\z")]
    private static partial Regex LocationOnly();

    [GeneratedRegex(@"\Aaccounts/[0-9]{1,32}/locations/[0-9]{1,32}\z")]
    private static partial Regex LocationName();
}

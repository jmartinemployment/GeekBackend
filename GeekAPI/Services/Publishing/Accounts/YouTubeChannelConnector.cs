using System.Globalization;
using System.Text.Json;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using static GeekAPI.Services.Publishing.Accounts.PlatformAnswers;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// Connects the YouTube channels a Google login owns, copied from GeekSocial's <c>YouTubeAccountConnector</c> (its exchange, its
/// channel listing, <c>TradeAsync</c> and its revoke) and changed for Geek-Social-v2:
/// <list type="bullet">
/// <item>Every channel the login owns is offered, and the person picks which to connect. GeekSocial stored them all, and its uploader
/// refuses a login that owns more than one; here a login with several channels still connects the one the person chose.</item>
/// <item>The access token is kept beside the refresh token, with its expiry, and is renewed from the refresh token when it runs out.
/// GeekSocial kept only the refresh token and traded it on every call.</item>
/// <item>The sign-in uses PKCE (S256), which Google's web-server guide recommends.</item>
/// </list>
/// The scope is GeekSocial's, <c>youtube.force-ssl</c>, which the first real connect (2026-12-01) proved lists the channel. It also
/// reaches comments; the publishing-only pair (<c>youtube.upload</c> with <c>youtube.readonly</c>) is not on the Google app's consent
/// screen today, so moving to it is left to the console.
/// </summary>
public sealed class YouTubeChannelConnector(YouTubeOptions options, YouTubeClient google, TimeProvider clock)
    : IPlatformConnector, IPlatformTokenRenewer, IPlatformAccessRevoker
{
    public static readonly Uri AuthorizationEndpoint = new("https://accounts.google.com/o/oauth2/v2/auth");

    /// <summary>Channels asked for per page (channels.list allows 0 to 50), and the most pages read before the connect stops and says so.</summary>
    private const int PageSize = 50;
    private const int MostPages = 4;

    public string Platform => SocialAccountPlatforms.YouTube;

    public bool UsesPkce => true;

    public string? Missing() => options.Missing();

    public Result<Uri> AuthorizationUrl(string state, Uri redirectUri, string? codeChallenge)
    {
        if (options.Missing() is { } missing)
            return Result<Uri>.Failure(missing, SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(state))
            return Result<Uri>.Failure("A state value is required.", SocialFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(codeChallenge))
            return Result<Uri>.Failure("A PKCE challenge is required.", SocialFailureCodes.InvalidRequest);
        if (!IsRedirect(redirectUri))
            return Result<Uri>.Failure("The redirect address must be an absolute https address.", SocialFailureCodes.InvalidRequest);

        // prompt=consent: without it Google returns a refresh token only on a login's first authorization.
        var query = string.Join('&', new[]
        {
            Pair("client_id", options.ClientId!),
            Pair("redirect_uri", redirectUri.ToString()),
            Pair("response_type", "code"),
            Pair("scope", YouTubeOptions.Scope),
            Pair("access_type", "offline"),
            Pair("prompt", "consent"),
            Pair("state", state),
            Pair("code_challenge", codeChallenge),
            Pair("code_challenge_method", "S256"),
        });
        return Result<Uri>.Success(new Uri($"{AuthorizationEndpoint}?{query}"));
    }

    public async Task<Result<ConnectOffers>> ExchangeAsync(string code, Uri redirectUri, string? codeVerifier, CancellationToken ct)
    {
        if (options.Missing() is { } missing)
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
            && !granted.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(YouTubeOptions.Scope, StringComparer.Ordinal))
        {
            return Result<ConnectOffers>.Failure(
                "The Google sign-in did not grant permission to manage the YouTube channel's videos, so no channel was connected. Connect again and allow it.",
                SocialFailureCodes.Forbidden);
        }

        var refreshToken = RefreshTokenFrom(exchanged.Value);
        if (!refreshToken.IsSuccess)
            return Result<ConnectOffers>.Failure(refreshToken.Error!, refreshToken.ErrorCode!);

        var channels = await OwnedChannelsAsync(accessToken.Value!, ct).ConfigureAwait(false);
        if (!channels.IsSuccess)
            return Result<ConnectOffers>.Failure(channels.Error!, channels.ErrorCode!);
        if (channels.Value!.Count == 0)
        {
            return Result<ConnectOffers>.Failure(
                "Google lists no YouTube channel for this Google login, so nothing was connected. Sign in with the Google account that owns the channel.",
                SocialFailureCodes.Forbidden);
        }

        var offers = channels.Value
            .Select(channel => new ConnectOffer(Platform, channel.Id, channel.Title, accessToken.Value!, refreshToken.Value))
            .ToList();
        return Result<ConnectOffers>.Success(new ConnectOffers(offers, []));
    }

    /// <summary>
    /// Trades the refresh token for a new access token at Google's token endpoint (<c>grant_type=refresh_token</c>). A refresh token
    /// Google no longer accepts (<c>invalid_grant</c>) is token_invalid; a wrong client id or secret is not_configured, the operator's
    /// to fix. Google answers a new refresh token only sometimes; when it does, it is kept.
    /// </summary>
    public async Task<Result<RenewedTokens>> RenewAsync(SocialToken refreshToken, CancellationToken ct)
    {
        if (options.Missing() is { } missing)
            return Result<RenewedTokens>.Failure(missing, SocialFailureCodes.NotConfigured);

        var traded = await google.TokenAsync(new[]
        {
            new KeyValuePair<string, string>("client_id", options.ClientId!),
            new("client_secret", options.ClientSecret!),
            new("refresh_token", refreshToken.Reveal()),
            new("grant_type", "refresh_token"),
        }, ct).ConfigureAwait(false);
        if (!traded.IsSuccess)
            return Result<RenewedTokens>.Failure($"Google did not renew the channel's sign-in. {traded.Error}", traded.ErrorCode!);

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

    /// <summary>
    /// Revokes a token at <c>https://oauth2.googleapis.com/revoke</c>, the token in the form body; Google says revocation removes every
    /// scope the person granted this project. One attempt; a 200 is Google's confirmation.
    /// </summary>
    public async Task<Result<bool>> RevokeAsync(SocialToken token, CancellationToken ct)
    {
        var revoked = await google.RevokeAsync(token, ct).ConfigureAwait(false);
        return revoked.IsSuccess
            ? Result<bool>.Success(true)
            : Result<bool>.Failure($"Google did not confirm Geek-Social-v2's access was withdrawn. {revoked.Error}", revoked.ErrorCode!);
    }

    private Result<SocialToken> AccessTokenFrom(JsonElement answer)
    {
        var accessToken = StringOf(answer, "access_token");
        if (accessToken is null)
            return Result<SocialToken>.Failure("Google accepted the sign-in and returned no access token.", SocialFailureCodes.PlatformRejected);

        if (SecondsOf(answer, "expires_in") is not { } seconds)
            return Result<SocialToken>.Failure("Google returned an access token without saying how long it lasts.", SocialFailureCodes.PlatformRejected);

        return Result<SocialToken>.Success(new SocialToken(accessToken, clock.GetUtcNow().UtcDateTime.AddSeconds(seconds)));
    }

    /// <summary>
    /// The refresh token, with the expiry Google gives it in <c>refresh_token_expires_in</c> when it gives one (time-based access);
    /// otherwise none, because a refresh token ends by disuse or revocation, not on a date.
    /// </summary>
    private Result<SocialToken> RefreshTokenFrom(JsonElement answer)
    {
        var refreshToken = StringOf(answer, "refresh_token");
        if (refreshToken is null)
        {
            return Result<SocialToken>.Failure(
                "Google returned no lasting permission (refresh token) for this sign-in, so no channel was connected. Remove Geek-Social-v2's access in your Google account settings and connect again.",
                SocialFailureCodes.PlatformRejected);
        }

        DateTime? expiresAt = SecondsOf(answer, "refresh_token_expires_in") is { } seconds
            ? clock.GetUtcNow().UtcDateTime.AddSeconds(seconds)
            : null;
        return Result<SocialToken>.Success(new SocialToken(refreshToken, expiresAt));
    }

    /// <summary>The channels the login owns, as (id, title), read page by page with <c>pageToken</c>.</summary>
    private async Task<Result<List<(string Id, string Title)>>> OwnedChannelsAsync(SocialToken accessToken, CancellationToken ct)
    {
        var channels = new List<(string Id, string Title)>();
        string? pageToken = null;
        for (var page = 0; page < MostPages; page++)
        {
            var path = $"channels?part=snippet&mine=true&maxResults={PageSize.ToString(CultureInfo.InvariantCulture)}"
                + (pageToken is null ? string.Empty : $"&pageToken={Uri.EscapeDataString(pageToken)}");
            var answer = await google.GetAsync(path, accessToken, ct).ConfigureAwait(false);
            if (!answer.IsSuccess)
                return Result<List<(string, string)>>.Failure($"YouTube did not list this login's channels. {answer.Error}", answer.ErrorCode!);

            // A login with no channel may come back with no items list at all; that is an empty list, said by the caller.
            if (answer.Value.ValueKind != JsonValueKind.Object)
                return Result<List<(string, string)>>.Failure("YouTube answered the channel list without a list.", SocialFailureCodes.PlatformRejected);

            if (answer.Value.TryGetProperty("items", out var items))
            {
                if (items.ValueKind != JsonValueKind.Array)
                    return Result<List<(string, string)>>.Failure("YouTube answered the channel list without a list.", SocialFailureCodes.PlatformRejected);

                foreach (var item in items.EnumerateArray())
                {
                    var id = StringOf(item, "id");
                    if (id is null)
                        return Result<List<(string, string)>>.Failure("YouTube listed a channel without its id.", SocialFailureCodes.PlatformRejected);

                    var title = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("snippet", out var snippet)
                        ? StringOf(snippet, "title")
                        : null;
                    if (title is null)
                    {
                        return Result<List<(string, string)>>.Failure(
                            $"YouTube described channel {id} without its title, so no channel was connected.", SocialFailureCodes.PlatformRejected);
                    }

                    if (!channels.Any(c => c.Id == id))
                        channels.Add((id, title));
                }
            }

            pageToken = StringOf(answer.Value, "nextPageToken");
            if (pageToken is null)
                return Result<List<(string, string)>>.Success(channels);
        }

        return Result<List<(string, string)>>.Failure(
            $"This Google login owns more than {MostPages * PageSize} YouTube channels; Geek-Social-v2 stopped reading the list, so none was connected.",
            SocialFailureCodes.InvalidRequest);
    }
}

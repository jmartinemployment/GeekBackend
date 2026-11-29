using System.Globalization;
using System.Text.Json;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Connector;

/// <summary>
/// Connects the YouTube channels a Google login owns. The person signs in on Google's own screen
/// (<c>https://accounts.google.com/o/oauth2/v2/auth</c>), the code is traded at <c>https://oauth2.googleapis.com/token</c>,
/// and the channels are read from <c>GET /youtube/v3/channels?part=snippet&amp;mine=true</c> ("only return channels owned
/// by the authenticated user"), each named by <c>snippet.title</c>.
/// </summary>
/// <remarks>
/// What is stored as each channel's token is Google's refresh token, not the access token. Google's access token lasts as
/// long as its <c>expires_in</c> says (the guide's example is 3,920 seconds), so a stored access token would be dead within
/// the hour; the refresh token lasts until it goes unused for six months, is revoked, or is the oldest past Google's
/// per-login limit. Every call to YouTube first trades it for an access token, which is used once and never stored. The
/// request asks for <c>access_type=offline</c>, which is what makes Google return a refresh token, and <c>prompt=consent</c>,
/// because without it Google returns a refresh token only on the first authorization.
/// <para>
/// Not proven against Google: no Google Cloud project with an OAuth client for GeekSocial exists yet. Each step follows
/// Google's OAuth web-server guide, the YouTube authentication guide, and the channels and channels.list pages as read on
/// 2026-11-29. The first real connect settles what they leave open: whether <c>youtube.force-ssl</c> is enough for
/// channels.list, and which channel <c>mine=true</c> returns for a login with several (brand) channels.
/// </para>
/// </remarks>
public sealed class YouTubeAccountConnector : ISocialAccountConnector, ISocialWebhookRemover, ISocialAccessRevoker
{
    public static readonly Uri AuthorizationEndpoint = new("https://accounts.google.com/o/oauth2/v2/auth");

    /// <summary>Channels asked for per page (channels.list allows 0 to 50), and the most pages read before the connect stops and says so.</summary>
    private const int PageSize = 50;
    private const int MostPages = 4;

    private readonly YouTubeOptions _options;
    private readonly YouTubeClient _google;
    private readonly TimeProvider _clock;

    public YouTubeAccountConnector(YouTubeOptions options, YouTubeClient google, TimeProvider clock)
    {
        _options = options;
        _google = google;
        _clock = clock;
    }

    public string Platform => SocialPlatforms.YouTube;

    public Result<Uri> BuildAuthorizationUrl(string state, Uri redirectUri)
    {
        if (_options.Missing() is { } missing)
            return Result<Uri>.Failure(missing, SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(state))
            return Result<Uri>.Failure("A state value is required.", SocialFailureCodes.InvalidRequest);
        if (!redirectUri.IsAbsoluteUri || redirectUri.Scheme != Uri.UriSchemeHttps && !redirectUri.IsLoopback)
            return Result<Uri>.Failure("The redirect address must be an absolute https address.", SocialFailureCodes.InvalidRequest);

        var query = string.Join('&', new[]
        {
            Pair("client_id", _options.ClientId!),
            Pair("redirect_uri", redirectUri.ToString()),
            Pair("response_type", "code"),
            Pair("scope", YouTubeOptions.Scope),
            Pair("access_type", "offline"),
            Pair("prompt", "consent"),
            Pair("state", state),
        });
        return Result<Uri>.Success(new Uri($"{AuthorizationEndpoint}?{query}"));
    }

    public async Task<Result<SocialConnection>> ExchangeAuthorizationCodeAsync(string code, Uri redirectUri, CancellationToken ct = default)
    {
        if (_options.Missing() is { } missing)
            return Result<SocialConnection>.Failure(missing, SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(code))
            return Result<SocialConnection>.Failure("Google sent no code.", SocialFailureCodes.InvalidRequest);

        var exchanged = await _google.TokenAsync(new[]
        {
            new KeyValuePair<string, string>("code", code),
            new("client_id", _options.ClientId!),
            new("client_secret", _options.ClientSecret!),
            new("redirect_uri", redirectUri.ToString()),
            new("grant_type", "authorization_code"),
        }, ct).ConfigureAwait(false);
        if (!exchanged.IsSuccess)
            return Result<SocialConnection>.Failure($"Google did not accept the sign-in. {exchanged.Error}", exchanged.ErrorCode!);

        var accessToken = AccessTokenFrom(exchanged.Value);
        if (!accessToken.IsSuccess)
            return Result<SocialConnection>.Failure(accessToken.Error!, accessToken.ErrorCode!);

        // Google lets the person untick a scope on its screen and names what was granted in the token answer. Without
        // this one nothing can be posted or answered, so the connect is refused here with that said.
        if (StringOf(exchanged.Value, "scope") is { } granted
            && !granted.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(YouTubeOptions.Scope, StringComparer.Ordinal))
            return Result<SocialConnection>.Failure(
                "The Google sign-in did not grant permission to manage the YouTube channel's videos and comments, so no channel was connected. Connect again and allow it.",
                SocialFailureCodes.Forbidden);

        var refreshToken = RefreshTokenFrom(exchanged.Value);
        if (!refreshToken.IsSuccess)
            return Result<SocialConnection>.Failure(refreshToken.Error!, refreshToken.ErrorCode!);

        var channels = await OwnedChannelsAsync(accessToken.Value!, ct).ConfigureAwait(false);
        if (!channels.IsSuccess)
            return Result<SocialConnection>.Failure(channels.Error!, channels.ErrorCode!);
        if (channels.Value!.Count == 0)
            return Result<SocialConnection>.Failure(
                "Google lists no YouTube channel for this Google login, so nothing was connected. Sign in with the Google account that owns the channel.",
                SocialFailureCodes.Forbidden);

        var connection = new SocialConnection();
        foreach (var (channelId, title) in channels.Value)
        {
            connection.Accounts.Add(new SocialConnectedAccount
            {
                Platform = SocialPlatforms.YouTube,
                PlatformAccountId = channelId,
                DisplayName = title,
                Token = refreshToken.Value!,
            });
        }

        return Result<SocialConnection>.Success(connection);
    }

    /// <summary>
    /// The stored token is Google's refresh token, which Google does not renew: each call trades it for an access token
    /// instead. It is used until Google stops accepting it (invalid_grant), and then the channel asks to be reconnected.
    /// </summary>
    public Task<Result<SocialToken>> RefreshTokenAsync(SocialToken token, CancellationToken ct = default) =>
        Task.FromResult(Result<SocialToken>.Failure(
            "Google's refresh token is not renewed; each YouTube call trades it for a short-lived access token, and the channel is reconnected when Google stops accepting it.",
            SocialFailureCodes.NotSupported));

    /// <summary>Proves the stored refresh token by trading it for an access token and listing the login's channel (1 quota unit).</summary>
    public async Task<Result<SocialTokenStatus>> GetTokenStatusAsync(SocialToken token, CancellationToken ct = default)
    {
        var traded = await TradeAsync(token, ct).ConfigureAwait(false);
        if (!traded.IsSuccess)
            return Result<SocialTokenStatus>.Failure(traded.Error!, traded.ErrorCode!);

        var (accessToken, scopes) = traded.Value;
        var answer = await _google.GetAsync("channels?part=id&mine=true&maxResults=1", accessToken, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return Result<SocialTokenStatus>.Failure($"YouTube did not accept the token. {answer.Error}", answer.ErrorCode!);

        return Result<SocialTokenStatus>.Success(new SocialTokenStatus { IsValid = true, ExpiresAt = token.ExpiresAt, GrantedScopes = scopes });
    }

    /// <summary>
    /// Nothing is subscribed. YouTube's push (WebSub) announces uploads and title or description changes only, never a
    /// comment, so there is no comment event to subscribe to. The answer says so (Active false).
    /// </summary>
    public Task<Result<SocialWebhookSubscription>> EnsureWebhookSubscriptionAsync(
        SocialAccount account, SocialToken token, Uri callbackUrl, CancellationToken ct = default) =>
        Task.FromResult(account.Platform == SocialPlatforms.YouTube
            ? Result<SocialWebhookSubscription>.Success(new SocialWebhookSubscription { Active = false, Fields = new List<string>() })
            : Result<SocialWebhookSubscription>.Failure("This connector serves YouTube channels only.", SocialFailureCodes.InvalidRequest));

    /// <summary>Nothing was ever subscribed (see <see cref="EnsureWebhookSubscriptionAsync"/>), so there is nothing for YouTube to stop sending and nothing is sent.</summary>
    public Task<Result<bool>> RemoveWebhookSubscriptionAsync(SocialAccount account, SocialToken token, CancellationToken ct = default) =>
        Task.FromResult(account.Platform == SocialPlatforms.YouTube
            ? Result<bool>.Success(false)
            : Result<bool>.Failure("This connector serves YouTube channels only.", SocialFailureCodes.InvalidRequest));

    /// <summary>
    /// Revokes the stored refresh token at <c>https://oauth2.googleapis.com/revoke</c>, which takes an access or a refresh
    /// token; Google says revocation removes every scope the person granted this project.
    /// The token travels in the form body (Google's Node.js example), never in the address, though the guide's other
    /// examples put it in the query. One attempt; a 200 is Google's confirmation.
    /// </summary>
    public async Task<Result<bool>> RevokeAccessAsync(SocialToken token, CancellationToken ct = default)
    {
        var revoked = await _google.RevokeAsync(token, ct).ConfigureAwait(false);
        return revoked.IsSuccess
            ? Result<bool>.Success(true)
            : Result<bool>.Failure($"Google did not confirm GeekSocial's access was withdrawn. {revoked.Error}", revoked.ErrorCode!);
    }

    /// <summary>
    /// Trades the stored refresh token for an access token at Google's token endpoint (<c>grant_type=refresh_token</c>).
    /// The access token is for this call only. A refused refresh token (<c>invalid_grant</c>) is token_invalid.
    /// </summary>
    public async Task<Result<(SocialToken AccessToken, List<string> Scopes)>> TradeAsync(SocialToken refreshToken, CancellationToken ct = default)
    {
        if (_options.Missing() is { } missing)
            return Result<(SocialToken, List<string>)>.Failure(missing, SocialFailureCodes.NotConfigured);

        var traded = await _google.TokenAsync(new[]
        {
            new KeyValuePair<string, string>("client_id", _options.ClientId!),
            new("client_secret", _options.ClientSecret!),
            new("refresh_token", refreshToken.Reveal()),
            new("grant_type", "refresh_token"),
        }, ct).ConfigureAwait(false);
        if (!traded.IsSuccess)
            return Result<(SocialToken, List<string>)>.Failure($"Google did not accept the channel's sign-in. {traded.Error}", traded.ErrorCode!);

        var accessToken = AccessTokenFrom(traded.Value);
        if (!accessToken.IsSuccess)
            return Result<(SocialToken, List<string>)>.Failure(accessToken.Error!, accessToken.ErrorCode!);

        var scopes = StringOf(traded.Value, "scope") is { } granted
            ? granted.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList()
            : new List<string>();
        return Result<(SocialToken, List<string>)>.Success((accessToken.Value!, scopes));
    }

    private Result<SocialToken> AccessTokenFrom(JsonElement answer)
    {
        var accessToken = StringOf(answer, "access_token");
        if (accessToken is null)
            return Result<SocialToken>.Failure("Google accepted the sign-in and returned no access token.", SocialFailureCodes.PlatformRejected);

        if (SecondsOf(answer, "expires_in") is not { } seconds)
            return Result<SocialToken>.Failure("Google returned an access token without saying how long it lasts.", SocialFailureCodes.PlatformRejected);

        return Result<SocialToken>.Success(new SocialToken(accessToken, _clock.GetUtcNow().UtcDateTime.AddSeconds(seconds)));
    }

    /// <summary>
    /// The refresh token, with the expiry Google gives it in <c>refresh_token_expires_in</c> when it gives one (time-based
    /// access); otherwise none, because a refresh token ends by disuse or revocation, not on a date.
    /// </summary>
    private Result<SocialToken> RefreshTokenFrom(JsonElement answer)
    {
        var refreshToken = StringOf(answer, "refresh_token");
        if (refreshToken is null)
            return Result<SocialToken>.Failure(
                "Google returned no lasting permission (refresh token) for this sign-in, so no channel was connected. Remove GeekSocial's access in your Google account settings and connect again.",
                SocialFailureCodes.PlatformRejected);

        DateTime? expiresAt = SecondsOf(answer, "refresh_token_expires_in") is { } seconds
            ? _clock.GetUtcNow().UtcDateTime.AddSeconds(seconds)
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
            var answer = await _google.GetAsync(path, accessToken, ct).ConfigureAwait(false);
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
                        return Result<List<(string, string)>>.Failure(
                            $"YouTube described channel {id} without its title, so no channel was connected.", SocialFailureCodes.PlatformRejected);

                    if (!channels.Any(c => c.Id == id))
                        channels.Add((id, title));
                }
            }

            pageToken = StringOf(answer.Value, "nextPageToken");
            if (pageToken is null)
                return Result<List<(string, string)>>.Success(channels);
        }

        return Result<List<(string, string)>>.Failure(
            $"This Google login owns more than {MostPages * PageSize} YouTube channels; GeekSocial stopped reading the list, so none was connected.",
            SocialFailureCodes.InvalidRequest);
    }

    private static long? SecondsOf(JsonElement answer, string name) =>
        answer.ValueKind == JsonValueKind.Object
        && answer.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var seconds) && seconds > 0
            ? seconds
            : null;

    private static string Pair(string name, string value) => $"{Uri.EscapeDataString(name)}={Uri.EscapeDataString(value)}";

    private static string? StringOf(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}

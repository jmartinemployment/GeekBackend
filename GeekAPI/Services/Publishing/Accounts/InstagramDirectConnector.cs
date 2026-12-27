using System.Text.Json;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// Connects an Instagram Creator or Business account directly via Meta's Instagram API with Instagram Login
/// (no Facebook Page required): authorizes on <c>www.instagram.com/oauth/authorize</c> with
/// <c>instagram_business_basic</c> and <c>instagram_business_content_publish</c>, exchanges the authorization
/// code on <c>api.instagram.com/oauth/access_token</c>, upgrades it to a 60-day long-lived token via
/// <c>ig_exchange_token</c>, reads <c>/v21.0/me?fields=user_id,username,name</c>, and automatically renews
/// the token via <c>ig_refresh_token</c>.
/// </summary>
public sealed class InstagramDirectConnector(InstagramDirectOptions options, InstagramDirectClient instagram, TimeProvider clock)
    : IPlatformConnector, IPlatformTokenRenewer
{
    public static readonly IReadOnlyList<string> Scopes =
        ["instagram_business_basic", "instagram_business_content_publish"];

    private const int DefaultLongLivedSeconds = 60 * 24 * 60 * 60;

    public string Platform => SocialAccountPlatforms.InstagramDirect;

    public bool UsesPkce => false;

    public string? Missing() => options.Missing();

    public Result<Uri> AuthorizationUrl(string state, Uri redirectUri, string? codeChallenge)
    {
        if (Missing() is { } missing)
            return Result<Uri>.Failure(missing, SocialFailureCodes.NotConfigured);

        var query = string.Join("&", new[]
        {
            "enable_fb_login=0",
            "force_authentication=1",
            $"client_id={Uri.EscapeDataString(options.AppId!)}",
            $"redirect_uri={Uri.EscapeDataString(redirectUri.AbsoluteUri)}",
            "response_type=code",
            $"scope={Uri.EscapeDataString(string.Join(",", Scopes))}",
            $"state={Uri.EscapeDataString(state)}",
        });
        return Result<Uri>.Success(new Uri($"https://www.instagram.com/oauth/authorize?{query}"));
    }

    public async Task<Result<ConnectOffers>> ExchangeAsync(string code, Uri redirectUri, string? codeVerifier, CancellationToken ct)
    {
        if (Missing() is { } missing)
            return Result<ConnectOffers>.Failure(missing, SocialFailureCodes.NotConfigured);

        // Instagram appends "#_" to some redirect codes; trim defensively if a client forwarded it.
        var cleanCode = code.Trim().TrimEnd('_').TrimEnd('#');

        var traded = await instagram.PostFormAsync(
            InstagramDirectClient.ApiAddress("oauth/access_token"),
            [
                new KeyValuePair<string, string>("client_id", options.AppId!),
                new KeyValuePair<string, string>("client_secret", options.AppSecret!),
                new KeyValuePair<string, string>("grant_type", "authorization_code"),
                new KeyValuePair<string, string>("redirect_uri", redirectUri.AbsoluteUri),
                new KeyValuePair<string, string>("code", cleanCode),
            ],
            outcomeMayBeUnknown: false,
            ct).ConfigureAwait(false);
        if (!traded.IsSuccess)
            return Result<ConnectOffers>.Failure(traded.Error!, traded.ErrorCode!);

        var shortToken = StringOf(traded.Value, "access_token");
        if (shortToken is null)
            return Result<ConnectOffers>.Failure("Instagram answered the sign-in with no access token.", SocialFailureCodes.PlatformUnavailable);

        var exchanged = await instagram.GetAsync(
            InstagramDirectClient.GraphAddress(
                $"access_token?grant_type=ig_exchange_token&client_secret={Uri.EscapeDataString(options.AppSecret!)}&access_token={Uri.EscapeDataString(shortToken)}"),
            ct).ConfigureAwait(false);
        if (!exchanged.IsSuccess)
            return Result<ConnectOffers>.Failure(exchanged.Error!, exchanged.ErrorCode!);

        var longTokenText = StringOf(exchanged.Value, "access_token");
        if (longTokenText is null)
            return Result<ConnectOffers>.Failure("Instagram did not return a long-lived access token.", SocialFailureCodes.PlatformUnavailable);

        var expiresIn = IntOf(exchanged.Value, "expires_in") ?? DefaultLongLivedSeconds;
        var expiresAt = clock.GetUtcNow().UtcDateTime.AddSeconds(Math.Max(60, expiresIn));
        var longToken = new SocialToken(longTokenText, expiresAt);

        var me = await instagram.GetAsync(
            InstagramDirectClient.Versioned($"me?fields=user_id,id,username,name&access_token={Uri.EscapeDataString(longTokenText)}"),
            ct).ConfigureAwait(false);
        if (!me.IsSuccess)
            return Result<ConnectOffers>.Failure(me.Error!, me.ErrorCode!);

        // Prefer user_id (the Instagram Professional Account ID used for /{ig-user-id}/media publishing),
        // falling back to id or user_id from the initial token exchange.
        var accountId = IdOf(me.Value, "user_id") ?? IdOf(me.Value, "id") ?? IdOf(traded.Value, "user_id");
        if (accountId is null)
            return Result<ConnectOffers>.Failure("Instagram did not return an account id.", SocialFailureCodes.PlatformUnavailable);

        var username = StringOf(me.Value, "username");
        var name = StringOf(me.Value, "name");
        var displayName = !string.IsNullOrWhiteSpace(username)
            ? $"@{username.Trim().TrimStart('@')}"
            : !string.IsNullOrWhiteSpace(name)
                ? name.Trim()
                : $"Instagram ({accountId})";

        var offer = new ConnectOffer(
            Platform: SocialAccountPlatforms.InstagramDirect,
            PlatformAccountId: accountId,
            DisplayName: displayName,
            AccessToken: longToken,
            RefreshToken: longToken,
            PlatformUserId: accountId);

        return Result<ConnectOffers>.Success(new ConnectOffers([offer], []));
    }

    public async Task<Result<RenewedTokens>> RenewAsync(SocialToken refreshToken, CancellationToken ct)
    {
        if (Missing() is { } missing)
            return Result<RenewedTokens>.Failure(missing, SocialFailureCodes.NotConfigured);

        var refreshed = await instagram.GetAsync(
            InstagramDirectClient.GraphAddress(
                $"refresh_access_token?grant_type=ig_refresh_token&access_token={Uri.EscapeDataString(refreshToken.Reveal())}"),
            ct).ConfigureAwait(false);
        if (!refreshed.IsSuccess)
            return Result<RenewedTokens>.Failure(refreshed.Error!, refreshed.ErrorCode!);

        var tokenText = StringOf(refreshed.Value, "access_token");
        if (tokenText is null)
            return Result<RenewedTokens>.Failure("Instagram answered token renewal with no access token.", SocialFailureCodes.PlatformUnavailable);

        var expiresIn = IntOf(refreshed.Value, "expires_in") ?? DefaultLongLivedSeconds;
        var expiresAt = clock.GetUtcNow().UtcDateTime.AddSeconds(Math.Max(60, expiresIn));
        var renewed = new SocialToken(tokenText, expiresAt);
        return Result<RenewedTokens>.Success(new RenewedTokens(renewed, renewed));
    }

    private static string? StringOf(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var prop)
        && prop.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(prop.GetString())
            ? prop.GetString()!.Trim()
            : null;

    private static string? IdOf(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String when !string.IsNullOrWhiteSpace(prop.GetString()) => prop.GetString()!.Trim(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null,
        };
    }

    private static int? IntOf(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt32(out var value)
            ? value
            : null;
}

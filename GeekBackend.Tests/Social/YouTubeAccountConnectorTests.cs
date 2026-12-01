using System.Net;
using GeekAPI.Services.Social.Connector;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Models.Social;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Connecting YouTube channels, against the answers Google's pages document: the sign-in address (offline access and a
/// fresh consent, so a refresh token comes back), the code exchange (secret in the form body only), the scope the token
/// answer grants, the channels the login owns and their titles, the refresh token kept as the channel's token and traded
/// for an access token on each call, and every failure named by its status and Google's fixed error word, never by the
/// text Google wrote beside it.
/// </summary>
public class YouTubeAccountConnectorTests
{
    private const string ClientId = "YT-CLIENT.apps.googleusercontent.com";
    private const string ClientSecret = "PRIVATE-YT-SECRET";
    private const string AccessToken = "PRIVATE-YT-ACCESS";
    private const string RefreshToken = "PRIVATE-YT-REFRESH";
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 18, 0, 0, TimeSpan.Zero);
    private static readonly Uri Redirect = new("https://geek-social.geekatyourspot.com/connect/youtube/callback");

    private static YouTubeOptions Options(bool configured = true) => YouTubeOptions.From(name => !configured ? null : name switch
    {
        YouTubeOptions.ClientIdVariable => ClientId,
        YouTubeOptions.ClientSecretVariable => ClientSecret,
        _ => null,
    });

    private sealed record Call(HttpMethod Method, string Address, string? Body, string? Auth);

    private sealed class Recorder : HttpMessageHandler
    {
        public List<Call> Calls { get; } = new();
        public required Func<HttpRequestMessage, HttpResponseMessage> Respond { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Calls.Add(new Call(request.Method, request.RequestUri!.ToString(), body, request.Headers.Authorization?.ToString()));
            return Respond(request);
        }
    }

    private const string Granted =
        """{"access_token":"PRIVATE-YT-ACCESS","expires_in":3920,"token_type":"Bearer","scope":"https://www.googleapis.com/auth/youtube.force-ssl","refresh_token":"PRIVATE-YT-REFRESH"}""";

    private const string OneChannel =
        """{"kind":"youtube#channelListResponse","items":[{"kind":"youtube#channel","id":"UC111","snippet":{"title":"Geek At Your Spot","description":"x"}}]}""";

    private static Recorder Google(
        string token = Granted,
        HttpStatusCode tokenStatus = HttpStatusCode.OK,
        Func<string, HttpResponseMessage>? channels = null) => new()
    {
        Respond = request =>
        {
            var address = request.RequestUri!;
            if (address.Host == "oauth2.googleapis.com" && address.AbsolutePath == "/token")
                return ScriptedModelHandler.Json(tokenStatus, token);
            if (address.Host == "www.googleapis.com" && address.AbsolutePath == "/youtube/v3/channels")
                return channels?.Invoke(address.Query) ?? ScriptedModelHandler.Json(HttpStatusCode.OK, OneChannel);

            throw new InvalidOperationException($"Unexpected call {request.Method} {request.RequestUri}");
        },
    };

    private static YouTubeAccountConnector Connector(Recorder handler, bool configured = true) =>
        new(Options(configured),
            new YouTubeClient(new HttpClient(handler) { BaseAddress = new Uri("https://www.googleapis.com/") }),
            new MetaEngagementReaderTests.FixedClock(Now));

    private static Recorder NoCall() => new() { Respond = r => throw new InvalidOperationException($"No call expected: {r.RequestUri}") };

    private static List<Call> ChannelCalls(Recorder google) =>
        google.Calls.Where(c => c.Address.StartsWith("https://www.googleapis.com/youtube/v3/channels", StringComparison.Ordinal)).ToList();

    [Fact]
    public void The_sign_in_address_is_Googles_asking_for_offline_access_and_a_fresh_consent_with_no_secret()
    {
        var url = Connector(NoCall()).BuildAuthorizationUrl("STATE1", Redirect);

        Assert.True(url.IsSuccess, url.Error);
        var address = url.Value!.AbsoluteUri;
        Assert.StartsWith("https://accounts.google.com/o/oauth2/v2/auth?", address, StringComparison.Ordinal);
        Assert.Contains($"client_id={Uri.EscapeDataString(ClientId)}", address, StringComparison.Ordinal);
        Assert.Contains($"redirect_uri={Uri.EscapeDataString(Redirect.ToString())}", address, StringComparison.Ordinal);
        Assert.Contains("response_type=code", address, StringComparison.Ordinal);
        Assert.Contains($"scope={Uri.EscapeDataString(YouTubeOptions.Scope)}", address, StringComparison.Ordinal);
        Assert.Contains("access_type=offline", address, StringComparison.Ordinal);
        Assert.Contains("prompt=consent", address, StringComparison.Ordinal);
        Assert.Contains("state=STATE1", address, StringComparison.Ordinal);
        Assert.DoesNotContain(ClientSecret, address, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_the_apps_settings_nothing_starts_and_the_missing_variables_are_named()
    {
        var url = Connector(NoCall(), configured: false).BuildAuthorizationUrl("STATE1", Redirect);

        Assert.Equal(SocialFailureCodes.NotConfigured, url.ErrorCode);
        Assert.Contains(YouTubeOptions.ClientIdVariable, url.Error, StringComparison.Ordinal);
        Assert.Contains(YouTubeOptions.ClientSecretVariable, url.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_apps_settings_no_code_is_exchanged()
    {
        var connected = await Connector(NoCall(), configured: false).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.NotConfigured, connected.ErrorCode);
    }

    [Fact]
    public void A_plain_http_redirect_or_a_missing_state_is_refused()
    {
        Assert.Equal(SocialFailureCodes.InvalidRequest,
            Connector(NoCall()).BuildAuthorizationUrl("STATE1", new Uri("http://geek-social.geekatyourspot.com/callback")).ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, Connector(NoCall()).BuildAuthorizationUrl(" ", Redirect).ErrorCode);
    }

    [Fact]
    public async Task The_code_is_exchanged_with_the_secret_in_the_form_and_each_owned_channel_is_stored_with_the_refresh_token()
    {
        var google = Google();

        var connected = await Connector(google).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connected.IsSuccess, connected.Error);
        var exchange = google.Calls[0];
        Assert.Equal(HttpMethod.Post, exchange.Method);
        Assert.Equal("https://oauth2.googleapis.com/token", exchange.Address);
        Assert.Contains("code=CODE1", exchange.Body, StringComparison.Ordinal);
        Assert.Contains($"client_secret={ClientSecret}", exchange.Body, StringComparison.Ordinal);
        Assert.Contains("grant_type=authorization_code", exchange.Body, StringComparison.Ordinal);
        Assert.Contains($"redirect_uri={Uri.EscapeDataString(Redirect.ToString())}", exchange.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(ClientSecret, exchange.Address, StringComparison.Ordinal);

        var list = Assert.Single(ChannelCalls(google));
        Assert.Contains("part=snippet", list.Address, StringComparison.Ordinal);
        Assert.Contains("mine=true", list.Address, StringComparison.Ordinal);
        Assert.Equal($"Bearer {AccessToken}", list.Auth);
        Assert.DoesNotContain(AccessToken, list.Address, StringComparison.Ordinal);

        var channel = Assert.Single(connected.Value!.Accounts);
        Assert.Equal(SocialPlatforms.YouTube, channel.Platform);
        Assert.Equal("UC111", channel.PlatformAccountId);
        Assert.Equal("Geek At Your Spot", channel.DisplayName);
        Assert.Equal(RefreshToken, channel.Token.Reveal());
        Assert.Null(channel.Token.ExpiresAt);
        Assert.Empty(connected.Value.Notices);
        Assert.Null(connected.Value.BusinessId);
    }

    [Fact]
    public async Task A_refresh_token_Google_gives_a_lifetime_carries_that_expiry()
    {
        var google = Google(token: """{"access_token":"PRIVATE-YT-ACCESS","expires_in":3920,"scope":"https://www.googleapis.com/auth/youtube.force-ssl","refresh_token":"PRIVATE-YT-REFRESH","refresh_token_expires_in":604800}""");

        var connected = await Connector(google).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connected.IsSuccess, connected.Error);
        Assert.Equal(Now.UtcDateTime.AddDays(7), Assert.Single(connected.Value!.Accounts).Token.ExpiresAt);
    }

    [Fact]
    public async Task A_sign_in_that_did_not_grant_the_YouTube_scope_connects_nothing_and_says_so()
    {
        var google = Google(token: """{"access_token":"PRIVATE-YT-ACCESS","expires_in":3920,"scope":"openid","refresh_token":"PRIVATE-YT-REFRESH"}""");

        var connected = await Connector(google).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.Forbidden, connected.ErrorCode);
        Assert.Contains("YouTube channel's videos and comments", connected.Error, StringComparison.Ordinal);
        Assert.Empty(ChannelCalls(google));
    }

    [Fact]
    public async Task A_sign_in_without_a_refresh_token_connects_nothing_and_says_so()
    {
        var google = Google(token: """{"access_token":"PRIVATE-YT-ACCESS","expires_in":3920,"scope":"https://www.googleapis.com/auth/youtube.force-ssl"}""");

        var connected = await Connector(google).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformRejected, connected.ErrorCode);
        Assert.Contains("refresh token", connected.Error, StringComparison.Ordinal);
        Assert.Empty(ChannelCalls(google));
    }

    [Theory]
    [InlineData("""{"expires_in":3920,"refresh_token":"PRIVATE-YT-REFRESH"}""")]
    [InlineData("""{"access_token":"PRIVATE-YT-ACCESS","refresh_token":"PRIVATE-YT-REFRESH"}""")]
    [InlineData("""{"access_token":"PRIVATE-YT-ACCESS","expires_in":0,"refresh_token":"PRIVATE-YT-REFRESH"}""")]
    public async Task A_token_answer_without_an_access_token_or_its_lifetime_is_refused(string token)
    {
        var connected = await Connector(Google(token: token)).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformRejected, connected.ErrorCode);
    }

    [Theory]
    [InlineData("""{"kind":"youtube#channelListResponse","items":[]}""")]
    [InlineData("""{"kind":"youtube#channelListResponse","pageInfo":{"totalResults":0,"resultsPerPage":50}}""")]
    public async Task A_Google_login_with_no_channel_connects_nothing_and_says_so(string list)
    {
        var connected = await Connector(Google(channels: _ => ScriptedModelHandler.Json(HttpStatusCode.OK, list)))
            .ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.Forbidden, connected.ErrorCode);
        Assert.Contains("no YouTube channel", connected.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"items":[{"id":"UC111"}]}""")]
    [InlineData("""{"items":[{"id":"UC111","snippet":{"title":" "}}]}""")]
    [InlineData("""{"items":[{"snippet":{"title":"No id"}}]}""")]
    [InlineData("""{"items":"UC111"}""")]
    public async Task A_channel_without_its_id_or_title_stops_the_connect(string list)
    {
        var connected = await Connector(Google(channels: _ => ScriptedModelHandler.Json(HttpStatusCode.OK, list)))
            .ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformRejected, connected.ErrorCode);
    }

    [Fact]
    public async Task Every_page_of_channels_is_read_and_each_channel_is_stored_once()
    {
        var google = Google(channels: query => query.Contains("pageToken=NEXT1", StringComparison.Ordinal)
            ? ScriptedModelHandler.Json(HttpStatusCode.OK, """{"items":[{"id":"UC222","snippet":{"title":"Second"}},{"id":"UC111","snippet":{"title":"Geek At Your Spot"}}]}""")
            : ScriptedModelHandler.Json(HttpStatusCode.OK, """{"nextPageToken":"NEXT1","items":[{"id":"UC111","snippet":{"title":"Geek At Your Spot"}}]}"""));

        var connected = await Connector(google).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connected.IsSuccess, connected.Error);
        Assert.Equal(2, ChannelCalls(google).Count);
        Assert.Equal(new[] { "UC111", "UC222" }, connected.Value!.Accounts.Select(a => a.PlatformAccountId));
        Assert.All(connected.Value.Accounts, a => Assert.Equal(RefreshToken, a.Token.Reveal()));
    }

    [Fact]
    public async Task A_login_with_more_channels_than_GeekSocial_reads_connects_nothing_and_says_so()
    {
        var page = 0;
        var google = Google(channels: _ =>
        {
            page++;
            return ScriptedModelHandler.Json(HttpStatusCode.OK, $$$"""{"nextPageToken":"P{{{page}}}","items":[{"id":"UC{{{page}}}","snippet":{"title":"Channel {{{page}}}"}}]}""");
        });

        var connected = await Connector(google).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.InvalidRequest, connected.ErrorCode);
        Assert.Equal(4, ChannelCalls(google).Count);
    }

    [Fact]
    public async Task A_refused_code_is_named_by_status_and_Googles_error_word_and_never_by_its_description()
    {
        var google = Google(
            token: """{"error":"invalid_grant","error_description":"PRIVATE Bad Request for jane@example.com"}""",
            tokenStatus: HttpStatusCode.BadRequest);

        var connected = await Connector(google).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.TokenInvalid, connected.ErrorCode);
        Assert.Contains("HTTP 400, invalid_grant", connected.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", connected.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("jane", connected.Error, StringComparison.Ordinal);
        Assert.Empty(ChannelCalls(google));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "quotaExceeded", SocialFailureCodes.RateLimited)]
    [InlineData(HttpStatusCode.Forbidden, "insufficientPermissions", SocialFailureCodes.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized, "youtubeSignupRequired", SocialFailureCodes.TokenInvalid)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "backendError", SocialFailureCodes.PlatformUnavailable)]
    public async Task A_refused_channel_list_is_named_by_status_and_reason_and_never_by_Googles_message(HttpStatusCode status, string reason, string code)
    {
        var google = Google(channels: _ => ScriptedModelHandler.Json(status,
            $$$"""{"error":{"code":{{{(int)status}}},"message":"PRIVATE text about jane","errors":[{"message":"PRIVATE","domain":"youtube","reason":"{{{reason}}}"}]}}"""));

        var connected = await Connector(google).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(code, connected.ErrorCode);
        Assert.Contains($"HTTP {(int)status}, {reason}", connected.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", connected.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("jane", connected.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reason_that_is_not_a_plain_word_is_not_repeated()
    {
        var google = Google(channels: _ => ScriptedModelHandler.Json(HttpStatusCode.Forbidden,
            """{"error":{"errors":[{"reason":"PRIVATE jane@example.com"}]}}"""));

        var connected = await Connector(google).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.Forbidden, connected.ErrorCode);
        Assert.Contains("(HTTP 403)", connected.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", connected.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unreachable_Google_is_platform_unavailable()
    {
        var google = new Recorder { Respond = _ => throw new HttpRequestException("no route") };

        var connected = await Connector(google).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformUnavailable, connected.ErrorCode);
    }

    [Fact]
    public async Task The_refresh_token_is_not_renewed()
    {
        var renewed = await Connector(NoCall()).RefreshTokenAsync(new SocialToken(RefreshToken));

        Assert.Equal(SocialFailureCodes.NotSupported, renewed.ErrorCode);
    }

    [Fact]
    public async Task The_token_status_trades_the_refresh_token_in_the_form_body_and_lists_the_channel_with_the_access_token()
    {
        var google = Google(token: """{"access_token":"PRIVATE-YT-ACCESS","expires_in":3599,"scope":"https://www.googleapis.com/auth/youtube.force-ssl","token_type":"Bearer"}""");
        var stored = new SocialToken(RefreshToken, Now.UtcDateTime.AddDays(3));

        var status = await Connector(google).GetTokenStatusAsync(stored);

        Assert.True(status.IsSuccess, status.Error);
        Assert.True(status.Value!.IsValid);
        Assert.Equal(stored.ExpiresAt, status.Value.ExpiresAt);
        Assert.Equal(new[] { YouTubeOptions.Scope }, status.Value.GrantedScopes);

        var trade = google.Calls[0];
        Assert.Equal("https://oauth2.googleapis.com/token", trade.Address);
        Assert.Contains($"refresh_token={RefreshToken}", trade.Body, StringComparison.Ordinal);
        Assert.Contains("grant_type=refresh_token", trade.Body, StringComparison.Ordinal);
        Assert.Contains($"client_secret={ClientSecret}", trade.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(RefreshToken, trade.Address, StringComparison.Ordinal);

        var list = Assert.Single(ChannelCalls(google));
        Assert.Contains("part=id", list.Address, StringComparison.Ordinal);
        Assert.Equal($"Bearer {AccessToken}", list.Auth);
    }

    [Fact]
    public async Task A_refresh_token_Google_no_longer_accepts_is_token_invalid()
    {
        var google = Google(token: """{"error":"invalid_grant","error_description":"Token has been expired or revoked."}""", tokenStatus: HttpStatusCode.BadRequest);

        var status = await Connector(google).GetTokenStatusAsync(new SocialToken(RefreshToken));

        Assert.Equal(SocialFailureCodes.TokenInvalid, status.ErrorCode);
        Assert.Contains("invalid_grant", status.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("revoked", status.Error, StringComparison.Ordinal);
        Assert.Empty(ChannelCalls(google));
    }

    [Fact]
    public async Task Nothing_is_subscribed_or_removed_for_a_channel_and_another_platforms_account_is_refused()
    {
        var connector = Connector(NoCall());
        var channel = new SocialAccount { Platform = SocialPlatforms.YouTube, PlatformAccountId = "UC111" };
        var token = new SocialToken(RefreshToken);

        var subscribed = await connector.EnsureWebhookSubscriptionAsync(channel, token, new Uri("https://api.test/api/social/webhooks/youtube"));
        var removed = await connector.RemoveWebhookSubscriptionAsync(channel, token);

        Assert.True(subscribed.IsSuccess, subscribed.Error);
        Assert.False(subscribed.Value!.Active);
        Assert.True(removed.IsSuccess, removed.Error);
        Assert.False(removed.Value, "nothing was subscribed, so nothing is claimed as YouTube's confirmation");

        var facebook = new SocialAccount { Platform = SocialPlatforms.Facebook, PlatformAccountId = "PAGE1" };
        Assert.Equal(SocialFailureCodes.InvalidRequest, (await connector.EnsureWebhookSubscriptionAsync(facebook, token, new Uri("https://api.test/x"))).ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, (await connector.RemoveWebhookSubscriptionAsync(facebook, token)).ErrorCode);
    }

    [Fact]
    public async Task Withdrawing_access_revokes_the_refresh_token_at_Google_with_the_token_in_the_form_body()
    {
        var google = new Recorder { Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) };

        var revoked = await Connector(google).RevokeAccessAsync(new SocialToken(RefreshToken));

        Assert.True(revoked.IsSuccess, revoked.Error);
        var call = Assert.Single(google.Calls);
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal("https://oauth2.googleapis.com/revoke", call.Address);
        Assert.Equal($"token={RefreshToken}", call.Body);
    }

    [Fact]
    public async Task A_revocation_Google_refuses_is_reported_with_its_status_and_word_and_never_its_text()
    {
        var google = new Recorder
        {
            Respond = _ => ScriptedModelHandler.Json(HttpStatusCode.BadRequest, """{"error":"invalid_token","error_description":"PRIVATE Token expired or revoked"}"""),
        };

        var revoked = await Connector(google).RevokeAccessAsync(new SocialToken(RefreshToken));

        Assert.False(revoked.IsSuccess);
        Assert.Contains("Google did not confirm", revoked.Error, StringComparison.Ordinal);
        Assert.Contains("HTTP 400, invalid_token", revoked.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", revoked.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Googles_error_words_and_statuses_map_to_failure_codes()
    {
        Assert.Equal(SocialFailureCodes.TokenInvalid, YouTubeClient.CodeFor(HttpStatusCode.BadRequest, "invalid_grant"));
        // GeekSocial's own client id or secret being wrong is the operator's to fix: no channel is asked to reconnect for it.
        Assert.Equal(SocialFailureCodes.NotConfigured, YouTubeClient.CodeFor(HttpStatusCode.Unauthorized, "invalid_client"));
        Assert.Equal(SocialFailureCodes.NotConfigured, YouTubeClient.CodeFor(HttpStatusCode.BadRequest, "unauthorized_client"));
        Assert.Equal(SocialFailureCodes.TokenInvalid, YouTubeClient.CodeFor(HttpStatusCode.Unauthorized));
        Assert.Equal(SocialFailureCodes.PlatformRejected, YouTubeClient.CodeFor(HttpStatusCode.BadRequest));
        Assert.Equal(SocialFailureCodes.NotFound, YouTubeClient.CodeFor(HttpStatusCode.NotFound));
        Assert.Equal(SocialFailureCodes.RateLimited, YouTubeClient.CodeFor(HttpStatusCode.TooManyRequests));
    }
}

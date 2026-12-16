using System.Net;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using static GeekBackend.Tests.Repurposing.PlatformTestKit;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// Geek-Social-v2's connectors, adapted from GeekSocial's connector tests: each asks only for what publishing needs, sends the app's
/// secret in a form body and never in an address, offers every account the login reaches so the person can choose, keeps LinkedIn's
/// refresh token when LinkedIn returns one, lets a Google login with several channels connect, and lists Meta's Pages from
/// /me/accounts with no business. Every failure is named by its status and the platform's fixed word, never by its text.
/// </summary>
public sealed class RepurposingConnectorsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 18, 0, 0, TimeSpan.Zero);
    private static readonly Clock FixedClock = new(Now);

    // ----- YouTube -----

    private static readonly Uri YouTubeRedirect = new($"{AppUrl}/connect/youtube/callback");

    private const string Granted =
        """{"access_token":"PRIVATE-YT-ACCESS","expires_in":3600,"token_type":"Bearer","scope":"https://www.googleapis.com/auth/youtube.force-ssl","refresh_token":"PRIVATE-YT-REFRESH"}""";

    private const string OneChannel = """{"items":[{"id":"UC111","snippet":{"title":"Geek At Your Spot"}}]}""";

    private static Recorder Google(string token = Granted, HttpStatusCode tokenStatus = HttpStatusCode.OK, string channels = OneChannel,
        HttpStatusCode revokeStatus = HttpStatusCode.OK, string revokeBody = "") => new(request =>
    {
        var address = request.RequestUri!;
        if (address.Host == "oauth2.googleapis.com" && address.AbsolutePath == "/token")
            return Json(tokenStatus, token);
        if (address.Host == "oauth2.googleapis.com" && address.AbsolutePath == "/revoke")
            return Json(revokeStatus, revokeBody);
        if (address.AbsolutePath == "/youtube/v3/channels")
            return Json(HttpStatusCode.OK, channels);
        throw new InvalidOperationException($"Unexpected call {request.Method} {request.RequestUri}");
    });

    private static YouTubeChannelConnector YouTube(Recorder handler, bool configured = true) => new(
        configured ? Configured().YouTube : YouTubeOptions.From(_ => null),
        new YouTubeClient(new HttpClient(handler) { BaseAddress = new Uri("https://www.googleapis.com/") }),
        FixedClock);

    [Fact]
    public void Googles_sign_in_asks_for_offline_access_a_fresh_consent_and_a_PKCE_challenge_and_carries_no_secret()
    {
        var url = YouTube(Recorder.Never()).AuthorizationUrl("STATE1", YouTubeRedirect, "CHALLENGE1");

        Assert.True(url.IsSuccess, url.Error);
        var address = url.Value!.AbsoluteUri;
        Assert.StartsWith("https://accounts.google.com/o/oauth2/v2/auth?", address, StringComparison.Ordinal);
        Assert.Contains("access_type=offline", address, StringComparison.Ordinal);
        Assert.Contains("prompt=consent", address, StringComparison.Ordinal);
        Assert.Contains("code_challenge=CHALLENGE1", address, StringComparison.Ordinal);
        Assert.Contains("code_challenge_method=S256", address, StringComparison.Ordinal);
        Assert.Contains($"scope={Uri.EscapeDataString(YouTubeOptions.Scope)}", address, StringComparison.Ordinal);
        Assert.Contains($"redirect_uri={Uri.EscapeDataString(YouTubeRedirect.ToString())}", address, StringComparison.Ordinal);
        Assert.DoesNotContain(GoogleSecret, address, StringComparison.Ordinal);
        Assert.Equal(SocialFailureCodes.InvalidRequest, YouTube(Recorder.Never()).AuthorizationUrl("STATE1", YouTubeRedirect, null).ErrorCode);
    }

    [Fact]
    public async Task Without_Googles_app_nothing_starts_or_is_exchanged_and_the_variables_are_named()
    {
        var connector = YouTube(Recorder.Never(), configured: false);

        var url = connector.AuthorizationUrl("STATE1", YouTubeRedirect, "C");
        var exchanged = await connector.ExchangeAsync("CODE1", YouTubeRedirect, "V", default);

        Assert.Equal(SocialFailureCodes.NotConfigured, url.ErrorCode);
        Assert.Contains(YouTubeOptions.ClientIdVariable, url.Error, StringComparison.Ordinal);
        Assert.Equal(SocialFailureCodes.NotConfigured, exchanged.ErrorCode);
        Assert.Contains(YouTubeOptions.ClientIdVariable, connector.Missing(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_code_and_verifier_are_traded_in_the_form_and_each_channel_is_offered_with_the_access_and_refresh_tokens()
    {
        var google = Google();

        var exchanged = await YouTube(google).ExchangeAsync("CODE1", YouTubeRedirect, "VERIFIER1", default);

        Assert.True(exchanged.IsSuccess, exchanged.Error);
        var trade = google.Calls[0];
        Assert.Equal("https://oauth2.googleapis.com/token", trade.Address);
        Assert.Contains("code=CODE1", trade.Body, StringComparison.Ordinal);
        Assert.Contains("code_verifier=VERIFIER1", trade.Body, StringComparison.Ordinal);
        Assert.Contains($"client_secret={GoogleSecret}", trade.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(GoogleSecret, trade.Address, StringComparison.Ordinal);
        var list = google.Calls[1];
        Assert.Equal("Bearer PRIVATE-YT-ACCESS", list.Auth);
        Assert.DoesNotContain("PRIVATE", list.Address, StringComparison.Ordinal);

        var offer = Assert.Single(exchanged.Value!.Offers);
        Assert.Equal(("youtube", "UC111", "Geek At Your Spot"), (offer.Platform, offer.PlatformAccountId, offer.DisplayName));
        Assert.Equal("PRIVATE-YT-ACCESS", offer.AccessToken.Reveal());
        Assert.Equal(Now.UtcDateTime.AddSeconds(3600), offer.AccessToken.ExpiresAt);
        Assert.Equal("PRIVATE-YT-REFRESH", offer.RefreshToken!.Reveal());
        Assert.Null(offer.RefreshToken.ExpiresAt);
    }

    [Fact]
    public async Task A_login_that_owns_several_channels_offers_each_so_the_person_can_pick_one()
    {
        var google = Google(channels: """{"items":[{"id":"UC111","snippet":{"title":"Main"}},{"id":"UC222","snippet":{"title":"Brand"}}]}""");

        var exchanged = await YouTube(google).ExchangeAsync("CODE1", YouTubeRedirect, "V", default);

        Assert.True(exchanged.IsSuccess, exchanged.Error);
        Assert.Equal(new[] { "UC111", "UC222" }, exchanged.Value!.Offers.Select(o => o.PlatformAccountId));
    }

    [Theory]
    [InlineData("""{"access_token":"PRIVATE-YT-ACCESS","expires_in":3600,"scope":"https://www.googleapis.com/auth/youtube.force-ssl"}""", SocialFailureCodes.PlatformRejected)]
    [InlineData("""{"access_token":"PRIVATE-YT-ACCESS","expires_in":3600,"scope":"openid","refresh_token":"PRIVATE-YT-REFRESH"}""", SocialFailureCodes.Forbidden)]
    [InlineData("""{"expires_in":3600,"refresh_token":"PRIVATE-YT-REFRESH"}""", SocialFailureCodes.PlatformRejected)]
    public async Task A_sign_in_without_a_refresh_token_the_scope_or_an_access_token_connects_nothing(string token, string code)
    {
        var exchanged = await YouTube(Google(token: token)).ExchangeAsync("CODE1", YouTubeRedirect, "V", default);

        Assert.Equal(code, exchanged.ErrorCode);
        Assert.DoesNotContain("PRIVATE", exchanged.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_login_with_no_channel_connects_nothing_and_says_so()
    {
        var exchanged = await YouTube(Google(channels: """{"items":[]}""")).ExchangeAsync("CODE1", YouTubeRedirect, "V", default);

        Assert.Equal(SocialFailureCodes.Forbidden, exchanged.ErrorCode);
        Assert.Contains("no YouTube channel", exchanged.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_code_is_named_by_status_and_Googles_word_and_never_its_description()
    {
        var exchanged = await YouTube(Google(token: """{"error":"invalid_grant","error_description":"PRIVATE Jane"}""", tokenStatus: HttpStatusCode.BadRequest))
            .ExchangeAsync("CODE1", YouTubeRedirect, "V", default);

        Assert.Equal(SocialFailureCodes.TokenInvalid, exchanged.ErrorCode);
        Assert.Contains("HTTP 400, invalid_grant", exchanged.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", exchanged.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Renewal_trades_the_refresh_token_in_the_form_body_for_a_new_access_token_with_its_expiry()
    {
        var google = Google(token: """{"access_token":"PRIVATE-YT-NEW","expires_in":3599,"scope":"https://www.googleapis.com/auth/youtube.force-ssl"}""");

        var renewed = await YouTube(google).RenewAsync(new SocialToken("PRIVATE-YT-REFRESH"), default);

        Assert.True(renewed.IsSuccess, renewed.Error);
        Assert.Equal("PRIVATE-YT-NEW", renewed.Value!.AccessToken.Reveal());
        Assert.Equal(Now.UtcDateTime.AddSeconds(3599), renewed.Value.AccessToken.ExpiresAt);
        Assert.Null(renewed.Value.RefreshToken);
        var call = Assert.Single(google.Calls);
        Assert.Contains("grant_type=refresh_token", call.Body, StringComparison.Ordinal);
        Assert.Contains("refresh_token=PRIVATE-YT-REFRESH", call.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", call.Address, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("invalid_grant", SocialFailureCodes.TokenInvalid)]
    [InlineData("invalid_client", SocialFailureCodes.NotConfigured)]
    public async Task A_renewal_Google_refuses_is_named_so_only_a_lost_grant_reads_as_one(string word, string code)
    {
        var renewed = await YouTube(Google(token: $$"""{"error":"{{word}}"}""", tokenStatus: HttpStatusCode.BadRequest))
            .RenewAsync(new SocialToken("PRIVATE-YT-REFRESH"), default);

        Assert.Equal(code, renewed.ErrorCode);
        Assert.Contains(word, renewed.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Withdrawing_access_revokes_the_token_at_Google_in_the_form_body_and_a_refusal_is_named()
    {
        var google = Google();
        var revoked = await YouTube(google).RevokeAsync(new SocialToken("PRIVATE-YT-REFRESH"), default);

        Assert.True(revoked.IsSuccess, revoked.Error);
        var call = Assert.Single(google.Calls);
        Assert.Equal("https://oauth2.googleapis.com/revoke", call.Address);
        Assert.Contains("token=PRIVATE-YT-REFRESH", call.Body, StringComparison.Ordinal);

        var refused = await YouTube(Google(revokeStatus: HttpStatusCode.BadRequest, revokeBody: """{"error":"invalid_token"}"""))
            .RevokeAsync(new SocialToken("PRIVATE-YT-REFRESH"), default);
        Assert.False(refused.IsSuccess);
        Assert.Contains("Google did not confirm", refused.Error, StringComparison.Ordinal);
        Assert.Contains("HTTP 400, invalid_token", refused.Error, StringComparison.Ordinal);
    }

    // ----- LinkedIn Pages and profile -----

    private static readonly Uri PagesRedirect = new($"{AppUrl}/connect/linkedin/callback");

    private const string PagesToken =
        """{"access_token":"PRIVATE-LI-TOKEN","expires_in":5184000,"refresh_token":"PRIVATE-LI-REFRESH","refresh_token_expires_in":31536000,"scope":"rw_organization_admin,w_organization_social,r_organization_social_feed,w_organization_social_feed"}""";

    private const string TwoRoles =
        """{"elements":[{"role":"ADMINISTRATOR","state":"APPROVED","organization":"urn:li:organization:111"},{"role":"ADMINISTRATOR","state":"APPROVED","organizationTarget":"urn:li:organization:222"}]}""";

    private static Recorder LinkedIn(string token = PagesToken, HttpStatusCode tokenStatus = HttpStatusCode.OK, string roles = TwoRoles) => new(request =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/oauth/v2/accessToken")
            return Json(tokenStatus, token);
        if (path == "/rest/organizationAcls")
            return Json(HttpStatusCode.OK, roles);
        if (path.StartsWith("/rest/organizations/", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, $$"""{"localizedName":"Page {{path["/rest/organizations/".Length..]}}"}""");
        if (path == "/v2/userinfo")
            return Json(HttpStatusCode.OK, """{"sub":"782bbtaQ","name":"Jeff Martin"}""");
        throw new InvalidOperationException($"Unexpected call {request.Method} {request.RequestUri}");
    });

    private static LinkedInClient LinkedInClientOf(Recorder handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.linkedin.com/") });

    private static LinkedInPagesConnector Pages(Recorder handler) => new(Configured().LinkedInPages, LinkedInClientOf(handler), FixedClock);

    private static LinkedInProfileConnector Profile(Recorder handler) => new(Configured().LinkedInProfile, LinkedInClientOf(handler), FixedClock);

    [Fact]
    public void The_Pages_sign_in_asks_for_publishing_listing_and_comment_scopes()
    {
        var address = Pages(Recorder.Never()).AuthorizationUrl("STATE1", PagesRedirect, null).Value!.AbsoluteUri;

        Assert.StartsWith("https://www.linkedin.com/oauth/v2/authorization?", address, StringComparison.Ordinal);
        Assert.Contains("scope=w_organization_social%20rw_organization_admin%20r_organization_social_feed%20w_organization_social_feed&", address + "&", StringComparison.Ordinal);
        Assert.Contains($"client_id={LinkedInId}", address, StringComparison.Ordinal);
        Assert.DoesNotContain(LinkedInSecret, address, StringComparison.Ordinal);
    }

    [Fact]
    public void The_profile_sign_in_asks_who_the_person_is_and_for_posting_and_nothing_else()
    {
        var address = Profile(Recorder.Never()).AuthorizationUrl("STATE1", new Uri($"{AppUrl}/connect/linkedin-profile/callback"), null).Value!.AbsoluteUri;

        Assert.Contains("scope=openid%20profile%20w_member_social", address, StringComparison.Ordinal);
        Assert.Contains($"client_id={LinkedInMemberId}", address, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_administered_Page_is_offered_named_with_the_token_and_LinkedIns_refresh_token_and_its_expiry()
    {
        var linkedIn = LinkedIn();

        var exchanged = await Pages(linkedIn).ExchangeAsync("CODE1", PagesRedirect, null, default);

        Assert.True(exchanged.IsSuccess, exchanged.Error);
        Assert.Equal(new[] { ("111", "Page 111"), ("222", "Page 222") }, exchanged.Value!.Offers.Select(o => (o.PlatformAccountId, o.DisplayName)));
        Assert.All(exchanged.Value.Offers, offer =>
        {
            Assert.Equal(SocialAccountPlatforms.LinkedInOrganization, offer.Platform);
            Assert.Equal("PRIVATE-LI-TOKEN", offer.AccessToken.Reveal());
            Assert.Equal(Now.UtcDateTime.AddSeconds(5184000), offer.AccessToken.ExpiresAt);
            Assert.Equal("PRIVATE-LI-REFRESH", offer.RefreshToken!.Reveal());
            Assert.Equal(Now.UtcDateTime.AddSeconds(31536000), offer.RefreshToken.ExpiresAt);
        });
        Assert.Contains($"client_secret={LinkedInSecret}", linkedIn.Calls[0].Body, StringComparison.Ordinal);
        Assert.DoesNotContain(linkedIn.Calls, call => call.Address.Contains("PRIVATE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_LinkedIn_sign_in_without_a_refresh_token_offers_the_Page_with_none()
    {
        var exchanged = await Pages(LinkedIn(token: """{"access_token":"PRIVATE-LI-TOKEN","expires_in":5184000}""")).ExchangeAsync("CODE1", PagesRedirect, null, default);

        Assert.True(exchanged.IsSuccess, exchanged.Error);
        Assert.All(exchanged.Value!.Offers, offer => Assert.Null(offer.RefreshToken));
    }

    [Fact]
    public async Task A_Pages_sign_in_that_did_not_grant_a_publishing_scope_is_refused_with_it_named()
    {
        var exchanged = await Pages(LinkedIn(token: """{"access_token":"PRIVATE-LI-TOKEN","expires_in":5184000,"scope":"rw_organization_admin"}"""))
            .ExchangeAsync("CODE1", PagesRedirect, null, default);

        Assert.Equal(SocialFailureCodes.Forbidden, exchanged.ErrorCode);
        Assert.Contains("w_organization_social", exchanged.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Pages_sign_in_that_did_not_grant_the_comment_scopes_is_refused_with_both_named()
    {
        var exchanged = await Pages(LinkedIn(token: """{"access_token":"PRIVATE-LI-TOKEN","expires_in":5184000,"scope":"rw_organization_admin,w_organization_social"}"""))
            .ExchangeAsync("CODE1", PagesRedirect, null, default);

        Assert.Equal(SocialFailureCodes.Forbidden, exchanged.ErrorCode);
        Assert.Contains("r_organization_social_feed", exchanged.Error, StringComparison.Ordinal);
        Assert.Contains("w_organization_social_feed", exchanged.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_login_that_administers_no_Page_is_refused_and_says_so()
    {
        var exchanged = await Pages(LinkedIn(roles: """{"elements":[]}""")).ExchangeAsync("CODE1", PagesRedirect, null, default);

        Assert.Equal(SocialFailureCodes.Forbidden, exchanged.ErrorCode);
        Assert.Contains("no company Page", exchanged.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_profile_is_one_offer_with_its_id_name_token_and_refresh_token()
    {
        var exchanged = await Profile(LinkedIn(token: """{"access_token":"PRIVATE-LI-TOKEN","expires_in":5184000,"refresh_token":"PRIVATE-LI-REFRESH","scope":"openid,profile,w_member_social"}"""))
            .ExchangeAsync("CODE1", new Uri($"{AppUrl}/connect/linkedin-profile/callback"), null, default);

        Assert.True(exchanged.IsSuccess, exchanged.Error);
        var offer = Assert.Single(exchanged.Value!.Offers);
        Assert.Equal((SocialAccountPlatforms.LinkedInMember, "782bbtaQ", "Jeff Martin"), (offer.Platform, offer.PlatformAccountId, offer.DisplayName));
        Assert.Equal("PRIVATE-LI-REFRESH", offer.RefreshToken!.Reveal());
        Assert.Null(offer.RefreshToken.ExpiresAt);
    }

    [Fact]
    public async Task LinkedIn_renewal_trades_the_refresh_token_and_keeps_the_one_LinkedIn_answers()
    {
        var linkedIn = LinkedIn(token: """{"access_token":"PRIVATE-LI-NEW","expires_in":5184000,"refresh_token":"PRIVATE-LI-REFRESH","refresh_token_expires_in":30000000}""");

        var renewed = await Pages(linkedIn).RenewAsync(new SocialToken("PRIVATE-LI-REFRESH"), default);

        Assert.True(renewed.IsSuccess, renewed.Error);
        Assert.Equal("PRIVATE-LI-NEW", renewed.Value!.AccessToken.Reveal());
        Assert.Equal(Now.UtcDateTime.AddSeconds(30000000), renewed.Value.RefreshToken!.ExpiresAt);
        var call = Assert.Single(linkedIn.Calls);
        Assert.Contains("grant_type=refresh_token", call.Body, StringComparison.Ordinal);
        Assert.Contains("refresh_token=PRIVATE-LI-REFRESH", call.Body, StringComparison.Ordinal);
        Assert.Contains($"client_secret={LinkedInSecret}", call.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"invalid_request","error_description":"PRIVATE expired"}""", SocialFailureCodes.TokenInvalid)]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""", SocialFailureCodes.NotConfigured)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", SocialFailureCodes.PlatformUnavailable)]
    public async Task A_LinkedIn_renewal_refused_for_the_grant_is_token_invalid_and_the_apps_own_fault_or_an_outage_is_not(
        HttpStatusCode status, string body, string code)
    {
        var renewed = await Profile(LinkedIn(token: body, tokenStatus: status)).RenewAsync(new SocialToken("PRIVATE-LI-REFRESH"), default);

        Assert.Equal(code, renewed.ErrorCode);
        Assert.DoesNotContain("PRIVATE", renewed.Error, StringComparison.Ordinal);
    }

    // ----- GeekSocial's clients, changed in place -----

    private static HttpResponseMessage Text(HttpStatusCode status, string body, string? mediaType)
    {
        var answer = new HttpResponseMessage(status) { Content = new StringContent(body) };
        answer.Content.Headers.ContentType = mediaType is null ? null : new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
        return answer;
    }

    [Theory]
    [InlineData("<html>PRIVATE Jane Doe</html>", "text/html", "LinkedIn answered HTTP 200 with 29 characters of text/html, not JSON.")]
    [InlineData("", "application/json", "LinkedIn answered HTTP 200 with an empty body, not JSON.")]
    [InlineData("PRIVATE", null, "LinkedIn answered HTTP 200 with 7 characters of an unnamed type, not JSON.")]
    public async Task LinkedIns_success_that_is_not_JSON_is_named_by_what_it_was_and_never_its_text(string body, string? mediaType, string expected)
    {
        var client = LinkedInClientOf(new Recorder(_ => Text(HttpStatusCode.OK, body, mediaType)));

        var read = await client.GetAsync("rest/organizationAcls?q=roleAssignee", new SocialToken("PRIVATE-LI-TOKEN"), default);

        Assert.Equal(SocialFailureCodes.PlatformRejected, read.ErrorCode);
        Assert.Equal(expected, read.Error);
    }

    [Fact]
    public async Task LinkedIns_refusal_that_is_not_JSON_is_still_named_by_its_status_alone()
    {
        var client = LinkedInClientOf(new Recorder(_ => Text(HttpStatusCode.Forbidden, "<html>PRIVATE</html>", "text/html")));

        var read = await client.GetAsync("rest/organizationAcls?q=roleAssignee", new SocialToken("PRIVATE-LI-TOKEN"), default);

        Assert.Equal(SocialFailureCodes.Forbidden, read.ErrorCode);
        Assert.Equal("LinkedIn refused the call (HTTP 403).", read.Error);
    }

    [Fact]
    public async Task Googles_success_that_is_not_JSON_is_named_by_what_it_was()
    {
        var client = new YouTubeClient(new HttpClient(new Recorder(_ => Text(HttpStatusCode.OK, "<html>PRIVATE</html>", "text/html"))) { BaseAddress = new Uri("https://www.googleapis.com/") });

        var read = await client.GetAsync("youtube/v3/channels?part=snippet&mine=true", new SocialToken("PRIVATE-YT-ACCESS"), default);

        Assert.Equal(SocialFailureCodes.PlatformRejected, read.ErrorCode);
        Assert.Equal("Google answered HTTP 200 with 20 characters of text/html, not JSON.", read.Error);
    }

    [Fact]
    public async Task Googles_refusals_that_are_not_JSON_are_named_by_status_and_what_they_were_on_every_path()
    {
        var client = new YouTubeClient(new HttpClient(new Recorder(_ => Text(HttpStatusCode.BadGateway, "<html>PRIVATE</html>", "text/html"))) { BaseAddress = new Uri("https://www.googleapis.com/") });

        var read = await client.GetAsync("youtube/v3/channels?part=snippet&mine=true", new SocialToken("PRIVATE-YT-ACCESS"), default);
        var revoked = await client.RevokeAsync(new SocialToken("PRIVATE-YT-REFRESH"), default);
        var token = await client.TokenAsync([new("grant_type", "refresh_token")], default);

        foreach (var error in new[] { read.Error, revoked.Error, token.Error })
            Assert.Equal("Google refused the call (HTTP 502) with 20 characters of text/html, not JSON.", error);
        Assert.Equal(SocialFailureCodes.PlatformUnavailable, read.ErrorCode);

        var empty = new YouTubeClient(new HttpClient(new Recorder(_ => Text(HttpStatusCode.Unauthorized, "", null))) { BaseAddress = new Uri("https://www.googleapis.com/") });
        Assert.Equal("Google refused the call (HTTP 401) with an empty body, not JSON.",
            (await empty.GetAsync("youtube/v3/channels", new SocialToken("PRIVATE-YT-ACCESS"), default)).Error);
    }

    [Fact]
    public void LinkedIns_refresh_token_is_read_with_its_lifetime_and_its_absence_or_a_missing_lifetime_never_fails_the_grant()
    {
        var now = Now.UtcDateTime;
        using var full = System.Text.Json.JsonDocument.Parse("""{"refresh_token":"PRIVATE-R","refresh_token_expires_in":31536000}""");
        using var noLifetime = System.Text.Json.JsonDocument.Parse("""{"refresh_token":"PRIVATE-R","refresh_token_expires_in":"soon"}""");
        using var none = System.Text.Json.JsonDocument.Parse("""{"access_token":"PRIVATE-A"}""");

        var read = GeekAPI.Services.Social.Connector.LinkedInSignIn.RefreshTokenOf(full.RootElement, now);
        Assert.Equal("PRIVATE-R", read!.Reveal());
        Assert.Equal(now.AddSeconds(31536000), read.ExpiresAt);
        Assert.Null(GeekAPI.Services.Social.Connector.LinkedInSignIn.RefreshTokenOf(noLifetime.RootElement, now)!.ExpiresAt);
        Assert.Null(GeekAPI.Services.Social.Connector.LinkedInSignIn.RefreshTokenOf(none.RootElement, now));
    }

    // ----- Meta -----

    private static readonly Uri FacebookRedirect = new($"{AppUrl}/connect/meta/callback");

    private static string Permissions(params string[] granted) =>
        $$$"""{"data":[{{{string.Join(",", granted.Select(p => $$"""{"permission":"{{p}}","status":"granted"}"""))}}},{"permission":"public_profile","status":"declined"}]}""";

    private const string OnePage = """{"data":[{"id":"PAGE1","name":"Geek @ Your Spot","access_token":"PRIVATE-PAGE-TOKEN","tasks":["MANAGE","CREATE_CONTENT"]}]}""";

    private static Recorder Meta(string? permissions = null, string pages = OnePage, Func<string, HttpResponseMessage>? page = null) => new(request =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/oauth/access_token", StringComparison.Ordinal))
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json(HttpStatusCode.OK, body.Contains("fb_exchange_token", StringComparison.Ordinal)
                ? """{"access_token":"PRIVATE-LONG-USER","token_type":"bearer","expires_in":5183944}"""
                : """{"access_token":"PRIVATE-SHORT-USER","token_type":"bearer","expires_in":3600}""");
        }

        if (path.EndsWith("/me/permissions", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, permissions ?? Permissions([.. MetaPagesConnector.InstagramPermissions, "pages_manage_posts"]));
        if (path.EndsWith("/me", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, """{"id":"META-USER-1"}""");
        if (path.EndsWith("/me/accounts", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, pages);
        if (page is not null && path.Split('/')[^1] is { } last && last.StartsWith("PAGE", StringComparison.Ordinal))
            return page(last);
        throw new InvalidOperationException($"Unexpected call to {path}.");
    });

    private static MetaPagesConnector MetaFor(string platform, Recorder handler, PublishingPlatformSettings? settings = null) =>
        new(platform, settings ?? Configured(), new MetaGraphClient(new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.test/") }));

    [Fact]
    public void Metas_dialog_names_Geek_Social_v2s_own_login_configuration_and_the_return_address()
    {
        var address = MetaFor(SocialAccountPlatforms.Facebook, Recorder.Never()).AuthorizationUrl("STATE1", FacebookRedirect, null).Value!.AbsoluteUri;

        Assert.StartsWith($"https://www.facebook.com/{MetaOptions.GraphVersion}/dialog/oauth?", address, StringComparison.Ordinal);
        Assert.Contains($"config_id={MetaConfig}", address, StringComparison.Ordinal);
        Assert.Contains($"client_id={MetaAppId}", address, StringComparison.Ordinal);
        Assert.Contains("state=STATE1", address, StringComparison.Ordinal);
        Assert.DoesNotContain(MetaSecret, address, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_Geek_Social_v2s_login_configuration_Meta_is_not_set_up_and_it_is_named()
    {
        var settings = PublishingPlatformSettings.From(Env([.. Everything(), (PublishingPlatformSettings.MetaLoginConfigVariable, null)]));

        var url = MetaFor(SocialAccountPlatforms.Instagram, Recorder.Never(), settings).AuthorizationUrl("STATE1", FacebookRedirect, null);

        Assert.Equal(SocialFailureCodes.NotConfigured, url.ErrorCode);
        Assert.Contains(PublishingPlatformSettings.MetaLoginConfigVariable, url.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Meta_asks_only_for_publishing_permissions()
    {
        Assert.Equal(new[] { "pages_show_list", "pages_read_engagement", "pages_manage_posts" }, MetaPagesConnector.PagePermissions);
        Assert.Equal(new[] { "pages_show_list", "pages_read_engagement", "instagram_basic", "instagram_content_publish" }, MetaPagesConnector.InstagramPermissions);
        Assert.DoesNotContain(MetaPagesConnector.PagePermissions.Concat(MetaPagesConnector.InstagramPermissions), permission =>
            permission is "pages_manage_engagement" or "pages_read_user_content" or "pages_manage_metadata" or "instagram_manage_comments" or "business_management");
    }

    [Fact]
    public async Task A_code_becomes_a_lasting_user_login_and_each_Page_from_me_accounts_with_its_own_token_and_no_business()
    {
        var meta = Meta();

        var exchanged = await MetaFor(SocialAccountPlatforms.Facebook, meta).ExchangeAsync("CODE1", FacebookRedirect, null, default);

        Assert.True(exchanged.IsSuccess, exchanged.Error);
        var offer = Assert.Single(exchanged.Value!.Offers);
        Assert.Equal((SocialAccountPlatforms.Facebook, "PAGE1", "Geek @ Your Spot"), (offer.Platform, offer.PlatformAccountId, offer.DisplayName));
        Assert.Equal("PRIVATE-PAGE-TOKEN", offer.AccessToken.Reveal());
        Assert.Null(offer.AccessToken.ExpiresAt);
        Assert.Null(offer.RefreshToken);

        // The code, the lasting login, the permissions, /me?fields=id (for deletion callbacks), the Pages: no business id, no debug_token.
        Assert.Equal(5, meta.Calls.Count);
        Assert.Equal("META-USER-1", offer.PlatformUserId);
        Assert.Contains("code=CODE1", meta.Calls[0].Body, StringComparison.Ordinal);
        Assert.Contains($"client_secret={MetaSecret}", meta.Calls[0].Body, StringComparison.Ordinal);
        Assert.Contains("fb_exchange_token=PRIVATE-SHORT-USER", meta.Calls[1].Body, StringComparison.Ordinal);
        Assert.Equal("Bearer PRIVATE-LONG-USER", meta.Calls[2].Auth);
        Assert.Equal("Bearer PRIVATE-LONG-USER", meta.Calls[3].Auth);
        Assert.Contains("/me?fields=id", meta.Calls[3].Address, StringComparison.Ordinal);
        Assert.Equal("Bearer PRIVATE-LONG-USER", meta.Calls[4].Auth);
        Assert.Contains("/me/accounts", meta.Calls[4].Address, StringComparison.Ordinal);
        Assert.All(meta.Calls, call =>
        {
            Assert.DoesNotContain("PRIVATE", call.Address, StringComparison.Ordinal);
            Assert.DoesNotContain("debug_token", call.Address, StringComparison.Ordinal);
            Assert.DoesNotContain("client_business_id", Uri.UnescapeDataString(call.Address), StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task A_login_missing_a_publishing_permission_is_refused_and_names_it()
    {
        var exchanged = await MetaFor(SocialAccountPlatforms.Facebook, Meta(Permissions("pages_show_list", "pages_read_engagement")))
            .ExchangeAsync("CODE1", FacebookRedirect, null, default);

        Assert.Equal(SocialFailureCodes.Forbidden, exchanged.ErrorCode);
        Assert.Contains("pages_manage_posts", exchanged.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Page_the_person_cannot_create_content_on_is_left_out_and_said()
    {
        var pages = """{"data":[{"id":"PAGE1","name":"Mine","access_token":"PRIVATE-1","tasks":["CREATE_CONTENT"]},{"id":"PAGE2","name":"Watched","access_token":"PRIVATE-2","tasks":["ANALYZE"]}]}""";

        var exchanged = await MetaFor(SocialAccountPlatforms.Facebook, Meta(pages: pages)).ExchangeAsync("CODE1", FacebookRedirect, null, default);

        Assert.True(exchanged.IsSuccess, exchanged.Error);
        Assert.Equal("PAGE1", Assert.Single(exchanged.Value!.Offers).PlatformAccountId);
        Assert.Contains("Watched", Assert.Single(exchanged.Value.Notices), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_login_that_granted_no_Page_is_refused()
    {
        var exchanged = await MetaFor(SocialAccountPlatforms.Facebook, Meta(pages: """{"data":[]}""")).ExchangeAsync("CODE1", FacebookRedirect, null, default);

        Assert.Equal(SocialFailureCodes.InvalidRequest, exchanged.ErrorCode);
    }

    [Fact]
    public async Task Instagram_offers_each_Pages_linked_account_with_the_Pages_token_and_names_a_Page_that_links_none()
    {
        var pages = """{"data":[{"id":"PAGE1","name":"Mine","access_token":"PRIVATE-PAGE-1","tasks":["CREATE_CONTENT"]},{"id":"PAGE2","name":"Other","access_token":"PRIVATE-PAGE-2","tasks":["CREATE_CONTENT"]}]}""";
        var meta = Meta(pages: pages, page: id => Json(HttpStatusCode.OK, id == "PAGE1"
            ? """{"instagram_business_account":{"id":"IG1","username":"geekatyourspot"},"id":"PAGE1"}"""
            : """{"id":"PAGE2"}"""));

        var exchanged = await MetaFor(SocialAccountPlatforms.Instagram, meta).ExchangeAsync("CODE1", new Uri($"{AppUrl}/connect/meta/callback"), null, default);

        Assert.True(exchanged.IsSuccess, exchanged.Error);
        var offer = Assert.Single(exchanged.Value!.Offers);
        Assert.Equal((SocialAccountPlatforms.Instagram, "IG1", "@geekatyourspot"), (offer.Platform, offer.PlatformAccountId, offer.DisplayName));
        Assert.Equal("PRIVATE-PAGE-1", offer.AccessToken.Reveal());
        Assert.Contains("The Page Other has no linked Instagram professional account", Assert.Single(exchanged.Value.Notices), StringComparison.Ordinal);
        var read = Assert.Single(meta.Calls, call => new Uri(call.Address).AbsolutePath.EndsWith("/PAGE1", StringComparison.Ordinal));
        Assert.Equal("Bearer PRIVATE-PAGE-1", read.Auth);
    }

    [Fact]
    public async Task Instagram_with_no_Page_linking_an_account_connects_nothing_and_says_why()
    {
        var exchanged = await MetaFor(SocialAccountPlatforms.Instagram, Meta(page: _ => Json(HttpStatusCode.OK, """{"id":"PAGE1"}""")))
            .ExchangeAsync("CODE1", new Uri($"{AppUrl}/connect/meta/callback"), null, default);

        Assert.Equal(SocialFailureCodes.InvalidRequest, exchanged.ErrorCode);
        Assert.Contains("no linked Instagram professional account", exchanged.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Instagram_without_its_publishing_permissions_is_refused_before_any_Page_is_read()
    {
        var meta = Meta(Permissions(MetaPagesConnector.PagePermissions.ToArray()));

        var exchanged = await MetaFor(SocialAccountPlatforms.Instagram, meta).ExchangeAsync("CODE1", FacebookRedirect, null, default);

        Assert.Equal(SocialFailureCodes.Forbidden, exchanged.ErrorCode);
        Assert.Contains("instagram_basic, instagram_content_publish", exchanged.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(meta.Calls, call => call.Address.Contains("/me/accounts", StringComparison.Ordinal));
    }
}

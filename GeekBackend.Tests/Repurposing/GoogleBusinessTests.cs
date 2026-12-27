using System.Net;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using Microsoft.Extensions.DependencyInjection;
using static GeekBackend.Tests.Repurposing.PlatformTestKit;
using Post = GeekApplication.Models.Publishing.Post;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// Google Business Profile (9 Dec 2026): the connect signs in through the Google OAuth client YouTube uses and returns to its registered
/// address; it asks for <c>business.manage</c> alone, offline, with a fresh consent and PKCE; it offers every location of every account
/// the login reaches, once each, stored as the location's v4 name; Google's "not enabled" and "quota" refusals say what to do; the
/// sign-in renews and is revoked at Google; and a graphic is sent as one local post with the media server's fetch address. No token,
/// secret or signed address reaches a failure.
/// </summary>
public sealed class GoogleBusinessTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 15, 0, 0, TimeSpan.Zero);
    private static readonly Clock FixedClock = new(Now);
    private static readonly Uri Redirect = new($"{AppUrl}/connect/youtube/callback");

    private const string Granted =
        """{"access_token":"PRIVATE-GBP-ACCESS","expires_in":3599,"token_type":"Bearer","scope":"https://www.googleapis.com/auth/business.manage","refresh_token":"PRIVATE-GBP-REFRESH"}""";

    private const string TwoAccounts = """{"accounts":[{"name":"accounts/111","accountName":"Jeff Martin","type":"PERSONAL"},{"name":"accounts/222","accountName":"Geek group","type":"LOCATION_GROUP"}]}""";

    private static Recorder Google(
        string token = Granted, string accounts = TwoAccounts, HttpStatusCode accountsStatus = HttpStatusCode.OK,
        Func<string, string>? locations = null) => new(request =>
    {
        var address = request.RequestUri!;
        if (address.Host == "oauth2.googleapis.com" && address.AbsolutePath == "/token")
            return Json(HttpStatusCode.OK, token);
        if (address.Host == "oauth2.googleapis.com" && address.AbsolutePath == "/revoke")
            return Json(HttpStatusCode.OK, "");
        if (address.Host == GoogleBusinessClient.AccountManagementHost && address.AbsolutePath == "/v1/accounts")
            return Json(accountsStatus, accounts);
        if (address.Host == GoogleBusinessClient.BusinessInformationHost && address.AbsolutePath.EndsWith("/locations", StringComparison.Ordinal))
        {
            var account = address.AbsolutePath["/v1/".Length..^"/locations".Length];
            return Json(HttpStatusCode.OK, (locations ?? DefaultLocations)(account));
        }
        throw new InvalidOperationException($"Unexpected call {request.Method} {request.RequestUri}");
    });

    private static string DefaultLocations(string account) => account switch
    {
        "accounts/111" => """{"locations":[{"name":"locations/9001","title":"Geek @ Your Spot","storefrontAddress":{"locality":"Miami"}}]}""",
        // The same location reached through a location group, and one more that has no address.
        _ => """{"locations":[{"name":"locations/9001","title":"Geek @ Your Spot"},{"name":"locations/9002","title":"Geek @ Your Spot Labs"}]}""",
    };

    private static GoogleBusinessConnector Connector(Recorder handler, bool configured = true) => new(
        configured ? Configured().YouTube : YouTubeOptions.From(_ => null),
        new YouTubeClient(new HttpClient(handler) { BaseAddress = new Uri("https://www.googleapis.com/") }),
        new GoogleBusinessClient(new HttpClient(handler)),
        FixedClock);

    // ----- The sign-in -----

    [Fact]
    public void It_returns_to_the_Google_clients_registered_youtube_callback_and_adds_no_callback_of_its_own()
    {
        Assert.Equal($"{AppUrl}/connect/youtube/callback", Configured().RedirectFor(SocialAccountPlatforms.GoogleBusiness).AbsoluteUri);
        Assert.Equal(["meta", "instagram", "threads", "linkedin", "linkedin-profile", "youtube"], PublishingPlatformSettings.Callbacks);
    }

    [Fact]
    public void The_sign_in_asks_for_business_manage_alone_offline_with_a_fresh_consent_and_PKCE_through_YouTubes_client()
    {
        var url = Connector(Recorder.Never()).AuthorizationUrl("STATE1", Redirect, "CHALLENGE1");

        Assert.True(url.IsSuccess, url.Error);
        var address = url.Value!.AbsoluteUri;
        Assert.StartsWith("https://accounts.google.com/o/oauth2/v2/auth?", address, StringComparison.Ordinal);
        Assert.Contains($"client_id={Uri.EscapeDataString(GoogleId)}&", address, StringComparison.Ordinal);
        Assert.Contains($"scope={Uri.EscapeDataString(GoogleBusinessConnector.Scope)}&", address, StringComparison.Ordinal);
        Assert.Equal("https://www.googleapis.com/auth/business.manage", GoogleBusinessConnector.Scope);
        Assert.Contains("access_type=offline", address, StringComparison.Ordinal);
        Assert.Contains("prompt=consent", address, StringComparison.Ordinal);
        Assert.Contains("code_challenge=CHALLENGE1&code_challenge_method=S256", address, StringComparison.Ordinal);
        Assert.Contains($"redirect_uri={Uri.EscapeDataString(Redirect.ToString())}", address, StringComparison.Ordinal);
        Assert.DoesNotContain(GoogleSecret, address, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_Googles_client_nothing_starts_and_the_YouTube_variables_are_named()
    {
        var connector = Connector(Recorder.Never(), configured: false);

        Assert.Equal(SocialFailureCodes.NotConfigured, connector.AuthorizationUrl("S", Redirect, "C").ErrorCode);
        Assert.Equal(SocialFailureCodes.NotConfigured, (await connector.ExchangeAsync("CODE1", Redirect, "V", default)).ErrorCode);
        Assert.Contains("Google Business Profile is not configured", connector.Missing(), StringComparison.Ordinal);
        Assert.Contains(YouTubeOptions.ClientIdVariable, connector.Missing(), StringComparison.Ordinal);
        Assert.Contains(YouTubeOptions.ClientSecretVariable, connector.Missing(), StringComparison.Ordinal);
    }

    // ----- Locations -----

    [Fact]
    public async Task Every_location_of_every_account_is_offered_once_as_its_v4_name_with_both_tokens()
    {
        var google = Google();

        var exchanged = await Connector(google).ExchangeAsync("CODE1", Redirect, "VERIFIER1", default);

        Assert.True(exchanged.IsSuccess, exchanged.Error);
        var trade = google.Calls[0];
        Assert.Equal("https://oauth2.googleapis.com/token", trade.Address);
        Assert.Contains("code_verifier=VERIFIER1", trade.Body, StringComparison.Ordinal);
        Assert.Contains($"client_secret={GoogleSecret}", trade.Body, StringComparison.Ordinal);
        Assert.Contains($"redirect_uri={Uri.EscapeDataString(Redirect.ToString())}", trade.Body, StringComparison.Ordinal);

        Assert.Equal("https://mybusinessaccountmanagement.googleapis.com/v1/accounts?pageSize=20", google.Calls[1].Address);
        Assert.Equal(
            "https://mybusinessbusinessinformation.googleapis.com/v1/accounts/111/locations?readMask=name,title,storefrontAddress&pageSize=100",
            google.Calls[2].Address);
        Assert.All(google.Calls.Skip(1), call => Assert.Equal("Bearer PRIVATE-GBP-ACCESS", call.Auth));
        Assert.All(google.Calls.Skip(1), call => Assert.DoesNotContain("PRIVATE", call.Address, StringComparison.Ordinal));

        Assert.Equal(
            [("accounts/111/locations/9001", "Geek @ Your Spot (Miami)"), ("accounts/222/locations/9002", "Geek @ Your Spot Labs")],
            exchanged.Value!.Offers.Select(o => (o.PlatformAccountId, o.DisplayName)));
        Assert.All(exchanged.Value.Offers, offer =>
        {
            Assert.Equal(SocialAccountPlatforms.GoogleBusiness, offer.Platform);
            Assert.True(GoogleBusinessConnector.IsLocationName(offer.PlatformAccountId));
            Assert.Equal("PRIVATE-GBP-ACCESS", offer.AccessToken.Reveal());
            Assert.Equal(Now.UtcDateTime.AddSeconds(3599), offer.AccessToken.ExpiresAt);
            Assert.Equal("PRIVATE-GBP-REFRESH", offer.RefreshToken!.Reveal());
        });
    }

    [Fact]
    public async Task The_account_list_is_read_page_by_page()
    {
        var google = new Recorder(request =>
        {
            var address = request.RequestUri!;
            if (address.AbsolutePath == "/token") return Json(HttpStatusCode.OK, Granted);
            if (address.Host == GoogleBusinessClient.AccountManagementHost)
            {
                return address.Query.Contains("pageToken=NEXT", StringComparison.Ordinal)
                    ? Json(HttpStatusCode.OK, """{"accounts":[{"name":"accounts/222"}]}""")
                    : Json(HttpStatusCode.OK, """{"accounts":[{"name":"accounts/111"}],"nextPageToken":"NEXT"}""");
            }
            return Json(HttpStatusCode.OK, DefaultLocations(address.AbsolutePath["/v1/".Length..^"/locations".Length]));
        });

        var exchanged = await Connector(google).ExchangeAsync("CODE1", Redirect, "V", default);

        Assert.True(exchanged.IsSuccess, exchanged.Error);
        Assert.Equal(2, exchanged.Value!.Offers.Count);
        Assert.Contains(google.Calls, call => call.Address.EndsWith("/v1/accounts?pageSize=20&pageToken=NEXT", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(
        """{"error":{"code":403,"message":"My Business Account Management API has not been used in project 407646023326 before or it is disabled.","status":"PERMISSION_DENIED","details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"SERVICE_DISABLED","domain":"googleapis.com"}]}}""",
        403, SocialFailureCodes.NotConfigured, "not enabled in GeekSocial's Google Cloud project")]
    [InlineData(
        """{"error":{"code":429,"message":"Quota exceeded for quota metric 'Requests' and limit 'Requests per minute' of service 'mybusinessaccountmanagement.googleapis.com' for consumer 'project_number:407646023326'.","status":"RESOURCE_EXHAUSTED"}}""",
        429, SocialFailureCodes.RateLimited, "Until Google approves Business Profile API access")]
    public async Task Googles_not_enabled_and_quota_refusals_say_what_is_missing_and_never_Googles_text(string answer, int status, string code, string says)
    {
        var exchanged = await Connector(Google(accounts: answer, accountsStatus: (HttpStatusCode)status)).ExchangeAsync("CODE1", Redirect, "V", default);

        Assert.Equal(code, exchanged.ErrorCode);
        Assert.Contains(says, exchanged.Error, StringComparison.Ordinal);
        Assert.Contains("Nothing was connected", exchanged.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("has not been used", exchanged.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Quota exceeded", exchanged.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", exchanged.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"access_token":"PRIVATE-GBP-ACCESS","expires_in":3599,"scope":"https://www.googleapis.com/auth/business.manage"}""", SocialFailureCodes.PlatformRejected)]
    [InlineData("""{"access_token":"PRIVATE-GBP-ACCESS","expires_in":3599,"scope":"openid","refresh_token":"PRIVATE-GBP-REFRESH"}""", SocialFailureCodes.Forbidden)]
    public async Task A_sign_in_without_a_refresh_token_or_without_the_scope_connects_nothing(string token, string code)
    {
        var exchanged = await Connector(Google(token: token)).ExchangeAsync("CODE1", Redirect, "V", default);

        Assert.Equal(code, exchanged.ErrorCode);
        Assert.DoesNotContain("PRIVATE", exchanged.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"accounts":[]}""", null, "no Business Profile account")]
    [InlineData(TwoAccounts, """{}""", "no Business Profile location")]
    public async Task A_login_with_no_account_or_no_location_connects_nothing_and_says_so(string accounts, string? locations, string says)
    {
        var exchanged = await Connector(Google(accounts: accounts, locations: locations is null ? null : _ => locations))
            .ExchangeAsync("CODE1", Redirect, "V", default);

        Assert.Equal(SocialFailureCodes.Forbidden, exchanged.ErrorCode);
        Assert.Contains(says, exchanged.Error, StringComparison.Ordinal);
    }

    // ----- Renewal and revoke -----

    [Fact]
    public async Task The_refresh_token_is_traded_for_a_new_access_token_and_a_withdrawn_grant_is_token_invalid()
    {
        var google = Google(token: """{"access_token":"PRIVATE-GBP-NEW","expires_in":3599}""");

        var renewed = await Connector(google).RenewAsync(new SocialToken("PRIVATE-GBP-REFRESH"), default);

        Assert.True(renewed.IsSuccess, renewed.Error);
        Assert.Equal("PRIVATE-GBP-NEW", renewed.Value!.AccessToken.Reveal());
        Assert.Null(renewed.Value.RefreshToken);
        Assert.Contains("grant_type=refresh_token", google.Calls[0].Body, StringComparison.Ordinal);

        var refused = new Recorder(_ => Json(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"Token has been expired or revoked."}"""));
        var gone = await Connector(refused).RenewAsync(new SocialToken("PRIVATE-GBP-REFRESH"), default);
        Assert.Equal(SocialFailureCodes.TokenInvalid, gone.ErrorCode);
        Assert.DoesNotContain("expired or revoked", gone.Error, StringComparison.Ordinal);

        var revoke = Google();
        Assert.True((await Connector(revoke).RevokeAsync(new SocialToken("PRIVATE-GBP-REFRESH"), default)).Value);
        Assert.Equal("https://oauth2.googleapis.com/revoke", Assert.Single(revoke.Calls).Address);
    }

    [Fact]
    public void A_Google_Business_Profile_token_is_renewed_within_a_Google_tokens_hour()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), AccountTokenProvider.RenewalWindowFor(SocialAccountPlatforms.GoogleBusiness));
        Assert.Equal(TimeSpan.FromMinutes(10), AccountTokenProvider.RenewalWindowFor(SocialAccountPlatforms.YouTube));
        Assert.Equal(TimeSpan.FromDays(7), AccountTokenProvider.RenewalWindowFor(SocialAccountPlatforms.LinkedInOrganization));
    }

    // ----- The client -----

    [Fact]
    public async Task The_client_calls_only_the_three_Business_Profile_hosts()
    {
        var client = new GoogleBusinessClient(new HttpClient(Recorder.Never()));

        var refused = await client.GetAsync(new Uri("https://example.test/v1/accounts"), new SocialToken("PRIVATE-GBP-ACCESS"), default);

        Assert.Equal(SocialFailureCodes.InvalidRequest, refused.ErrorCode);
    }

    // ----- Rules -----

    [Fact]
    public void A_Google_Business_Profile_account_takes_its_graphic_as_drawn_so_no_rule_is_kept_for_it()
    {
        var rule = new SetAccountRuleCommand(1080, 1080, "jpeg", "white", 300, 300, "png");

        Assert.Contains("no rule", AccountRuleLimits.Problem(SocialAccountPlatforms.GoogleBusiness, rule), StringComparison.Ordinal);
        Assert.Null(AccountRuleLimits.Problem(SocialAccountPlatforms.Facebook, rule));
        Assert.DoesNotContain(SocialAccountPlatforms.GoogleBusiness, AccountRuleLimits.RuledKinds);
    }

    [Fact]
    public void Its_drafts_are_posted_directly_and_pass_media_preflight_without_account_rules()
    {
        Assert.Contains(SocialAccountPlatforms.GoogleBusiness, SocialAccountPlatforms.All);
        Assert.Equal(PostPlatforms.GoogleBusiness, SocialAccountPlatforms.Network(SocialAccountPlatforms.GoogleBusiness));
        Assert.Contains(PostPlatforms.GoogleBusiness, PostPlatforms.Posted);
        Assert.Null(PostPlatforms.CopiedOut(PostPlatforms.GoogleBusiness));

        var gbpDraft = new GeekApplication.Models.ContentCreator.MultiAgent.AgentRunDraft(
            Guid.NewGuid(), Guid.NewGuid(), null,
            GeekApplication.Models.ContentCreator.MultiAgent.AgentRunDraftMethods.DailyPost,
            PostPlatforms.GoogleBusiness, PostTypes.Graphic, "Close in 4 days", "Local update.",
            Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            PictureMediaId: Guid.NewGuid(),
            Graphic: System.Text.Json.JsonDocument.Parse("{}").RootElement);
        Assert.False(GeekAPI.Services.ContentCreator.MultiAgent.Media.AccountAds.DrawnPerAccount(gbpDraft));

        var ok = GeekAPI.Services.Publishing.MediaPreflightInspector.Evaluate(
            new GeekAPI.Services.Publishing.MediaPreflightInput(
                PostPlatforms.GoogleBusiness,
                PostTypes.Graphic,
                "Close in 4 days",
                "Local update.",
                Guid.NewGuid(),
                null,
                DateTimeOffset.UtcNow.AddHours(2),
                Asset: new GeekAPI.Services.Publishing.MediaAssetFacts("image/jpeg", 512_000, 1200, 900)));
        Assert.True(ok.Passed);
        Assert.Empty(ok.Violations);

        var bad = GeekAPI.Services.Publishing.MediaPreflightInspector.Evaluate(
            new GeekAPI.Services.Publishing.MediaPreflightInput(
                PostPlatforms.GoogleBusiness,
                PostTypes.Graphic,
                "Too long",
                new string('a', 1501),
                null,
                null,
                DateTimeOffset.UtcNow.AddHours(2),
                Asset: new GeekAPI.Services.Publishing.MediaAssetFacts("image/gif", 11L * 1024 * 1024, 1200, 900)));
        Assert.False(bad.Passed);
        Assert.Contains(bad.Violations, v => v.Code == "GBP_MEDIA_REQUIRED");
        Assert.Contains(bad.Violations, v => v.Code == "GBP_SUMMARY_TOO_LONG");
        Assert.Contains(bad.Violations, v => v.Code == "GBP_IMAGE_FORMAT");
        Assert.Contains(bad.Violations, v => v.Code == "GBP_IMAGE_TOO_LARGE");
    }

    // ----- The local post -----

    private const string Location = "accounts/111/locations/9001";
    private static readonly Guid File = Guid.Parse("f1f1f1f1-0000-0000-0000-0000000000f2");

    private sealed class Setup
    {
        public PublisherTestKit.Rig Rig { get; } = new();
        public PublisherTestKit.Network Google { get; }
        public ServiceProvider Provider { get; }
        private readonly RepurposingMediaSettings _media = PublisherTestKit.Media();

        public Setup(Func<PublisherTestKit.Seen, HttpResponseMessage> google)
        {
            Google = new PublisherTestKit.Network(google);
            Provider = Rig.Services(services => services.AddTransient(_ => new GoogleBusinessClient(new HttpClient(Google))));
        }

        public GoogleBusinessGraphicPublisher Publisher() =>
            new(Provider.GetRequiredService<IServiceScopeFactory>(), _media, new MediaUploadTokenSigner(_media, Rig.Clock));
    }

    private static Post Graphic(string? link) =>
        PublisherTestKit.Post(PostPlatforms.GoogleBusiness, PostTypes.Graphic, "Close in 4 days", "Daily matching cut the close to 4 days.", File) with { LinkUrl = link };

    [Fact]
    public async Task A_graphic_is_one_standard_local_post_with_its_caption_its_photo_fetched_from_the_media_server_and_its_link_as_Learn_more()
    {
        var setup = new Setup(_ => PublisherTestKit.Answer(HttpStatusCode.OK, new { name = $"{Location}/localPosts/abc123", state = "LIVE" }));
        var account = setup.Rig.Seed(SocialAccountPlatforms.GoogleBusiness, Location);

        var outcome = await setup.Publisher().PublishAsync(PublisherTestKit.Sending(Graphic("https://site.test/close"), account), default);

        Assert.Equal(PublishOutcome.Done($"{Location}/localPosts/abc123"), outcome);
        var call = Assert.Single(setup.Google.Calls);
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal($"https://mybusiness.googleapis.com/v4/{Location}/localPosts", call.Address);
        Assert.Equal($"Bearer {PublisherTestKit.AccessToken}", call.Header("Authorization"));
        var body = call.Json();
        Assert.Equal("en-US", body.GetProperty("languageCode").GetString());
        Assert.Equal("Daily matching cut the close to 4 days.", body.GetProperty("summary").GetString());
        Assert.Equal("STANDARD", body.GetProperty("topicType").GetString());
        var photo = Assert.Single(body.GetProperty("media").EnumerateArray());
        Assert.Equal("PHOTO", photo.GetProperty("mediaFormat").GetString());
        Assert.StartsWith(PublisherTestKit.MediaServer + "m/", photo.GetProperty("sourceUrl").GetString(), StringComparison.Ordinal);
        Assert.Equal("LEARN_MORE", body.GetProperty("callToAction").GetProperty("actionType").GetString());
        Assert.Equal("https://site.test/close", body.GetProperty("callToAction").GetProperty("url").GetString());
    }

    [Fact]
    public async Task A_graphic_with_no_link_has_no_button()
    {
        var setup = new Setup(_ => PublisherTestKit.Answer(HttpStatusCode.OK, new { name = $"{Location}/localPosts/abc124", state = "PROCESSING" }));
        var account = setup.Rig.Seed(SocialAccountPlatforms.GoogleBusiness, Location);

        var outcome = await setup.Publisher().PublishAsync(PublisherTestKit.Sending(Graphic(null), account), default);

        Assert.True(outcome.Published);
        Assert.False(Assert.Single(setup.Google.Calls).Json().TryGetProperty("callToAction", out _));
    }

    [Fact]
    public async Task A_rejected_post_a_refusal_and_an_unclear_answer_are_each_said_and_none_carries_the_token_or_the_fetch_address()
    {
        var rejected = new Setup(_ => PublisherTestKit.Answer(HttpStatusCode.OK, new { name = $"{Location}/localPosts/abc125", state = "REJECTED" }));
        var refused = new Setup(_ => Json(HttpStatusCode.BadRequest, """{"error":{"code":400,"message":"Request contains an invalid argument: secret words","status":"INVALID_ARGUMENT"}}"""));
        var unclear = new Setup(_ => Json(HttpStatusCode.ServiceUnavailable, """{"error":{"code":503,"status":"UNAVAILABLE"}}"""));

        var outcomes = new List<PublishOutcome>();
        foreach (var setup in new[] { rejected, refused, unclear })
            outcomes.Add(await setup.Publisher().PublishAsync(PublisherTestKit.Sending(Graphic(null), setup.Rig.Seed(SocialAccountPlatforms.GoogleBusiness, Location)), default));

        Assert.Equal(PostFailureKinds.Rejected, outcomes[0].FailureKind);
        Assert.Contains("Nothing was published", outcomes[1].Error, StringComparison.Ordinal);
        Assert.Contains("INVALID_ARGUMENT", outcomes[1].Error, StringComparison.Ordinal);
        Assert.DoesNotContain("secret words", outcomes[1].Error, StringComparison.Ordinal);
        Assert.Contains("may have been published", outcomes[2].Error, StringComparison.Ordinal);
        var addresses = new[] { rejected, refused, unclear }
            .Select(s => Assert.Single(s.Google.Calls).Json().GetProperty("media")[0].GetProperty("sourceUrl").GetString()!).ToArray();
        rejected.Rig.AssertNothingCarries(outcomes.Select(o => o.Error), addresses);
    }

    [Fact]
    public async Task An_account_that_names_no_location_sends_nothing()
    {
        var setup = new Setup(seen => throw new InvalidOperationException($"No call expected: {seen.Address}"));
        var account = setup.Rig.Seed(SocialAccountPlatforms.GoogleBusiness, "locations/9001");

        var outcome = await setup.Publisher().PublishAsync(PublisherTestKit.Sending(Graphic(null), account), default);

        Assert.False(outcome.Published);
        Assert.Contains("Connect it again", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(setup.Google.Calls);
    }
}

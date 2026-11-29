using System.Net;
using GeekAPI.Services.Social.Connector;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Models.Social;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Connecting a Facebook Page: the consent address names the login configuration; the code becomes a
/// long-lived login whose permissions are checked before any Page is taken; each Page's token is kept;
/// the app secret and every token travel in a form body or a header, never an address; and a webhook
/// subscription counts only when Meta lists the feed field for this app.
/// </summary>
public class MetaAccountConnectorTests
{
    private const string AppId = "APP1";
    private const string AppSecret = "PRIVATE-APP-SECRET";
    private const string ConfigId = "CONFIG1";
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 18, 0, 0, TimeSpan.Zero);
    private static readonly Uri Redirect = new("https://geek-social.geekatyourspot.com/connect/meta/callback");

    private static MetaOptions Options(bool configured = true) => MetaOptions.From(name => !configured ? null : name switch
    {
        MetaOptions.AppIdVariable => AppId,
        MetaOptions.AppSecretVariable => AppSecret,
        MetaOptions.LoginConfigIdVariable => ConfigId,
        MetaOptions.VerifyTokenVariable => "verify",
        _ => null,
    });

    private sealed class Recorder : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Address, string? Body, string? Auth)> Calls { get; } = new();
        public required Func<HttpRequestMessage, string?, HttpResponseMessage> Respond { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.Method, request.RequestUri!.ToString(), body, request.Headers.Authorization?.ToString()));
            return Respond(request, body);
        }
    }

    private static string Scopes(params string[] scopes) =>
        string.Join(",", scopes.Select(s => $"{{\"permission\":\"{s}\",\"status\":\"granted\"}}"));

    private static Recorder Meta(string? scopes = null, string? businessId = null, string pages ="""{"data":[{"id":"PAGE1","name":"Geek @ Your Spot","access_token":"PRIVATE-PAGE-TOKEN","tasks":["MODERATE"]}]}""") => new()
    {
        Respond = (request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/oauth/access_token", StringComparison.Ordinal))
                return ScriptedModelHandler.Json(HttpStatusCode.OK, """{"access_token":"PRIVATE-BUSINESS-TOKEN","expires_in":5184000}""");
            if (path.EndsWith("/me", StringComparison.Ordinal))
                return ScriptedModelHandler.Json(HttpStatusCode.OK, businessId ?? """{"client_business_id":"BUSINESS1","id":"SYSTEMUSER1"}""");
            if (path.EndsWith("/me/permissions", StringComparison.Ordinal))
                return ScriptedModelHandler.Json(HttpStatusCode.OK,
                    $$$"""{"data":[{{{scopes ?? Scopes(MetaAccountConnector.RequiredPermissions.ToArray())}}},{"permission":"public_profile","status":"declined"}]}""");
            if (path.EndsWith("/debug_token", StringComparison.Ordinal))
                return ScriptedModelHandler.Json(HttpStatusCode.OK, """{"data":{"is_valid":true,"user_id":"META-USER-1"}}""");
            if (path.EndsWith("/me/accounts", StringComparison.Ordinal))
                return ScriptedModelHandler.Json(HttpStatusCode.OK, pages);
            throw new InvalidOperationException($"Unexpected call to {path}.");
        },
    };

    private static MetaAccountConnector Connector(HttpMessageHandler handler, MetaOptions? options = null) =>
        new(options ?? Options(), new MetaGraphClient(new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.test/") }),
            new MetaEngagementReaderTests.FixedClock(Now));

    private static Recorder BusinessEdges(Func<string, HttpResponseMessage> edge) => new()
    {
        Respond = (request, _) => edge(request.RequestUri!.AbsolutePath.Split('/')[^1]),
    };

    private const string Refused100 = """{"error":{"code":100,"message":"PRIVATE","fbtrace_id":"TRACE1"}}""";

    private static readonly SocialToken BusinessToken = new("PRIVATE-BUSINESS-TOKEN", Now.UtcDateTime.AddDays(60));

    [Fact]
    public async Task Ad_account_edges_Meta_rejects_are_reported_as_a_shortfall_and_the_pixels_and_catalogs_are_still_listed()
    {
        var handler = BusinessEdges(edge => edge switch
        {
            "owned_ad_accounts" or "client_ad_accounts" => ScriptedModelHandler.Json(HttpStatusCode.BadRequest, Refused100),
            "owned_pixels" => ScriptedModelHandler.Json(HttpStatusCode.OK, """{"data":[{"id":"PIXEL1","name":"Site pixel"}]}"""),
            "owned_product_catalogs" => ScriptedModelHandler.Json(HttpStatusCode.OK, """{"data":[{"id":"CAT1","name":"Shop"}]}"""),
            _ => ScriptedModelHandler.Json(HttpStatusCode.OK, """{"data":[]}"""),
        });

        var listed = await Connector(handler).ListBusinessAssetsAsync("BUSINESS1", BusinessToken);

        Assert.True(listed.IsSuccess, listed.Error);
        Assert.Equal(new[] { "CAT1", "PIXEL1" }, listed.Value!.Assets.Select(a => a.PlatformAssetId).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Equal(2, listed.Value.NotGranted.Count);
        Assert.All(listed.Value.NotGranted, s =>
        {
            Assert.Equal(BusinessAssetKinds.AdAccount, s.Kind);
            Assert.Equal(SocialFailureCodes.PlatformRejected, s.Code);
            Assert.Contains("error 100", s.Error, StringComparison.Ordinal);
            Assert.Contains("TRACE1", s.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("PRIVATE", s.Error, StringComparison.Ordinal);   // still none of Meta's words
        });
        Assert.Equal(
            new[] { BusinessAssetRelations.Client, BusinessAssetRelations.Owned },
            listed.Value.NotGranted.Select(s => s.Relation).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    [Theory]
    [InlineData("owned_pixels")]
    [InlineData("client_pixels")]
    [InlineData("owned_product_catalogs")]
    [InlineData("client_product_catalogs")]
    public async Task A_pixel_or_catalog_edge_Meta_rejects_still_stops_the_listing_so_nothing_half_is_stored(string rejected)
    {
        var handler = BusinessEdges(edge => edge == rejected
            ? ScriptedModelHandler.Json(HttpStatusCode.BadRequest, Refused100)
            : ScriptedModelHandler.Json(HttpStatusCode.OK, """{"data":[]}"""));

        var listed = await Connector(handler).ListBusinessAssetsAsync("BUSINESS1", BusinessToken);

        Assert.False(listed.IsSuccess);
        Assert.Equal(SocialFailureCodes.PlatformRejected, listed.ErrorCode);
        Assert.Contains(rejected, listed.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_ad_account_edge_that_fails_for_any_other_reason_still_stops_the_listing()
    {
        var handler = BusinessEdges(edge => edge == "owned_ad_accounts"
            ? ScriptedModelHandler.Json(HttpStatusCode.ServiceUnavailable, """{"error":{"code":2,"fbtrace_id":"T"}}""")
            : ScriptedModelHandler.Json(HttpStatusCode.OK, """{"data":[]}"""));

        var listed = await Connector(handler).ListBusinessAssetsAsync("BUSINESS1", BusinessToken);

        Assert.False(listed.IsSuccess);
        Assert.Equal(SocialFailureCodes.PlatformUnavailable, listed.ErrorCode);
    }

    [Fact]
    public void The_consent_address_names_the_app_the_login_configuration_the_state_and_the_return_address()
    {
        var url = Connector(new Recorder { Respond = (_, _) => throw new InvalidOperationException() }).BuildAuthorizationUrl("STATE1", Redirect);

        Assert.True(url.IsSuccess, url.Error);
        var address = url.Value!.ToString();
        Assert.StartsWith($"https://www.facebook.com/{MetaOptions.GraphVersion}/dialog/oauth?", address, StringComparison.Ordinal);
        Assert.Contains($"client_id={AppId}", address, StringComparison.Ordinal);
        Assert.Contains($"config_id={ConfigId}", address, StringComparison.Ordinal);
        Assert.Contains("state=STATE1", address, StringComparison.Ordinal);
        Assert.Contains("redirect_uri=https%3A%2F%2Fgeek-social.geekatyourspot.com%2Fconnect%2Fmeta%2Fcallback", address, StringComparison.Ordinal);
        Assert.Contains("response_type=code", address, StringComparison.Ordinal);
        Assert.DoesNotContain(AppSecret, address, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_the_app_settings_nothing_can_be_connected_and_the_variables_are_named()
    {
        var url = Connector(new Recorder { Respond = (_, _) => throw new InvalidOperationException() }, Options(configured: false))
            .BuildAuthorizationUrl("STATE1", Redirect);

        Assert.Equal(SocialFailureCodes.NotConfigured, url.ErrorCode);
        Assert.Contains(MetaOptions.AppIdVariable, url.Error, StringComparison.Ordinal);
        Assert.Contains(MetaOptions.LoginConfigIdVariable, url.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_code_becomes_each_granted_page_with_its_own_token_and_no_secret_or_token_in_any_address()
    {
        var meta = Meta();

        var connection = await Connector(meta).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connection.IsSuccess, connection.Error);
        var page = Assert.Single(connection.Value!.Accounts);
        Assert.Equal("PAGE1", page.PlatformAccountId);
        Assert.Equal("Geek @ Your Spot", page.DisplayName);
        Assert.Equal("PRIVATE-PAGE-TOKEN", page.Token.Reveal());
        Assert.Null(page.Token.ExpiresAt);

        // The trade, the permission check, the business id, who authorized it and the Page list: five calls, one trade.
        Assert.Equal(5, meta.Calls.Count);
        Assert.Equal("META-USER-1", connection.Value.PlatformUserId);
        // debug_token is the one call Meta takes the checked token in the address for; the client keeps no request log.
        Assert.All(meta.Calls.Where(call => !call.Address.Contains("/debug_token", StringComparison.Ordinal)), call =>
        {
            Assert.DoesNotContain("PRIVATE", call.Address, StringComparison.Ordinal);
            Assert.DoesNotContain(AppSecret, call.Address, StringComparison.Ordinal);
        });
        Assert.Contains("code=CODE1", meta.Calls[0].Body, StringComparison.Ordinal);
        Assert.Contains("client_secret=PRIVATE-APP-SECRET", meta.Calls[0].Body, StringComparison.Ordinal);
        Assert.DoesNotContain(meta.Calls, call => call.Body?.Contains("fb_exchange_token", StringComparison.Ordinal) == true);
        Assert.Equal("Bearer PRIVATE-BUSINESS-TOKEN", meta.Calls[1].Auth);
        Assert.Equal("Bearer PRIVATE-BUSINESS-TOKEN", meta.Calls[2].Auth);
        Assert.Contains("fields=client_business_id", meta.Calls[2].Address, StringComparison.Ordinal);
        Assert.Contains("/debug_token", meta.Calls[3].Address, StringComparison.Ordinal);
        Assert.Equal($"Bearer {AppId}|{AppSecret}", meta.Calls[3].Auth);
        Assert.Equal("Bearer PRIVATE-BUSINESS-TOKEN", meta.Calls[4].Auth);
    }

    [Fact]
    public async Task The_login_carries_the_customers_business_id_and_the_business_token_with_its_expiry()
    {
        var connection = await Connector(Meta()).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connection.IsSuccess, connection.Error);
        Assert.Equal("BUSINESS1", connection.Value!.BusinessId);
        Assert.Equal("PRIVATE-BUSINESS-TOKEN", connection.Value.BusinessToken!.Reveal());
        Assert.Equal(Now.UtcDateTime.AddSeconds(5184000), connection.Value.BusinessToken.ExpiresAt);
    }

    [Fact]
    public async Task A_login_whose_token_names_no_business_is_refused_and_not_connected()
    {
        var connection = await Connector(Meta(businessId: """{"id":"SYSTEMUSER1"}""")).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformRejected, connection.ErrorCode);
        Assert.Contains("business id", connection.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_login_missing_a_permission_is_refused_and_names_what_is_missing()
    {
        var granted = MetaAccountConnector.RequiredPermissions.Where(p => p != "pages_manage_engagement").ToArray();

        var connection = await Connector(Meta(scopes: Scopes(granted))).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.Forbidden, connection.ErrorCode);
        Assert.Contains("pages_manage_engagement", connection.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_login_that_granted_no_page_is_refused()
    {
        var connection = await Connector(Meta(pages: """{"data":[]}""")).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.InvalidRequest, connection.ErrorCode);
    }

    [Fact]
    public async Task A_page_listed_without_its_token_is_refused_and_not_skipped()
    {
        var connection = await Connector(Meta(pages: """{"data":[{"id":"PAGE1","name":"Geek @ Your Spot"}]}"""))
            .ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformRejected, connection.ErrorCode);
    }

    [Fact]
    public async Task A_code_meta_refuses_fails_with_its_code_and_without_meta_s_words()
    {
        var meta = new Recorder
        {
            Respond = (_, _) => ScriptedModelHandler.Json(HttpStatusCode.BadRequest,
                """{"error":{"code":100,"message":"PRIVATE code has expired","fbtrace_id":"T1"}}"""),
        };

        var connection = await Connector(meta).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformRejected, connection.ErrorCode);
        Assert.DoesNotContain("PRIVATE", connection.Error, StringComparison.Ordinal);
        Assert.Single(meta.Calls);
    }

    [Fact]
    public async Task A_page_token_has_no_renewal()
    {
        var renewed = await Connector(new Recorder { Respond = (_, _) => throw new InvalidOperationException() })
            .RefreshTokenAsync(new SocialToken("t"));

        Assert.Equal(SocialFailureCodes.NotSupported, renewed.ErrorCode);
    }

    [Fact]
    public async Task A_token_meta_calls_invalid_is_token_invalid()
    {
        var meta = new Recorder { Respond = (_, _) => ScriptedModelHandler.Json(HttpStatusCode.OK, """{"data":{"is_valid":false}}""") };

        var status = await Connector(meta).GetTokenStatusAsync(new SocialToken("t"));

        Assert.Equal(SocialFailureCodes.TokenInvalid, status.ErrorCode);
        Assert.Equal($"Bearer {AppId}|{AppSecret}", Assert.Single(meta.Calls).Auth);
        Assert.DoesNotContain(AppSecret, meta.Calls[0].Address, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_webhook_counts_as_subscribed_only_when_meta_lists_the_feed_field_for_this_app()
    {
        var page = new SocialAccount { Id = Guid.NewGuid(), Platform = SocialPlatforms.Facebook, PlatformAccountId = "PAGE1" };
        Recorder Subscriptions(string listed) => new()
        {
            Respond = (request, _) => request.Method == HttpMethod.Post
                ? ScriptedModelHandler.Json(HttpStatusCode.OK, """{"success":true}""")
                : ScriptedModelHandler.Json(HttpStatusCode.OK, listed),
        };
        var webhook = new Uri("https://api.geekatyourspot.com/api/social/webhooks/meta");

        var good = Subscriptions($$$"""{"data":[{"id":"{{{AppId}}}","subscribed_fields":["feed"]}]}""");
        var subscribed = await Connector(good).EnsureWebhookSubscriptionAsync(page, new SocialToken("PRIVATE-PAGE-TOKEN"), webhook);
        var missing = await Connector(Subscriptions("""{"data":[{"id":"OTHER-APP","subscribed_fields":["feed"]}]}"""))
            .EnsureWebhookSubscriptionAsync(page, new SocialToken("PRIVATE-PAGE-TOKEN"), webhook);

        Assert.True(subscribed.IsSuccess, subscribed.Error);
        Assert.Contains("feed", subscribed.Value!.Fields);
        Assert.Contains("subscribed_fields=feed", good.Calls[0].Body, StringComparison.Ordinal);
        Assert.EndsWith("/PAGE1/subscribed_apps", new Uri(good.Calls[0].Address).AbsolutePath, StringComparison.Ordinal);
        Assert.Equal(SocialFailureCodes.PlatformRejected, missing.ErrorCode);
    }

    [Fact]
    public async Task Removing_the_webhook_deletes_the_pages_subscription_and_counts_only_when_meta_confirms()
    {
        var page = new SocialAccount { Id = Guid.NewGuid(), Platform = SocialPlatforms.Facebook, PlatformAccountId = "PAGE1" };
        var confirmed = new Recorder { Respond = (_, _) => ScriptedModelHandler.Json(HttpStatusCode.OK, """{"success":true}""") };
        var unconfirmed = new Recorder { Respond = (_, _) => ScriptedModelHandler.Json(HttpStatusCode.OK, """{"success":false}""") };
        var refused = new Recorder { Respond = (_, _) => ScriptedModelHandler.Json(HttpStatusCode.BadRequest, """{"error":{"message":"nope","type":"OAuthException","code":100}}""") };

        var ok = await Connector(confirmed).RemoveWebhookSubscriptionAsync(page, new SocialToken("PRIVATE-PAGE-TOKEN"));
        var notConfirmed = await Connector(unconfirmed).RemoveWebhookSubscriptionAsync(page, new SocialToken("PRIVATE-PAGE-TOKEN"));
        var rejected = await Connector(refused).RemoveWebhookSubscriptionAsync(page, new SocialToken("PRIVATE-PAGE-TOKEN"));

        Assert.True(ok.IsSuccess, ok.Error);
        var call = Assert.Single(confirmed.Calls);
        Assert.Equal(HttpMethod.Delete, call.Method);
        Assert.EndsWith("/PAGE1/subscribed_apps", new Uri(call.Address).AbsolutePath, StringComparison.Ordinal);
        Assert.False(notConfirmed.IsSuccess);
        Assert.Equal(SocialFailureCodes.PlatformRejected, notConfirmed.ErrorCode);
        Assert.False(rejected.IsSuccess);
        Assert.DoesNotContain("PRIVATE-PAGE-TOKEN", rejected.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Removing_the_webhook_refuses_another_platform_without_calling_meta()
    {
        var meta = new Recorder { Respond = (_, _) => throw new InvalidOperationException("must not call") };
        var linkedIn = new SocialAccount { Platform = SocialPlatforms.LinkedInOrganization, PlatformAccountId = "ORG1" };

        var result = await Connector(meta).RemoveWebhookSubscriptionAsync(linkedIn, new SocialToken("t"));

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Empty(meta.Calls);
    }

    // ----- Instagram accounts that ride on the Page login -----

    private static string PageWithInstagram(string igId = "IG1", string username = "geekatyourspot") =>
        $$"""{"instagram_business_account":{"id":"{{igId}}","username":"{{username}}"},"id":"PAGE1"}""";

    private static Recorder MetaWithInstagram(string? scopes, Func<string> pageRead) => new()
    {
        Respond = (request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/PAGE1", StringComparison.Ordinal))
                return ScriptedModelHandler.Json(HttpStatusCode.OK, pageRead());
            return Meta(scopes).Respond(request, body);
        },
    };

    private static string[] WithInstagramPermissions() =>
        MetaAccountConnector.RequiredPermissions.Concat(MetaAccountConnector.InstagramPermissions).ToArray();

    [Fact]
    public async Task A_page_that_links_an_instagram_account_gives_that_account_too_with_the_pages_token()
    {
        var meta = MetaWithInstagram(Scopes(WithInstagramPermissions()), () => PageWithInstagram());

        var connection = await Connector(meta).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connection.IsSuccess, connection.Error);
        Assert.Equal(2, connection.Value!.Accounts.Count);
        var page = connection.Value.Accounts[0];
        var instagram = connection.Value.Accounts[1];
        Assert.Equal(SocialPlatforms.Facebook, page.Platform);
        Assert.Equal(SocialPlatforms.Instagram, instagram.Platform);
        Assert.Equal("IG1", instagram.PlatformAccountId);
        Assert.Equal("geekatyourspot", instagram.DisplayName);
        Assert.Equal("PRIVATE-PAGE-TOKEN", instagram.Token.Reveal());
        Assert.Empty(connection.Value.Notices);

        var read = Assert.Single(meta.Calls, call => new Uri(call.Address).AbsolutePath.EndsWith("/PAGE1", StringComparison.Ordinal));
        Assert.Equal(HttpMethod.Get, read.Method);
        Assert.Equal("Bearer PRIVATE-PAGE-TOKEN", read.Auth);
        Assert.Contains("instagram_business_account", Uri.UnescapeDataString(read.Address), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", read.Address, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_with_no_linked_instagram_account_is_connected_alone_and_says_so_in_a_notice()
    {
        var meta = MetaWithInstagram(Scopes(WithInstagramPermissions()), () => """{"id":"PAGE1"}""");

        var connection = await Connector(meta).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connection.IsSuccess, connection.Error);
        Assert.Equal(SocialPlatforms.Facebook, Assert.Single(connection.Value!.Accounts).Platform);
        var notice = Assert.Single(connection.Value.Notices);
        Assert.Contains("has no linked Instagram professional account", notice, StringComparison.Ordinal);
        Assert.Contains("Link the account to the Page in Meta", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_instagram_permissions_no_instagram_call_is_made_and_the_missing_ones_are_named()
    {
        var meta = Meta();

        var connection = await Connector(meta).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connection.IsSuccess, connection.Error);
        Assert.Equal(SocialPlatforms.Facebook, Assert.Single(connection.Value!.Accounts).Platform);
        var notice = Assert.Single(connection.Value.Notices);
        Assert.StartsWith("No Instagram account was connected", notice, StringComparison.Ordinal);
        foreach (var permission in MetaAccountConnector.InstagramPermissions)
            Assert.Contains(permission, notice, StringComparison.Ordinal);
        Assert.DoesNotContain(meta.Calls, call => new Uri(call.Address).AbsolutePath.EndsWith("/PAGE1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task One_missing_instagram_permission_is_named_alone()
    {
        var meta = Meta(Scopes(MetaAccountConnector.RequiredPermissions.Append("instagram_basic").ToArray()));

        var connection = await Connector(meta).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        var notice = Assert.Single(connection.Value!.Notices);
        Assert.Contains("instagram_content_publish", notice, StringComparison.Ordinal);
        Assert.DoesNotContain("instagram_basic", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_instagram_read_meta_refuses_leaves_that_account_out_says_so_and_keeps_the_page()
    {
        var meta = new Recorder
        {
            Respond = (request, body) => request.RequestUri!.AbsolutePath.EndsWith("/PAGE1", StringComparison.Ordinal)
                ? ScriptedModelHandler.Json(HttpStatusCode.BadRequest, """{"error":{"message":"Permissions error","type":"OAuthException","code":10}}""")
                : Meta(Scopes(WithInstagramPermissions())).Respond(request, body),
        };

        var connection = await Connector(meta).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connection.IsSuccess, connection.Error);
        Assert.Equal(SocialPlatforms.Facebook, Assert.Single(connection.Value!.Accounts).Platform);
        var notice = Assert.Single(connection.Value.Notices);
        Assert.Contains("Geek @ Your Spot", notice, StringComparison.Ordinal);
        Assert.Contains("could not be read", notice, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_linked_account_without_an_id_is_left_out_and_said()
    {
        var meta = MetaWithInstagram(Scopes(WithInstagramPermissions()), () => """{"instagram_business_account":{"username":"x"},"id":"PAGE1"}""");

        var connection = await Connector(meta).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialPlatforms.Facebook, Assert.Single(connection.Value!.Accounts).Platform);
        Assert.Contains("without its id", Assert.Single(connection.Value.Notices), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_instagram_account_is_not_subscribed_to_any_event_and_no_call_is_made_for_it()
    {
        var meta = new Recorder { Respond = (_, _) => throw new InvalidOperationException("must not call") };
        var instagram = new SocialAccount { Platform = SocialPlatforms.Instagram, PlatformAccountId = "IG1" };

        var subscribed = await Connector(meta).EnsureWebhookSubscriptionAsync(
            instagram, new SocialToken("t"), new Uri("https://api.example.test/api/social/webhooks/meta"));

        Assert.True(subscribed.IsSuccess, subscribed.Error);
        Assert.False(subscribed.Value!.Active);
        Assert.Empty(subscribed.Value.Fields);
        Assert.Empty(meta.Calls);
    }

    [Fact]
    public async Task Removing_an_instagram_accounts_webhook_has_nothing_to_remove_and_calls_nothing()
    {
        var meta = new Recorder { Respond = (_, _) => throw new InvalidOperationException("must not call") };
        var instagram = new SocialAccount { Platform = SocialPlatforms.Instagram, PlatformAccountId = "IG1" };

        var result = await Connector(meta).RemoveWebhookSubscriptionAsync(instagram, new SocialToken("t"));

        Assert.True(result.IsSuccess, result.Error);
        Assert.False(result.Value, "nothing was subscribed, so nothing is claimed as Meta's confirmation");
        Assert.Empty(meta.Calls);
    }

    [Fact]
    public async Task Subscribing_refuses_another_platform_without_calling_meta()
    {
        var meta = new Recorder { Respond = (_, _) => throw new InvalidOperationException("must not call") };
        var linkedIn = new SocialAccount { Platform = SocialPlatforms.LinkedInOrganization, PlatformAccountId = "ORG1" };

        var result = await Connector(meta).EnsureWebhookSubscriptionAsync(
            linkedIn, new SocialToken("t"), new Uri("https://api.example.test/api/social/webhooks/meta"));

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Empty(meta.Calls);
    }
}

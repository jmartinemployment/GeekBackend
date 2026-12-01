using System.Net;
using GeekAPI.Services.Social.Connector;
using GeekAPI.Services.Social.LinkedIn;
using GeekApplication.Models.Social;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Connecting LinkedIn company Pages, against the answers LinkedIn's pages document: the sign-in address, the code
/// exchange (secret in the form body only), the scopes the token answer grants, the Pages the person administers, their
/// names, and every failure named by its status and never by what LinkedIn wrote in the body.
/// </summary>
public class LinkedInAccountConnectorTests
{
    private const string ClientId = "LI-CLIENT";
    private const string ClientSecret = "PRIVATE-LI-SECRET";
    private const string AccessToken = "PRIVATE-LI-TOKEN";
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 18, 0, 0, TimeSpan.Zero);
    private static readonly Uri Redirect = new("https://geek-social.geekatyourspot.com/connect/linkedin/callback");

    private static LinkedInOptions Options(bool configured = true) => LinkedInOptions.From(name => !configured ? null : name switch
    {
        LinkedInOptions.ClientIdVariable => ClientId,
        LinkedInOptions.ClientSecretVariable => ClientSecret,
        _ => null,
    });

    private sealed record Call(HttpMethod Method, string Address, string? Body, string? Auth, string? Version, string? Protocol);

    private sealed class Recorder : HttpMessageHandler
    {
        public List<Call> Calls { get; } = new();
        public required Func<HttpRequestMessage, HttpResponseMessage> Respond { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Calls.Add(new Call(
                request.Method,
                request.RequestUri!.ToString(),
                body,
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("Linkedin-Version", out var v) ? v.Single() : null,
                request.Headers.TryGetValues("X-Restli-Protocol-Version", out var p) ? p.Single() : null));
            return Respond(request);
        }
    }

    private const string GrantedToken =
        """{"access_token":"PRIVATE-LI-TOKEN","expires_in":5184000,"scope":"rw_organization_admin,w_organization_social,r_organization_social_feed,w_organization_social_feed"}""";

    private const string TwoRoles =
        """{"elements":[{"role":"ADMINISTRATOR","state":"APPROVED","roleAssignee":"urn:li:person:P1","organization":"urn:li:organization:111"},{"role":"ADMINISTRATOR","state":"APPROVED","roleAssignee":"urn:li:person:P1","organizationTarget":"urn:li:organization:222"}],"paging":{"count":100,"start":0,"links":[]}}""";

    private static Recorder LinkedIn(
        string token = GrantedToken,
        string roles = TwoRoles,
        Func<string, HttpResponseMessage>? organization = null,
        HttpStatusCode tokenStatus = HttpStatusCode.OK) => new()
    {
        Respond = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/oauth/v2/accessToken")
                return ScriptedModelHandler.Json(tokenStatus, token);
            if (path == "/rest/organizationAcls")
                return ScriptedModelHandler.Json(HttpStatusCode.OK, roles);
            if (path.StartsWith("/rest/organizations/", StringComparison.Ordinal))
            {
                var id = path["/rest/organizations/".Length..];
                return organization?.Invoke(id)
                    ?? ScriptedModelHandler.Json(HttpStatusCode.OK, $$"""{"id":{{id}},"localizedName":"Page {{id}}","vanityName":"page-{{id}}"}""");
            }

            throw new InvalidOperationException($"Unexpected call {request.Method} {request.RequestUri}");
        },
    };

    private static LinkedInAccountConnector Connector(Recorder handler, bool configured = true) =>
        new(Options(configured),
            new LinkedInClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.linkedin.com/") }),
            new MetaEngagementReaderTests.FixedClock(Now));

    private static Recorder NoCall() => new() { Respond = r => throw new InvalidOperationException($"No call expected: {r.RequestUri}") };

    [Fact]
    public void The_sign_in_address_is_LinkedIns_with_the_scopes_space_delimited_and_no_secret()
    {
        var url = Connector(NoCall()).BuildAuthorizationUrl("STATE1", Redirect);

        Assert.True(url.IsSuccess, url.Error);
        var address = url.Value!.AbsoluteUri;
        Assert.StartsWith("https://www.linkedin.com/oauth/v2/authorization?", address, StringComparison.Ordinal);
        Assert.Contains("response_type=code", address, StringComparison.Ordinal);
        Assert.Contains($"client_id={ClientId}", address, StringComparison.Ordinal);
        Assert.Contains("state=STATE1", address, StringComparison.Ordinal);
        Assert.Contains($"redirect_uri={Uri.EscapeDataString(Redirect.ToString())}", address, StringComparison.Ordinal);
        Assert.Contains("scope=w_organization_social%20rw_organization_admin%20r_organization_social_feed%20w_organization_social_feed", address, StringComparison.Ordinal);
        Assert.DoesNotContain(ClientSecret, address, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_the_apps_settings_nothing_starts_and_the_missing_variables_are_named()
    {
        var url = Connector(NoCall(), configured: false).BuildAuthorizationUrl("STATE1", Redirect);

        Assert.Equal(SocialFailureCodes.NotConfigured, url.ErrorCode);
        Assert.Contains(LinkedInOptions.ClientIdVariable, url.Error, StringComparison.Ordinal);
        Assert.Contains(LinkedInOptions.ClientSecretVariable, url.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_plain_http_redirect_is_refused()
    {
        var url = Connector(NoCall()).BuildAuthorizationUrl("STATE1", new Uri("http://geek-social.geekatyourspot.com/callback"));

        Assert.Equal(SocialFailureCodes.InvalidRequest, url.ErrorCode);
    }

    [Fact]
    public async Task The_code_becomes_one_account_per_administered_Page_each_named_and_holding_the_member_token()
    {
        var handler = LinkedIn();

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connected.IsSuccess, connected.Error);
        var accounts = connected.Value!.Accounts;
        Assert.Equal(new[] { "111", "222" }, accounts.Select(a => a.PlatformAccountId).ToArray());
        Assert.Equal(new[] { "Page 111", "Page 222" }, accounts.Select(a => a.DisplayName).ToArray());
        Assert.All(accounts, a =>
        {
            Assert.Equal(SocialPlatforms.LinkedInOrganization, a.Platform);
            Assert.Equal(AccessToken, a.Token.Reveal());
            Assert.Equal(Now.UtcDateTime.AddSeconds(5184000), a.Token.ExpiresAt);
        });
        Assert.Empty(connected.Value.Notices);
        Assert.Null(connected.Value.BusinessId);
    }

    [Fact]
    public async Task The_exchange_sends_the_secret_in_the_form_body_and_every_API_call_carries_the_token_and_both_version_headers()
    {
        var handler = LinkedIn();

        await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        var exchange = handler.Calls[0];
        Assert.Equal(HttpMethod.Post, exchange.Method);
        Assert.Equal("https://www.linkedin.com/oauth/v2/accessToken", exchange.Address);
        Assert.Contains("grant_type=authorization_code", exchange.Body, StringComparison.Ordinal);
        Assert.Contains("code=CODE1", exchange.Body, StringComparison.Ordinal);
        Assert.Contains($"client_secret={ClientSecret}", exchange.Body, StringComparison.Ordinal);
        Assert.Contains($"redirect_uri={Uri.EscapeDataString(Redirect.ToString())}", exchange.Body, StringComparison.Ordinal);

        Assert.All(handler.Calls, c => Assert.DoesNotContain(ClientSecret, c.Address, StringComparison.Ordinal));
        Assert.All(handler.Calls, c => Assert.DoesNotContain(AccessToken, c.Address, StringComparison.Ordinal));

        var apiCalls = handler.Calls.Skip(1).ToList();
        Assert.Equal(3, apiCalls.Count);
        Assert.All(apiCalls, c =>
        {
            Assert.StartsWith("https://api.linkedin.com/rest/", c.Address, StringComparison.Ordinal);
            Assert.Equal($"Bearer {AccessToken}", c.Auth);
            Assert.Equal(LinkedInClient.ApiVersion, c.Version);
            Assert.Equal("2.0.0", c.Protocol);
        });
        Assert.Contains("q=roleAssignee&role=ADMINISTRATOR&state=APPROVED&count=100&start=0", apiCalls[0].Address, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sign_in_that_did_not_grant_a_scope_is_refused_with_the_scope_named_and_no_Page_is_read()
    {
        var handler = LinkedIn(token: """{"access_token":"PRIVATE-LI-TOKEN","expires_in":5184000,"scope":"rw_organization_admin"}""");

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.Forbidden, connected.ErrorCode);
        Assert.Contains("w_organization_social", connected.Error, StringComparison.Ordinal);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task A_sign_in_that_did_not_grant_the_comment_scopes_is_refused_with_them_named()
    {
        var handler = LinkedIn(token: """{"access_token":"PRIVATE-LI-TOKEN","expires_in":5184000,"scope":"rw_organization_admin,w_organization_social"}""");

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.Forbidden, connected.ErrorCode);
        Assert.Contains("r_organization_social_feed", connected.Error, StringComparison.Ordinal);
        Assert.Contains("w_organization_social_feed", connected.Error, StringComparison.Ordinal);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task A_login_that_administers_no_Page_is_refused_and_says_so()
    {
        var handler = LinkedIn(roles: """{"elements":[],"paging":{"count":100,"start":0}}""");

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.Forbidden, connected.ErrorCode);
        Assert.Contains("no company Page", connected.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Page_LinkedIn_will_not_describe_is_left_out_with_a_notice_and_the_others_connect()
    {
        var handler = LinkedIn(organization: id => id == "111"
            ? ScriptedModelHandler.Json(HttpStatusCode.Forbidden, """{"message":"PRIVATE","status":403}""")
            : null!);

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connected.IsSuccess, connected.Error);
        Assert.Equal("222", Assert.Single(connected.Value!.Accounts).PlatformAccountId);
        var notice = Assert.Single(connected.Value.Notices);
        Assert.Contains("111", notice, StringComparison.Ordinal);
        Assert.Contains("HTTP 403", notice, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task When_no_Page_can_be_described_the_connect_fails_and_names_why()
    {
        var handler = LinkedIn(organization: _ => ScriptedModelHandler.Json(HttpStatusCode.Forbidden, "{}"));

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.Forbidden, connected.ErrorCode);
        Assert.Contains("111", connected.Error, StringComparison.Ordinal);
        Assert.Contains("222", connected.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Page_lookup_that_fails_for_any_other_reason_stops_the_connect()
    {
        var handler = LinkedIn(organization: _ => ScriptedModelHandler.Json(HttpStatusCode.ServiceUnavailable, "{}"));

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformUnavailable, connected.ErrorCode);
    }

    [Fact]
    public async Task A_Page_described_without_a_name_is_not_connected_under_a_made_up_one()
    {
        var handler = LinkedIn(organization: id => ScriptedModelHandler.Json(HttpStatusCode.OK, $$"""{"id":{{id}},"vanityName":"page"}"""));

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformRejected, connected.ErrorCode);
    }

    [Fact]
    public async Task A_refused_exchange_names_LinkedIns_error_word_and_not_its_description()
    {
        var handler = LinkedIn(
            token: """{"error":"invalid_request","error_description":"PRIVATE detail"}""",
            tokenStatus: HttpStatusCode.BadRequest);

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformRejected, connected.ErrorCode);
        Assert.Contains("invalid_request", connected.Error, StringComparison.Ordinal);
        Assert.Contains("HTTP 400", connected.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", connected.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_without_its_lifetime_is_refused()
    {
        var handler = LinkedIn(token: """{"access_token":"PRIVATE-LI-TOKEN","scope":"rw_organization_admin,w_organization_social,r_organization_social_feed,w_organization_social_feed"}""");

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformRejected, connected.ErrorCode);
    }

    [Fact]
    public async Task A_role_without_a_Page_id_stops_the_connect()
    {
        var handler = LinkedIn(roles: """{"elements":[{"role":"ADMINISTRATOR","state":"APPROVED"}]}""");

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformRejected, connected.ErrorCode);
    }

    [Fact]
    public async Task A_role_on_something_that_is_not_a_company_Page_is_left_out_with_a_notice_and_the_Pages_connect()
    {
        var handler = LinkedIn(roles: """{"elements":[{"organization":"urn:li:organizationBrand:900"},{"organization":"urn:li:organization:111"}]}""");

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connected.IsSuccess, connected.Error);
        Assert.Equal("111", Assert.Single(connected.Value!.Accounts).PlatformAccountId);
        Assert.Contains("urn:li:organizationBrand:900", Assert.Single(connected.Value.Notices), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_login_with_only_roles_that_are_not_company_Pages_is_refused_and_names_them()
    {
        var handler = LinkedIn(roles: """{"elements":[{"organization":"urn:li:organizationBrand:900"}]}""");

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.Forbidden, connected.ErrorCode);
        Assert.Contains("urn:li:organizationBrand:900", connected.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Jane Smith PRIVATE")]
    [InlineData("urn:li:organization:not-a-number")]
    public async Task A_role_whose_id_cannot_be_read_stops_the_connect_and_is_not_shown(string urn)
    {
        var handler = LinkedIn(roles: $$"""{"elements":[{"organization":"{{urn}}"}]}""");

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformRejected, connected.ErrorCode);
        Assert.DoesNotContain(urn, connected.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_full_page_of_roles_is_followed_by_the_next_page()
    {
        var full = string.Join(",", Enumerable.Range(1, 100).Select(i => $$"""{"organization":"urn:li:organization:{{i}}"}"""));
        var handler = new Recorder
        {
            Respond = request =>
            {
                var address = request.RequestUri!;
                if (address.AbsolutePath == "/oauth/v2/accessToken")
                    return ScriptedModelHandler.Json(HttpStatusCode.OK, GrantedToken);
                if (address.AbsolutePath == "/rest/organizationAcls")
                    return ScriptedModelHandler.Json(HttpStatusCode.OK, address.Query.Contains("start=0", StringComparison.Ordinal)
                        ? $$"""{"elements":[{{full}}]}"""
                        : """{"elements":[{"organization":"urn:li:organization:101"}]}""");
                var id = address.AbsolutePath["/rest/organizations/".Length..];
                return ScriptedModelHandler.Json(HttpStatusCode.OK, $$"""{"localizedName":"Page {{id}}"}""");
            },
        };

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connected.IsSuccess, connected.Error);
        Assert.Equal(101, connected.Value!.Accounts.Count);
        Assert.Contains(handler.Calls, c => c.Address.Contains("start=100", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_token_LinkedIn_refuses_while_listing_Pages_is_token_invalid()
    {
        var handler = new Recorder
        {
            Respond = request => request.RequestUri!.AbsolutePath == "/oauth/v2/accessToken"
                ? ScriptedModelHandler.Json(HttpStatusCode.OK, GrantedToken)
                : ScriptedModelHandler.Json(HttpStatusCode.Unauthorized, """{"message":"PRIVATE"}"""),
        };

        var connected = await Connector(handler).ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.TokenInvalid, connected.ErrorCode);
        Assert.DoesNotContain("PRIVATE", connected.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_event_subscription_is_made_and_the_answer_says_it_is_inactive()
    {
        var connector = Connector(NoCall());
        var page = new SocialAccount { Platform = SocialPlatforms.LinkedInOrganization, PlatformAccountId = "111" };
        var token = new SocialToken(AccessToken);

        var subscribed = await connector.EnsureWebhookSubscriptionAsync(page, token, new Uri("https://api.test/api/social/webhooks/linkedin"));
        var removed = await connector.RemoveWebhookSubscriptionAsync(page, token);

        Assert.True(subscribed.IsSuccess);
        Assert.False(subscribed.Value!.Active);
        Assert.True(removed.IsSuccess);
        Assert.False(removed.Value, "nothing was subscribed, so nothing is claimed as LinkedIn's confirmation");
        var facebook = new SocialAccount { Platform = SocialPlatforms.Facebook, PlatformAccountId = "PAGE1" };
        Assert.Equal(SocialFailureCodes.InvalidRequest, (await connector.EnsureWebhookSubscriptionAsync(facebook, token, new Uri("https://api.test/x"))).ErrorCode);
    }

    [Fact]
    public async Task A_LinkedIn_token_is_not_renewed_so_it_is_used_until_it_expires()
    {
        var renewed = await Connector(NoCall()).RefreshTokenAsync(new SocialToken(AccessToken, Now.UtcDateTime.AddDays(1)));

        Assert.Equal(SocialFailureCodes.NotSupported, renewed.ErrorCode);
    }

    [Fact]
    public async Task The_token_check_asks_for_one_role_and_reports_the_expiry_given_at_sign_in()
    {
        var handler = LinkedIn();
        var expires = Now.UtcDateTime.AddDays(30);

        var status = await Connector(handler).GetTokenStatusAsync(new SocialToken(AccessToken, expires));

        Assert.True(status.IsSuccess, status.Error);
        Assert.True(status.Value!.IsValid);
        Assert.Equal(expires, status.Value.ExpiresAt);
        Assert.Contains("count=1&start=0", Assert.Single(handler.Calls).Address, StringComparison.Ordinal);
    }
}

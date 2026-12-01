using System.Net;
using GeekAPI.Services.Social.Connector;
using GeekAPI.Services.Social.LinkedIn;
using GeekApplication.Models.Social;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Connecting a person's own LinkedIn profile, against the answers LinkedIn's pages document: the second app's sign-in
/// address, the code exchange, the one scope posting needs, whose profile it is, and every failure named by its status and
/// never by what LinkedIn wrote in the body.
/// </summary>
public class LinkedInMemberConnectorTests
{
    private const string ClientId = "LI-MEMBER-CLIENT";
    private const string ClientSecret = "PRIVATE-LI-MEMBER-SECRET";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);
    private static readonly Uri Redirect = new("https://geek-social.geekatyourspot.com/connect/linkedin-profile/callback");
    private static readonly SocialToken Token = new("PRIVATE-LI-TOKEN");

    private const string GrantedToken =
        """{"access_token":"PRIVATE-LI-TOKEN","expires_in":5184000,"scope":"openid,profile,w_member_social","id_token":"PRIVATE"}""";

    private const string Person = """{"sub":"782bbtaQ","name":"John Doe","given_name":"John","family_name":"Doe","locale":"en-US"}""";

    private sealed record Call(HttpMethod Method, string Address, string? Body, string? Auth);

    private static (LinkedInMemberConnector Connector, List<Call> Calls) Build(
        string token = GrantedToken, string person = Person, HttpStatusCode tokenStatus = HttpStatusCode.OK,
        HttpStatusCode personStatus = HttpStatusCode.OK, bool configured = true)
    {
        var calls = new List<Call>();
        var handler = new ScriptedModelHandler((request, body) =>
        {
            calls.Add(new Call(request.Method, request.RequestUri!.ToString(), body, request.Headers.Authorization?.ToString()));
            return request.RequestUri!.AbsolutePath switch
            {
                "/oauth/v2/accessToken" => ScriptedModelHandler.Json(tokenStatus, token),
                "/v2/userinfo" => ScriptedModelHandler.Json(personStatus, person),
                _ => throw new InvalidOperationException($"Unexpected call {request.Method} {request.RequestUri}"),
            };
        });
        var options = LinkedInMemberOptions.From(name => !configured ? null : name switch
        {
            LinkedInMemberOptions.ClientIdVariable => ClientId,
            LinkedInMemberOptions.ClientSecretVariable => ClientSecret,
            _ => null,
        });
        var client = new LinkedInClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.linkedin.com/") });
        return (new LinkedInMemberConnector(options, client, new MetaEngagementReaderTests.FixedClock(Now)), calls);
    }

    [Fact]
    public void The_sign_in_asks_for_who_the_person_is_and_posting_and_for_nothing_else()
    {
        var (connector, calls) = Build();

        var url = connector.BuildAuthorizationUrl("STATE1", Redirect);

        Assert.True(url.IsSuccess, url.Error);
        var address = url.Value!.AbsoluteUri;
        Assert.StartsWith("https://www.linkedin.com/oauth/v2/authorization?", address, StringComparison.Ordinal);
        Assert.Contains($"client_id={ClientId}", address, StringComparison.Ordinal);
        Assert.Contains("state=STATE1", address, StringComparison.Ordinal);
        Assert.Contains($"redirect_uri={Uri.EscapeDataString(Redirect.ToString())}", address, StringComparison.Ordinal);
        Assert.EndsWith("scope=openid%20profile%20w_member_social", address, StringComparison.Ordinal);
        Assert.DoesNotContain(ClientSecret, address, StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [Fact]
    public void Without_the_profile_apps_own_settings_nothing_starts_and_they_are_named()
    {
        var url = Build(configured: false).Connector.BuildAuthorizationUrl("STATE1", Redirect);

        Assert.Equal(SocialFailureCodes.NotConfigured, url.ErrorCode);
        Assert.Contains("GEEK_SOCIAL_LINKEDIN_MEMBER_CLIENT_ID", url.Error, StringComparison.Ordinal);
        Assert.Contains("GEEK_SOCIAL_LINKEDIN_MEMBER_CLIENT_SECRET", url.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_code_becomes_the_persons_one_profile_with_the_token_and_its_60_days()
    {
        var (connector, calls) = Build();

        var connected = await connector.ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.True(connected.IsSuccess, connected.Error);
        var account = Assert.Single(connected.Value!.Accounts);
        Assert.Equal(SocialPlatforms.LinkedInMember, account.Platform);
        Assert.Equal("782bbtaQ", account.PlatformAccountId);
        Assert.Equal("John Doe", account.DisplayName);
        Assert.Equal("PRIVATE-LI-TOKEN", account.Token.Reveal());
        Assert.Equal(Now.UtcDateTime.AddDays(60), account.Token.ExpiresAt);

        Assert.Equal(2, calls.Count);
        Assert.Equal("https://www.linkedin.com/oauth/v2/accessToken", calls[0].Address);
        Assert.Contains($"client_secret={ClientSecret}", calls[0].Body, StringComparison.Ordinal);
        Assert.Equal("https://api.linkedin.com/v2/userinfo", calls[1].Address);
        Assert.Equal("Bearer PRIVATE-LI-TOKEN", calls[1].Auth);
    }

    [Fact]
    public async Task A_sign_in_that_did_not_grant_posting_is_refused_and_no_profile_is_read()
    {
        var (connector, calls) = Build(token: """{"access_token":"PRIVATE-LI-TOKEN","expires_in":5184000,"scope":"openid,profile"}""");

        var connected = await connector.ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.Forbidden, connected.ErrorCode);
        Assert.Contains("w_member_social", connected.Error, StringComparison.Ordinal);
        Assert.Contains("Share on LinkedIn", connected.Error, StringComparison.Ordinal);
        Assert.Single(calls);
    }

    [Theory]
    [InlineData("""{"name":"John Doe"}""")]
    [InlineData("""{"sub":"","name":"John Doe"}""")]
    [InlineData("""{"sub":"urn:li:person:782bbtaQ","name":"John Doe"}""")]
    [InlineData("""{"sub":"782 bbtaQ","name":"John Doe"}""")]
    [InlineData("""{"sub":"782bbtaQ"}""")]
    [InlineData("""{"sub":"782bbtaQ","name":"  "}""")]
    public async Task A_profile_without_a_usable_id_or_a_name_is_not_connected_under_a_made_up_one(string person)
    {
        var connected = await Build(person: person).Connector.ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.PlatformRejected, connected.ErrorCode);
    }

    [Fact]
    public async Task A_profile_LinkedIn_will_not_describe_connects_nothing_and_its_text_is_not_shown()
    {
        var (connector, _) = Build(personStatus: HttpStatusCode.Forbidden, person: """{"message":"PRIVATE","code":"ACCESS_DENIED","serviceErrorCode":100}""");

        var connected = await connector.ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.Equal(SocialFailureCodes.Forbidden, connected.ErrorCode);
        Assert.Contains("ACCESS_DENIED", connected.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", connected.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_exchange_names_LinkedIns_error_word_and_not_its_description()
    {
        var (connector, calls) = Build(
            token: """{"error":"invalid_request","error_description":"PRIVATE"}""", tokenStatus: HttpStatusCode.BadRequest);

        var connected = await connector.ExchangeAuthorizationCodeAsync("CODE1", Redirect);

        Assert.False(connected.IsSuccess);
        Assert.Contains("invalid_request", connected.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", connected.Error, StringComparison.Ordinal);
        Assert.Single(calls);
    }

    [Fact]
    public async Task The_token_is_not_renewed_and_its_check_asks_whose_it_is()
    {
        var (connector, calls) = Build();

        var renewed = await connector.RefreshTokenAsync(Token);
        var status = await connector.GetTokenStatusAsync(Token);

        Assert.Equal(SocialFailureCodes.NotSupported, renewed.ErrorCode);
        Assert.True(status.IsSuccess, status.Error);
        Assert.True(status.Value!.IsValid);
        Assert.Equal("https://api.linkedin.com/v2/userinfo", Assert.Single(calls).Address);
    }

    [Fact]
    public async Task No_event_subscription_is_made_or_removed_and_another_networks_account_is_refused()
    {
        var (connector, calls) = Build();
        var profile = new SocialAccount { Platform = SocialPlatforms.LinkedInMember, PlatformAccountId = "782bbtaQ" };
        var page = new SocialAccount { Platform = SocialPlatforms.LinkedInOrganization, PlatformAccountId = "111" };
        var webhook = new Uri("https://api.geekatyourspot.com/api/social/webhooks/linkedin");

        var subscribed = await connector.EnsureWebhookSubscriptionAsync(profile, Token, webhook);
        var removed = await connector.RemoveWebhookSubscriptionAsync(profile, Token);

        Assert.True(subscribed.IsSuccess);
        Assert.False(subscribed.Value!.Active);
        Assert.True(removed.IsSuccess);
        Assert.False(removed.Value);
        Assert.Equal(SocialFailureCodes.InvalidRequest, (await connector.EnsureWebhookSubscriptionAsync(page, Token, webhook)).ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, (await connector.RemoveWebhookSubscriptionAsync(page, Token)).ErrorCode);
        Assert.Empty(calls);
    }
}

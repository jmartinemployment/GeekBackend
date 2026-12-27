using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Sending;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SocialAccount = GeekApplication.Models.Publishing.SocialAccount;
using SocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;
using ConnectSocialAccountCommand = GeekApplication.Models.Publishing.ConnectSocialAccountCommand;

namespace GeekBackend.Tests.Publishing;

public sealed class InstagramDirectConnectorAndPublishersTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-27T09:30:00Z");
    private static readonly ECDsa TestMediaKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ScriptHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Uri, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, body));
            return respond(request, body);
        }
    }

    private static HttpResponseMessage Json(object payload, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };

    private static PublishingPlatformSettings TestSettings(bool withInstagramDirect = true)
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var state = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return PublishingPlatformSettings.From(name => name switch
        {
            PublishingPlatformSettings.EncryptionKeyVariable => $"v1:{key}",
            PublishingPlatformSettings.StateKeyVariable => state,
            PublishingPlatformSettings.AppUrlVariable => "https://geek-social.geekatyourspot.com",
            InstagramDirectOptions.AppIdVariable when withInstagramDirect => "ig-app-123",
            InstagramDirectOptions.AppSecretVariable when withInstagramDirect => "ig-secret-456",
            _ => null,
        });
    }

    [Fact]
    public void InstagramDirectConnector_builds_authorize_url_and_reports_missing_when_unconfigured()
    {
        var unconfigured = new InstagramDirectConnector(new InstagramDirectOptions(null, null), new InstagramDirectClient(new HttpClient()), new FixedTime(Now));
        Assert.NotNull(unconfigured.Missing());
        Assert.False(unconfigured.AuthorizationUrl("st-1", new Uri("https://geek-social.geekatyourspot.com/connect/instagram/callback"), null).IsSuccess);

        var configured = new InstagramDirectConnector(new InstagramDirectOptions("ig-app-123", "ig-secret-456"), new InstagramDirectClient(new HttpClient()), new FixedTime(Now));
        Assert.Null(configured.Missing());
        var url = configured.AuthorizationUrl("st-1", new Uri("https://geek-social.geekatyourspot.com/connect/instagram/callback"), null);
        Assert.True(url.IsSuccess, url.Error);
        Assert.StartsWith("https://www.instagram.com/oauth/authorize?", url.Value!.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("client_id=ig-app-123", url.Value.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("instagram_business_basic%2Cinstagram_business_content_publish", url.Value.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InstagramDirectConnector_exchanges_code_for_long_lived_token_reads_username_and_refreshes()
    {
        var handler = new ScriptHandler((req, _) => (req.RequestUri!.Host, req.RequestUri.AbsolutePath) switch
        {
            ("api.instagram.com", "/oauth/access_token") => Json(new { access_token = "short-ig-tok", user_id = 17841400000012345L }),
            ("graph.instagram.com", "/access_token") => Json(new { access_token = "long-ig-tok-60d", token_type = "bearer", expires_in = 5184000 }),
            ("graph.instagram.com", "/v21.0/me") => Json(new { user_id = "17841400000012345", id = "999", username = "jmartinpersonal", name = "Jeff Martin" }),
            ("graph.instagram.com", "/refresh_access_token") => Json(new { access_token = "refreshed-ig-tok-60d", token_type = "bearer", expires_in = 5184000 }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var client = new InstagramDirectClient(new HttpClient(handler));
        var connector = new InstagramDirectConnector(new InstagramDirectOptions("ig-app-123", "ig-secret-456"), client, new FixedTime(Now));

        var offers = await connector.ExchangeAsync("auth-code#_", new Uri("https://geek-social.geekatyourspot.com/connect/instagram/callback"), null, CancellationToken.None);
        Assert.True(offers.IsSuccess, offers.Error);
        var offer = Assert.Single(offers.Value!.Offers);
        Assert.Equal(SocialAccountPlatforms.InstagramDirect, offer.Platform);
        Assert.Equal("17841400000012345", offer.PlatformAccountId);
        Assert.Equal("@jmartinpersonal", offer.DisplayName);
        Assert.Equal("long-ig-tok-60d", offer.AccessToken.Reveal());
        Assert.Equal("long-ig-tok-60d", offer.RefreshToken!.Reveal());

        var renewed = await connector.RenewAsync(offer.RefreshToken, CancellationToken.None);
        Assert.True(renewed.IsSuccess, renewed.Error);
        Assert.Equal("refreshed-ig-tok-60d", renewed.Value!.AccessToken.Reveal());
        Assert.Equal("refreshed-ig-tok-60d", renewed.Value.RefreshToken!.Reveal());
    }

    private sealed class SingleAccountStore(SocialAccountTokens tokens) : ISocialAccountStore
    {
        public Task<Result<SocialAccountTokens>> GetTokensForSenderAsync(Guid accountId, CancellationToken ct = default) =>
            Task.FromResult(Result<SocialAccountTokens>.Success(tokens));
        public Task<Result<IReadOnlyList<SocialAccount>>> ListAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<SocialAccount>> ConnectAsync(Guid workspaceId, ConnectSocialAccountCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<SocialAccount>> ConnectDemoAsync(Guid workspaceId, ConnectDemoAccountCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<DisconnectedSocialAccount>> DisconnectAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<SocialAccountTokens>> GetTokensAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<SocialAccountTokens>> RenewAsync(Guid accountId, RenewSocialAccountCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<SocialAccount>> MarkNeedsReconnectAsync(Guid accountId, SocialAccountProblemCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<RemovedPublishingAccounts>> RemoveByPlatformUserAsync(RemovePublishingAccountsByPlatformUserCommand command, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private static (ServiceProvider Provider, Guid WorkspaceId, SocialAccountTokens Account, MediaUploadTokenSigner Signer, RepurposingMediaSettings Media) BuildPublisherRig(ScriptHandler handler)
    {
        var workspaceId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var settings = TestSettings();
        var protector = new PublishingTokenProtector(settings);
        var owner = new TokenOwner(workspaceId, SocialAccountPlatforms.InstagramDirect, "17841400000012345");
        var sealedAccess = protector.Seal(new SocialToken("ig-live-token", Now.AddDays(30).UtcDateTime), owner).Value!;
        var accountTokens = new SocialAccountTokens(
            accountId, workspaceId, SocialAccountPlatforms.InstagramDirect, "17841400000012345", "@jmartinpersonal",
            false, sealedAccess, sealedAccess, Now.AddDays(30), null, SocialAccountStatuses.Connected, null, Now, Now, protector.CurrentKeyVersion);

        var mediaSettings = RepurposingMediaSettings.From(name => name switch
        {
            RepurposingMediaSettings.UrlVariable => "https://geek-media.geekatyourspot.com",
            RepurposingMediaSettings.ApiKeyVariable => "media-api-key",
            RepurposingMediaSettings.SigningKeyVariable => Convert.ToBase64String(TestMediaKey.ExportPkcs8PrivateKey()),
            _ => null,
        }, () => [RepurposingMediaSettings.Caller]);
        var signer = new MediaUploadTokenSigner(mediaSettings, new FixedTime(Now));

        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<TimeProvider>(new FixedTime(Now));
        services.AddSingleton(protector);
        services.AddSingleton<ISocialAccountStore>(new SingleAccountStore(accountTokens));
        services.AddSingleton(new AccountRenewalLocks());
        services.AddSingleton(new InstagramDirectClient(new HttpClient(handler)));
        services.AddSingleton(sp => new InstagramDirectConnector(settings.InstagramDirect, sp.GetRequiredService<InstagramDirectClient>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IPlatformConnector>(sp => sp.GetRequiredService<InstagramDirectConnector>());
        services.AddSingleton<IPlatformTokenRenewer>(sp => sp.GetRequiredService<InstagramDirectConnector>());
        services.AddSingleton<PlatformConnectors>();
        services.AddSingleton(sp => new AccountTokenProvider(
            sp.GetRequiredService<ISocialAccountStore>(),
            sp.GetRequiredService<PublishingTokenProtector>(),
            sp.GetRequiredService<PlatformConnectors>(),
            sp.GetRequiredService<AccountRenewalLocks>(),
            sp.GetRequiredService<TimeProvider>(),
            NullLogger<AccountTokenProvider>.Instance));
        return (services.BuildServiceProvider(), workspaceId, accountTokens, signer, mediaSettings);
    }

    [Fact]
    public async Task InstagramDirectCarouselPublisher_creates_slides_and_publishes_on_graph_instagram_com()
    {
        var nextChild = 0;
        var handler = new ScriptHandler((req, body) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v21.0/17841400000012345/media")
            {
                if (body!.Contains("is_carousel_item=true", StringComparison.Ordinal))
                    return Json(new { id = $"ig-child-{++nextChild}" });
                return Json(new { id = "ig-carousel-parent-1" });
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v21.0/ig-carousel-parent-1")
                return Json(new { status_code = "FINISHED" });
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v21.0/17841400000012345/media_publish")
                return Json(new { id = "ig-published-999" });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var (provider, wsId, account, signer, media) = BuildPublisherRig(handler);
        using (provider)
        {
            var publisher = new InstagramDirectCarouselPublisher(provider.GetRequiredService<IServiceScopeFactory>(), media, signer);
            var slides = new[] { Guid.NewGuid(), Guid.NewGuid() };
            var post = new Post(Guid.NewGuid(), wsId, Guid.NewGuid(), PostPlatforms.Instagram, PostTypes.CarouselImages,
                "Carousel", "Swipe through both slides.", slides[0], null, null, PostStatuses.Publishing,
                Now, null, null, Now, Now, account.Id, SlideMediaIds: slides);

            var outcome = await publisher.PublishAsync(new PostForSending(post, account), CancellationToken.None);
            Assert.True(outcome.Published, outcome.Error);
            Assert.Equal("ig-published-999", outcome.PlatformPostId);
            Assert.All(handler.Requests, r => Assert.StartsWith("https://graph.instagram.com/", r.Uri, StringComparison.Ordinal));
            Assert.Contains(handler.Requests, r => r.Body is not null && r.Body.Contains("children=ig-child-1%2Cig-child-2", StringComparison.Ordinal));
        }
    }
}

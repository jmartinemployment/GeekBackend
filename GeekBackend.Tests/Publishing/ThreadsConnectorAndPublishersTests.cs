using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing;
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

public sealed class ThreadsConnectorAndPublishersTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-26T18:00:00Z");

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

    private static PublishingPlatformSettings TestSettings(bool withThreads = true)
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var state = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return PublishingPlatformSettings.From(name => name switch
        {
            PublishingPlatformSettings.EncryptionKeyVariable => $"v1:{key}",
            PublishingPlatformSettings.StateKeyVariable => state,
            PublishingPlatformSettings.AppUrlVariable => "https://geek-social.geekatyourspot.com",
            ThreadsOptions.AppIdVariable when withThreads => "threads-app-123",
            ThreadsOptions.AppSecretVariable when withThreads => "threads-secret-456",
            _ => null,
        });
    }

    [Fact]
    public void ThreadsConnector_builds_authorize_url_and_reports_missing_when_unconfigured()
    {
        var unconfigured = new ThreadsConnector(new ThreadsOptions(null, null), new ThreadsClient(new HttpClient()), new FixedTime(Now));
        Assert.NotNull(unconfigured.Missing());
        Assert.False(unconfigured.AuthorizationUrl("st-1", new Uri("https://geek-social.geekatyourspot.com/connect/threads/callback"), null).IsSuccess);

        var configured = new ThreadsConnector(new ThreadsOptions("threads-app-123", "threads-secret-456"), new ThreadsClient(new HttpClient()), new FixedTime(Now));
        Assert.Null(configured.Missing());
        var url = configured.AuthorizationUrl("st-1", new Uri("https://geek-social.geekatyourspot.com/connect/threads/callback"), null);
        Assert.True(url.IsSuccess, url.Error);
        Assert.StartsWith("https://threads.net/oauth/authorize?", url.Value!.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("client_id=threads-app-123", url.Value.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("threads_basic%2Cthreads_content_publish", url.Value.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThreadsConnector_exchanges_code_for_long_lived_token_and_reads_username_and_refreshes()
    {
        var handler = new ScriptHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/oauth/access_token" => Json(new { access_token = "short-tok", user_id = 987654321L }),
            "/access_token" => Json(new { access_token = "long-tok-60d", token_type = "bearer", expires_in = 5184000 }),
            "/v1.0/me" => Json(new { id = "987654321", username = "geekatyourspot", name = "Geek @ Your Spot" }),
            "/refresh_access_token" => Json(new { access_token = "refreshed-tok-60d", token_type = "bearer", expires_in = 5184000 }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var client = new ThreadsClient(new HttpClient(handler));
        var connector = new ThreadsConnector(new ThreadsOptions("threads-app-123", "threads-secret-456"), client, new FixedTime(Now));

        var offers = await connector.ExchangeAsync("auth-code", new Uri("https://geek-social.geekatyourspot.com/connect/threads/callback"), null, CancellationToken.None);
        Assert.True(offers.IsSuccess, offers.Error);
        var offer = Assert.Single(offers.Value!.Offers);
        Assert.Equal(SocialAccountPlatforms.Threads, offer.Platform);
        Assert.Equal("987654321", offer.PlatformAccountId);
        Assert.Equal("@geekatyourspot", offer.DisplayName);
        Assert.Equal("long-tok-60d", offer.AccessToken.Reveal());
        Assert.Equal("long-tok-60d", offer.RefreshToken!.Reveal());

        var renewed = await connector.RenewAsync(offer.RefreshToken, CancellationToken.None);
        Assert.True(renewed.IsSuccess, renewed.Error);
        Assert.Equal("refreshed-tok-60d", renewed.Value!.AccessToken.Reveal());
        Assert.Equal("refreshed-tok-60d", renewed.Value.RefreshToken!.Reveal());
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

    private static readonly ECDsa TestMediaKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    private static (ServiceProvider Provider, Guid WorkspaceId, SocialAccountTokens Account, MediaUploadTokenSigner Signer, RepurposingMediaSettings Media) BuildPublisherRig(ScriptHandler handler)
    {
        var workspaceId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var settings = TestSettings();
        var protector = new PublishingTokenProtector(settings);
        var owner = new TokenOwner(workspaceId, SocialAccountPlatforms.Threads, "987654321");
        var sealedAccess = protector.Seal(new SocialToken("threads-live-token", Now.AddDays(30).UtcDateTime), owner).Value!;
        var accountTokens = new SocialAccountTokens(
            accountId, workspaceId, SocialAccountPlatforms.Threads, "987654321", "@geekatyourspot",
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
        services.AddSingleton(new ThreadsClient(new HttpClient(handler)));
        services.AddSingleton(sp => new ThreadsConnector(settings.Threads, sp.GetRequiredService<ThreadsClient>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IPlatformConnector>(sp => sp.GetRequiredService<ThreadsConnector>());
        services.AddSingleton<IPlatformTokenRenewer>(sp => sp.GetRequiredService<ThreadsConnector>());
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
    public async Task ThreadsTextPostPublisher_creates_TEXT_container_and_publishes()
    {
        var handler = new ScriptHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/v1.0/987654321/threads" => Json(new { id = "container-text-1" }),
            "/v1.0/987654321/threads_publish" => Json(new { id = "thread-post-777" }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var (provider, wsId, account, _, _) = BuildPublisherRig(handler);
        using (provider)
        {
            var publisher = new ThreadsTextPostPublisher(provider.GetRequiredService<IServiceScopeFactory>());
            var post = new Post(Guid.NewGuid(), wsId, Guid.NewGuid(), PostPlatforms.Threads, PostTypes.AuthorityPost,
                "Check POs", "Match purchase orders before paying.", null, null, null, PostStatuses.Publishing,
                Now, null, null, Now, Now, account.Id);

            var outcome = await publisher.PublishAsync(new PostForSending(post, account), CancellationToken.None);
            Assert.True(outcome.Published, outcome.Error);
            Assert.Equal("thread-post-777", outcome.PlatformPostId);
            Assert.Equal(2, handler.Requests.Count);
            Assert.Contains("media_type=TEXT", handler.Requests[0].Body!, StringComparison.Ordinal);
            Assert.Contains("creation_id=container-text-1", handler.Requests[1].Body!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ThreadsCarouselPublisher_creates_child_items_then_carousel_parent_and_publishes()
    {
        var nextChild = 0;
        var handler = new ScriptHandler((req, body) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1.0/987654321/threads")
            {
                if (body!.Contains("is_carousel_item=true", StringComparison.Ordinal))
                    return Json(new { id = $"child-{++nextChild}" });
                return Json(new { id = "carousel-parent-1" });
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1.0/carousel-parent-1")
                return Json(new { status = "FINISHED" });
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1.0/987654321/threads_publish")
                return Json(new { id = "thread-carousel-888" });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var (provider, wsId, account, signer, media) = BuildPublisherRig(handler);
        using (provider)
        {
            var publisher = new ThreadsCarouselPublisher(provider.GetRequiredService<IServiceScopeFactory>(), media, signer);
            var slides = new[] { Guid.NewGuid(), Guid.NewGuid() };
            var post = new Post(Guid.NewGuid(), wsId, Guid.NewGuid(), PostPlatforms.Threads, PostTypes.CarouselImages,
                "2 slides", "Swipe through both slides.", slides[0], null, null, PostStatuses.Publishing,
                Now, null, null, Now, Now, account.Id, SlideMediaIds: slides);

            var outcome = await publisher.PublishAsync(new PostForSending(post, account), CancellationToken.None);
            Assert.True(outcome.Published, outcome.Error);
            Assert.Equal("thread-carousel-888", outcome.PlatformPostId);
            Assert.Contains(handler.Requests, r => r.Body is not null && r.Body.Contains("children=child-1%2Cchild-2", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void MediaPreflightInspector_enforces_Threads_500_character_limit()
    {
        var ok = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.Threads, PostTypes.AuthorityPost, null, new string('a', 500), null, null, Now.AddHours(1), null), Now);
        Assert.True(ok.Passed);

        var tooLong = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.Threads, PostTypes.AuthorityPost, null, new string('a', 501), null, null, Now.AddHours(1), null), Now);
        Assert.False(tooLong.Passed);
        Assert.Contains(tooLong.Violations, v => v.Code == "THREADS_TEXT_TOO_LONG");
    }
}

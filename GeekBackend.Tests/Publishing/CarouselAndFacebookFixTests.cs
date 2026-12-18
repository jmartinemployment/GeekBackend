using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.Workflow.Services;
using PublishingSocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekBackend.Tests.Repurposing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Post = GeekApplication.Models.Publishing.Post;
using PublishingSocialAccount = GeekApplication.Models.Publishing.SocialAccount;

namespace GeekBackend.Tests.Publishing;

public sealed class CarouselAndFacebookFixTests
{
    private static readonly byte[] MinimalJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0xFF, 0xD9];
    private static readonly byte[] MinimalPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x00];
    private static readonly byte[] FakeWebp = Encoding.ASCII.GetBytes("RIFF1234WEBPVP8 ");

    [Fact]
    public async Task FacebookGraphicPublisher_uploads_multipart_source_bytes_instead_of_url()
    {
        var workspaceId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var mediaId = Guid.NewGuid();
        var capturedRequests = new List<(string Url, string ContentType, string Body)>();

        var handler = new DelegateHandler(async (req, ct) =>
        {
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            capturedRequests.Add((req.RequestUri!.ToString(), req.Content?.Headers.ContentType?.ToString() ?? "", body));
            return JsonResponse(new { id = "999888777", post_id = "123456_999888777" });
        });

        var vps = new StubVpsMediaClient(new Dictionary<Guid, byte[]> { [mediaId] = MinimalJpeg });
        using var provider = BuildProvider(workspaceId, accountId, SocialAccountPlatforms.Facebook, "123456", handler, vps, out var media, out var signer, out var account);
        var publisher = new FacebookGraphicPublisher(provider.GetRequiredService<IServiceScopeFactory>(), media, signer);

        var post = MakePost(workspaceId, accountId, PostPlatforms.Facebook, PostTypes.Graphic, mediaId: mediaId, bodyText: "Direct multipart upload test");
        var outcome = await publisher.PublishAsync(new PostForSending(post, account), CancellationToken.None);

        Assert.True(outcome.Published, outcome.Error);
        Assert.Equal("123456_999888777", outcome.PlatformPostId);
        Assert.Single(capturedRequests);
        Assert.Contains("/123456/photos", capturedRequests[0].Url);
        Assert.StartsWith("multipart/form-data", capturedRequests[0].ContentType);
        Assert.Contains("name=source", capturedRequests[0].Body);
        Assert.Contains("image/jpeg", capturedRequests[0].Body);
        Assert.DoesNotContain("name=url", capturedRequests[0].Body);
    }

    [Fact]
    public async Task FacebookGraphicPublisher_rejects_unsupported_webp_bytes_before_calling_meta()
    {
        var workspaceId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var mediaId = Guid.NewGuid();
        var calls = 0;

        var handler = new DelegateHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(JsonResponse(new { id = "1" }));
        });

        var vps = new StubVpsMediaClient(new Dictionary<Guid, byte[]> { [mediaId] = FakeWebp });
        using var provider = BuildProvider(workspaceId, accountId, SocialAccountPlatforms.Facebook, "123456", handler, vps, out var media, out var signer, out var account);
        var publisher = new FacebookGraphicPublisher(provider.GetRequiredService<IServiceScopeFactory>(), media, signer);

        var post = MakePost(workspaceId, accountId, PostPlatforms.Facebook, PostTypes.Graphic, mediaId: mediaId, bodyText: "WebP rejected");
        var outcome = await publisher.PublishAsync(new PostForSending(post, account), CancellationToken.None);

        Assert.False(outcome.Published);
        Assert.Contains("JPEG or PNG", outcome.Error);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task FacebookCarouselPublisher_uploads_unpublished_photos_in_order_then_posts_attached_media_to_feed()
    {
        var workspaceId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var slide1 = Guid.NewGuid();
        var slide2 = Guid.NewGuid();
        var slide3 = Guid.NewGuid();
        var calls = new List<(string Path, string ContentType, string Body)>();
        var photoSeq = 0;

        var handler = new DelegateHandler(async (req, ct) =>
        {
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            var path = req.RequestUri!.AbsolutePath;
            calls.Add((path, req.Content?.Headers.ContentType?.ToString() ?? "", body));
            if (path.EndsWith("/photos", StringComparison.Ordinal))
            {
                photoSeq++;
                return JsonResponse(new { id = $"10000{photoSeq}" });
            }
            return JsonResponse(new { id = "123456_777888999" });
        });

        var vps = new StubVpsMediaClient(new Dictionary<Guid, byte[]>
        {
            [slide1] = MinimalJpeg,
            [slide2] = MinimalPng,
            [slide3] = MinimalJpeg,
        });
        using var provider = BuildProvider(workspaceId, accountId, SocialAccountPlatforms.Facebook, "123456", handler, vps, out var media, out _, out var account);
        var publisher = new FacebookCarouselPublisher(provider.GetRequiredService<IServiceScopeFactory>(), media);

        var post = MakePost(
            workspaceId,
            accountId,
            PostPlatforms.Facebook,
            PostTypes.CarouselImages,
            mediaId: slide1,
            bodyText: "Worker classification carousel on Facebook",
            slideMediaIds: [slide1, slide2, slide3]);
        var outcome = await publisher.PublishAsync(new PostForSending(post, account), CancellationToken.None);

        Assert.True(outcome.Published, outcome.Error);
        Assert.Equal("123456_777888999", outcome.PlatformPostId);
        Assert.Equal(4, calls.Count);

        for (var i = 0; i < 3; i++)
        {
            Assert.EndsWith("/123456/photos", calls[i].Path);
            Assert.StartsWith("multipart/form-data", calls[i].ContentType);
            Assert.Contains("false", calls[i].Body);
            Assert.Contains("name=source", calls[i].Body);
        }

        Assert.EndsWith("/123456/feed", calls[3].Path);
        var decodedFeed = Uri.UnescapeDataString(calls[3].Body);
        Assert.Contains("""attached_media[0]={"media_fbid":"100001"}""", decodedFeed);
        Assert.Contains("""attached_media[1]={"media_fbid":"100002"}""", decodedFeed);
        Assert.Contains("""attached_media[2]={"media_fbid":"100003"}""", decodedFeed);
    }

    [Fact]
    public async Task InstagramCarouselPublisher_posts_stored_SlideMediaIds_without_redrawing_or_deleting()
    {
        var workspaceId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var slide1 = Guid.NewGuid();
        var slide2 = Guid.NewGuid();
        var calls = new List<(string Method, string Path, string Body)>();
        var childSeq = 0;

        var handler = new DelegateHandler(async (req, ct) =>
        {
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            var path = req.RequestUri!.AbsolutePath;
            calls.Add((req.Method.Method, path, body));

            if (path.EndsWith("/content_publishing_limit", StringComparison.Ordinal))
                return JsonResponse(new { data = new[] { new { quota_usage = 1, config = new { quota_total = 25 } } } });
            if (path.EndsWith("/media", StringComparison.Ordinal) && body.Contains("is_carousel_item=true"))
            {
                childSeq++;
                return JsonResponse(new { id = $"20000{childSeq}" });
            }
            if (path.EndsWith("/media", StringComparison.Ordinal) && body.Contains("media_type=CAROUSEL"))
                return JsonResponse(new { id = "300001" });
            if (req.Method == HttpMethod.Get && path.EndsWith("/300001", StringComparison.Ordinal))
                return JsonResponse(new { status_code = "FINISHED" });
            if (path.EndsWith("/media_publish", StringComparison.Ordinal))
                return JsonResponse(new { id = "400001" });

            return JsonResponse(new { });
        });

        var vps = new StubVpsMediaClient(new Dictionary<Guid, byte[]>());
        var renderer = new ThrowingRenderer();
        using var provider = BuildProvider(workspaceId, accountId, SocialAccountPlatforms.Instagram, "987654", handler, vps, out var media, out var signer, out var account);
        var publisher = new InstagramCarouselPublisher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            media,
            signer,
            Options.Create(new CompanyProfileOptions()),
            slideRenderer: renderer,
            statusCheckDelay: TimeSpan.Zero);

        var post = MakePost(
            workspaceId,
            accountId,
            PostPlatforms.Instagram,
            PostTypes.CarouselImages,
            mediaId: slide1,
            bodyText: "Stored slide JPGs carousel",
            slideMediaIds: [slide1, slide2]);
        var outcome = await publisher.PublishAsync(new PostForSending(post, account), CancellationToken.None);

        Assert.True(outcome.Published, outcome.Error);
        Assert.Equal("400001", outcome.PlatformPostId);
        Assert.Equal(0, vps.UploadCalls);
        Assert.Equal(0, vps.DeleteCalls);
        Assert.Contains(calls, c => c.Path.EndsWith("/media", StringComparison.Ordinal) && Uri.UnescapeDataString(c.Body).Contains("children=200001,200002"));
    }

    [Fact]
    public void CampaignLimits_and_MediaPreflight_accept_campaign_carousels()
    {
        var plannedAt = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);
        var day = new DateOnly(2026, 12, 21);
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();

        var cmd = new SaveCampaignDraftsCommand(
            "week2-worker-classification",
            day,
            DailyPostKinds.Problem,
            "AI Employee",
            "Worker Classification",
            [
                new NewCampaignDraft(PostPlatforms.LinkedIn, "A", "W-2 vs 1099", plannedAt, "1099 or W-2?", "LinkedIn caption", Guid.NewGuid(), PostType: PostTypes.CarouselPdf),
                new NewCampaignDraft(PostPlatforms.Facebook, "A", "W-2 vs 1099", plannedAt, "1099 or W-2?", "Facebook caption", s1, PostType: PostTypes.CarouselImages, SlideMediaIds: [s1, s2]),
                new NewCampaignDraft(PostPlatforms.Instagram, "A", "W-2 vs 1099", plannedAt, "1099 or W-2?", "Instagram caption", s1, PostType: PostTypes.CarouselImages, SlideMediaIds: [s1, s2]),
            ]);

        Assert.Null(CampaignLimits.Problem(cmd));

        var fbPreflight = MediaPreflightInspector.Evaluate(
            new MediaPreflightInput(PostPlatforms.Facebook, PostTypes.CarouselImages, "1099 or W-2?", "Facebook caption", s1, null, plannedAt, SlideMediaIds: [s1, s2]),
            plannedAt.AddHours(-1));
        Assert.True(fbPreflight.Passed, string.Join("; ", fbPreflight.Violations.Select(v => v.Message)));

        var igPreflight = MediaPreflightInspector.Evaluate(
            new MediaPreflightInput(PostPlatforms.Instagram, PostTypes.CarouselImages, "1099 or W-2?", "Instagram caption", s1, null, plannedAt, SlideMediaIds: [s1, s2]),
            plannedAt.AddHours(-1));
        Assert.True(igPreflight.Passed, string.Join("; ", igPreflight.Violations.Select(v => v.Message)));
    }

    [Fact]
    public void PostRepository_NewPostProblem_allows_imported_carousel_pdf_and_carousel_images_without_text_slides()
    {
        var draftId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var scheduledFor = DateTimeOffset.UtcNow.AddHours(2);
        var pdfId = Guid.NewGuid();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();

        // LinkedIn carousel_pdf with MediaId and null CarouselSlides must pass
        var liCmd = new NewPostCommand(
            draftId, PostPlatforms.LinkedIn, PostTypes.CarouselPdf, "1099 or W-2?", "LinkedIn caption",
            pdfId, CarouselSlides: null, Hashtags: null, accountId, scheduledFor);
        Assert.Null(GeekRepository.Repositories.Publishing.PostRepository.NewPostProblem(liCmd));

        // Facebook carousel_images with SlideMediaIds and null CarouselSlides must pass
        var fbCmd = new NewPostCommand(
            draftId, PostPlatforms.Facebook, PostTypes.CarouselImages, "1099 or W-2?", "Facebook caption",
            s1, CarouselSlides: null, Hashtags: null, accountId, scheduledFor, SlideMediaIds: [s1, s2]);
        Assert.Null(GeekRepository.Repositories.Publishing.PostRepository.NewPostProblem(fbCmd));

        // Instagram carousel_images with SlideMediaIds and null CarouselSlides must pass
        var igCmd = new NewPostCommand(
            draftId, PostPlatforms.Instagram, PostTypes.CarouselImages, "1099 or W-2?", "Instagram caption",
            s1, CarouselSlides: null, Hashtags: null, accountId, scheduledFor, SlideMediaIds: [s1, s2]);
        Assert.Null(GeekRepository.Repositories.Publishing.PostRepository.NewPostProblem(igCmd));

        // carousel_images with neither SlideMediaIds nor CarouselSlides must still be rejected
        var badCarousel = new NewPostCommand(
            draftId, PostPlatforms.Facebook, PostTypes.CarouselImages, "1099 or W-2?", "Facebook caption",
            s1, CarouselSlides: null, Hashtags: null, accountId, scheduledFor, SlideMediaIds: null);
        Assert.NotNull(GeekRepository.Repositories.Publishing.PostRepository.NewPostProblem(badCarousel));

        // Non-carousel with SlideMediaIds must be rejected
        var badGraphic = new NewPostCommand(
            draftId, PostPlatforms.Facebook, PostTypes.Graphic, "1099 or W-2?", "Facebook caption",
            s1, CarouselSlides: null, Hashtags: null, accountId, scheduledFor, SlideMediaIds: [s1, s2]);
        Assert.NotNull(GeekRepository.Repositories.Publishing.PostRepository.NewPostProblem(badGraphic));
    }

    private static ServiceProvider BuildProvider(
        Guid workspaceId,
        Guid accountId,
        string accountPlatform,
        string platformAccountId,
        HttpMessageHandler handler,
        IVpsMediaClient vps,
        out RepurposingMediaSettings media,
        out MediaUploadTokenSigner signer,
        out SocialAccountTokens account)
    {
        media = PublisherTestKit.Media();
        signer = new MediaUploadTokenSigner(media, TimeProvider.System);
        var encKey = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var stateKey = Convert.ToBase64String(Enumerable.Range(41, 32).Select(i => (byte)i).ToArray());
        var protector = new PublishingTokenProtector(PublishingPlatformSettings.From(name => name switch
        {
            PublishingPlatformSettings.EncryptionKeyVariable => $"v1:{encKey}",
            PublishingPlatformSettings.StateKeyVariable => stateKey,
            PublishingPlatformSettings.AppUrlVariable => "https://social.geekatyourspot.com",
            _ => null,
        }));
        var owner = new TokenOwner(workspaceId, accountPlatform, platformAccountId);
        var sealedAccess = protector.Seal(new SocialToken("access-token-value"), owner).Value!;
        account = new SocialAccountTokens(
            accountId, workspaceId, accountPlatform, platformAccountId, "Test Page",
            false, sealedAccess, null, DateTimeOffset.UtcNow.AddDays(30), null,
            PublishingSocialAccountStatuses.Connected, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(media);
        services.AddSingleton(signer);
        services.AddSingleton(protector);
        services.AddSingleton(new PlatformConnectors([], [], []));
        services.AddSingleton(new AccountRenewalLocks());
        services.AddSingleton<ISocialAccountStore>(new SingleAccountStore(account));
        services.AddScoped<AccountTokenProvider>(sp => new AccountTokenProvider(
            sp.GetRequiredService<ISocialAccountStore>(),
            sp.GetRequiredService<PublishingTokenProtector>(),
            sp.GetRequiredService<PlatformConnectors>(),
            sp.GetRequiredService<AccountRenewalLocks>(),
            TimeProvider.System,
            NullLogger<AccountTokenProvider>.Instance));
        services.AddSingleton(vps);
        services.AddSingleton(new MetaGraphClient(new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com/") }));
        return services.BuildServiceProvider();
    }

    private static Post MakePost(
        Guid workspaceId,
        Guid accountId,
        string platform,
        string postType,
        Guid? mediaId,
        string bodyText,
        IReadOnlyList<Guid>? slideMediaIds = null) =>
        new(
            Guid.NewGuid(), workspaceId, Guid.NewGuid(), platform, postType, "1099 or W-2?", bodyText,
            mediaId, null, null, PostStatuses.Publishing,
            DateTimeOffset.UtcNow, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            AccountId: accountId, SlideMediaIds: slideMediaIds);

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handle(request, cancellationToken);
    }

    private sealed class ThrowingRenderer : IInstagramCarouselSlideRenderer
    {
        public IReadOnlyList<byte[]> RenderSlides(string title, IReadOnlyList<CarouselSlide> slides) =>
            throw new InvalidOperationException("Renderer must not be invoked when SlideMediaIds are already stored.");
    }

    private sealed class SingleAccountStore(SocialAccountTokens account) : ISocialAccountStore
    {
        public Task<Result<IReadOnlyList<PublishingSocialAccount>>> ListAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<PublishingSocialAccount>> ConnectAsync(Guid workspaceId, GeekApplication.Models.Publishing.ConnectSocialAccountCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<PublishingSocialAccount>> ConnectDemoAsync(Guid workspaceId, ConnectDemoAccountCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<DisconnectedSocialAccount>> DisconnectAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<SocialAccountTokens>> GetTokensAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) => Task.FromResult(Result<SocialAccountTokens>.Success(account));
        public Task<Result<SocialAccountTokens>> GetTokensForSenderAsync(Guid accountId, CancellationToken ct = default) => Task.FromResult(Result<SocialAccountTokens>.Success(account));
        public Task<Result<SocialAccountTokens>> RenewAsync(Guid accountId, RenewSocialAccountCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<PublishingSocialAccount>> MarkNeedsReconnectAsync(Guid accountId, SocialAccountProblemCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<RemovedPublishingAccounts>> RemoveByPlatformUserAsync(RemovePublishingAccountsByPlatformUserCommand command, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class StubVpsMediaClient(Dictionary<Guid, byte[]> files) : IVpsMediaClient
    {
        public int UploadCalls { get; private set; }
        public int DeleteCalls { get; private set; }

        public Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct) => throw new NotImplementedException();
        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct)
        {
            DeleteCalls++;
            return Task.FromResult(Result<bool>.Success(true));
        }
        public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct) => throw new NotImplementedException();
        public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) => throw new NotImplementedException();
        public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<Result<bool>> UploadAsync(Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct)
        {
            UploadCalls++;
            files[mediaId] = bytes;
            return Task.FromResult(Result<bool>.Success(true));
        }
        public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct) =>
            files.TryGetValue(mediaId, out var bytes)
                ? Task.FromResult(Result<byte[]>.Success(bytes))
                : Task.FromResult(Result<byte[]>.Failure("Not found", StoreFailureCodes.NotFound));
    }
}

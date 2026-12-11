using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using GeekAPI.Auth;
using GeekAPI.Controllers.Publishing;
using GeekAPI.Controllers.Social;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Sending;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Publishing;

public sealed class PublishingReadinessAndV1CleanupTests
{
    private static readonly Guid UserId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid WorkspaceId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static string SecretKeyBase64() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static string CreateP256PrivateKeyBase64()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey());
    }

    private static PublishingPlatformSettings ConfiguredPlatformSettings(
        string encSecret,
        string stateSecret,
        string metaSecret,
        string liPagesSecret,
        string liProfileSecret,
        string ytSecret)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PublishingPlatformSettings.EncryptionKeyVariable] = $"k2:{encSecret}",
            [PublishingPlatformSettings.StateKeyVariable] = stateSecret,
            [PublishingPlatformSettings.AppUrlVariable] = "https://geek-social.geekatyourspot.com",
            [PublishingPlatformSettings.MetaLoginConfigVariable] = "meta-cfg-secret-123",
            ["GEEK_SOCIAL_META_APP_ID"] = "1952063012160616",
            ["GEEK_SOCIAL_META_APP_SECRET"] = metaSecret,
            ["GEEK_SOCIAL_LINKEDIN_CLIENT_ID"] = "li-pages-id",
            ["GEEK_SOCIAL_LINKEDIN_CLIENT_SECRET"] = liPagesSecret,
            ["GEEK_SOCIAL_LINKEDIN_MEMBER_CLIENT_ID"] = "li-member-id",
            ["GEEK_SOCIAL_LINKEDIN_MEMBER_CLIENT_SECRET"] = liProfileSecret,
            ["GEEK_SOCIAL_YOUTUBE_CLIENT_ID"] = "yt-client-id",
            ["GEEK_SOCIAL_YOUTUBE_CLIENT_SECRET"] = ytSecret,
        };
        return PublishingPlatformSettings.From(name => env.TryGetValue(name, out var value) ? value : null);
    }

    private static RepurposingMediaSettings ConfiguredMediaSettings(string mediaApiKey, string signingKey)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RepurposingMediaSettings.UrlVariable] = "https://media.geekatyourspot.com",
            [RepurposingMediaSettings.ApiKeyVariable] = mediaApiKey,
            [RepurposingMediaSettings.SigningKeyVariable] = signingKey,
        };
        return RepurposingMediaSettings.From(
            name => env.TryGetValue(name, out var value) ? value : null,
            () => [RepurposingMediaSettings.Caller]);
    }

    private static PublishingReadinessController ControllerWith(
        PublishingPlatformSettings platformSettings,
        RepurposingMediaSettings mediaSettings,
        IVpsMediaClient mediaClient,
        IDataProtectionKeyStore dpKeyStore,
        KeyManagementOptions keyManagementOptions,
        IYouTubeQuotaStore quotaStore,
        YouTubeQuotaOptions? quotaOptions = null,
        DateTimeOffset? utcNow = null,
        bool workspaceExists = true,
        bool authenticated = true)
    {
        var controller = new PublishingReadinessController(
            workspaces: new StubWorkspaceStore(workspaceExists),
            settings: platformSettings,
            tokenProtector: new PublishingTokenProtector(platformSettings),
            mediaSettings: mediaSettings,
            vpsMedia: mediaClient,
            dataProtectionKeys: dpKeyStore,
            keyManagementOptions: Options.Create(keyManagementOptions),
            youTubeQuotaStore: quotaStore,
            youTubeQuotaOptions: Options.Create(quotaOptions ?? new YouTubeQuotaOptions()),
            clock: new FakeTimeProvider(utcNow ?? new DateTimeOffset(2026, 12, 11, 18, 0, 0, TimeSpan.Zero)));

        var identity = authenticated
            ? new ClaimsIdentity([new Claim("sub", UserId.ToString("D"))], "test")
            : new ClaimsIdentity();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
        };
        return controller;
    }

    [Fact]
    public async Task Readiness_returns_milestone1_ready_and_never_exposes_secrets()
    {
        var encSecret = SecretKeyBase64();
        var stateSecret = SecretKeyBase64();
        var metaSecret = "super-secret-meta-value";
        var liPagesSecret = "super-secret-li-pages";
        var liProfileSecret = "super-secret-li-profile";
        var ytSecret = "super-secret-yt-value";
        var mediaApiKey = "super-secret-media-api-key";
        var mediaSigningKey = CreateP256PrivateKeyBase64();

        var platformSettings = ConfiguredPlatformSettings(encSecret, stateSecret, metaSecret, liPagesSecret, liProfileSecret, ytSecret);
        var mediaSettings = ConfiguredMediaSettings(mediaApiKey, mediaSigningKey);

        // 2026-12-12 03:00 UTC is still 2026-12-11 19:00 Pacific Time (PST, UTC-8).
        var utcNow = new DateTimeOffset(2026, 12, 12, 3, 0, 0, TimeSpan.Zero);
        var expectedPtDay = new DateOnly(2026, 12, 11);

        var controller = ControllerWith(
            platformSettings: platformSettings,
            mediaSettings: mediaSettings,
            mediaClient: new StubMediaClient(Result<WorkspaceMedia>.Success(new WorkspaceMedia([], 0))),
            dpKeyStore: new StubDpKeyStore(Result<IReadOnlyList<DataProtectionKeyRecord>>.Success([
                new DataProtectionKeyRecord(Guid.NewGuid(), "key-1", "<key id=\"1\" />", utcNow),
            ])),
            keyManagementOptions: new KeyManagementOptions { XmlRepository = new StubRepositoryXmlRepository() },
            quotaStore: new StubQuotaStore(Result<YouTubeQuotaUsage>.Success(new YouTubeQuotaUsage(
                QuotaDay: expectedPtDay,
                ProjectUploadsUsed: 4,
                ProjectUnitsUsed: 6400,
                WorkspaceUploadsUsed: 1,
                WorkspaceUnitsUsed: 1600))),
            utcNow: utcNow);

        var actionResult = await controller.Get(CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(actionResult);
        var view = Assert.IsType<PublishingReadinessController.PublishingReadinessView>(ok.Value);

        Assert.True(view.Milestone1Ready);
        Assert.True(view.CorePublishingConfigured);
        Assert.True(view.LinkedInPages.Configured);
        Assert.True(view.LinkedInProfile.Configured);
        Assert.True(view.Meta.Configured);
        Assert.True(view.Meta.AppConfigured);
        Assert.True(view.Meta.LoginConfigConfigured);
        Assert.True(view.YouTube.Configured);
        Assert.True(view.MediaServer.Configured);
        Assert.True(view.MediaServer.Reachable);
        Assert.Equal("ready", view.MediaServer.Status);
        Assert.True(view.DataProtection.RepositoryConfigured);
        Assert.True(view.DataProtection.StoreReachable);
        Assert.True(view.DataProtection.Active);
        Assert.Equal(1, view.DataProtection.KeyCount);
        Assert.True(view.TokenProtector.Active);
        Assert.True(view.TokenProtector.KeyVersioned);
        Assert.Equal(1, view.TokenProtector.KeyCount);
        Assert.Equal("2026-12-11", view.YouTubeQuota.QuotaDay);
        Assert.True(view.YouTubeQuota.Available);
        Assert.Equal(4, view.YouTubeQuota.ProjectUploadsUsed);
        Assert.Equal(100, view.YouTubeQuota.ProjectMaxUploadsPerDay);
        Assert.Equal(6400, view.YouTubeQuota.ProjectUnitsUsed);
        Assert.Equal(10000, view.YouTubeQuota.ProjectMaxUnitsPerDay);
        Assert.Equal(1, view.YouTubeQuota.WorkspaceUploadsUsed);
        Assert.Equal(1600, view.YouTubeQuota.WorkspaceUnitsUsed);
        Assert.True(view.YouTubeQuota.ProjectQuotaRemaining);
        Assert.True(view.YouTubeQuota.WorkspaceQuotaRemaining);

        var serialized = JsonSerializer.Serialize(view);
        foreach (var secret in new[] { encSecret, stateSecret, metaSecret, liPagesSecret, liProfileSecret, ytSecret, mediaApiKey, mediaSigningKey, "meta-cfg-secret-123", "1952063012160616", "k2" })
        {
            Assert.DoesNotContain(secret, serialized, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Readiness_fails_closed_when_channels_media_dp_or_quota_are_unavailable()
    {
        var unconfiguredPlatforms = PublishingPlatformSettings.From(_ => null);
        var unconfiguredMedia = RepurposingMediaSettings.From(_ => null, () => []);

        var controller = ControllerWith(
            platformSettings: unconfiguredPlatforms,
            mediaSettings: unconfiguredMedia,
            mediaClient: new StubMediaClient(Result<WorkspaceMedia>.Failure("down", StoreFailureCodes.StoreUnavailable)),
            dpKeyStore: new StubDpKeyStore(Result<IReadOnlyList<DataProtectionKeyRecord>>.Failure("db down", StoreFailureCodes.StoreUnavailable)),
            keyManagementOptions: new KeyManagementOptions { XmlRepository = null },
            quotaStore: new StubQuotaStore(Result<YouTubeQuotaUsage>.Failure("quota down", StoreFailureCodes.StoreUnavailable)));

        var ok = Assert.IsType<OkObjectResult>(await controller.Get(CancellationToken.None));
        var view = Assert.IsType<PublishingReadinessController.PublishingReadinessView>(ok.Value);

        Assert.False(view.Milestone1Ready);
        Assert.False(view.CorePublishingConfigured);
        Assert.False(view.LinkedInPages.Configured);
        Assert.False(view.LinkedInProfile.Configured);
        Assert.False(view.Meta.Configured);
        Assert.False(view.YouTube.Configured);
        Assert.False(view.MediaServer.Configured);
        Assert.False(view.MediaServer.Reachable);
        Assert.Equal("unconfigured", view.MediaServer.Status);
        Assert.False(view.DataProtection.RepositoryConfigured);
        Assert.False(view.DataProtection.StoreReachable);
        Assert.False(view.DataProtection.Active);
        Assert.False(view.TokenProtector.Active);
        Assert.False(view.TokenProtector.KeyVersioned);
        Assert.False(view.YouTubeQuota.Available);
        Assert.False(view.YouTubeQuota.ProjectQuotaRemaining);
        Assert.False(view.YouTubeQuota.WorkspaceQuotaRemaining);
    }

    [Fact]
    public async Task Readiness_marks_configured_media_server_unreachable_when_probe_fails()
    {
        var platformSettings = ConfiguredPlatformSettings(SecretKeyBase64(), SecretKeyBase64(), "m", "lp", "lm", "yt");
        var mediaSettings = ConfiguredMediaSettings("api-key", CreateP256PrivateKeyBase64());

        var controller = ControllerWith(
            platformSettings: platformSettings,
            mediaSettings: mediaSettings,
            mediaClient: new StubMediaClient(Result<WorkspaceMedia>.Failure("timeout", "media_unavailable")),
            dpKeyStore: new StubDpKeyStore(Result<IReadOnlyList<DataProtectionKeyRecord>>.Success([])),
            keyManagementOptions: new KeyManagementOptions { XmlRepository = new StubRepositoryXmlRepository() },
            quotaStore: new StubQuotaStore(Result<YouTubeQuotaUsage>.Success(new YouTubeQuotaUsage(new DateOnly(2026, 12, 11), 0, 0, 0, 0))));

        var ok = Assert.IsType<OkObjectResult>(await controller.Get(CancellationToken.None));
        var view = Assert.IsType<PublishingReadinessController.PublishingReadinessView>(ok.Value);

        Assert.False(view.Milestone1Ready);
        Assert.True(view.MediaServer.Configured);
        Assert.False(view.MediaServer.Reachable);
        Assert.Equal("unreachable", view.MediaServer.Status);
    }

    [Fact]
    public async Task Readiness_refuses_unauthenticated_and_missing_workspace_callers_and_requires_publishing_manage_policy()
    {
        var authorize = Assert.Single(typeof(PublishingReadinessController).GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>());
        Assert.Equal(PublishingAuthConstants.ManagePolicy, authorize.Policy);

        var platformSettings = PublishingPlatformSettings.From(_ => null);
        var mediaSettings = RepurposingMediaSettings.From(_ => null, () => []);
        var media = new StubMediaClient(Result<WorkspaceMedia>.Success(new WorkspaceMedia([], 0)));
        var dp = new StubDpKeyStore(Result<IReadOnlyList<DataProtectionKeyRecord>>.Success([]));
        var quota = new StubQuotaStore(Result<YouTubeQuotaUsage>.Success(new YouTubeQuotaUsage(new DateOnly(2026, 12, 11), 0, 0, 0, 0)));

        var unauth = ControllerWith(platformSettings, mediaSettings, media, dp, new KeyManagementOptions(), quota, authenticated: false);
        var unauthResult = Assert.IsType<ObjectResult>(await unauth.Get(CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, unauthResult.StatusCode);

        var noWorkspace = ControllerWith(platformSettings, mediaSettings, media, dp, new KeyManagementOptions(), quota, workspaceExists: false);
        var noWorkspaceResult = Assert.IsType<ObjectResult>(await noWorkspace.Get(CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, noWorkspaceResult.StatusCode);
    }

    [Fact]
    public void Legacy_v1_content_sources_profile_ctas_and_short_posts_return_410_gone()
    {
        var sources = new ContentSourcesController();
        var profile = new ContentProfileController();
        var articles = new ContentArticlesController(null!, null!);

        var responses = new IActionResult[]
        {
            sources.List(),
            sources.Create(),
            sources.ShortPosts(Guid.NewGuid()),
            profile.GetProfile(),
            profile.SaveProfile(),
            profile.ListCtas(),
            profile.CreateCta(),
            articles.ShortPosts(),
        };

        foreach (var response in responses)
        {
            var gone = Assert.IsType<ObjectResult>(response);
            Assert.Equal(StatusCodes.Status410Gone, gone.StatusCode);
            var json = JsonSerializer.Serialize(gone.Value);
            using var doc = JsonDocument.Parse(json);
            Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal(ContentSourcesController.RetiredCode, doc.RootElement.GetProperty("code").GetString());
            Assert.Contains("/api/workspace/brand", doc.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
    }

    private sealed class StubWorkspaceStore(bool exists) : IWorkspaceStore
    {
        private readonly Workspace _workspace = new(WorkspaceId, UserId, "Geek @ Your Spot", 1024L * 1024 * 1024, DateTimeOffset.UtcNow, Demo: false);

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(exists && ownerUserId == UserId
                ? Result<Workspace>.Success(_workspace)
                : Result<Workspace>.Failure("No workspace exists.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(exists && workspaceId == WorkspaceId
                ? Result<Workspace>.Success(_workspace)
                : Result<Workspace>.Failure("No workspace exists.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubMediaClient(Result<WorkspaceMedia> listResult) : IVpsMediaClient
    {
        public Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct) => Task.FromResult(listResult);
        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> UploadAsync(Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class StubDpKeyStore(Result<IReadOnlyList<DataProtectionKeyRecord>> listResult) : IDataProtectionKeyStore
    {
        public Task<Result<IReadOnlyList<DataProtectionKeyRecord>>> ListAsync(CancellationToken ct = default) => Task.FromResult(listResult);
        public Task<Result<DataProtectionKeyRecord>> StoreAsync(StoreDataProtectionKeyCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubRepositoryXmlRepository : IRepositoryXmlRepository
    {
        public IReadOnlyCollection<XElement> GetAllElements() => [];
        public void StoreElement(XElement element, string friendlyName) { }
    }

    private sealed class StubQuotaStore(Result<YouTubeQuotaUsage> usageResult) : IYouTubeQuotaStore
    {
        public Task<Result<YouTubeQuotaReservation>> ReserveAsync(ReserveYouTubeQuotaCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<YouTubeQuotaUsage>> GetUsageAsync(DateOnly quotaDay, Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(usageResult);
    }
}

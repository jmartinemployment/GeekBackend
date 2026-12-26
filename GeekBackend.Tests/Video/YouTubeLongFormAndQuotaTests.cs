using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Scheduling;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Video;
using GeekApplication.Results;
using GeekBackend.Tests.Repurposing;
using GeekBackend.Tests.Scheduling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using static GeekBackend.Tests.Repurposing.PublisherTestKit;

namespace GeekBackend.Tests.Video;

public sealed class YouTubeLongFormAndQuotaTests
{
    private const string Channel = "UCchannel0000000000000002";
    private const string VideoId = "dQw4w9WgXcQ";
    private const string UploadId = "PRIVATE-LONGFORM-UPLOAD-92";
    private const string UploadUrl = "https://www.googleapis.com/upload/youtube/v3/videos?uploadType=resumable&upload_id=" + UploadId;
    private const string ThumbUploadId = "PRIVATE-THUMB-UPLOAD-44";
    private const string ThumbUploadUrl = "https://www.googleapis.com/upload/youtube/v3/thumbnails/set?uploadType=resumable&upload_id=" + ThumbUploadId;
    private const long VideoBytes = 128_000_000;
    private static readonly byte[] ThumbnailBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0xFF, 0xD9];
    private static readonly Guid VideoMediaId = Guid.Parse("a1a1a1a1-0000-0000-0000-0000000000a1");
    private static readonly Guid ThumbMediaId = Guid.Parse("b2b2b2b2-0000-0000-0000-0000000000b2");
    private static readonly Guid VideoProjectId = Guid.Parse("c3c3c3c3-0000-0000-0000-0000000000c3");

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GeekBackend.slnx")) && !Directory.Exists(Path.Combine(dir.FullName, "GeekRepository")))
            {
                dir = dir.Parent;
            }
            return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        }
    }

    [Fact]
    public void Migration_0153_permits_youtube_long_form_and_linkedin_short_video_keeps_google_business_graphic_only_and_adds_draft_columns()
    {
        var sqlPath = Path.Combine(RepoRoot, "GeekRepository", "Migrations", "Sql", "0153_publishing_long_form_and_linkedin_video.sql");
        Assert.True(File.Exists(sqlPath), $"Missing migration {sqlPath}");
        var sql = Regex.Replace(File.ReadAllText(sqlPath), @"--[^\n]*", string.Empty);

        var postsFits = ExtractConstraint(sql, "ck_posts_platform_fits");
        var postPairs = ParsePlatformFits(postsFits);
        Assert.Contains((PostTypes.VideoLongForm, PostPlatforms.YouTube), postPairs);
        Assert.Contains((PostTypes.ShortVideo, PostPlatforms.LinkedIn), postPairs);
        Assert.Equal([PostTypes.Graphic], postPairs.Where(p => p.Platform == PostPlatforms.GoogleBusiness).Select(p => p.PostType).ToArray());

        var draftsFits = ExtractConstraint(sql, "ck_agent_run_drafts_platform_fits");
        var draftPairs = ParsePlatformFits(draftsFits);
        Assert.Contains((PostTypes.VideoLongForm, PostPlatforms.YouTube), draftPairs);
        Assert.Contains((PostTypes.ShortVideo, PostPlatforms.LinkedIn), draftPairs);
        Assert.Equal([PostTypes.Graphic], draftPairs.Where(p => p.Platform == PostPlatforms.GoogleBusiness).Select(p => p.PostType).ToArray());

        var ytSettings = ExtractConstraint(sql, "ck_posts_youtube_settings");
        Assert.Contains("'video_long_form'", ytSettings, StringComparison.Ordinal);

        Assert.Contains("ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS source_video_project_id uuid NULL;", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS awaiting_youtube_url boolean NOT NULL DEFAULT false;", sql, StringComparison.Ordinal);

        Assert.Equal("video_long_form", PostTypes.VideoLongForm);
        Assert.True(PostTypes.Fits(PostTypes.VideoLongForm, PostPlatforms.YouTube));
        Assert.True(PostTypes.Fits(PostTypes.ShortVideo, PostPlatforms.LinkedIn));
        Assert.False(PostTypes.Fits(PostTypes.VideoLongForm, PostPlatforms.GoogleBusiness));
        Assert.False(PostTypes.Fits(PostTypes.ShortVideo, PostPlatforms.GoogleBusiness));
    }

    [Fact]
    public async Task YouTubeQuotaGuard_honors_workspace_overrides_while_keeping_default_cap_for_other_workspaces()
    {
        var primaryWorkspace = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var standardWorkspace = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero));

        var options = Options.Create(new YouTubeQuotaOptions
        {
            ProjectMaxUploadsPerDay = 100,
            ProjectMaxUnitsPerDay = 10_000,
            WorkspaceMaxUploadsPerDay = 20,
            WorkspaceMaxUnitsPerDay = 3_200,
            UploadUnitCost = 1_600,
            WorkspaceOverrides = new Dictionary<Guid, int>
            {
                [primaryWorkspace] = 8_000,
            },
        });

        // Primary workspace gets 5 uploads/day (8,000 units).
        var primaryLedger = new InMemoryQuotaStore();
        var primaryGuard = new YouTubeQuotaGuard(primaryLedger, options, clock);
        for (var i = 0; i < 5; i++)
        {
            var res = await primaryGuard.ReserveUploadAsync(primaryWorkspace);
            Assert.True(res.IsSuccess, $"Upload {i + 1} should succeed under 8,000-unit override.");
            Assert.Equal(8_000, primaryLedger.LastCommand!.WorkspaceMaxUnits);
        }

        var sixthPrimary = await primaryGuard.ReserveUploadAsync(primaryWorkspace);
        Assert.False(sixthPrimary.IsSuccess);
        Assert.Equal(PublishingFailureCodes.PlatformDailyQuotaReached, sixthPrimary.ErrorCode);

        // Unlisted workspace stays capped at 3,200 units/day (2 uploads/day).
        var standardLedger = new InMemoryQuotaStore();
        var standardGuard = new YouTubeQuotaGuard(standardLedger, options, clock);
        Assert.True((await standardGuard.ReserveUploadAsync(standardWorkspace)).IsSuccess);
        Assert.True((await standardGuard.ReserveUploadAsync(standardWorkspace)).IsSuccess);
        Assert.Equal(3_200, standardLedger.LastCommand!.WorkspaceMaxUnits);

        var thirdStandard = await standardGuard.ReserveUploadAsync(standardWorkspace);
        Assert.False(thirdStandard.IsSuccess);
        Assert.Equal(PublishingFailureCodes.PlatformDailyQuotaReached, thirdStandard.ErrorCode);

        // ReserveUnitsAsync also honors WorkspaceOverrides (e.g. 50-unit thumbnails.set past 3,200 units).
        var unitLedger = new InMemoryQuotaStore();
        var unitGuard = new YouTubeQuotaGuard(unitLedger, options, clock);
        Assert.True((await unitGuard.ReserveUnitsAsync(primaryWorkspace, 3_250, "thumbnails.set")).IsSuccess);
        Assert.Equal(8_000, unitLedger.LastCommand!.WorkspaceMaxUnits);
        Assert.False((await unitGuard.ReserveUnitsAsync(standardWorkspace, 3_250, "thumbnails.set")).IsSuccess);
        Assert.Equal(3_200, unitLedger.LastCommand!.WorkspaceMaxUnits);
    }

    [Fact]
    public async Task AddPublishingSenders_binds_YouTubeQuotaOptions_from_IConfiguration_including_WorkspaceOverrides()
    {
        var primaryWorkspace = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var disabledWorkspace = Guid.Parse("88888888-8888-8888-8888-888888888888");
        var otherWorkspace = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{YouTubeQuotaOptions.SectionName}:ProjectMaxUnitsPerDay"] = "12000",
                [$"{YouTubeQuotaOptions.SectionName}:WorkspaceMaxUnitsPerDay"] = "3200",
                [$"{YouTubeQuotaOptions.SectionName}:WorkspaceOverrides:{primaryWorkspace:D}"] = "8000",
                [$"{YouTubeQuotaOptions.SectionName}:WorkspaceOverrides:{disabledWorkspace:D}"] = "0",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(PublisherTestKit.Media());
        services.AddSingleton<MediaUploadTokenSigner>();
        services.AddHttpClient<MetaGraphClient>(client => client.BaseAddress = new Uri("https://graph.facebook.com/"));
        services.AddHttpClient<LinkedInClient>(client => client.BaseAddress = new Uri("https://api.linkedin.com/"));
        services.AddHttpClient<YouTubeClient>(client => client.BaseAddress = new Uri("https://www.googleapis.com/"));
        services.AddScoped<ISocialAccountStore>(_ => new PlatformTestKit.AccountStore(TimeProvider.System));
        services.AddScoped<IConnectChoiceStore>(_ => new PlatformTestKit.ChoiceStore(TimeProvider.System));
        PublishingAccountsRegistration.AddPublishingAccounts(services, PlatformTestKit.Env(PlatformTestKit.Everything()));
        services.AddHttpClient<IVpsMediaClient, VpsMediaClient>();
        services.AddHttpClient<VpsMediaPushClient>();
        services.AddSingleton<IStopGeekApi, Stops>();
        services.AddScheduler(_ => new SchedulerSettings(TimeSpan.FromMinutes(4)));
        var quotaLedger = new InMemoryQuotaStore();
        services.AddScoped<IYouTubeQuotaStore>(_ => quotaLedger);
        services.AddPublishingSenders();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        var bound = provider.GetRequiredService<IOptions<YouTubeQuotaOptions>>().Value;

        Assert.Equal(12_000, bound.ProjectMaxUnitsPerDay);
        Assert.Equal(8_000, bound.WorkspaceOverrides[primaryWorkspace]);
        Assert.Equal(0, bound.WorkspaceOverrides[disabledWorkspace]);
        Assert.Equal(8_000, bound.WorkspaceMaxUnitsFor(primaryWorkspace));
        Assert.Equal(0, bound.WorkspaceMaxUnitsFor(disabledWorkspace));
        Assert.Equal(3_200, bound.WorkspaceMaxUnitsFor(otherWorkspace));
        Assert.Equal(Timeout.InfiniteTimeSpan, provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(VpsMediaStreamClient)).Timeout);

        using var scope = provider.CreateScope();
        var guard = scope.ServiceProvider.GetRequiredService<YouTubeQuotaGuard>();
        for (var i = 0; i < 5; i++)
            Assert.True((await guard.ReserveUploadAsync(primaryWorkspace)).IsSuccess);
        Assert.False((await guard.ReserveUploadAsync(primaryWorkspace)).IsSuccess);
        Assert.False((await guard.ReserveUploadAsync(disabledWorkspace)).IsSuccess);
    }

    [Fact]
    public async Task YouTubeQuotaOptions_clamps_non_positive_and_over_project_workspace_overrides()
    {
        var zeroWorkspace = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var negativeWorkspace = Guid.Parse("66666666-6666-6666-6666-666666666666");
        var hugeWorkspace = Guid.Parse("77777777-7777-7777-7777-777777777777");
        var options = Options.Create(new YouTubeQuotaOptions
        {
            ProjectMaxUploadsPerDay = 100,
            ProjectMaxUnitsPerDay = 10_000,
            WorkspaceMaxUploadsPerDay = 20,
            WorkspaceMaxUnitsPerDay = 3_200,
            UploadUnitCost = 1_600,
            WorkspaceOverrides = new Dictionary<Guid, int>
            {
                [zeroWorkspace] = 0,
                [negativeWorkspace] = -500,
                [hugeWorkspace] = 25_000,
            },
        });

        Assert.Equal(0, options.Value.WorkspaceMaxUnitsFor(zeroWorkspace));
        Assert.Equal(0, options.Value.WorkspaceMaxUnitsFor(negativeWorkspace));
        Assert.Equal(10_000, options.Value.WorkspaceMaxUnitsFor(hugeWorkspace));

        var ledger = new InMemoryQuotaStore();
        var guard = new YouTubeQuotaGuard(ledger, options, new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero)));

        var zeroUpload = await guard.ReserveUploadAsync(zeroWorkspace);
        Assert.False(zeroUpload.IsSuccess);
        Assert.Equal(PublishingFailureCodes.PlatformDailyQuotaReached, zeroUpload.ErrorCode);
        Assert.Null(ledger.LastCommand);

        var negativeUnits = await guard.ReserveUnitsAsync(negativeWorkspace, 50, "thumbnails.set");
        Assert.False(negativeUnits.IsSuccess);
        Assert.Equal(PublishingFailureCodes.PlatformDailyQuotaReached, negativeUnits.ErrorCode);
        Assert.Null(ledger.LastCommand);

        var hugeUpload = await guard.ReserveUploadAsync(hugeWorkspace);
        Assert.True(hugeUpload.IsSuccess);
        Assert.Equal(10_000, ledger.LastCommand!.WorkspaceMaxUnits);
    }

    [Fact]
    public async Task YouTubeLongFormPublisher_reserves_1600_units_uploads_16x9_mp4_sets_thumbnail_and_invokes_publish_hook()
    {
        var quotaStore = new InMemoryQuotaStore();
        var hook = new RecordingPublishHook();
        var setup = new Setup(
            quotaStore: quotaStore,
            publishHook: hook,
            videoProjects: new StubVideoProjects(VideoProjectId, ThumbMediaId));

        var post = setup.LongFormPost();
        var outcome = await setup.Publisher().PublishAsync(post, CancellationToken.None);

        Assert.Equal(PublishOutcome.Done(VideoId), outcome);
        Assert.Equal(1, quotaStore.WorkspaceUploads(WorkspaceId));
        Assert.Equal(1_650, quotaStore.WorkspaceUnits(WorkspaceId));
        Assert.Equal(["video_upload", "thumbnails.set"], quotaStore.ReservationOperations);

        Assert.Equal(
            [
                "https://www.googleapis.com/youtube/v3/channels?part=id&mine=true&maxResults=50",
                "https://www.googleapis.com/upload/youtube/v3/videos?uploadType=resumable&part=snippet,status&notifySubscribers=true",
                $"https://www.googleapis.com/youtube/v3/videos?part=snippet,status&id={VideoId}",
                $"https://www.googleapis.com/upload/youtube/v3/thumbnails/set?uploadType=resumable&videoId={VideoId}",
                ThumbUploadUrl,
            ],
            setup.Google.Calls.Select(c => c.Address));

        var openVideo = setup.Google.Calls[1];
        Assert.Null(openVideo.Header("Origin"));
        var videoJson = openVideo.Json();
        Assert.Equal("Zapier Automation Walkthrough", videoJson.GetProperty("snippet").GetProperty("title").GetString());
        Assert.Equal("Complete 16:9 guide to automating workflows.", videoJson.GetProperty("snippet").GetProperty("description").GetString());
        Assert.Equal("public", videoJson.GetProperty("status").GetProperty("privacyStatus").GetString());
        Assert.False(videoJson.GetProperty("status").GetProperty("selfDeclaredMadeForKids").GetBoolean());
        Assert.False(videoJson.GetProperty("status").GetProperty("containsSyntheticMedia").GetBoolean());

        var putThumb = setup.Google.Calls[4];
        Assert.Equal(HttpMethod.Put, putThumb.Method);
        Assert.Equal("image/jpeg", putThumb.Header("Content-Type"));
        Assert.Equal(ThumbnailBytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), putThumb.Header("Content-Length"));

        var hookCall = Assert.Single(hook.Calls);
        Assert.Equal(WorkspaceId, hookCall.WorkspaceId);
        Assert.Equal(post.Post.Id, hookCall.PostId);
        Assert.Equal(post.Post.DraftId, hookCall.DraftId);
        Assert.Equal(VideoId, hookCall.PlatformPostId);
        Assert.Equal($"https://www.youtube.com/watch?v={VideoId}", hookCall.WatchUrl);

        setup.Rig.AssertNothingCarries([], UploadUrl, UploadId, ThumbUploadUrl, ThumbUploadId);
    }

    [Fact]
    public async Task YouTubeLongFormPublisher_never_fails_published_video_when_thumbnail_quota_is_exhausted()
    {
        // Only 1,600 units left under workspace cap (3,200 - 1,600 = 1,600): video succeeds, 50-unit thumbnail fails closed.
        var quotaStore = new InMemoryQuotaStore(preUsedWorkspaceUploads: 1, preUsedWorkspaceUnits: 1_600);
        var hook = new RecordingPublishHook();
        var setup = new Setup(
            quotaStore: quotaStore,
            quotaOptions: new YouTubeQuotaOptions { WorkspaceMaxUnitsPerDay = 3_200 },
            publishHook: hook,
            videoProjects: new StubVideoProjects(VideoProjectId, ThumbMediaId));

        var outcome = await setup.Publisher().PublishAsync(setup.LongFormPost(), CancellationToken.None);

        Assert.Equal(PublishOutcome.Done(VideoId), outcome);
        Assert.Equal(2, quotaStore.WorkspaceUploads(WorkspaceId));
        Assert.Equal(3_200, quotaStore.WorkspaceUnits(WorkspaceId));
        Assert.DoesNotContain(setup.Google.Calls, c => c.Address.Contains("thumbnails/set", StringComparison.Ordinal));
        var hookCall = Assert.Single(hook.Calls);
        Assert.Equal($"https://www.youtube.com/watch?v={VideoId}", hookCall.WatchUrl);
    }

    [Fact]
    public async Task YouTubeLongFormPublisher_allows_second_upload_after_metric_read_under_default_cap()
    {
        // Regression for 1601/3200 bug: 1 upload (1,600) + 1 metric read (1) must not block the 2nd upload under default 5,000 cap.
        var quotaStore = new InMemoryQuotaStore(preUsedWorkspaceUploads: 1, preUsedWorkspaceUnits: 1_601);
        var hook = new RecordingPublishHook();
        var setup = new Setup(quotaStore: quotaStore, publishHook: hook);

        var outcome = await setup.Publisher().PublishAsync(setup.LongFormPost(), CancellationToken.None);

        Assert.Equal(PublishOutcome.Done(VideoId), outcome);
        Assert.Equal(2, quotaStore.WorkspaceUploads(WorkspaceId));
        Assert.Equal(3_201, quotaStore.WorkspaceUnits(WorkspaceId));
    }

    [Fact]
    public async Task YouTubeLongFormPublisher_never_fails_published_video_when_channel_is_unverified_for_custom_thumbnails()
    {
        var quotaStore = new InMemoryQuotaStore();
        var hook = new RecordingPublishHook();
        var setup = new Setup(
            quotaStore: quotaStore,
            publishHook: hook,
            videoProjects: new StubVideoProjects(VideoProjectId, ThumbMediaId),
            thumbnailOpen: _ => PlatformTestKit.Json(
                HttpStatusCode.Forbidden,
                """{"error":{"code":403,"errors":[{"reason":"forbidden","domain":"youtube.thumbnail","message":"The authenticated user doesn't have permissions to upload and set custom video thumbnails."}]}}"""));

        var outcome = await setup.Publisher().PublishAsync(setup.LongFormPost(), CancellationToken.None);

        Assert.Equal(PublishOutcome.Done(VideoId), outcome);
        Assert.Single(hook.Calls);
        setup.Rig.AssertNothingCarries([], UploadUrl, UploadId, ThumbUploadUrl, ThumbUploadId);
    }

    [Fact]
    public async Task YouTubeLongFormPublisher_never_fails_published_video_when_thumbnail_or_hook_throws_or_times_out()
    {
        var hookTimeoutSetup = new Setup(
            quotaStore: new InMemoryQuotaStore(),
            publishHook: new ThrowingPublishHook(() => new TaskCanceledException("Hook HTTP request timed out.")),
            videoProjects: new StubVideoProjects(VideoProjectId, ThumbMediaId),
            thumbnailOpen: _ => throw new TaskCanceledException("Thumbnail HTTP open timed out."));

        var timeoutOutcome = await hookTimeoutSetup.Publisher().PublishAsync(hookTimeoutSetup.LongFormPost(), CancellationToken.None);
        Assert.Equal(PublishOutcome.Done(VideoId), timeoutOutcome);

        var hookErrorSetup = new Setup(
            quotaStore: new InMemoryQuotaStore(),
            publishHook: new ThrowingPublishHook(() => new InvalidOperationException("Hook downstream bug.")),
            videoProjects: new StubVideoProjects(VideoProjectId, ThumbMediaId));

        var errorOutcome = await hookErrorSetup.Publisher().PublishAsync(hookErrorSetup.LongFormPost(), CancellationToken.None);
        Assert.Equal(PublishOutcome.Done(VideoId), errorOutcome);

        using var callerCts = new CancellationTokenSource();
        callerCts.Cancel();
        var cancelledSetup = new Setup(
            quotaStore: new InMemoryQuotaStore(),
            publishHook: new ThrowingPublishHook(() => new OperationCanceledException(callerCts.Token)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelledSetup.Publisher().PublishAsync(cancelledSetup.LongFormPost(), callerCts.Token));
    }

    [Fact]
    public async Task YouTubeLongFormPublisher_refuses_upload_before_opening_session_when_quota_exhausted()
    {
        var quotaStore = new InMemoryQuotaStore(preUsedWorkspaceUploads: 2, preUsedWorkspaceUnits: 3_200);
        var hook = new RecordingPublishHook();
        var stepFailures = new RecordingStepFailures();
        var setup = new Setup(
            quotaStore: quotaStore,
            quotaOptions: new YouTubeQuotaOptions { WorkspaceMaxUnitsPerDay = 3_200 },
            publishHook: hook,
            stepFailures: stepFailures);

        var outcome = await setup.Publisher().PublishAsync(setup.LongFormPost(), CancellationToken.None);

        Assert.False(outcome.Published);
        Assert.Equal(PostFailureKinds.Rejected, outcome.FailureKind);
        Assert.Contains(PublishingFailureCodes.PlatformDailyQuotaReached, outcome.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(setup.Google.Calls, c => c.Address.Contains("/upload/", StringComparison.Ordinal));
        Assert.Empty(hook.Calls);
        Assert.Single(stepFailures.Recorded);
        Assert.Equal(PublishingFailureCodes.PlatformDailyQuotaReached, stepFailures.Recorded[0].Code);
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(YouTubePrivacies.Private, null, false)]
    [InlineData(YouTubePrivacies.Private, false, null)]
    public async Task YouTubeLongFormPublisher_requires_explicit_youtube_answers_and_sends_only_youtube_long_form(
        string? privacy, bool? madeForKids, bool? alteredContent)
    {
        var setup = new Setup();
        Assert.True(setup.Publisher().Sends(SocialAccountPlatforms.YouTube, PostTypes.VideoLongForm));
        Assert.False(setup.Publisher().Sends(SocialAccountPlatforms.YouTube, PostTypes.ShortVideo));
        Assert.False(setup.Publisher().Sends(SocialAccountPlatforms.LinkedInOrganization, PostTypes.VideoLongForm));
        Assert.False(setup.Publisher().NeedsPreparation);

        var post = setup.LongFormPost(privacy ?? YouTubePrivacies.Private, madeForKids, alteredContent);
        if (privacy is null) post = post with { Post = post.Post with { YouTubePrivacy = null } };

        var outcome = await setup.Publisher().PublishAsync(post, CancellationToken.None);

        Assert.False(outcome.Published);
        Assert.StartsWith("YouTube's questions were not answered", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(setup.Google.Calls);
        Assert.Empty(setup.Media.Calls);
    }

    private sealed class Setup
    {
        public Rig Rig { get; } = new();
        public Network Google { get; }
        public Network Media { get; }
        public ServiceProvider Provider { get; }

        public Setup(
            InMemoryQuotaStore? quotaStore = null,
            YouTubeQuotaOptions? quotaOptions = null,
            IYouTubePublishHook? publishHook = null,
            StubVideoProjects? videoProjects = null,
            RecordingStepFailures? stepFailures = null,
            Func<Seen, HttpResponseMessage>? thumbnailOpen = null)
        {
            Google = new Network(seen =>
            {
                if (seen.Address.Contains("/youtube/v3/channels?", StringComparison.Ordinal))
                    return Answer(HttpStatusCode.OK, new { items = new[] { new { id = Channel } } });
                if (seen.Address.StartsWith("https://www.googleapis.com/upload/youtube/v3/videos?", StringComparison.Ordinal))
                {
                    var opened = new HttpResponseMessage(HttpStatusCode.OK);
                    opened.Headers.Location = new Uri(UploadUrl);
                    return opened;
                }
                if (seen.Address.Contains("/youtube/v3/videos?", StringComparison.Ordinal))
                {
                    return Answer(HttpStatusCode.OK, new
                    {
                        items = new[]
                        {
                            new
                            {
                                id = VideoId,
                                snippet = new { channelId = Channel, title = "Zapier Automation Walkthrough" },
                                status = new { uploadStatus = "uploaded", privacyStatus = "public" },
                            },
                        },
                    });
                }
                if (seen.Address.StartsWith("https://www.googleapis.com/upload/youtube/v3/thumbnails/set?", StringComparison.Ordinal))
                {
                    if (thumbnailOpen is not null) return thumbnailOpen(seen);
                    var opened = new HttpResponseMessage(HttpStatusCode.OK);
                    opened.Headers.Location = new Uri(ThumbUploadUrl);
                    return opened;
                }
                if (seen.Address == ThumbUploadUrl && seen.Method == HttpMethod.Put)
                {
                    return Answer(HttpStatusCode.OK, new { kind = "youtube#thumbnailSetResponse" });
                }

                throw new InvalidOperationException($"No call expected: {seen.Method} {seen.Address}");
            });

            Media = new Network(seen =>
            {
                if (seen.Method == HttpMethod.Get && seen.Address == $"{MediaServer}internal/media/{WorkspaceId:D}")
                {
                    return Answer(HttpStatusCode.OK, new
                    {
                        media = new[]
                        {
                            new { mediaId = VideoMediaId, kind = "derived", contentType = "video/mp4", bytes = VideoBytes, name = "long-form.mp4", createdAt = Now },
                            new { mediaId = ThumbMediaId, kind = "derived", contentType = "image/jpeg", bytes = (long)ThumbnailBytes.Length, name = "thumb.jpg", createdAt = Now },
                        },
                        usedBytes = VideoBytes + ThumbnailBytes.Length,
                    });
                }

                if (seen.Method == HttpMethod.Post && seen.Address == $"{MediaServer}internal/push")
                    return Answer(HttpStatusCode.OK, new { videoId = VideoId, bytes = VideoBytes });

                if (seen.Method == HttpMethod.Get && seen.Address.StartsWith(MediaServer + "m/", StringComparison.Ordinal))
                {
                    var content = new ByteArrayContent(ThumbnailBytes);
                    content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                }

                throw new InvalidOperationException($"No media call expected: {seen.Method} {seen.Address}");
            });

            var media = PublisherTestKit.Media();
            Provider = Rig.Services(services =>
            {
                services.AddTransient(_ => new YouTubeClient(new HttpClient(Google) { BaseAddress = new Uri("https://www.googleapis.com/") }));
                services.AddTransient<IVpsMediaClient>(sp => new VpsMediaClient(
                    MediaClient(media), media, new MediaUploadTokenSigner(media, Rig.Clock), sp.GetRequiredService<ILogger<VpsMediaClient>>()));
                services.AddTransient(sp => new VpsMediaPushClient(
                    MediaClient(media), media, sp.GetRequiredService<ILogger<VpsMediaPushClient>>()));
                if (quotaStore is not null)
                {
                    services.AddSingleton<IYouTubeQuotaStore>(quotaStore);
                    services.AddSingleton(Options.Create(quotaOptions ?? new YouTubeQuotaOptions()));
                    services.AddScoped<YouTubeQuotaGuard>(sp => new YouTubeQuotaGuard(
                        sp.GetRequiredService<IYouTubeQuotaStore>(),
                        sp.GetRequiredService<IOptions<YouTubeQuotaOptions>>(),
                        Rig.Clock));
                }
                if (publishHook is not null) services.AddSingleton(publishHook);
                if (videoProjects is not null)
                {
                    services.AddSingleton<IVideoRepositoryClient>(videoProjects);
                    services.AddSingleton<IAgentRunDraftStore>(videoProjects);
                }
                if (stepFailures is not null) services.AddSingleton<IPublishingStepFailureStore>(stepFailures);
            });
        }

        private HttpClient MediaClient(RepurposingMediaSettings media)
        {
            var http = new HttpClient(Media) { BaseAddress = media.BaseUrl };
            http.DefaultRequestHeaders.Add(VpsMediaClient.ApiKeyHeader, media.ApiKey);
            return http;
        }

        public YouTubeLongFormPublisher Publisher() => new(Provider.GetRequiredService<IServiceScopeFactory>());

        public PostForSending LongFormPost(string privacy = YouTubePrivacies.Public, bool? madeForKids = false, bool? altered = false)
        {
            var channel = Rig.Seed(SocialAccountPlatforms.YouTube, Channel, expires: Now.AddHours(1));
            var post = Post(
                PostPlatforms.YouTube,
                PostTypes.VideoLongForm,
                "Zapier Automation Walkthrough",
                "Complete 16:9 guide to automating workflows.",
                VideoMediaId) with
            {
                YouTubePrivacy = privacy,
                YouTubeMadeForKids = madeForKids,
                YouTubeAlteredContent = altered,
            };
            return Sending(post, channel);
        }
    }

    private sealed class RecordingPublishHook : IYouTubePublishHook
    {
        public List<(Guid WorkspaceId, Guid PostId, Guid? DraftId, string PlatformPostId, string WatchUrl)> Calls { get; } = [];

        public Task OnYouTubeVideoPublishedAsync(
            Guid workspaceId, Guid postId, Guid? draftId, string platformPostId, string watchUrl, CancellationToken ct = default)
        {
            Calls.Add((workspaceId, postId, draftId, platformPostId, watchUrl));
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingPublishHook(Func<Exception> createException) : IYouTubePublishHook
    {
        public Task OnYouTubeVideoPublishedAsync(
            Guid workspaceId, Guid postId, Guid? draftId, string platformPostId, string watchUrl, CancellationToken ct = default) =>
            throw createException();
    }

    private sealed class RecordingStepFailures : IPublishingStepFailureStore
    {
        public List<RecordPublishingStepFailureCommand> Recorded { get; } = [];

        public Task<Result<PublishingStepFailure>> RecordAsync(RecordPublishingStepFailureCommand command, CancellationToken ct = default)
        {
            Recorded.Add(command);
            return Task.FromResult(Result<PublishingStepFailure>.Success(new PublishingStepFailure(
                Guid.NewGuid(), command.WorkspaceId, command.Step, command.Code, command.OccurredAt)));
        }

        public Task<Result<IReadOnlyList<PublishingStepFailure>>> ListAsync(Guid? workspaceId, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<PublishingStepFailure>>.Success((IReadOnlyList<PublishingStepFailure>)[]));
    }

    private sealed class InMemoryQuotaStore(int preUsedWorkspaceUploads = 0, int preUsedWorkspaceUnits = 0) : IYouTubeQuotaStore
    {
        private readonly record struct WorkspaceUsage(int Uploads, int Units);

        private readonly Dictionary<Guid, WorkspaceUsage> _byWorkspace = new();
        private readonly WorkspaceUsage _initial = new(preUsedWorkspaceUploads, preUsedWorkspaceUnits);
        private int _projectUploads = preUsedWorkspaceUploads;
        private int _projectUnits = preUsedWorkspaceUnits;

        public ReserveYouTubeQuotaCommand? LastCommand { get; private set; }
        public List<string> ReservationOperations { get; } = [];

        public int WorkspaceUploads(Guid workspaceId) =>
            _byWorkspace.GetValueOrDefault(workspaceId, _initial).Uploads;

        public int WorkspaceUnits(Guid workspaceId) =>
            _byWorkspace.GetValueOrDefault(workspaceId, _initial).Units;

        public Task<Result<YouTubeQuotaReservation>> ReserveAsync(ReserveYouTubeQuotaCommand c, CancellationToken ct = default)
        {
            LastCommand = c;
            var current = _byWorkspace.GetValueOrDefault(c.WorkspaceId, _initial);

            if (_projectUploads + c.UploadsRequested > c.ProjectMaxUploads
                || _projectUnits + c.UnitsRequested > c.ProjectMaxUnits
                || current.Uploads + c.UploadsRequested > c.WorkspaceMaxUploads
                || current.Units + c.UnitsRequested > c.WorkspaceMaxUnits)
            {
                return Task.FromResult(Result<YouTubeQuotaReservation>.Success(new YouTubeQuotaReservation(
                    false, c.QuotaDay, _projectUploads, _projectUnits, current.Uploads, current.Units, "Cap reached.")));
            }

            _projectUploads += c.UploadsRequested;
            _projectUnits += c.UnitsRequested;
            var next = new WorkspaceUsage(current.Uploads + c.UploadsRequested, current.Units + c.UnitsRequested);
            _byWorkspace[c.WorkspaceId] = next;
            ReservationOperations.Add(c.UploadsRequested > 0 ? "video_upload" : "thumbnails.set");

            return Task.FromResult(Result<YouTubeQuotaReservation>.Success(new YouTubeQuotaReservation(
                true, c.QuotaDay, _projectUploads, _projectUnits, next.Uploads, next.Units)));
        }

        public Task<Result<YouTubeQuotaUsage>> GetUsageAsync(DateOnly quotaDay, Guid workspaceId, CancellationToken ct = default)
        {
            var current = _byWorkspace.GetValueOrDefault(workspaceId, _initial);
            return Task.FromResult(Result<YouTubeQuotaUsage>.Success(new YouTubeQuotaUsage(
                quotaDay, _projectUploads, _projectUnits, current.Uploads, current.Units)));
        }
    }

    private sealed class StubVideoProjects(Guid projectId, Guid? thumbnailMediaId) : IVideoRepositoryClient, IAgentRunDraftStore
    {
        public Task<Result<AgentRunDraft>> GetAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(Result<AgentRunDraft>.Success(new AgentRunDraft(
                draftId, workspaceId, null, AgentRunDraftMethods.Repurpose, PostPlatforms.YouTube, PostTypes.VideoLongForm,
                "Zapier Automation Walkthrough", "Complete 16:9 guide to automating workflows.", VideoMediaId, null, null,
                Now, Now, SourceVideoProjectId: projectId)));

        public Task<Result<VideoProjectDto>> GetProjectAsync(Guid workspaceId, Guid id, CancellationToken ct = default) =>
            Task.FromResult(Result<VideoProjectDto>.Success(new VideoProjectDto(
                id, workspaceId, VideoSourceTypes.SitePage, null, null, null, "Zapier", VideoContentAngles.ToolOverview,
                VideoProjectStatuses.Rendered, 1, VideoMediaId, thumbnailMediaId, 120_000, null, null, null, null, null, Now, Now)));

        public Task<Result<IReadOnlyList<VideoProjectDto>>> ListProjectsAsync(Guid workspaceId, string? status = null, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<VideoProjectDto>>.Success([]));

        public Task<Result<IReadOnlyList<AgentRunDraft>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRunDraft>> UpdateAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRunDraft>> DeleteAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<TenantBrandDto>> GetBrandAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<TenantBrandDto>> UpsertBrandAsync(Guid workspaceId, UpsertTenantBrandCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<PublicTenantThemeDto>> ResolveBrandByHostAsync(string host, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoProjectDto>> CreateProjectAsync(Guid workspaceId, CreateVideoProjectCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoProjectDto>> UpdateProjectAsync(Guid workspaceId, Guid projectId1, UpdateVideoProjectCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoProjectDto>> SetProjectYouTubeAsync(Guid workspaceId, Guid projectId1, SetVideoProjectYouTubeCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteProjectAsync(Guid workspaceId, Guid projectId1, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoStoryboardDto>> GetStoryboardAsync(Guid workspaceId, Guid projectId1, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoStoryboardDto>> UpsertStoryboardAsync(Guid workspaceId, Guid projectId1, UpsertVideoStoryboardCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VideoShortDto>>> ListShortsAsync(Guid workspaceId, Guid projectId1, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoShortDto>> GetShortAsync(Guid workspaceId, Guid projectId1, Guid shortId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoShortDto>> CreateShortAsync(Guid workspaceId, Guid projectId1, CreateVideoShortCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoShortDto>> UpdateShortAsync(Guid workspaceId, Guid projectId1, Guid shortId, UpdateVideoShortCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteShortAsync(Guid workspaceId, Guid projectId1, Guid shortId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> EnqueueRenderJobAsync(Guid workspaceId, EnqueueRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RenderJobDto>>> ListRenderJobsAsync(Guid workspaceId, Guid? projectId1 = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> GetRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> CancelRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto?>> ClaimNextRenderJobAsync(ClaimNextRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> ClaimRenderJobAsync(Guid jobId, ClaimRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> GetWorkerRenderJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> ExtendRenderJobLeaseAsync(Guid jobId, ExtendRenderJobLeaseCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> CompleteRenderJobAsync(Guid jobId, CompleteRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> FailRenderJobAsync(Guid jobId, FailRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static string ExtractConstraint(string sql, string name)
    {
        var matches = Regex.Matches(
            sql,
            $@"CONSTRAINT\s+{Regex.Escape(name)}\s+CHECK\s*\((.*?)\)\s*;",
            RegexOptions.Singleline);
        Assert.True(matches.Count > 0, $"Missing CHECK constraint {name} in 0153 migration.");
        return matches[^1].Groups[1].Value;
    }

    private static HashSet<(string PostType, string Platform)> ParsePlatformFits(string checkBody)
    {
        var pairs = new HashSet<(string PostType, string Platform)>();
        foreach (Match clause in Regex.Matches(
                     checkBody,
                     @"\(post_type\s+(?:IN\s*\(([^)]*)\)|=\s*'(\w+)')\s+AND\s+platform\s+(?:IN\s*\(([^)]*)\)|=\s*'(\w+)')\)"))
        {
            var types = clause.Groups[1].Success ? Quoted(clause.Groups[1].Value) : [clause.Groups[2].Value];
            var platforms = clause.Groups[3].Success ? Quoted(clause.Groups[3].Value) : [clause.Groups[4].Value];
            foreach (var type in types)
                foreach (var platform in platforms)
                    pairs.Add((type, platform));
        }
        return pairs;
    }

    private static string[] Quoted(string list) =>
        Regex.Matches(list, "'([^']+)'").Select(m => m.Groups[1].Value).ToArray();
}

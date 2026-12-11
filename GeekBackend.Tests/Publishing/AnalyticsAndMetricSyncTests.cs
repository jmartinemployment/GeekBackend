using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GeekAPI.Controllers.Publishing;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Metrics;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Scheduling;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Repositories.Publishing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using PublishingSocialAccount = GeekApplication.Models.Publishing.SocialAccount;
using PublishingConnectSocialAccountCommand = GeekApplication.Models.Publishing.ConnectSocialAccountCommand;
using SocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;

namespace GeekBackend.Tests.Publishing;

public sealed class AnalyticsAndMetricSyncTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 16, 0, 0, TimeSpan.Zero);
    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-7777-4000-8000-000000000001");
    private static readonly Guid WorkspaceB = Guid.Parse("bbbbbbbb-7777-4000-8000-000000000002");
    private static readonly Guid OwnerA = Guid.Parse("11111111-7777-4000-8000-000000000001");
    private static readonly Guid GuestA = Guid.Parse("22222222-7777-4000-8000-000000000002");

    private static string FindBackendRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GeekAPI", "GeekAPI.csproj")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("GeekBackend root not found.");
    }

    // ----- 1. Migration 0141 structure & repo invariants -----

    [Fact]
    public void Migration_0141_defines_all_four_tables_composite_fks_and_zero_banned_terms()
    {
        var sql = File.ReadAllText(Path.Combine(
            FindBackendRoot(), "GeekRepository", "Migrations", "Sql", "0141_analytics_snapshots_and_lineage.sql"));

        Assert.Contains("geek_publishing.post_metric_snapshots", sql, StringComparison.Ordinal);
        Assert.Contains("geek_publishing.metric_sync_schedules", sql, StringComparison.Ordinal);
        Assert.Contains("geek_publishing.account_metric_snapshots", sql, StringComparison.Ordinal);
        Assert.Contains("geek_publishing.post_attribution", sql, StringComparison.Ordinal);
        Assert.Contains("WHERE checkpoint <> 'manual'", sql, StringComparison.Ordinal);
        Assert.Contains("REFERENCES geek_publishing.posts (workspace_id, id) ON DELETE CASCADE", sql, StringComparison.Ordinal);
        Assert.Contains("REFERENCES geek_publishing.social_accounts (workspace_id, id) ON DELETE CASCADE", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant", sql, StringComparison.OrdinalIgnoreCase);

        var repoText = File.ReadAllText(Path.Combine(
            FindBackendRoot(), "GeekRepository", "Repositories", "Publishing", "AnalyticsRepository.cs"));
        Assert.DoesNotContain("tenant", repoText, StringComparison.OrdinalIgnoreCase);
    }

    // ----- 2. Checkpoint scheduling & Scheduler.cs integration -----

    [Fact]
    public void ComputeCheckpoints_produces_exact_five_offsets_in_order()
    {
        var checkpoints = AnalyticsMath.ComputeCheckpoints(Now);
        Assert.Equal(5, checkpoints.Count);
        Assert.Equal((MetricCheckpoints.T1h, Now.AddHours(1)), checkpoints[0]);
        Assert.Equal((MetricCheckpoints.T6h, Now.AddHours(6)), checkpoints[1]);
        Assert.Equal((MetricCheckpoints.T24h, Now.AddHours(24)), checkpoints[2]);
        Assert.Equal((MetricCheckpoints.T7d, Now.AddDays(7)), checkpoints[3]);
        Assert.Equal((MetricCheckpoints.T30d, Now.AddDays(30)), checkpoints[4]);
    }

    [Fact]
    public async Task MetricSyncWork_enqueues_five_single_shot_timers_and_loads_pending_after_settling_stale()
    {
        var postId = Guid.NewGuid();
        var store = new InMemoryAnalyticsStore();
        var scheduler = new RecordingScheduler();

        var services = new ServiceCollection();
        services.AddScoped<IAnalyticsStore>(_ => store);
        services.AddSingleton<IScheduler>(scheduler);
        await using var provider = services.BuildServiceProvider();

        var work = new MetricSyncWork(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<MetricSyncWork>.Instance);

        await work.EnqueueForPublishedPostAsync(WorkspaceA, postId, Now, CancellationToken.None);

        Assert.Equal(5, scheduler.Watched.Count);
        Assert.All(scheduler.Watched, item => Assert.Equal(MetricSyncWork.KindName, item.Kind));
        Assert.Equal(
            [Now.AddHours(1), Now.AddHours(6), Now.AddHours(24), Now.AddDays(7), Now.AddDays(30)],
            scheduler.Watched.Select(i => i.At).ToArray());

        var loaded = await work.LoadAsync(CancellationToken.None);
        Assert.True(loaded.IsSuccess);
        Assert.Equal(1, store.FailStaleCalls);
        Assert.Equal(5, loaded.Value!.Count);
        Assert.Null(work.TooLate(TimeSpan.FromHours(10)));
    }

    // ----- 3. LinkedIn, Meta & YouTube Readers -----

    [Fact]
    public async Task LinkedInMetricReader_skips_linkedin_member_without_fabricating_zeros_or_calling_http()
    {
        var httpCalls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            httpCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var (tokenProvider, _, accountId) = CreateTokenProvider(SocialAccountPlatforms.LinkedInMember, "urn:li:person:abc");
        var linkedIn = new LinkedInClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.linkedin.com/") });
        var reader = new LinkedInMetricReader(tokenProvider, linkedIn);

        var post = MakePublishedPost(WorkspaceA, accountId, PostPlatforms.LinkedIn, PostTypes.AuthorityPost, "urn:li:share:12345");
        var reading = await reader.ReadAsync(post, SocialAccountPlatforms.LinkedInMember, CancellationToken.None);

        Assert.Equal(PlatformMetricReading.SkippedStatus, reading.Status);
        Assert.Equal(LinkedInMetricReader.MemberUnavailableNote, reading.Note);
        Assert.Equal(0, httpCalls);
        Assert.Null(reading.Impressions);
        Assert.Null(reading.Likes);
    }

    [Fact]
    public async Task LinkedInMetricReader_reads_org_statistics_with_pinned_version_header()
    {
        string? versionHeader = null;
        string? protocolHeader = null;
        string? requestUri = null;
        var handler = new StubHttpHandler(req =>
        {
            requestUri = req.RequestUri?.ToString();
            versionHeader = req.Headers.TryGetValues("Linkedin-Version", out var v) ? v.FirstOrDefault() : null;
            protocolHeader = req.Headers.TryGetValues("X-Restli-Protocol-Version", out var p) ? p.FirstOrDefault() : null;
            return JsonResponse("""
                {
                  "elements": [
                    {
                      "totalShareStatistics": {
                        "impressionCount": 1400,
                        "uniqueImpressionsCount": 1100,
                        "likeCount": 42,
                        "commentCount": 8,
                        "shareCount": 5,
                        "clickCount": 31
                      }
                    }
                  ]
                }
                """);
        });

        var (tokenProvider, _, accountId) = CreateTokenProvider(SocialAccountPlatforms.LinkedInOrganization, "123456");
        var linkedIn = new LinkedInClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.linkedin.com/") });
        var reader = new LinkedInMetricReader(tokenProvider, linkedIn);

        var post = MakePublishedPost(WorkspaceA, accountId, PostPlatforms.LinkedIn, PostTypes.CarouselPdf, "urn:li:share:999");
        var reading = await reader.ReadAsync(post, SocialAccountPlatforms.LinkedInOrganization, CancellationToken.None);

        Assert.Equal(PlatformMetricReading.OkStatus, reading.Status);
        Assert.Equal("202610", versionHeader);
        Assert.Equal("2.0.0", protocolHeader);
        Assert.Contains("organizationalEntityShareStatistics", requestUri);
        Assert.Equal(1400, reading.Impressions);
        Assert.Equal(1100, reading.Reach);
        Assert.Equal(42, reading.Likes);
        Assert.Equal(8, reading.Comments);
        Assert.Equal(5, reading.Shares);
        Assert.Equal(31, reading.Clicks);
    }

    [Fact]
    public async Task MetaMetricReader_reads_instagram_counts_and_insights_over_v27()
    {
        var seenUris = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            var uri = req.RequestUri!.ToString();
            seenUris.Add(uri);
            if (uri.Contains("/insights", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "data": [
                        { "name": "impressions", "values": [ { "value": 2500 } ] },
                        { "name": "reach", "values": [ { "value": 2000 } ] },
                        { "name": "saved", "values": [ { "value": 34 } ] },
                        { "name": "shares", "values": [ { "value": 12 } ] },
                        { "name": "views", "total_value": { "value": 1800 } }
                      ]
                    }
                    """);
            }

            return JsonResponse("""{ "like_count": 88, "comments_count": 14 }""");
        });

        var (tokenProvider, _, accountId) = CreateTokenProvider(SocialAccountPlatforms.Instagram, "17841400001");
        var graph = new MetaGraphClient(new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com/") });
        var reader = new MetaMetricReader(tokenProvider, graph);

        var post = MakePublishedPost(WorkspaceA, accountId, PostPlatforms.Instagram, PostTypes.CarouselImages, "18000000001");
        var reading = await reader.ReadAsync(post, SocialAccountPlatforms.Instagram, CancellationToken.None);

        Assert.Equal(PlatformMetricReading.OkStatus, reading.Status);
        Assert.All(seenUris, u => Assert.Contains("/v27.0/", u));
        Assert.Equal(2500, reading.Impressions);
        Assert.Equal(2000, reading.Reach);
        Assert.Equal(88, reading.Likes);
        Assert.Equal(14, reading.Comments);
        Assert.Equal(12, reading.Shares);
        Assert.Equal(34, reading.Saves);
        Assert.Equal(1800, reading.VideoViews);
    }

    [Fact]
    public async Task YouTubeMetricReader_reserves_one_unit_and_fails_closed_when_daily_quota_exhausted()
    {
        var httpCalls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            httpCalls++;
            return JsonResponse("""
                {
                  "items": [
                    {
                      "id": "yt_abc123",
                      "statistics": { "viewCount": "5400", "likeCount": "210", "commentCount": "19" }
                    }
                  ]
                }
                """);
        });

        var (tokenProvider, _, accountId) = CreateTokenProvider(SocialAccountPlatforms.YouTube, "UC_channel_1");
        var ytClient = new YouTubeClient(new HttpClient(handler) { BaseAddress = new Uri("https://www.googleapis.com/") });
        var quotaStore = new StubYouTubeQuotaStore(maxUnits: 1);
        var quotaGuard = new YouTubeQuotaGuard(
            quotaStore,
            Options.Create(new YouTubeQuotaOptions { ProjectMaxUnitsPerDay = 1, WorkspaceMaxUnitsPerDay = 1 }),
            new FakeTimeProvider(Now));
        var reader = new YouTubeMetricReader(tokenProvider, ytClient, quotaGuard);

        var post = MakePublishedPost(WorkspaceA, accountId, PostPlatforms.YouTube, PostTypes.ShortVideo, "yt_abc123");

        // First call reserves 1 unit (0 uploads) and succeeds.
        var first = await reader.ReadAsync(post, SocialAccountPlatforms.YouTube, CancellationToken.None);
        Assert.Equal(PlatformMetricReading.OkStatus, first.Status);
        Assert.Equal(1, httpCalls);
        Assert.Equal(5400, first.VideoViews);
        Assert.Equal(210, first.Likes);
        Assert.Equal(19, first.Comments);
        Assert.Equal(0, quotaStore.LastCommand!.UploadsRequested);
        Assert.Equal(1, quotaStore.LastCommand!.UnitsRequested);

        // Second call hits shared quota cap -> fails closed with PLATFORM_DAILY_QUOTA_REACHED and ZERO HTTP calls!
        var second = await reader.ReadAsync(post, SocialAccountPlatforms.YouTube, CancellationToken.None);
        Assert.Equal(PlatformMetricReading.FailedStatus, second.Status);
        Assert.Equal(PublishingFailureCodes.PlatformDailyQuotaReached, second.ErrorCode);
        Assert.Equal(1, httpCalls);
    }

    // ----- 4. Read-path auth refusal -> needs_reconnect + step_failures + SignalR AccountUpdated -----

    [Fact]
    public async Task MetricSyncService_marks_needs_reconnect_records_step_failure_and_pushes_account_updated_on_auth_refusal()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                """{"error":{"message":"Error validating access token","type":"OAuthException","code":190,"fbtrace_id":"trace-1"}}""",
                Encoding.UTF8,
                "application/json"),
        });

        var (tokenProvider, accountStore, accountId) = CreateTokenProvider(SocialAccountPlatforms.Facebook, "page_123");
        var graph = new MetaGraphClient(new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com/") });
        var reader = new MetaMetricReader(tokenProvider, graph);

        var analytics = new InMemoryAnalyticsStore();
        var stepFailures = new RecordingStepFailureStore();
        var notifier = new RecordingPublishingNotifier();
        var sync = new MetricSyncService(
            [reader],
            analytics,
            accountStore,
            stepFailures,
            notifier,
            new FakeTimeProvider(Now),
            NullLogger<MetricSyncService>.Instance);

        var post = MakePublishedPost(WorkspaceA, accountId, PostPlatforms.Facebook, PostTypes.Graphic, "page_123_post_1");
        var outcome = await sync.SyncPostAsync(post, SocialAccountPlatforms.Facebook, MetricCheckpoints.T24h, CancellationToken.None);

        Assert.Equal(MetricSyncStatuses.Failed, outcome.Status);
        Assert.Single(accountStore.MarkedNeedsReconnect);
        Assert.Equal(accountId, accountStore.MarkedNeedsReconnect[0].AccountId);
        Assert.Single(stepFailures.Recorded);
        Assert.Equal("metric_sync:facebook", stepFailures.Recorded[0].Step);
        Assert.Single(notifier.AccountUpdates);
        Assert.Equal((WorkspaceA, accountId, SocialAccountStatuses.NeedsReconnect), notifier.AccountUpdates[0]);
        Assert.Empty(notifier.MetricUpdates);
    }

    [Fact]
    public async Task MetricSyncService_saves_snapshot_with_deterministic_bps_and_pushes_metrics_updated()
    {
        var accountId = Guid.NewGuid();
        var post = MakePublishedPost(WorkspaceA, accountId, PostPlatforms.LinkedIn, PostTypes.AuthorityPost, "urn:li:share:555");
        var stubReader = new StubMetricReader(
            PostPlatforms.LinkedIn,
            PlatformMetricReading.Ok(impressions: 1000, reach: 800, likes: 30, comments: 10, shares: 0, clicks: 15));

        var analytics = new InMemoryAnalyticsStore();
        var accountStore = new StubSocialAccountStore();
        var stepFailures = new RecordingStepFailureStore();
        var notifier = new RecordingPublishingNotifier();
        var sync = new MetricSyncService(
            [stubReader],
            analytics,
            accountStore,
            stepFailures,
            notifier,
            new FakeTimeProvider(Now),
            NullLogger<MetricSyncService>.Instance);

        var result = await sync.SyncPostAsync(post, SocialAccountPlatforms.LinkedInOrganization, MetricCheckpoints.T6h, CancellationToken.None);

        Assert.Equal(MetricSyncStatuses.Completed, result.Status);
        Assert.NotNull(result.Snapshot);
        // 40 engagements / 800 reach = 5.00% = 500 bps
        Assert.Equal(500, result.Snapshot!.EngagementRateBps);
        Assert.Single(notifier.MetricUpdates);
        Assert.Equal((WorkspaceA, post.Id, MetricCheckpoints.T6h), notifier.MetricUpdates[0]);
    }

    // ----- 5. Deterministic Engagement Rate, InsufficientSample & Lineage Rollup Math -----

    [Fact]
    public void AnalyticsMath_and_rollups_compute_exact_bps_insufficient_sample_and_lineage_grouping()
    {
        // Null denominator never fabricates 0 bps.
        Assert.Null(AnalyticsMath.ComputeEngagementRateBps(null, null, 10, 5, 2, 1, null));
        // Reach takes precedence over impressions: (25+5+0+0)/500 = 6.00% = 600 bps.
        Assert.Equal(600, AnalyticsMath.ComputeEngagementRateBps(1000, 500, 25, 5, 0, 0));
        Assert.Equal(250, AnalyticsMath.MeanBps([100, 200, 450]));
        Assert.Equal(200, AnalyticsMath.MedianBps([100, 450, 200]));
        Assert.Equal(250, AnalyticsMath.MedianBps([100, 200, 300, 400]));
        Assert.True(AnalyticsMath.IsInsufficientSample(4));
        Assert.False(AnalyticsMath.IsInsufficientSample(5));

        var runId = Guid.NewGuid();
        var ragProjectId = Guid.NewGuid();
        var ragPageId = Guid.NewGuid();

        var rows = new List<AnalyticsRepository.PublishedMetricProjection>();
        // 5 LinkedIn authority_posts (sufficient sample >= 5) from one source run
        for (var i = 0; i < 5; i++)
        {
            rows.Add(new AnalyticsRepository.PublishedMetricProjection(
                Guid.NewGuid(), Guid.NewGuid(), PostPlatforms.LinkedIn, PostTypes.AuthorityPost,
                $"LinkedIn Post {i + 1}", $"urn:li:share:{i + 1}", Now.AddHours(-i),
                Impressions: 1000, Reach: 800, Likes: 20 + i * 2, Comments: 4, Shares: 2, Saves: null,
                SnapshotClicks: 10, VideoViews: null, EngagementRateBps: null, MetricNote: null, LastSyncedAt: Now,
                AttributionClicks: 15, Conversions: 1, RevenueCents: 2500,
                RunId: runId, SourceType: "rag_page", SourceTitle: "Managed IT Guide", RagProjectId: ragProjectId, RagPageId: ragPageId));
        }

        // 2 Instagram carousels (insufficient sample < 5), 1 in same run, 1 standalone
        rows.Add(new AnalyticsRepository.PublishedMetricProjection(
            Guid.NewGuid(), Guid.NewGuid(), PostPlatforms.Instagram, PostTypes.CarouselImages,
            "IG Carousel 1", "1800001", Now.AddHours(-1),
            Impressions: 1200, Reach: 1000, Likes: 80, Comments: 15, Shares: 5, Saves: 20,
            SnapshotClicks: null, VideoViews: null, EngagementRateBps: null, MetricNote: null, LastSyncedAt: Now,
            AttributionClicks: 4, Conversions: 0, RevenueCents: 0,
            RunId: runId, SourceType: "rag_page", SourceTitle: "Managed IT Guide", RagProjectId: ragProjectId, RagPageId: ragPageId));

        rows.Add(new AnalyticsRepository.PublishedMetricProjection(
            Guid.NewGuid(), null, PostPlatforms.Instagram, PostTypes.CarouselImages,
            "Standalone Carousel", "1800002", Now.AddHours(-2),
            Impressions: 600, Reach: 500, Likes: 10, Comments: 2, Shares: 0, Saves: 3,
            SnapshotClicks: null, VideoViews: null, EngagementRateBps: null, MetricNote: null, LastSyncedAt: Now,
            AttributionClicks: 0, Conversions: 0, RevenueCents: 0,
            RunId: null, SourceType: null, SourceTitle: null, RagProjectId: null, RagPageId: null));

        var overview = AnalyticsRepository.BuildOverview(30, rows);
        Assert.Equal(7, overview.PublishedPosts);
        Assert.Equal(7, overview.PostsWithMetrics);
        Assert.Equal(2, overview.ByPlatform.Count);
        Assert.Equal(5, overview.Conversions);
        Assert.Equal(12500, overview.RevenueCents);

        var formats = AnalyticsRepository.BuildFormats(30, rows);
        var liFormat = Assert.Single(formats.Formats, f => f.Platform == PostPlatforms.LinkedIn && f.PostType == PostTypes.AuthorityPost);
        Assert.Equal(5, liFormat.SampleSize);
        Assert.False(liFormat.InsufficientSample);

        var igFormat = Assert.Single(formats.Formats, f => f.Platform == PostPlatforms.Instagram && f.PostType == PostTypes.CarouselImages);
        Assert.Equal(2, igFormat.SampleSize);
        Assert.True(igFormat.InsufficientSample);

        var lineage = AnalyticsRepository.BuildLineage(30, rows);
        Assert.Equal(2, lineage.Assets.Count);
        var ragAsset = Assert.Single(lineage.Assets, a => a.RunId == runId);
        Assert.Equal("Managed IT Guide", ragAsset.SourceTitle);
        Assert.Equal(ragProjectId, ragAsset.RagProjectId);
        Assert.Equal(ragPageId, ragAsset.RagPageId);
        Assert.Equal(6, ragAsset.DerivedPostCount);
        // IG Carousel 1 has 120/1000 = 1200 bps, beating LinkedIn ~375 bps
        Assert.Equal("instagram:carousel_images", ragAsset.BestFormat);
    }

    // ----- 6. Controller RBAC, Days Validation & Cross-Workspace Isolation -----

    [Fact]
    public async Task Controller_enforces_workspace_isolation_rbac_and_days_validation()
    {
        var postInWorkspaceB = MakePublishedPost(WorkspaceB, Guid.NewGuid(), PostPlatforms.YouTube, PostTypes.ShortVideo, "vid_other");
        var postStore = new StubPostStore([postInWorkspaceB]);
        var analytics = new InMemoryAnalyticsStore();
        var accounts = new StubSocialAccountStore();
        var sync = new MetricSyncService(
            [], analytics, accounts, new RecordingStepFailureStore(), new RecordingPublishingNotifier(),
            new FakeTimeProvider(Now), NullLogger<MetricSyncService>.Instance);

        var wsStore = new StubWorkspaceStore(
            new Workspace(WorkspaceA, OwnerA, "Workspace A", StoreLimits.DefaultStorageQuotaBytes, Now, false));
        var memberStore = new StubWorkspaceMemberStore(
            new Dictionary<Guid, WorkspaceMembership>
            {
                [OwnerA] = new(new Workspace(WorkspaceA, OwnerA, "Workspace A", StoreLimits.DefaultStorageQuotaBytes, Now, false),
                    new WorkspaceMember(Guid.NewGuid(), WorkspaceA, OwnerA, WorkspaceRoles.Owner, OwnerA, Now)),
                [GuestA] = new(new Workspace(WorkspaceA, OwnerA, "Workspace A", StoreLimits.DefaultStorageQuotaBytes, Now, false),
                    new WorkspaceMember(Guid.NewGuid(), WorkspaceA, GuestA, WorkspaceRoles.ClientGuest, OwnerA, Now)),
            });

        // 1) Owner of WorkspaceA asking for invalid ?days=14 -> 400
        var ownerController = BuildController(wsStore, analytics, postStore, accounts, sync, memberStore, OwnerA);
        var badDays = await ownerController.Overview("14", CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ObjectResult>(badDays).StatusCode);

        // 2) Owner of WorkspaceA trying to refresh a post belonging to WorkspaceB -> 404 (cross-workspace isolation)
        var crossWorkspace = await ownerController.RefreshPostMetrics(postInWorkspaceB.Id, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsType<ObjectResult>(crossWorkspace).StatusCode);

        // 3) client_guest trying to read analytics overview -> 403 Forbidden
        var guestController = BuildController(wsStore, analytics, postStore, accounts, sync, memberStore, GuestA);
        var guestOverview = await guestController.Overview("30", CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(guestOverview).StatusCode);

        // 4) Owner requesting valid ?days=all -> 200 OK
        var okOverview = await ownerController.Overview("all", CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(okOverview);
        var payload = Assert.IsType<AnalyticsOverview>(ok.Value);
        Assert.Null(payload.WindowDays);
    }

    // ----- Helpers & Fakes -----

    private static PublishingAnalyticsController BuildController(
        IWorkspaceStore workspaces,
        IAnalyticsStore analytics,
        IPostStore posts,
        ISocialAccountStore accounts,
        MetricSyncService sync,
        IWorkspaceMemberStore members,
        Guid userId)
    {
        var controller = new PublishingAnalyticsController(workspaces, analytics, posts, accounts, sync, members)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId.ToString("D"))], "test")),
                },
            },
        };
        return controller;
    }

    private static Post MakePublishedPost(Guid workspaceId, Guid accountId, string platform, string postType, string platformPostId) =>
        new(
            Id: Guid.NewGuid(),
            WorkspaceId: workspaceId,
            DraftId: null,
            Platform: platform,
            PostType: postType,
            Title: "Sample Title",
            BodyText: "Sample body text.",
            MediaId: null,
            CarouselSlides: null,
            Hashtags: null,
            Status: PostStatuses.Published,
            ScheduledFor: Now.AddHours(-2),
            PublishedAt: Now.AddHours(-2),
            ErrorMessage: null,
            CreatedAt: Now.AddHours(-3),
            UpdatedAt: Now.AddHours(-2),
            AccountId: accountId,
            PlatformPostId: platformPostId);

    private static (AccountTokenProvider Provider, StubSocialAccountStore Accounts, Guid AccountId) CreateTokenProvider(
        string platform, string platformAccountId)
    {
        var keyBytes = RandomNumberGenerator.GetBytes(32);
        var stateBytes = RandomNumberGenerator.GetBytes(32);
        var settings = PublishingPlatformSettings.From(name => name switch
        {
            PublishingPlatformSettings.EncryptionKeyVariable => $"k1:{Convert.ToBase64String(keyBytes)}",
            PublishingPlatformSettings.StateKeyVariable => Convert.ToBase64String(stateBytes),
            PublishingPlatformSettings.AppUrlVariable => "https://social.geekatyourspot.com",
            _ => null,
        });
        var protector = new PublishingTokenProtector(settings);
        var accountId = Guid.NewGuid();
        var owner = new TokenOwner(WorkspaceA, platform, platformAccountId);
        var sealedAccess = protector.SealWithVersion(new SocialToken("test-access-token", Now.AddDays(30).UtcDateTime), owner);
        Assert.True(sealedAccess.IsSuccess);

        var tokens = new SocialAccountTokens(
            accountId, WorkspaceA, platform, platformAccountId, "Test Account",
            Demo: false,
            AccessToken: sealedAccess.Value!.Ciphertext,
            RefreshToken: null,
            AccessExpiresAt: Now.AddDays(30),
            RefreshExpiresAt: null,
            Status: SocialAccountStatuses.Connected,
            StatusReason: null,
            ConnectedAt: Now,
            UpdatedAt: Now,
            TokenKeyVersion: sealedAccess.Value.KeyVersion);

        var accounts = new StubSocialAccountStore(tokens);
        var provider = new AccountTokenProvider(
            accounts,
            protector,
            new PlatformConnectors([], [], []),
            new AccountRenewalLocks(),
            new FakeTimeProvider(Now),
            NullLogger<AccountTokenProvider>.Instance);
        return (provider, accounts, accountId);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class StubMetricReader(string platform, PlatformMetricReading reading) : IPlatformMetricReader
    {
        public bool Supports(string postPlatform, string? accountPlatform) => postPlatform == platform;
        public Task<PlatformMetricReading> ReadAsync(Post post, string? accountPlatform, CancellationToken ct) => Task.FromResult(reading);
    }

    private sealed class RecordingScheduler : IScheduler
    {
        public List<ScheduledItem> Watched { get; } = [];
        public void Watch(ScheduledItem item) => Watched.Add(item);
        public void Forget(string kind, Guid id) { }
    }

    private sealed class RecordingPublishingNotifier : IPublishingNotifier
    {
        public List<(Guid WorkspaceId, Guid PostId, string Checkpoint)> MetricUpdates { get; } = [];
        public List<(Guid WorkspaceId, Guid AccountId, string Status)> AccountUpdates { get; } = [];

        public Task PostUpdatedAsync(Guid workspaceId, Guid postId, string status, CancellationToken ct) => Task.CompletedTask;
        public Task PostRemovedAsync(Guid workspaceId, Guid postId, CancellationToken ct) => Task.CompletedTask;
        public Task MetricsUpdatedAsync(Guid workspaceId, Guid postId, string checkpoint, CancellationToken ct)
        {
            MetricUpdates.Add((workspaceId, postId, checkpoint));
            return Task.CompletedTask;
        }

        public Task AccountUpdatedAsync(Guid workspaceId, Guid accountId, string status, CancellationToken ct)
        {
            AccountUpdates.Add((workspaceId, accountId, status));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingStepFailureStore : IPublishingStepFailureStore
    {
        public List<RecordPublishingStepFailureCommand> Recorded { get; } = [];

        public Task<Result<PublishingStepFailure>> RecordAsync(RecordPublishingStepFailureCommand command, CancellationToken ct = default)
        {
            Recorded.Add(command);
            return Task.FromResult(Result<PublishingStepFailure>.Success(
                new PublishingStepFailure(Guid.NewGuid(), command.WorkspaceId, command.Step, command.Code, command.OccurredAt)));
        }

        public Task<Result<IReadOnlyList<PublishingStepFailure>>> ListAsync(Guid? workspaceId, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<PublishingStepFailure>>.Success([]));
    }

    private sealed class StubYouTubeQuotaStore(int maxUnits) : IYouTubeQuotaStore
    {
        private int _unitsUsed;
        public ReserveYouTubeQuotaCommand? LastCommand { get; private set; }

        public Task<Result<YouTubeQuotaReservation>> ReserveAsync(ReserveYouTubeQuotaCommand command, CancellationToken ct = default)
        {
            LastCommand = command;
            if (_unitsUsed + command.UnitsRequested > maxUnits)
            {
                return Task.FromResult(Result<YouTubeQuotaReservation>.Success(
                    new YouTubeQuotaReservation(false, command.QuotaDay, 0, _unitsUsed, 0, _unitsUsed, "Shared daily YouTube unit cap reached.")));
            }

            _unitsUsed += command.UnitsRequested;
            return Task.FromResult(Result<YouTubeQuotaReservation>.Success(
                new YouTubeQuotaReservation(true, command.QuotaDay, 0, _unitsUsed, 0, _unitsUsed)));
        }

        public Task<Result<YouTubeQuotaUsage>> GetUsageAsync(DateOnly quotaDay, Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<YouTubeQuotaUsage>.Success(new YouTubeQuotaUsage(quotaDay, 0, _unitsUsed, 0, _unitsUsed)));
    }

    private sealed class StubSocialAccountStore(SocialAccountTokens? tokens = null) : ISocialAccountStore
    {
        public List<(Guid AccountId, string Reason)> MarkedNeedsReconnect { get; } = [];

        public Task<Result<IReadOnlyList<PublishingSocialAccount>>> ListAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<PublishingSocialAccount>>.Success([]));

        public Task<Result<PublishingSocialAccount>> ConnectAsync(Guid workspaceId, PublishingConnectSocialAccountCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<PublishingSocialAccount>> ConnectDemoAsync(Guid workspaceId, ConnectDemoAccountCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<DisconnectedSocialAccount>> DisconnectAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<SocialAccountTokens>> GetTokensAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<SocialAccountTokens>> GetTokensForSenderAsync(Guid accountId, CancellationToken ct = default) =>
            Task.FromResult(tokens is not null && tokens.Id == accountId
                ? Result<SocialAccountTokens>.Success(tokens)
                : Result<SocialAccountTokens>.Failure("Account not found.", StoreFailureCodes.NotFound));

        public Task<Result<SocialAccountTokens>> RenewAsync(Guid accountId, RenewSocialAccountCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<PublishingSocialAccount>> MarkNeedsReconnectAsync(Guid accountId, SocialAccountProblemCommand command, CancellationToken ct = default)
        {
            MarkedNeedsReconnect.Add((accountId, command.Reason));
            return Task.FromResult(Result<PublishingSocialAccount>.Success(new PublishingSocialAccount(
                accountId, WorkspaceA, tokens?.Platform ?? SocialAccountPlatforms.Facebook, tokens?.PlatformAccountId ?? "1",
                "Test", Demo: false, CanRenew: false, AccessExpiresAt: null, RefreshExpiresAt: null,
                Status: SocialAccountStatuses.NeedsReconnect, StatusReason: command.Reason, ConnectedAt: Now, UpdatedAt: Now)));
        }

        public Task<Result<RemovedPublishingAccounts>> RemoveByPlatformUserAsync(RemovePublishingAccountsByPlatformUserCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubPostStore(IReadOnlyList<Post> items) : IPostStore
    {
        public Task<Result<IReadOnlyList<Post>>> ListAsync(Guid workspaceId, string? status, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<Post>>.Success(items.Where(p => p.WorkspaceId == workspaceId).ToList()));

        public Task<Result<Post>> GetAsync(Guid workspaceId, Guid postId, CancellationToken ct = default)
        {
            var match = items.FirstOrDefault(p => p.WorkspaceId == workspaceId && p.Id == postId);
            return Task.FromResult(match is not null
                ? Result<Post>.Success(match)
                : Result<Post>.Failure("No post has that id.", StoreFailureCodes.NotFound));
        }

        public Task<Result<Post>> CreateAsync(Guid workspaceId, NewPostCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<Post>> DeleteAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubWorkspaceStore(Workspace workspace) : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(workspaceId == workspace.Id
                ? Result<Workspace>.Success(workspace)
                : Result<Workspace>.Failure("Not found.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(ownerUserId == workspace.OwnerUserId
                ? Result<Workspace>.Success(workspace)
                : Result<Workspace>.Failure("Not found.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubWorkspaceMemberStore(Dictionary<Guid, WorkspaceMembership> memberships) : IWorkspaceMemberStore
    {
        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default) =>
            Task.FromResult(memberships.TryGetValue(userId, out var found)
                ? Result<WorkspaceMembership>.Success(found)
                : Result<WorkspaceMembership>.Failure("Not found.", StoreFailureCodes.NotFound));

        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<WorkspaceMember>>.Success([]));

        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class InMemoryAnalyticsStore : IAnalyticsStore
    {
        public List<MetricSyncSchedule> Schedules { get; } = [];
        public List<PostMetricSnapshot> Snapshots { get; } = [];
        public int FailStaleCalls { get; private set; }

        public Task<Result<IReadOnlyList<MetricSyncSchedule>>> EnqueueCheckpointsAsync(
            Guid workspaceId, EnqueueMetricCheckpointsCommand command, CancellationToken ct = default)
        {
            var created = new List<MetricSyncSchedule>();
            foreach (var (cp, dueAt) in AnalyticsMath.ComputeCheckpoints(command.PublishedAt))
            {
                var schedule = new MetricSyncSchedule(
                    Guid.NewGuid(), workspaceId, command.PostId, cp, dueAt,
                    MetricSyncStatuses.Queued, null, null, null, null, Now);
                Schedules.Add(schedule);
                created.Add(schedule);
            }

            return Task.FromResult(Result<IReadOnlyList<MetricSyncSchedule>>.Success(created));
        }

        public Task<Result<IReadOnlyList<MetricSyncSchedule>>> ListPendingSchedulesAsync(CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<MetricSyncSchedule>>.Success(
                Schedules.Where(s => s.Status == MetricSyncStatuses.Queued).ToList()));

        public Task<Result<int>> FailStaleSchedulesAsync(FailStaleMetricSyncsCommand command, CancellationToken ct = default)
        {
            FailStaleCalls++;
            return Task.FromResult(Result<int>.Success(0));
        }

        public Task<Result<MetricSyncTarget>> ClaimScheduleAsync(Guid scheduleId, ClaimMetricSyncCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<MetricSyncSchedule>> CompleteScheduleAsync(Guid scheduleId, CompleteMetricSyncCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<PostMetricSnapshot>> RecordSnapshotAsync(
            Guid workspaceId, RecordPostMetricSnapshotCommand command, CancellationToken ct = default)
        {
            var snapshot = new PostMetricSnapshot(
                Guid.NewGuid(), workspaceId, command.PostId, command.Checkpoint, command.Platform, command.PlatformPostId,
                command.Impressions, command.Reach, command.Likes, command.Comments, command.Shares, command.Saves,
                command.Clicks, command.VideoViews, command.AvgWatchSeconds, command.EngagementRateBps, command.Note, Now);
            Snapshots.Add(snapshot);
            return Task.FromResult(Result<PostMetricSnapshot>.Success(snapshot));
        }

        public Task<Result<AnalyticsOverview>> GetOverviewAsync(Guid workspaceId, int? days, CancellationToken ct = default) =>
            Task.FromResult(Result<AnalyticsOverview>.Success(
                new AnalyticsOverview(days, 0, 0, 0, 0, 0, null, 0, 0, 0, [])));

        public Task<Result<FormatAnalyticsReport>> GetFormatsAsync(Guid workspaceId, int? days, CancellationToken ct = default) =>
            Task.FromResult(Result<FormatAnalyticsReport>.Success(
                new FormatAnalyticsReport(days, AnalyticsMath.MinSampleSize, [])));

        public Task<Result<LineageAnalyticsReport>> GetLineageAsync(Guid workspaceId, int? days, CancellationToken ct = default) =>
            Task.FromResult(Result<LineageAnalyticsReport>.Success(
                new LineageAnalyticsReport(days, [])));
    }
}

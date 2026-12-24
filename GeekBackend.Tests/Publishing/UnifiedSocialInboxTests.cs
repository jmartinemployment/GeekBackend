using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GeekAPI.Controllers.Publishing;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Inbox;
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
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using PublishingConnectSocialAccountCommand = GeekApplication.Models.Publishing.ConnectSocialAccountCommand;
using PublishingSocialAccount = GeekApplication.Models.Publishing.SocialAccount;
using SocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;

namespace GeekBackend.Tests.Publishing;

public sealed class UnifiedSocialInboxTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 17, 0, 0, TimeSpan.Zero);
    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-8888-4000-8000-000000000001");
    private static readonly Guid WorkspaceB = Guid.Parse("bbbbbbbb-8888-4000-8000-000000000002");
    private static readonly Guid OwnerA = Guid.Parse("11111111-8888-4000-8000-000000000001");
    private static readonly Guid EditorA = Guid.Parse("22222222-8888-4000-8000-000000000002");
    private static readonly Guid GuestA = Guid.Parse("33333333-8888-4000-8000-000000000003");

    private static string FindBackendRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GeekAPI", "GeekAPI.csproj")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("GeekBackend root not found.");
    }

    // ----- 1. Migration 0142 & Retention Policy -----

    [Fact]
    public void Migration_0142_defines_all_four_tables_cascade_disconnect_and_zero_banned_terms()
    {
        var sql = File.ReadAllText(Path.Combine(
            FindBackendRoot(), "GeekRepository", "Migrations", "Sql", "0142_unified_social_inbox.sql"));

        Assert.Contains("geek_publishing.inbox_threads", sql, StringComparison.Ordinal);
        Assert.Contains("geek_publishing.inbox_messages", sql, StringComparison.Ordinal);
        Assert.Contains("geek_publishing.inbox_saved_replies", sql, StringComparison.Ordinal);
        Assert.Contains("geek_publishing.inbox_audit_events", sql, StringComparison.Ordinal);
        Assert.Contains("REFERENCES geek_publishing.social_accounts (workspace_id, id) ON DELETE CASCADE", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant", sql, StringComparison.OrdinalIgnoreCase);

        var repo = File.ReadAllText(Path.Combine(
            FindBackendRoot(), "GeekRepository", "Repositories", "Publishing", "InboxRepository.cs"));
        Assert.DoesNotContain("tenant", repo, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RetentionPolicy_clamps_linkedin_48h_24h_and_meta_youtube_30d()
    {
        // Even if caller requests 90 days, LinkedIn org is strictly clamped to 48h text and 24h author!
        var (liText, liAuthor) = InboxRetentionPolicy.ComputeExpiry(
            InboxPlatforms.LinkedInOrganization, Now, Now.AddDays(90), Now.AddDays(90));
        Assert.Equal(Now.AddHours(48), liText);
        Assert.Equal(Now.AddHours(24), liAuthor);

        // Meta & YouTube clamp to 30 days.
        var (fbText, fbAuthor) = InboxRetentionPolicy.ComputeExpiry(
            InboxPlatforms.Facebook, Now, Now.AddDays(90), Now.AddDays(90));
        Assert.Equal(Now.AddDays(30), fbText);
        Assert.Equal(Now.AddDays(30), fbAuthor);

        var (ytText, ytAuthor) = InboxRetentionPolicy.ComputeExpiry(
            InboxPlatforms.YouTube, Now);
        Assert.Equal(Now.AddDays(30), ytText);
        Assert.Equal(Now.AddDays(30), ytAuthor);
    }

    // ----- 2. Collision Lock Contention (409) & Guardrails on Outbound Replies -----

    [Fact]
    public async Task Reply_returns_409_when_another_teammate_holds_active_collision_lock()
    {
        var threadId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var thread = MakeThread(threadId, WorkspaceA, accountId, InboxPlatforms.Facebook, lockedBy: EditorA, lockedUntil: Now.AddSeconds(90));

        var inbox = new InMemoryInboxStore(thread);
        var platformClient = new StubInboxClient(InboxPlatforms.Facebook);
        var controller = BuildController(inbox, platformClient, OwnerA);

        var answer = await controller.SendReply(threadId, new PublishingInboxController.SendReplyRequest("Thanks for reaching out!"), CancellationToken.None);
        var obj = Assert.IsType<ObjectResult>(answer);
        Assert.Equal(StatusCodes.Status409Conflict, obj.StatusCode);
        Assert.Equal(0, platformClient.RepliesSent.Count);
    }

    [Fact]
    public async Task Reply_enforces_copy_guardrail_pii_and_approved_link_checks_before_dispatch()
    {
        var threadId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var thread = MakeThread(threadId, WorkspaceA, accountId, InboxPlatforms.Facebook, lockedBy: OwnerA, lockedUntil: Now.AddSeconds(90));

        var inbox = new InMemoryInboxStore(thread);
        var platformClient = new StubInboxClient(InboxPlatforms.Facebook);
        var notifier = new RecordingPublishingNotifier();
        var sla = new RecordingSlaScheduler();
        var brand = new StubBrandBrainStore(websiteUrl: "https://geekatyourspot.com");
        var controller = BuildController(inbox, platformClient, OwnerA, notifier: notifier, sla: sla, brandBrain: brand);

        // 1) Em dash blocked by UnifiedCopyGuardrail
        var emDash = await controller.SendReply(threadId, new PublishingInboxController.SendReplyRequest("Hello \u2014 we can help."), CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ObjectResult>(emDash).StatusCode);

        // 2) PII email blocked
        var pii = await controller.SendReply(threadId, new PublishingInboxController.SendReplyRequest("Email john.doe@example.com right now."), CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ObjectResult>(pii).StatusCode);

        // 3) Unapproved external link blocked
        var badLink = await controller.SendReply(threadId, new PublishingInboxController.SendReplyRequest("Check https://unapproved-other.example/deal"), CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ObjectResult>(badLink).StatusCode);
        Assert.Empty(platformClient.RepliesSent);

        // 4) Clean human reply with approved domain link succeeds, clears SLA, notifies hub
        var ok = await controller.SendReply(
            threadId,
            new PublishingInboxController.SendReplyRequest("Thanks for asking! Details are at https://geekatyourspot.com/services"),
            CancellationToken.None);
        Assert.IsType<OkObjectResult>(ok);
        Assert.Single(platformClient.RepliesSent);
        Assert.Contains(threadId, sla.Forgotten);
        Assert.Single(notifier.ThreadUpdates);
        Assert.Single(notifier.LockUpdates);
    }

    // ----- 3. YouTube Quota Deduction (1 unit resync, 50 units reply) & LinkedIn Member Refusal -----

    [Fact]
    public async Task YouTubeInboxClient_deducts_1_unit_for_resync_and_50_units_for_reply_and_fails_closed_at_cap()
    {
        var httpCalls = 0;
        var handler = new StubHttpHandler(req =>
        {
            httpCalls++;
            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse("""
                    {
                      "items": [
                        {
                          "id": "yt_thread_1",
                          "snippet": {
                            "videoId": "vid_1",
                            "topLevelComment": {
                              "id": "yt_comment_1",
                              "snippet": {
                                "authorChannelId": { "value": "UC_viewer" },
                                "authorDisplayName": "Viewer One",
                                "textOriginal": "Great breakdown!",
                                "publishedAt": "2026-12-11T15:00:00Z"
                              }
                            }
                          }
                        }
                      ]
                    }
                    """);
            }

            return JsonResponse("""{ "id": "yt_reply_99" }""");
        });

        var (tokenProvider, _, accountId) = CreateTokenProvider(SocialAccountPlatforms.YouTube, "UC_owner");
        var ytClient = new YouTubeClient(new HttpClient(handler) { BaseAddress = new Uri("https://www.googleapis.com/") });
        var quotaStore = new StubYouTubeQuotaStore(maxUnits: 51);
        var quotaGuard = new YouTubeQuotaGuard(
            quotaStore,
            Options.Create(new YouTubeQuotaOptions { ProjectMaxUnitsPerDay = 51, WorkspaceMaxUnitsPerDay = 51 }),
            new FakeTimeProvider(Now));
        var client = new YouTubeInboxClient(tokenProvider, ytClient, quotaGuard);

        var account = new PublishingSocialAccount(
            accountId, WorkspaceA, SocialAccountPlatforms.YouTube, "UC_owner", "My Channel",
            false, true, Now.AddHours(1), Now.AddDays(30), SocialAccountStatuses.Connected, null, Now, Now);

        // 1) Resync deducts 1 unit
        var resync = await client.ResyncAsync(account, CancellationToken.None);
        Assert.True(resync.Success);
        Assert.Single(resync.Messages);
        Assert.Equal(1, quotaStore.TotalUnitsUsed);
        Assert.Equal(1, httpCalls);

        // 2) Reply deducts 50 units (total 51/51)
        var thread = MakeThread(Guid.NewGuid(), WorkspaceA, accountId, InboxPlatforms.YouTube);
        var reply = await client.SendReplyAsync(thread, "Appreciate the comment!", CancellationToken.None);
        Assert.True(reply.Success);
        Assert.Equal("yt_reply_99", reply.ExternalMessageId);
        Assert.Equal(51, quotaStore.TotalUnitsUsed);
        Assert.Equal(2, httpCalls);

        // 3) Next call fails closed with PLATFORM_DAILY_QUOTA_REACHED and ZERO extra HTTP calls!
        var blocked = await client.SendReplyAsync(thread, "Another reply", CancellationToken.None);
        Assert.False(blocked.Success);
        Assert.Equal(PublishingFailureCodes.PlatformDailyQuotaReached, blocked.ErrorCode);
        Assert.Equal(2, httpCalls);
    }

    [Fact]
    public async Task LinkedInInboxClient_refuses_linkedin_member_explicitly_as_publish_only()
    {
        var (tokenProvider, _, accountId) = CreateTokenProvider(SocialAccountPlatforms.LinkedInMember, "urn:li:person:1");
        var linkedIn = new LinkedInClient(new HttpClient(new StubHttpHandler(_ => throw new InvalidOperationException("No HTTP call expected.")))
        {
            BaseAddress = new Uri("https://api.linkedin.com/"),
        });
        var client = new LinkedInInboxClient(tokenProvider, linkedIn, new StubPostStore());
        var memberAccount = new PublishingSocialAccount(
            accountId, WorkspaceA, SocialAccountPlatforms.LinkedInMember, "urn:li:person:1", "Personal",
            false, false, Now.AddDays(30), null, SocialAccountStatuses.Connected, null, Now, Now);

        var resync = await client.ResyncAsync(memberAccount, CancellationToken.None);
        Assert.False(resync.Success);
        Assert.Equal(SocialFailureCodes.NotSupported, resync.ErrorCode);
        Assert.Contains("r_member_social", resync.ErrorMessage);
    }

    // ----- 4. Single-Shot SLA Breach Worker on Scheduler.cs -----

    [Fact]
    public async Task InboxSlaWork_loads_pending_timers_marks_breached_and_broadcasts_signalr()
    {
        var threadId = Guid.NewGuid();
        var thread = MakeThread(threadId, WorkspaceA, Guid.NewGuid(), InboxPlatforms.Instagram, slaDueAt: Now.AddMinutes(-5));
        var store = new InMemoryInboxStore(thread);
        var notifier = new RecordingPublishingNotifier();

        var services = new ServiceCollection();
        services.AddScoped<IInboxStore>(_ => store);
        services.AddSingleton<IPublishingNotifier>(notifier);
        await using var provider = services.BuildServiceProvider();

        var work = new InboxSlaWork(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new FakeTimeProvider(Now),
            NullLogger<InboxSlaWork>.Instance);

        var loaded = await work.LoadAsync(CancellationToken.None);
        Assert.True(loaded.IsSuccess);
        var item = Assert.Single(loaded.Value!);
        Assert.Equal(InboxSlaWork.KindName, item.Kind);
        Assert.Equal(threadId, item.Id);

        var claim = await work.ClaimAsync(item, CancellationToken.None);
        Assert.NotNull(claim.Claimed);
        var outcome = await claim.Claimed!.RunAsync(CancellationToken.None);
        Assert.True(outcome.Done);
        Assert.Single(notifier.SlaBreaches);
        Assert.Equal((WorkspaceA, threadId), (notifier.SlaBreaches[0].WorkspaceId, notifier.SlaBreaches[0].ThreadId));
        Assert.Single(notifier.ThreadUpdates);
    }

    // ----- 5. Meta & LinkedIn Webhook HMAC Verification + Ingestion -----

    [Fact]
    public async Task InboxWebhookIngestor_verifies_meta_and_linkedin_hmac_and_ingests_ig_and_org_comments()
    {
        var accountIdIg = Guid.NewGuid();
        var accountIdLi = Guid.NewGuid();
        var store = new InMemoryInboxStore();
        store.WebhookAccounts[(InboxPlatforms.Instagram, "17841400001")] = [new WebhookAccountTarget(WorkspaceA, accountIdIg, InboxPlatforms.Instagram, "17841400001")];
        store.WebhookAccounts[(InboxPlatforms.LinkedInOrganization, "987654")] = [new WebhookAccountTarget(WorkspaceA, accountIdLi, InboxPlatforms.LinkedInOrganization, "987654")];

        var metaSecret = "meta-app-secret-test";
        var liSecret = "linkedin-client-secret-test";
        var metaOpts = MetaOptions.From(k => k == MetaOptions.AppSecretVariable ? metaSecret : null);
        var liOpts = new LinkedInOptions { ClientId = "cid", ClientSecret = liSecret };
        var sla = new RecordingSlaScheduler();
        var notifier = new RecordingPublishingNotifier();
        var ingestor = new InboxWebhookIngestor(
            metaOpts, liOpts, store, sla, notifier, new FakeTimeProvider(Now), NullLogger<InboxWebhookIngestor>.Instance);

        // 1) Meta Instagram comment webhook HMAC verification
        var igBody = Encoding.UTF8.GetBytes("""
            {
              "object": "instagram",
              "entry": [
                {
                  "id": "17841400001",
                  "changes": [
                    {
                      "field": "comments",
                      "value": {
                        "id": "ig_c_1",
                        "text": "Do you support remote teams?",
                        "from": { "id": "user_99", "username": "alice_biz" },
                        "media": { "id": "ig_media_1" }
                      }
                    }
                  ]
                }
              ]
            }
            """);
        var validMetaSig = "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(metaSecret), igBody)).ToLowerInvariant();
        Assert.True(ingestor.VerifyMetaSignature(igBody, new Dictionary<string, string> { [MetaEngagementReader.SignatureHeader] = validMetaSig }).IsSuccess);
        Assert.False(ingestor.VerifyMetaSignature(igBody, new Dictionary<string, string> { [MetaEngagementReader.SignatureHeader] = "sha256=0000" }).IsSuccess);

        var igIngested = await ingestor.IngestMetaWebhookAsync(igBody, CancellationToken.None);
        Assert.True(igIngested.IsSuccess);
        Assert.Equal(1, igIngested.Value);

        // 2) LinkedIn challenge HMAC response (<3s in-memory)
        var challenge = ingestor.AnswerLinkedInChallenge("challenge-abc-123");
        Assert.True(challenge.IsSuccess);
        var expectedChallengeHex = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(liSecret), Encoding.UTF8.GetBytes("challenge-abc-123"))).ToLowerInvariant();
        Assert.Equal(expectedChallengeHex, challenge.Value!.ChallengeResponse);

        // 3) LinkedIn X-LI-Signature HMAC verification + ingestion
        var liBody = Encoding.UTF8.GetBytes("""
            {
              "organization": "urn:li:organization:987654",
              "commentUrn": "urn:li:comment:(activity:1,2)",
              "sourceEntity": "urn:li:share:1",
              "actor": "urn:li:person:viewer1",
              "actorName": "Bob Buyer",
              "actorHeadline": "IT Director",
              "text": "Can we book a consult?"
            }
            """);
        var prefixed = Encoding.UTF8.GetBytes("hmacsha256=").Concat(liBody).ToArray();
        var validLiSig = "hmacsha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(liSecret), prefixed)).ToLowerInvariant();
        Assert.True(ingestor.VerifyLinkedInSignature(liBody, validLiSig).IsSuccess);
        Assert.False(ingestor.VerifyLinkedInSignature(liBody, "hmacsha256=deadbeef").IsSuccess);

        var liIngested = await ingestor.IngestLinkedInWebhookAsync(liBody, CancellationToken.None);
        Assert.True(liIngested.IsSuccess);
        Assert.Equal(1, liIngested.Value);
        Assert.Equal(2, sla.Watched.Count);
        Assert.Equal(2, notifier.ThreadUpdates.Count);
    }

    // ----- 6. Cross-Workspace & RBAC Isolation -----

    [Fact]
    public async Task Controller_enforces_rbac_and_cross_workspace_isolation()
    {
        var threadInB = MakeThread(Guid.NewGuid(), WorkspaceB, Guid.NewGuid(), InboxPlatforms.Facebook);
        var inbox = new InMemoryInboxStore(threadInB);
        var client = new StubInboxClient(InboxPlatforms.Facebook);

        // client_guest refused 403
        var guestController = BuildController(inbox, client, GuestA);
        var guestList = await guestController.ListThreads(null, null, null, false, 50, ct: CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(guestList).StatusCode);

        // Owner of WorkspaceA cannot open WorkspaceB thread -> 404
        var ownerController = BuildController(inbox, client, OwnerA);
        var crossGet = await ownerController.GetThread(threadInB.Id, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsType<ObjectResult>(crossGet).StatusCode);
    }

    // ----- Helpers & Fakes -----

    private static PublishingInboxController BuildController(
        InMemoryInboxStore inbox,
        IPlatformInboxClient client,
        Guid userId,
        RecordingPublishingNotifier? notifier = null,
        RecordingSlaScheduler? sla = null,
        IBrandBrainStore? brandBrain = null)
    {
        var wsA = new Workspace(WorkspaceA, OwnerA, "Workspace A", StoreLimits.DefaultStorageQuotaBytes, Now, false);
        var wsStore = new StubWorkspaceStore(wsA);
        var memberStore = new StubWorkspaceMemberStore(new Dictionary<Guid, WorkspaceMembership>
        {
            [OwnerA] = new(wsA, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, OwnerA, WorkspaceRoles.Owner, OwnerA, Now)),
            [EditorA] = new(wsA, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, EditorA, WorkspaceRoles.Editor, OwnerA, Now)),
            [GuestA] = new(wsA, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, GuestA, WorkspaceRoles.ClientGuest, OwnerA, Now)),
        });
        var accounts = new StubSocialAccountStore();
        var pubNotifier = notifier ?? new RecordingPublishingNotifier();
        var failureHandler = new InboxPlatformFailureHandler(
            accounts, new RecordingStepFailureStore(), pubNotifier, new FakeTimeProvider(Now), NullLogger<InboxPlatformFailureHandler>.Instance);

        return new PublishingInboxController(
            wsStore,
            inbox,
            accounts,
            brandBrain ?? new StubBrandBrainStore(),
            [client],
            failureHandler,
            sla ?? new RecordingSlaScheduler(),
            pubNotifier,
            new FakeTimeProvider(Now),
            memberStore)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId.ToString("D"))], "test")),
                },
            },
        };
    }

    private static InboxThread MakeThread(
        Guid id,
        Guid workspaceId,
        Guid accountId,
        string platform,
        Guid? lockedBy = null,
        DateTimeOffset? lockedUntil = null,
        DateTimeOffset? slaDueAt = null) =>
        new(
            id, workspaceId, accountId, platform, "ext_thread_1", null, "ext_post_1",
            InboxThreadStatuses.Open, null, slaDueAt ?? Now.AddHours(4), null,
            lockedBy, lockedUntil, Now.AddMinutes(-10), Now.AddMinutes(-10), Now.AddMinutes(-10),
            "Test Account", "Hello there", "Customer", 1);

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
        var sealedAccess = protector.SealWithVersion(
            new SocialToken("test-access-token", Now.AddDays(30).UtcDateTime),
            new TokenOwner(WorkspaceA, platform, platformAccountId));

        var tokens = new SocialAccountTokens(
            accountId, WorkspaceA, platform, platformAccountId, "Test Account",
            false, sealedAccess.Value!.Ciphertext, null, Now.AddDays(30), null,
            SocialAccountStatuses.Connected, null, Now, Now, sealedAccess.Value.KeyVersion);

        var accounts = new StubSocialAccountStore(tokens);
        var provider = new AccountTokenProvider(
            accounts, protector, new PlatformConnectors([], [], []), new AccountRenewalLocks(),
            new FakeTimeProvider(Now), NullLogger<AccountTokenProvider>.Instance);
        return (provider, accounts, accountId);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class StubInboxClient(string platform) : IPlatformInboxClient
    {
        public List<(Guid ThreadId, string Text)> RepliesSent { get; } = [];
        public bool Supports(string accountPlatform) => accountPlatform == platform;
        public Task<PlatformInboxResyncResult> ResyncAsync(PublishingSocialAccount account, CancellationToken ct) =>
            Task.FromResult(PlatformInboxResyncResult.Ok([]));
        public Task<PlatformInboxReplyResult> SendReplyAsync(InboxThread thread, string replyText, CancellationToken ct)
        {
            RepliesSent.Add((thread.Id, replyText));
            return Task.FromResult(PlatformInboxReplyResult.Ok($"ext_reply_{RepliesSent.Count}"));
        }
    }

    private sealed class RecordingSlaScheduler : IInboxSlaScheduler
    {
        public List<(Guid ThreadId, DateTimeOffset DueAt)> Watched { get; } = [];
        public List<Guid> Forgotten { get; } = [];
        public void WatchThread(Guid threadId, DateTimeOffset slaDueAt) => Watched.Add((threadId, slaDueAt));
        public void ForgetThread(Guid threadId) => Forgotten.Add(threadId);
    }

    private sealed class RecordingPublishingNotifier : IPublishingNotifier
    {
        public List<(Guid WorkspaceId, Guid ThreadId, string Status)> ThreadUpdates { get; } = [];
        public List<(Guid WorkspaceId, Guid ThreadId, Guid? LockedBy)> LockUpdates { get; } = [];
        public List<(Guid WorkspaceId, Guid ThreadId, DateTimeOffset BreachedAt)> SlaBreaches { get; } = [];

        public Task PostUpdatedAsync(Guid workspaceId, Guid postId, string status, CancellationToken ct) => Task.CompletedTask;
        public Task PostRemovedAsync(Guid workspaceId, Guid postId, CancellationToken ct) => Task.CompletedTask;
        public Task InboxThreadUpdatedAsync(Guid workspaceId, Guid threadId, string status, CancellationToken ct)
        {
            ThreadUpdates.Add((workspaceId, threadId, status));
            return Task.CompletedTask;
        }
        public Task InboxLockChangedAsync(Guid workspaceId, Guid threadId, Guid? lockedByUserId, DateTimeOffset? lockedUntil, CancellationToken ct)
        {
            LockUpdates.Add((workspaceId, threadId, lockedByUserId));
            return Task.CompletedTask;
        }
        public Task InboxSlaBreachedAsync(Guid workspaceId, Guid threadId, DateTimeOffset breachedAt, CancellationToken ct)
        {
            SlaBreaches.Add((workspaceId, threadId, breachedAt));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingStepFailureStore : IPublishingStepFailureStore
    {
        public Task<Result<PublishingStepFailure>> RecordAsync(RecordPublishingStepFailureCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<PublishingStepFailure>.Success(
                new PublishingStepFailure(Guid.NewGuid(), command.WorkspaceId, command.Step, command.Code, command.OccurredAt)));
        public Task<Result<IReadOnlyList<PublishingStepFailure>>> ListAsync(Guid? workspaceId, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<PublishingStepFailure>>.Success([]));
    }

    private sealed class StubYouTubeQuotaStore(int maxUnits) : IYouTubeQuotaStore
    {
        public int TotalUnitsUsed { get; private set; }
        public Task<Result<YouTubeQuotaReservation>> ReserveAsync(ReserveYouTubeQuotaCommand command, CancellationToken ct = default)
        {
            if (TotalUnitsUsed + command.UnitsRequested > maxUnits)
                return Task.FromResult(Result<YouTubeQuotaReservation>.Success(
                    new YouTubeQuotaReservation(false, command.QuotaDay, 0, TotalUnitsUsed, 0, TotalUnitsUsed, "Quota reached.")));
            TotalUnitsUsed += command.UnitsRequested;
            return Task.FromResult(Result<YouTubeQuotaReservation>.Success(
                new YouTubeQuotaReservation(true, command.QuotaDay, 0, TotalUnitsUsed, 0, TotalUnitsUsed)));
        }
        public Task<Result<YouTubeQuotaUsage>> GetUsageAsync(DateOnly quotaDay, Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<YouTubeQuotaUsage>.Success(new YouTubeQuotaUsage(quotaDay, 0, TotalUnitsUsed, 0, TotalUnitsUsed)));
    }

    private sealed class StubBrandBrainStore(string? websiteUrl = null) : IBrandBrainStore
    {
        public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default)
        {
            if (websiteUrl is null)
                return Task.FromResult(Result<BrandProfile>.Failure("Not found.", StoreFailureCodes.NotFound));

            var emptyObj = JsonDocument.Parse("{}").RootElement.Clone();
            return Task.FromResult(Result<BrandProfile>.Success(new BrandProfile(
                Guid.NewGuid(), workspaceId, null, BrandProfileKinds.BrandBase, "Geek @ Your Spot", "Geek @ Your Spot",
                websiteUrl, null, websiteUrl, emptyObj, emptyObj, null, null, 1, Now, Now, null)));
        }

        public Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(Guid workspaceId, Guid? brandProfileId, bool activeOnly, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandPolicyRule>>.Success([]));
        public Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(Guid workspaceId, Guid? brandProfileId, string? status, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> UpdateFactStatusAsync(Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubSocialAccountStore(SocialAccountTokens? tokens = null) : ISocialAccountStore
    {
        public Task<Result<IReadOnlyList<PublishingSocialAccount>>> ListAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<PublishingSocialAccount>>.Success([]));
        public Task<Result<PublishingSocialAccount>> ConnectAsync(Guid workspaceId, PublishingConnectSocialAccountCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<PublishingSocialAccount>> ConnectDemoAsync(Guid workspaceId, ConnectDemoAccountCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<DisconnectedSocialAccount>> DisconnectAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<SocialAccountTokens>> GetTokensAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<SocialAccountTokens>> GetTokensForSenderAsync(Guid accountId, CancellationToken ct = default) =>
            Task.FromResult(tokens is not null && tokens.Id == accountId
                ? Result<SocialAccountTokens>.Success(tokens)
                : Result<SocialAccountTokens>.Failure("Not found.", StoreFailureCodes.NotFound));
        public Task<Result<SocialAccountTokens>> RenewAsync(Guid accountId, RenewSocialAccountCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<PublishingSocialAccount>> MarkNeedsReconnectAsync(Guid accountId, SocialAccountProblemCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<PublishingSocialAccount>.Success(new PublishingSocialAccount(
                accountId, WorkspaceA, tokens?.Platform ?? SocialAccountPlatforms.Facebook, tokens?.PlatformAccountId ?? "1",
                "Test", false, false, null, null, SocialAccountStatuses.NeedsReconnect, command.Reason, Now, Now)));
        public Task<Result<RemovedPublishingAccounts>> RemoveByPlatformUserAsync(RemovePublishingAccountsByPlatformUserCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubPostStore : IPostStore
    {
        public Task<Result<IReadOnlyList<Post>>> ListAsync(Guid workspaceId, string? status, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<Post>>.Success([]));
        public Task<Result<Post>> GetAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Post>> CreateAsync(Guid workspaceId, NewPostCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Post>> DeleteAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubWorkspaceStore(Workspace workspace) : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(workspaceId == workspace.Id ? Result<Workspace>.Success(workspace) : Result<Workspace>.Failure("Not found.", StoreFailureCodes.NotFound));
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(ownerUserId == workspace.OwnerUserId ? Result<Workspace>.Success(workspace) : Result<Workspace>.Failure("Not found.", StoreFailureCodes.NotFound));
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubWorkspaceMemberStore(Dictionary<Guid, WorkspaceMembership> memberships) : IWorkspaceMemberStore
    {
        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default) =>
            Task.FromResult(memberships.TryGetValue(userId, out var m) ? Result<WorkspaceMembership>.Success(m) : Result<WorkspaceMembership>.Failure("Not found.", StoreFailureCodes.NotFound));
        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<WorkspaceMember>>.Success([]));
        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class InMemoryInboxStore : IInboxStore
    {
        public Dictionary<Guid, InboxThread> Threads { get; } = [];
        public Dictionary<(string Platform, string PlatformAccountId), List<WebhookAccountTarget>> WebhookAccounts { get; } = [];

        public InMemoryInboxStore(params InboxThread[] seed)
        {
            foreach (var t in seed) Threads[t.Id] = t;
        }

        public Task<Result<IReadOnlyList<WebhookAccountTarget>>> FindWebhookAccountsAsync(string platform, string platformAccountId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<WebhookAccountTarget>>.Success(
                WebhookAccounts.TryGetValue((platform, platformAccountId), out var list) ? list : []));

        public Task<Result<UpsertInboxMessageResult>> UpsertMessageAsync(Guid workspaceId, UpsertInboxMessageCommand command, CancellationToken ct = default)
        {
            var thread = MakeThread(Guid.NewGuid(), workspaceId, command.AccountId, command.Platform, slaDueAt: Now.AddHours(4));
            Threads[thread.Id] = thread;
            var (textExp, authorExp) = InboxRetentionPolicy.ComputeExpiry(command.Platform, Now);
            var msg = new InboxMessage(Guid.NewGuid(), workspaceId, thread.Id, command.ExternalMessageId, command.Direction,
                command.AuthorExternalId, command.AuthorDisplayName, command.AuthorHeadline, command.BodyText, command.SentByUserId,
                command.CreatedAtPlatform, textExp, authorExp, Now);
            return Task.FromResult(Result<UpsertInboxMessageResult>.Success(new UpsertInboxMessageResult(thread, msg, true)));
        }

        public Task<Result<IReadOnlyList<InboxThread>>> ListThreadsAsync(
            Guid workspaceId, string? status = null, string? platform = null, Guid? assignedToUserId = null, bool slaBreachedOnly = false, int limit = 100, CancellationToken ct = default, string? channelType = null) =>
            Task.FromResult(Result<IReadOnlyList<InboxThread>>.Success(Threads.Values.Where(t => t.WorkspaceId == workspaceId).ToList()));

        public Task<Result<InboxThreadDetail>> GetThreadDetailAsync(Guid workspaceId, Guid threadId, CancellationToken ct = default) =>
            Task.FromResult(Threads.TryGetValue(threadId, out var t) && t.WorkspaceId == workspaceId
                ? Result<InboxThreadDetail>.Success(new InboxThreadDetail(t, [], []))
                : Result<InboxThreadDetail>.Failure("No inbox thread has that id.", StoreFailureCodes.NotFound));

        public Task<Result<InboxThread>> AssignThreadAsync(Guid workspaceId, Guid threadId, AssignInboxThreadCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<InboxThread>> UpdateThreadStatusAsync(Guid workspaceId, Guid threadId, UpdateInboxThreadStatusCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<InboxThread>> AcquireLockAsync(Guid workspaceId, Guid threadId, AcquireInboxLockCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<InboxThread>> ReleaseLockAsync(Guid workspaceId, Guid threadId, ReleaseInboxLockCommand command, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<InboxThreadDetail>> RecordOutboundReplyAsync(Guid workspaceId, Guid threadId, RecordOutboundReplyCommand command, CancellationToken ct = default)
        {
            if (!Threads.TryGetValue(threadId, out var t) || t.WorkspaceId != workspaceId)
                return Task.FromResult(Result<InboxThreadDetail>.Failure("Not found.", StoreFailureCodes.NotFound));
            var updated = t with { SlaDueAt = null, SlaBreachedAt = null, LockedByUserId = null, LockedUntil = null };
            Threads[threadId] = updated;
            return Task.FromResult(Result<InboxThreadDetail>.Success(new InboxThreadDetail(updated, [], [])));
        }

        public Task<Result<IReadOnlyList<InboxSlaCandidate>>> ListPendingSlaAsync(CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<InboxSlaCandidate>>.Success(
                Threads.Values
                    .Where(t => InboxThreadStatuses.IsActiveForSla(t.Status) && t.SlaDueAt.HasValue && !t.SlaBreachedAt.HasValue)
                    .Select(t => new InboxSlaCandidate(t.Id, t.WorkspaceId, t.SlaDueAt!.Value))
                    .ToList()));

        public Task<Result<InboxThread>> MarkSlaBreachedAsync(Guid threadId, MarkInboxSlaBreachedCommand command, CancellationToken ct = default)
        {
            if (!Threads.TryGetValue(threadId, out var t))
                return Task.FromResult(Result<InboxThread>.Failure("Not found.", StoreFailureCodes.NotFound));
            var breached = t with { SlaBreachedAt = command.AsOf };
            Threads[threadId] = breached;
            return Task.FromResult(Result<InboxThread>.Success(breached));
        }

        public Task<Result<IReadOnlyList<InboxSavedReply>>> ListSavedRepliesAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<InboxSavedReply>>.Success([]));
        public Task<Result<InboxSavedReply>> CreateSavedReplyAsync(Guid workspaceId, SaveInboxSavedReplyCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<InboxSavedReply>> UpdateSavedReplyAsync(Guid workspaceId, Guid replyId, SaveInboxSavedReplyCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteSavedReplyAsync(Guid workspaceId, Guid replyId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}

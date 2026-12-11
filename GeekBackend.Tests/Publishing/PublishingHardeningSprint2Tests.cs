using System.Net;
using System.Security.Cryptography;
using System.Text;
using GeekAPI.Controllers.Social;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Metrics;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Scheduling;
using GeekAPI.Services.Social.Connector;
using GeekAPI.Services.Social.Listener;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.Orchestration;
using GeekAPI.Services.Social.Sending;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekBackend.Tests.Repurposing;
using GeekBackend.Tests.Social;
using GeekRepository.Repositories.Publishing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PublishingConnectCommand = GeekApplication.Models.Publishing.ConnectSocialAccountCommand;
using PublishingSocialAccount = GeekApplication.Models.Publishing.SocialAccount;
using PublishingSocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;
using SocialV1Account = GeekApplication.Models.Social.SocialAccount;
using SocialV1AccountStatuses = GeekApplication.Models.Social.SocialAccountStatuses;

namespace GeekBackend.Tests.Publishing;

/// <summary>
/// Sprint 2 Publishing hardening and v1 bridge verification:
/// DataProtection key persistence via GeekRepository, key-versioned PublishingTokenProtector,
/// Meta Data Deletion / Deauthorize across both geek_social and geek_publishing with step_failures,
/// MetaPagesConnector CREATE_CONTENT task check, read/write needs_reconnect on token_invalid and
/// Meta permission forbidden (codes 10, 200-299), and RetentionPurgeWork on Scheduler.cs.
/// </summary>
public sealed class PublishingHardeningSprint2Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 14, 0, 0, TimeSpan.Zero);
    private static readonly Guid WorkspaceId = Guid.NewGuid();
    private static readonly byte[] KeyV1 = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] KeyV2 = Enumerable.Range(101, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] StateKey = Enumerable.Range(51, 32).Select(i => (byte)i).ToArray();

    private static PublishingPlatformSettings SettingsWithKeys(string keys) =>
        PublishingPlatformSettings.From(name => name switch
        {
            PublishingPlatformSettings.EncryptionKeyVariable => keys,
            PublishingPlatformSettings.StateKeyVariable => Convert.ToBase64String(StateKey),
            PublishingPlatformSettings.AppUrlVariable => "https://social.geekatyourspot.com",
            MetaOptions.AppIdVariable => "APP1",
            MetaOptions.AppSecretVariable => "PRIVATE-APP-SECRET",
            PublishingPlatformSettings.MetaLoginConfigVariable => "CONFIG1",
            _ => null,
        });

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    // ----- 1. Data Protection persistence across deploys -----

    private sealed class InMemoryDataProtectionKeyStore : IDataProtectionKeyStore
    {
        public List<DataProtectionKeyRecord> Rows { get; } = [];
        public string? ListFailure { get; set; }
        public string? StoreFailure { get; set; }

        public Task<Result<IReadOnlyList<DataProtectionKeyRecord>>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult(ListFailure is not null
                ? Result<IReadOnlyList<DataProtectionKeyRecord>>.Failure(ListFailure, StoreFailureCodes.StoreUnavailable)
                : Result<IReadOnlyList<DataProtectionKeyRecord>>.Success((IReadOnlyList<DataProtectionKeyRecord>)Rows.ToList()));

        public Task<Result<DataProtectionKeyRecord>> StoreAsync(StoreDataProtectionKeyCommand command, CancellationToken ct = default)
        {
            if (StoreFailure is not null)
                return Task.FromResult(Result<DataProtectionKeyRecord>.Failure(StoreFailure, StoreFailureCodes.StoreUnavailable));

            var row = new DataProtectionKeyRecord(Guid.NewGuid(), command.FriendlyName, command.Xml, DateTimeOffset.UtcNow);
            Rows.Add(row);
            return Task.FromResult(Result<DataProtectionKeyRecord>.Success(row));
        }
    }

    private static ServiceProvider BuildDataProtectionHost(IDataProtectionKeyStore keyStore)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<IDataProtectionKeyStore>(_ => keyStore);
        services.AddDataProtection().SetApplicationName("geek-api-test");
        services.AddSingleton<IRepositoryXmlRepository, RepositoryXmlRepository>();
        services.AddOptions<KeyManagementOptions>()
            .Configure<IRepositoryXmlRepository>((options, repository) => options.XmlRepository = repository);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Data_protection_keys_persisted_through_repository_survive_a_fresh_provider_restart()
    {
        var sharedStore = new InMemoryDataProtectionKeyStore();

        string protectedState;
        using (var beforeRestart = BuildDataProtectionHost(sharedStore))
        {
            var protector = beforeRestart.GetRequiredService<IDataProtectionProvider>().CreateProtector("oauth-state");
            protectedState = protector.Protect("workspace-1|facebook|nonce-123");
        }

        Assert.NotEmpty(sharedStore.Rows);

        // Fresh DI container simulates a new Railway deploy/instance reading the persisted key ring.
        using var afterRestart = BuildDataProtectionHost(sharedStore);
        var restored = afterRestart.GetRequiredService<IDataProtectionProvider>().CreateProtector("oauth-state");
        Assert.Equal("workspace-1|facebook|nonce-123", restored.Unprotect(protectedState));
    }

    [Fact]
    public void RepositoryXmlRepository_fails_closed_when_key_store_is_unavailable()
    {
        var brokenStore = new InMemoryDataProtectionKeyStore { ListFailure = "GeekRepository unavailable." };
        using var host = BuildDataProtectionHost(brokenStore);
        var repo = host.GetRequiredService<IRepositoryXmlRepository>();

        Assert.Throws<InvalidOperationException>(() => repo.GetAllElements());
    }

    // ----- 2. Key-versioned PublishingTokenProtector -----

    [Fact]
    public void PublishingTokenProtector_tracks_key_version_supports_rotation_and_rejects_mismatched_version()
    {
        var owner = new TokenOwner(WorkspaceId, SocialAccountPlatforms.Facebook, "PAGE1");
        var v1Protector = new PublishingTokenProtector(SettingsWithKeys($"v1:{Convert.ToBase64String(KeyV1)}"));
        var rotatedProtector = new PublishingTokenProtector(SettingsWithKeys($"v2:{Convert.ToBase64String(KeyV2)},v1:{Convert.ToBase64String(KeyV1)}"));

        Assert.Equal("v1", v1Protector.CurrentKeyVersion);
        Assert.Equal("v2", rotatedProtector.CurrentKeyVersion);

        var sealedV1 = v1Protector.SealWithVersion(new SocialToken("PRIVATE-PAGE-TOKEN"), owner);
        Assert.True(sealedV1.IsSuccess, sealedV1.Error);
        Assert.Equal("v1", sealedV1.Value!.KeyVersion);
        Assert.Equal("v1", PublishingTokenProtector.KeyVersionOf(sealedV1.Value.Ciphertext));

        Assert.True(rotatedProtector.NeedsReencryption("v1", sealedV1.Value.Ciphertext));
        Assert.False(rotatedProtector.NeedsReencryption("v2"));

        // Rotated protector still opens v1 ciphertext when expectedKeyVersion matches v1.
        var openedV1 = rotatedProtector.Open(sealedV1.Value.Ciphertext, owner, null, "v1");
        Assert.True(openedV1.IsSuccess, openedV1.Error);
        Assert.Equal("PRIVATE-PAGE-TOKEN", openedV1.Value!.Reveal());

        // Mismatched expectedKeyVersion fails closed.
        var mismatch = rotatedProtector.Open(sealedV1.Value.Ciphertext, owner, null, "v2");
        Assert.False(mismatch.IsSuccess);
        Assert.Equal(SocialFailureCodes.EncryptionUnavailable, mismatch.ErrorCode);
    }

    // ----- 3. MetaPagesConnector strict CREATE_CONTENT task check & platform_user_id -----

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public async Task MetaPagesConnector_leaves_out_pages_missing_or_empty_tasks_and_records_platform_user_id()
    {
        var pagesJson = """
            {"data":[
              {"id":"PAGE_OK","name":"Usable Page","access_token":"PRIVATE-OK","tasks":["ANALYZE","CREATE_CONTENT"]},
              {"id":"PAGE_NO_TASKS","name":"Missing Tasks Page","access_token":"PRIVATE-NO-TASKS"},
              {"id":"PAGE_EMPTY","name":"Empty Tasks Page","access_token":"PRIVATE-EMPTY","tasks":[]},
              {"id":"PAGE_ANALYZE","name":"Analyze Only Page","access_token":"PRIVATE-ANALYZE","tasks":["ANALYZE"]}
            ]}
            """;

        var handler = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/oauth/access_token", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, """{"access_token":"PRIVATE-USER-TOKEN","expires_in":5184000}""");
            if (path.EndsWith("/me/permissions", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, """{"data":[{"permission":"pages_show_list","status":"granted"},{"permission":"pages_read_engagement","status":"granted"},{"permission":"pages_manage_posts","status":"granted"}]}""");
            if (path.EndsWith("/me", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, """{"id":"META-USER-42"}""");
            if (path.EndsWith("/me/accounts", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, pagesJson);
            throw new InvalidOperationException($"Unexpected call to {path}.");
        });

        var connector = new MetaPagesConnector(
            SocialAccountPlatforms.Facebook,
            SettingsWithKeys($"v1:{Convert.ToBase64String(KeyV1)}"),
            new MetaGraphClient(new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.test/") }));

        var exchanged = await connector.ExchangeAsync("CODE1", new Uri("https://social.geekatyourspot.com/connect/meta/callback"), null, default);

        Assert.True(exchanged.IsSuccess, exchanged.Error);
        var offer = Assert.Single(exchanged.Value!.Offers);
        Assert.Equal("PAGE_OK", offer.PlatformAccountId);
        Assert.Equal("META-USER-42", offer.PlatformUserId);
        Assert.Equal(3, exchanged.Value.Notices.Count);
        Assert.Contains(exchanged.Value.Notices, n => n.Contains("Missing Tasks Page", StringComparison.Ordinal));
        Assert.Contains(exchanged.Value.Notices, n => n.Contains("Empty Tasks Page", StringComparison.Ordinal));
        Assert.Contains(exchanged.Value.Notices, n => n.Contains("Analyze Only Page", StringComparison.Ordinal));
    }

    // ----- 4. Meta Data Deletion / Deauthorize cleans both geek_social and geek_publishing -----

    private sealed class StubSocialRemover : ISocialAccountRemover
    {
        public int SocialRemoved { get; set; }
        public int LastAdditionalRemoved { get; private set; }
        public string? LastUserId { get; private set; }
        public Result<int>? Failure { get; set; }

        public Task<Result<SocialDisconnectCounts>> RemoveAccountAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<int>> RemoveAccountsOfPlatformUserAsync(
            IReadOnlyList<string> platforms, string platformUserId, string? confirmationCode, DateTime at, CancellationToken ct = default) =>
            RemoveAccountsOfPlatformUserAsync(platforms, platformUserId, confirmationCode, at, 0, ct);

        public Task<Result<int>> RemoveAccountsOfPlatformUserAsync(
            IReadOnlyList<string> platforms, string platformUserId, string? confirmationCode, DateTime at, int additionalAccountsRemoved, CancellationToken ct = default)
        {
            LastUserId = platformUserId;
            LastAdditionalRemoved = additionalAccountsRemoved;
            return Task.FromResult(Failure ?? Result<int>.Success(SocialRemoved + additionalAccountsRemoved));
        }

        public Task<Result<SocialDeletionRequest>> GetDeletionRequestAsync(string confirmationCode, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class InMemoryPublishingStepFailureStore : IPublishingStepFailureStore
    {
        public List<RecordPublishingStepFailureCommand> Recorded { get; } = [];

        public Task<Result<PublishingStepFailure>> RecordAsync(RecordPublishingStepFailureCommand command, CancellationToken ct = default)
        {
            Recorded.Add(command);
            return Task.FromResult(Result<PublishingStepFailure>.Success(
                new PublishingStepFailure(Guid.NewGuid(), command.WorkspaceId, command.Step, command.Code, command.OccurredAt)));
        }

        public Task<Result<IReadOnlyList<PublishingStepFailure>>> ListAsync(Guid? workspaceId, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<PublishingStepFailure>>.Success((IReadOnlyList<PublishingStepFailure>)[]));
    }

    private sealed class StubPublishSchedule : IPublishSchedule
    {
        public List<Guid> Forgotten { get; } = [];
        public bool Sends(string network, string postType) => true;
        public bool NeedsPreparation(string network, string postType) => false;
        public void Watch(SenderPost post) { }
        public void Forget(Guid heldPostId) => Forgotten.Add(heldPostId);
    }

    private static string SignMetaRequest(string userId, string secret = "PRIVATE-APP-SECRET")
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"algorithm":"HMAC-SHA256","user_id":"{{userId}}","issued_at":1}"""))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var sig = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{sig}.{payload}";
    }

    [Fact]
    public async Task MetaDeletionController_cleans_both_geek_social_and_geek_publishing_and_forgets_scheduled_timers()
    {
        var clock = new MetaEngagementReaderTests.FixedClock(Now);
        var pubStore = new PlatformTestKit.AccountStore(clock);
        var connected = await pubStore.ConnectAsync(WorkspaceId, new PublishingConnectCommand(
            SocialAccountPlatforms.Facebook, "PAGE1", "Geek @ Your Spot", "v1.cipher", null, null, null, "v1", "META-USER-99"));
        var scheduledPostId = Guid.NewGuid();
        pubStore.Unscheduled[connected.Value!.Id] = [scheduledPostId];

        var socialRemover = new StubSocialRemover { SocialRemoved = 0 };
        var socialFailures = new List<RecordSocialStepFailureCommand>();
        var socialStore = new FakeSocialStore { OnRecordStepFailure = c => { socialFailures.Add(c); return Result<SocialStepFailure>.Success(new SocialStepFailure()); } };
        var pubFailures = new InMemoryPublishingStepFailureStore();
        var schedule = new StubPublishSchedule();

        var service = new MetaDeletionService(socialRemover, socialStore, clock, NullLogger<MetaDeletionService>.Instance, pubStore, pubFailures, schedule);
        var options = MetaOptions.From(name => name == MetaOptions.AppSecretVariable ? "PRIVATE-APP-SECRET" : null);
        var controller = new MetaDeletionController(options, service, socialRemover, NullLogger<MetaDeletionController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { Request = { Scheme = "https", Host = new HostString("api.example.test") } } },
        };

        var response = Assert.IsType<OkObjectResult>(await controller.DataDeletion(SignMetaRequest("META-USER-99"), CancellationToken.None));

        Assert.NotNull(response.Value);
        Assert.Empty(pubStore.Rows);
        Assert.Equal([scheduledPostId], schedule.Forgotten);
        Assert.Equal(1, socialRemover.LastAdditionalRemoved);
        Assert.Empty(socialFailures);
        Assert.Empty(pubFailures.Recorded);
    }

    [Fact]
    public async Task MetaDeletion_records_step_failure_in_both_schemas_when_no_account_exists()
    {
        var clock = new MetaEngagementReaderTests.FixedClock(Now);
        var pubStore = new PlatformTestKit.AccountStore(clock);
        var socialRemover = new StubSocialRemover { SocialRemoved = 0 };
        var socialFailures = new List<RecordSocialStepFailureCommand>();
        var socialStore = new FakeSocialStore { OnRecordStepFailure = c => { socialFailures.Add(c); return Result<SocialStepFailure>.Success(new SocialStepFailure()); } };
        var pubFailures = new InMemoryPublishingStepFailureStore();

        var service = new MetaDeletionService(socialRemover, socialStore, clock, NullLogger<MetaDeletionService>.Instance, pubStore, pubFailures);

        var result = await service.DeauthorizeAsync("UNKNOWN-META-USER", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(0, result.Value);
        Assert.Equal("no_account_for_meta_user", Assert.Single(socialFailures).Code);
        Assert.Equal("no_account_for_meta_user", Assert.Single(pubFailures.Recorded).Code);
    }

    // ----- 5. Read-path token_invalid and permission forbidden (Meta 10, 200-299) mark needs_reconnect -----

    private sealed class StubPostStore(IReadOnlyList<Post> posts) : IPostStore
    {
        public Task<Result<IReadOnlyList<Post>>> ListAsync(Guid workspaceId, string? status, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<Post>>.Success(posts));
        public Task<Result<Post>> GetAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Post>> CreateAsync(Guid workspaceId, NewPostCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Post>> DeleteAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubPostMetricsStore : IPostMetricsStore
    {
        public Task<Result<PostMetrics>> SaveAsync(Guid workspaceId, SavePostMetricsCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<Result<IReadOnlyList<PostMetrics>>> ListAsync(Guid workspaceId, string? campaign = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    [Theory]
    [InlineData(190, HttpStatusCode.Unauthorized)]
    [InlineData(102, HttpStatusCode.Unauthorized)]
    [InlineData(10, HttpStatusCode.Forbidden)]
    [InlineData(200, HttpStatusCode.Forbidden)]
    [InlineData(299, HttpStatusCode.Forbidden)]
    public async Task PostMetricsPull_marks_account_needs_reconnect_on_meta_token_invalid_and_permission_forbidden(int metaCode, HttpStatusCode httpStatus)
    {
        var clock = new MetaEngagementReaderTests.FixedClock(Now);
        var settings = SettingsWithKeys($"v1:{Convert.ToBase64String(KeyV1)}");
        var protector = new PublishingTokenProtector(settings);
        var accountStore = new PlatformTestKit.AccountStore(clock);
        var sealedAccess = protector.SealWithVersion(new SocialToken("PRIVATE-PAGE-TOKEN"), new TokenOwner(WorkspaceId, SocialAccountPlatforms.Facebook, "PAGE1")).Value!;
        var account = (await accountStore.ConnectAsync(WorkspaceId, new PublishingConnectCommand(
            SocialAccountPlatforms.Facebook, "PAGE1", "Geek @ Your Spot", sealedAccess.Ciphertext, null, null, null, sealedAccess.KeyVersion, "META-USER-1"))).Value!;

        var post = new Post(Guid.NewGuid(), WorkspaceId, null, PostPlatforms.Facebook, PostTypes.AuthorityPost, null, "Words.", null, null, null,
            PostStatuses.Published, Now.AddHours(-2), Now.AddHours(-2), null, Now.AddHours(-3), Now.AddHours(-2), account.Id, PlatformPostId: "PAGE1_999");

        var graphHandler = new StubHttpHandler(_ => Json(httpStatus, $$$"""{"error":{"code":{{{metaCode}}},"message":"denied","fbtrace_id":"T1"}}"""));
        var graph = new MetaGraphClient(new HttpClient(graphHandler) { BaseAddress = new Uri("https://graph.facebook.test/") });
        var tokenProvider = new AccountTokenProvider(
            accountStore, protector, new PlatformConnectors([], [], []), new AccountRenewalLocks(), clock, NullLogger<AccountTokenProvider>.Instance);
        var pull = new PostMetricsPull(new StubPostStore([post]), new StubPostMetricsStore(), tokenProvider, graph, NullLogger<PostMetricsPull>.Instance);

        var outcome = await pull.PullAsync(WorkspaceId, CancellationToken.None);

        Assert.Equal(0, outcome.Read);
        Assert.Single(outcome.NotRead);
        Assert.Single(accountStore.Marked, m => m.AccountId == account.Id);
        Assert.Equal(PublishingSocialAccountStatuses.NeedsReconnect, Assert.Single(accountStore.Rows).Status);
    }

    [Fact]
    public async Task PostMetricsPull_does_not_mark_account_on_transient_meta_outage()
    {
        var clock = new MetaEngagementReaderTests.FixedClock(Now);
        var settings = SettingsWithKeys($"v1:{Convert.ToBase64String(KeyV1)}");
        var protector = new PublishingTokenProtector(settings);
        var accountStore = new PlatformTestKit.AccountStore(clock);
        var sealedAccess = protector.SealWithVersion(new SocialToken("PRIVATE-PAGE-TOKEN"), new TokenOwner(WorkspaceId, SocialAccountPlatforms.Facebook, "PAGE1")).Value!;
        var account = (await accountStore.ConnectAsync(WorkspaceId, new PublishingConnectCommand(
            SocialAccountPlatforms.Facebook, "PAGE1", "Geek @ Your Spot", sealedAccess.Ciphertext, null, null, null, sealedAccess.KeyVersion, "META-USER-1"))).Value!;

        var post = new Post(Guid.NewGuid(), WorkspaceId, null, PostPlatforms.Facebook, PostTypes.AuthorityPost, null, "Words.", null, null, null,
            PostStatuses.Published, Now.AddHours(-2), Now.AddHours(-2), null, Now.AddHours(-3), Now.AddHours(-2), account.Id, PlatformPostId: "PAGE1_999");

        var graphHandler = new StubHttpHandler(_ => Json(HttpStatusCode.ServiceUnavailable, """{"error":{"code":2,"message":"temporary","fbtrace_id":"T2"}}"""));
        var graph = new MetaGraphClient(new HttpClient(graphHandler) { BaseAddress = new Uri("https://graph.facebook.test/") });
        var tokenProvider = new AccountTokenProvider(
            accountStore, protector, new PlatformConnectors([], [], []), new AccountRenewalLocks(), clock, NullLogger<AccountTokenProvider>.Instance);
        var pull = new PostMetricsPull(new StubPostStore([post]), new StubPostMetricsStore(), tokenProvider, graph, NullLogger<PostMetricsPull>.Instance);

        await pull.PullAsync(WorkspaceId, CancellationToken.None);

        Assert.Empty(accountStore.Marked);
        Assert.Equal(PublishingSocialAccountStatuses.Connected, Assert.Single(accountStore.Rows).Status);
    }

    private sealed class FailingReader(string errorCode, string errorMessage) : ISocialEngagementReader
    {
        public string Platform => SocialPlatforms.Facebook;
        public Result<SocialHandshakeResponse> AnswerHandshake(SocialHandshakeRequest request) => throw new NotSupportedException();
        public Result<IReadOnlyList<EngagementEvent>> ParseWebhook(SocialWebhookRequest request) => throw new NotSupportedException();
        public Task<Result<SocialCommentPage>> ListCommentsAsync(SocialV1Account account, SocialToken token, string platformPostId, string? cursor, CancellationToken ct = default) =>
            Task.FromResult(Result<SocialCommentPage>.Failure(errorMessage, errorCode));
    }

    [Theory]
    [InlineData(SocialFailureCodes.TokenInvalid, "Meta refused the call (HTTP 401, error 190, trace T1).")]
    [InlineData(SocialFailureCodes.Forbidden, "Meta refused the call (HTTP 403, error 10, trace T2).")]
    [InlineData(SocialFailureCodes.Forbidden, "Meta refused the call (HTTP 403, error 200, trace T3).")]
    public async Task SocialResync_marks_account_reconnect_required_on_read_path_token_invalid_and_meta_permission_forbidden(string code, string error)
    {
        var accountId = Guid.NewGuid();
        var marked = new List<Guid>();
        var store = new FakeSocialStore
        {
            OnGetAccount = id => Result<SocialV1Account>.Success(new SocialV1Account { Id = id, TenantId = TestTenant.Id, Platform = SocialPlatforms.Facebook, PlatformAccountId = "PAGE1" }),
            OnListPosts = (_, _) => Result<IReadOnlyList<SocialPost>>.Success([new SocialPost { PlatformPostId = "PAGE1_1", PublishedAt = Now.UtcDateTime.AddDays(-1) }]),
            OnMarkReconnectRequired = id => { marked.Add(id); return Result<SocialV1Account>.Success(new SocialV1Account { Id = id, Status = SocialV1AccountStatuses.ReconnectRequired }); },
        };
        var services = new ServiceCollection()
            .AddKeyedSingleton<ISocialEngagementReader>(SocialPlatforms.Facebook, new FailingReader(code, error))
            .BuildServiceProvider();
        var realtime = new FakeRealtime();
        var resync = new SocialResync(services, store, SocialSendStepTests.FakeTokens.Good(), new SocialWake(), new MetaEngagementReaderTests.FixedClock(Now), NullLogger<SocialResync>.Instance, realtime);

        var result = await resync.ResyncAsync(TestTenant.Id, accountId, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal([accountId], marked);
        Assert.Equal(("accountChanged", accountId, accountId, SocialV1AccountStatuses.ReconnectRequired), Assert.Single(realtime.Sent));
    }

    private sealed class FailingMetaPublisher(string errorCode, string errorMessage) : ISocialPublisher
    {
        public string Platform => SocialPlatforms.Facebook;
        public Task<Result<SocialPostResult>> PublishAsync(SocialV1Account account, SocialToken token, SocialPostRequest request, CancellationToken ct = default) =>
            Task.FromResult(Result<SocialPostResult>.Failure(errorMessage, errorCode));
    }

    [Theory]
    [InlineData("Meta refused the call (HTTP 403, error 10, trace T1).")]
    [InlineData("Meta refused the call (HTTP 403, error 200, trace T2).")]
    [InlineData("Meta refused the call (HTTP 403, error 299, trace T3).")]
    public async Task SocialSender_marks_account_reconnect_required_on_meta_permission_forbidden_codes(string errorMessage)
    {
        var account = new SocialV1Account { Id = Guid.NewGuid(), TenantId = TestTenant.Id, Platform = SocialPlatforms.Facebook, PlatformAccountId = "PAGE1" };
        var marked = new List<Guid>();
        var store = new FakeSocialStore
        {
            OnRecordAudit = a => Result<ActionAudit>.Success(a),
            OnMarkReconnectRequired = id => { marked.Add(id); return Result<SocialV1Account>.Success(new SocialV1Account { Id = id, Status = SocialV1AccountStatuses.ReconnectRequired }); },
        };
        var services = new ServiceCollection()
            .AddKeyedSingleton<ISocialPublisher>(SocialPlatforms.Facebook, new FailingMetaPublisher(SocialFailureCodes.Forbidden, errorMessage))
            .BuildServiceProvider();
        var realtime = new FakeRealtime();
        var sender = new SocialSender(services, store, realtime, new MetaEngagementReaderTests.FixedClock(Now), NullLogger<SocialSender>.Instance);

        var result = await sender.PublishAsync(account, new SocialToken("t"), new SocialPostRequest { Text = "hello" }, "user-1");

        Assert.Equal(SocialFailureCodes.Forbidden, result.ErrorCode);
        Assert.Equal([account.Id], marked);
        Assert.Equal(("accountChanged", account.Id, account.Id, SocialV1AccountStatuses.ReconnectRequired), Assert.Single(realtime.Sent));
    }

    // ----- 6. RetentionPurgeWork on Scheduler.cs -----

    private sealed class StubMaintenanceStore : IPublishingMaintenanceStore
    {
        public List<DateTimeOffset> Purges { get; } = [];
        public Result<PublishingPurgeResult>? NextResult { get; set; }

        public Task<Result<PublishingPurgeResult>> PurgeExpiredAsync(PublishingPurgeCommand command, CancellationToken ct = default)
        {
            Purges.Add(command.AsOf);
            return Task.FromResult(NextResult ?? Result<PublishingPurgeResult>.Success(new PublishingPurgeResult(2, 1, 3)));
        }
    }

    private sealed class RecordingScheduler : IScheduler
    {
        public List<ScheduledItem> Watched { get; } = [];
        public void Watch(ScheduledItem item) => Watched.Add(item);
        public void Forget(string kind, Guid id) { }
    }

    [Fact]
    public async Task RetentionPurgeWork_purges_both_schemas_and_rearms_single_shot_timer_on_scheduler()
    {
        var clock = new MetaEngagementReaderTests.FixedClock(Now);
        var socialPurgeTimes = new List<DateTime>();
        var socialStore = new FakeSocialStore
        {
            OnPurge = at =>
            {
                socialPurgeTimes.Add(at);
                return Result<SocialPurgeResult>.Success(new SocialPurgeResult { EventsScrubbed = 4, FailuresDeleted = 1, DeletionRequestsDeleted = 1, HeldPostsDeleted = 2 });
            },
        };
        var maintenance = new StubMaintenanceStore();
        var failures = new InMemoryPublishingStepFailureStore();
        var scheduler = new RecordingScheduler();

        var services = new ServiceCollection();
        services.AddScoped<ISocialStore>(_ => socialStore);
        services.AddScoped<IPublishingMaintenanceStore>(_ => maintenance);
        services.AddScoped<IPublishingStepFailureStore>(_ => failures);
        services.AddSingleton<IScheduler>(scheduler);
        await using var provider = services.BuildServiceProvider();

        var work = new RetentionPurgeWork(provider.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<RetentionPurgeWork>.Instance);

        var loaded = await work.LoadAsync(CancellationToken.None);
        Assert.True(loaded.IsSuccess, loaded.Error);
        var item = Assert.Single(loaded.Value!);
        Assert.Equal(RetentionPurgeWork.KindName, item.Kind);
        Assert.Equal(RetentionPurgeWork.ItemId, item.Id);
        Assert.Null(work.TooLate(TimeSpan.FromHours(5)));

        var claim = await work.ClaimAsync(item, CancellationToken.None);
        Assert.NotNull(claim.Claimed);
        Assert.NotNull(claim.Claimed);
        await using (claim.Claimed!)
        {
            var outcome = await claim.Claimed.RunAsync(CancellationToken.None);
            Assert.True(outcome.Done, outcome.Error);
            await claim.Claimed.FinishAsync(outcome, CancellationToken.None);
        }

        Assert.Equal([Now.UtcDateTime], socialPurgeTimes);
        Assert.Equal([Now], maintenance.Purges);
        Assert.Empty(failures.Recorded);

        var next = Assert.Single(scheduler.Watched);
        Assert.Equal(RetentionPurgeWork.KindName, next.Kind);
        Assert.Equal(RetentionPurgeWork.ItemId, next.Id);
        Assert.Equal(Now + RetentionPurgeWork.Interval, next.At);
    }

    [Fact]
    public async Task RetentionPurgeWork_records_step_failure_when_purge_fails_and_still_rearms_timer()
    {
        var clock = new MetaEngagementReaderTests.FixedClock(Now);
        var socialStore = new FakeSocialStore
        {
            OnPurge = _ => Result<SocialPurgeResult>.Failure("social store down", SocialFailureCodes.StoreUnavailable),
        };
        var maintenance = new StubMaintenanceStore
        {
            NextResult = Result<PublishingPurgeResult>.Failure("publishing store down", StoreFailureCodes.StoreUnavailable),
        };
        var failures = new InMemoryPublishingStepFailureStore();
        var scheduler = new RecordingScheduler();

        var services = new ServiceCollection();
        services.AddScoped<ISocialStore>(_ => socialStore);
        services.AddScoped<IPublishingMaintenanceStore>(_ => maintenance);
        services.AddScoped<IPublishingStepFailureStore>(_ => failures);
        services.AddSingleton<IScheduler>(scheduler);
        await using var provider = services.BuildServiceProvider();

        var work = new RetentionPurgeWork(provider.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<RetentionPurgeWork>.Instance);
        var item = Assert.Single((await work.LoadAsync(CancellationToken.None)).Value!);
        var claim = await work.ClaimAsync(item, CancellationToken.None);
        Assert.NotNull(claim.Claimed);
        await using (claim.Claimed!)
        {
            var outcome = await claim.Claimed.RunAsync(CancellationToken.None);
            Assert.False(outcome.Done);
            await claim.Claimed.FinishAsync(outcome, CancellationToken.None);
        }

        Assert.Equal(2, failures.Recorded.Count);
        Assert.Single(scheduler.Watched);
    }

    [Fact]
    public async Task Publishing_hardening_repositories_reject_invalid_inputs_before_touching_database()
    {
        var db = new ThrowingDbFactory();
        var dpKeys = new DataProtectionKeyRepository(db);
        var stepFailures = new PublishingStepFailureRepository(db);
        var maintenance = new PublishingMaintenanceRepository(db);
        var accounts = new SocialAccountRepository(db, NullLogger<SocialAccountRepository>.Instance);

        Assert.Equal(StoreFailureCodes.InvalidRequest, (await dpKeys.StoreAsync(new StoreDataProtectionKeyCommand(" ", "<key/>"))).ErrorCode);
        Assert.Equal(StoreFailureCodes.InvalidRequest, (await dpKeys.StoreAsync(new StoreDataProtectionKeyCommand("key-1", " "))).ErrorCode);
        Assert.Equal(StoreFailureCodes.InvalidRequest, (await stepFailures.RecordAsync(new RecordPublishingStepFailureCommand(null, " ", "code", Now))).ErrorCode);
        Assert.Equal(StoreFailureCodes.InvalidRequest, (await stepFailures.RecordAsync(new RecordPublishingStepFailureCommand(null, "step", "BAD-CODE!", Now))).ErrorCode);
        Assert.Equal(StoreFailureCodes.InvalidRequest, (await maintenance.PurgeExpiredAsync(new PublishingPurgeCommand(default))).ErrorCode);
        Assert.Equal(StoreFailureCodes.InvalidRequest, (await accounts.RemoveByPlatformUserAsync(new RemovePublishingAccountsByPlatformUserCommand([], "user-1"))).ErrorCode);
        Assert.Equal(StoreFailureCodes.InvalidRequest, (await accounts.RemoveByPlatformUserAsync(new RemovePublishingAccountsByPlatformUserCommand([SocialAccountPlatforms.Facebook], " "))).ErrorCode);
    }

    private sealed class ThrowingDbFactory : GeekRepository.Infrastructure.IDbConnectionFactory
    {
        public System.Data.IDbConnection CreateConnection() => throw new InvalidOperationException("database must not be opened");
    }
}

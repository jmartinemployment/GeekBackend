using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.HttpClients;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using Microsoft.Extensions.Logging;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// repo/repurposing/* over HTTP: a refusal GeekRepository names becomes that code, everything else is store_unavailable (never an
/// empty list or a quiet success), tenant-scoped calls carry the tenant header and worker calls do not, and no log line carries a body.
/// </summary>
public class HttpRepurposingRepositoryTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string PathAndQuery, string? Tenant)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery,
                request.Headers.TryGetValues(HttpRepurposingRepository.TenantHeader, out var values) ? values.Single() : null));
            return Task.FromResult(respond(request));
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }

    private sealed class CapturingLogger : ILogger<HttpRepurposingRepository>
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }

    private static (HttpRepurposingRepository Repo, StubHandler Handler, CapturingLogger Log) Build(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new StubHandler(respond);
        var log = new CapturingLogger();
        return (new HttpRepurposingRepository(new HttpClient(handler) { BaseAddress = new Uri("http://geek-repository.test/") }, log), handler, log);
    }

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(value, WebJson), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Refusal(HttpStatusCode status, string code, string message) => Json(new { code, message }, status);

    private static RepurposeWorkflow Workflow(Guid id) => new(
        id, Tenant, RepurposeSourceTypes.Text, null, null, null, null, "text", null, RepurposeWorkflowStatuses.Queued,
        RepurposeWorkflowSteps.IngestionAgent, null, null, null, null, [], null, null, null, null,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    public static TheoryData<HttpStatusCode, string, string> NamedRefusals => new()
    {
        { HttpStatusCode.BadRequest, RepurposingFailureCodes.InvalidRequest, RepurposingFailureCodes.InvalidRequest },
        { HttpStatusCode.NotFound, RepurposingFailureCodes.NotFound, RepurposingFailureCodes.NotFound },
        { HttpStatusCode.Conflict, RepurposingFailureCodes.Conflict, RepurposingFailureCodes.Conflict },
        { HttpStatusCode.Conflict, RepurposingFailureCodes.LockLost, RepurposingFailureCodes.LockLost },
        // A code that does not go with its status is not trusted.
        { HttpStatusCode.BadRequest, RepurposingFailureCodes.NotFound, RepurposingFailureCodes.StoreUnavailable },
        { HttpStatusCode.Conflict, RepurposingFailureCodes.InvalidRequest, RepurposingFailureCodes.StoreUnavailable },
        { HttpStatusCode.InternalServerError, "unnamed", RepurposingFailureCodes.StoreUnavailable },
    };

    [Theory]
    [MemberData(nameof(NamedRefusals))]
    public async Task A_refusal_is_answered_with_its_code_only_when_the_status_matches(HttpStatusCode status, string sent, string expected)
    {
        var (repo, _, _) = Build(_ => Refusal(status, sent, "Said by GeekRepository."));

        var result = await ((IRepurposeWorkflowStore)repo).GetAsync(Tenant, Guid.NewGuid());

        Assert.False(result.IsSuccess);
        Assert.Equal(expected, result.ErrorCode);
    }

    [Fact]
    public async Task A_404_with_no_refusal_is_a_missing_route_not_a_missing_row()
    {
        var (repo, _, log) = Build(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await ((IRepurposeWorkflowStore)repo).GetAsync(Tenant, Guid.NewGuid());

        Assert.Equal(RepurposingFailureCodes.StoreUnavailable, result.ErrorCode);
        Assert.Contains(log.Lines, line => line.Contains("404", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_unreachable_store_is_a_failure_and_never_an_empty_list()
    {
        var repo = new HttpRepurposingRepository(
            new HttpClient(new ThrowingHandler()) { BaseAddress = new Uri("http://geek-repository.test/") }, new CapturingLogger());

        var result = await ((IRepurposeWorkflowStore)repo).ListAsync(Tenant, 50);

        Assert.False(result.IsSuccess);
        Assert.Equal(RepurposingFailureCodes.StoreUnavailable, result.ErrorCode);
    }

    [Fact]
    public async Task A_body_that_does_not_parse_is_a_failure()
    {
        var (repo, _, _) = Build(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>", Encoding.UTF8, "text/html") });

        var result = await repo.ListRecoverableAsync();

        Assert.Equal(RepurposingFailureCodes.StoreUnavailable, result.ErrorCode);
    }

    [Fact]
    public async Task An_empty_list_is_a_success()
    {
        var (repo, _, _) = Build(_ => Json(Array.Empty<object>()));

        var result = await ((IHeldPostStore)repo).ListAsync(Tenant, null, 50);

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value!);
    }

    [Fact]
    public async Task A_workflow_reads_back_whole()
    {
        var id = Guid.NewGuid();
        var (repo, _, _) = Build(_ => Json(Workflow(id)));

        var result = await ((IRepurposeWorkflowStore)repo).GetAsync(Tenant, id);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal((id, Tenant, RepurposeWorkflowSteps.IngestionAgent), (result.Value!.Id, result.Value.TenantId, result.Value.CurrentStep));
    }

    [Fact]
    public async Task Tenant_calls_carry_the_tenant_and_worker_calls_do_not()
    {
        var workflowId = Guid.NewGuid();
        var (repo, handler, _) = Build(request => request.RequestUri!.AbsolutePath.EndsWith("/claim", StringComparison.Ordinal)
            ? Json(new WorkflowClaim(WorkflowClaimOutcomes.Claimed, Workflow(workflowId), null, RepurposeWorkflowStatuses.InProgress))
            : Json(Array.Empty<object>()));

        await ((IRepurposingCtaStore)repo).ListAsync(Tenant, activeOnly: true, 200);
        await repo.ClaimAsync(workflowId, new ClaimWorkflowCommand("lock-1", 90));

        Assert.Equal(
            [
                (HttpMethod.Get, "/repo/repurposing/ctas?activeOnly=true&limit=200", (string?)Tenant.ToString()),
                (HttpMethod.Post, $"/repo/repurposing/worker/workflows/{workflowId}/claim", (string?)null),
            ],
            handler.Requests);
    }

    [Fact]
    public async Task The_watchdog_reads_and_expires_waits_on_worker_routes_with_no_tenant()
    {
        var workflowId = Guid.NewGuid();
        var (repo, handler, _) = Build(request => request.Method == HttpMethod.Get ? Json(Array.Empty<object>()) : Json(Workflow(workflowId)));

        var waits = await repo.ListVpsWaitsAsync();
        var expired = await repo.ExpireVpsWaitAsync(workflowId, new ExpireVpsWaitCommand(RepurposeWorkflowSteps.VpsTranscription, DateTimeOffset.Parse("2026-12-01T09:00:00Z"), "Too long."));

        Assert.True(waits.IsSuccess);
        Assert.True(expired.IsSuccess);
        Assert.Equal(
            [
                (HttpMethod.Get, "/repo/repurposing/worker/vps-waits", (string?)null),
                (HttpMethod.Post, $"/repo/repurposing/worker/workflows/{workflowId}/expire-vps-wait", (string?)null),
            ],
            handler.Requests);
    }

    [Fact]
    public async Task Scheduling_and_accounts_carry_the_tenant_and_the_senders_calls_do_not()
    {
        var post = Guid.NewGuid();
        var account = Guid.NewGuid();
        var at = DateTimeOffset.Parse("2026-12-03T15:00:00Z");
        var (repo, handler, _) = Build(_ => Json(new { }));

        await ((IHeldPostStore)repo).ScheduleAsync(Tenant, post, new ScheduleHeldPostCommand(account, at));
        await ((IHeldPostStore)repo).UnscheduleAsync(Tenant, post);
        await ((ISocialAccountStore)repo).ConnectAsync(Tenant, new ConnectSocialAccountCommand(SocialAccountPlatforms.YouTube, "UC1", "A channel", "cipher", null, null, null));
        await ((ISocialAccountStore)repo).GetTokensAsync(Tenant, account);
        await ((ISocialAccountStore)repo).DisconnectAsync(Tenant, account);
        await ((IHeldPostSendingStore)repo).ReadScheduledAsync(post, new ReadScheduledHeldPostCommand(at));
        await ((IHeldPostSendingStore)repo).PrepareAsync(post, new PrepareHeldPostCommand(at, "17900000000000001"));
        await ((IHeldPostSendingStore)repo).ClaimAsync(post, new ClaimHeldPostCommand("sender-1", at, 90));
        await ((IHeldPostSendingStore)repo).RenewClaimAsync(post, new RenewHeldPostClaimCommand("sender-1", 90));
        await ((IHeldPostSendingStore)repo).FinishAsync(post, new FinishHeldPostCommand("sender-1", HeldPostStatuses.Failed, null, "Refused."));
        await ((ISocialAccountStore)repo).GetTokensForSenderAsync(account);
        await ((ISocialAccountStore)repo).RenewAsync(account, new RenewSocialAccountCommand(at, "cipher", null, null, null));
        await ((ISocialAccountStore)repo).MarkNeedsReconnectAsync(account, new SocialAccountProblemCommand("Refused."));

        var tenant = (string?)Tenant.ToString();
        Assert.Equal(
            [
                (HttpMethod.Post, $"/repo/repurposing/held-posts/{post}/schedule", tenant),
                (HttpMethod.Post, $"/repo/repurposing/held-posts/{post}/unschedule", tenant),
                (HttpMethod.Post, "/repo/repurposing/accounts", tenant),
                (HttpMethod.Get, $"/repo/repurposing/accounts/{account}/tokens", tenant),
                (HttpMethod.Delete, $"/repo/repurposing/accounts/{account}", tenant),
                (HttpMethod.Post, $"/repo/repurposing/sender/held-posts/{post}/read", (string?)null),
                (HttpMethod.Post, $"/repo/repurposing/sender/held-posts/{post}/prepare", (string?)null),
                (HttpMethod.Post, $"/repo/repurposing/sender/held-posts/{post}/claim", (string?)null),
                (HttpMethod.Post, $"/repo/repurposing/sender/held-posts/{post}/renew", (string?)null),
                (HttpMethod.Post, $"/repo/repurposing/sender/held-posts/{post}/finish", (string?)null),
                (HttpMethod.Get, $"/repo/repurposing/sender/accounts/{account}/tokens", (string?)null),
                (HttpMethod.Post, $"/repo/repurposing/sender/accounts/{account}/renew", (string?)null),
                (HttpMethod.Post, $"/repo/repurposing/sender/accounts/{account}/needs-reconnect", (string?)null),
            ],
            handler.Requests);
    }

    [Fact]
    public async Task The_senders_lists_are_read_on_their_own_routes()
    {
        var (repo, handler, _) = Build(_ => Json(Array.Empty<object>()));

        Assert.True((await ((IHeldPostSendingStore)repo).ListForSenderAsync()).IsSuccess);
        Assert.True((await ((IHeldPostSendingStore)repo).FailStaleAsync(new FailStaleHeldPostsCommand("Stopped."))).IsSuccess);
        Assert.True((await ((ISocialAccountStore)repo).ListAsync(Tenant)).IsSuccess);

        Assert.Equal(
            [
                (HttpMethod.Get, "/repo/repurposing/sender/held-posts", (string?)null),
                (HttpMethod.Post, "/repo/repurposing/sender/held-posts/fail-stale", (string?)null),
                (HttpMethod.Get, "/repo/repurposing/accounts", (string?)Tenant.ToString()),
            ],
            handler.Requests);
    }

    [Fact]
    public async Task A_held_choice_is_held_read_and_taken_on_tenant_routes()
    {
        var choice = Guid.NewGuid();
        var at = DateTimeOffset.Parse("2026-12-03T15:15:00Z");
        var (repo, handler, _) = Build(_ => Json(new HeldConnectChoice(choice, Tenant, SocialAccountPlatforms.Facebook, "sealed", at, at.AddMinutes(-15))));
        var store = (IConnectChoiceStore)repo;

        var held = await store.HoldAsync(Tenant, new HoldConnectChoiceCommand(SocialAccountPlatforms.Facebook, "sealed", at));
        Assert.True((await store.GetAsync(Tenant, choice)).IsSuccess);
        Assert.True((await store.TakeAsync(Tenant, choice)).IsSuccess);

        Assert.Equal((choice, "sealed", at), (held.Value!.Id, held.Value.SealedOffers, held.Value.ExpiresAt));
        var tenant = (string?)Tenant.ToString();
        Assert.Equal(
            [
                (HttpMethod.Post, "/repo/repurposing/connect-choices", tenant),
                (HttpMethod.Get, $"/repo/repurposing/connect-choices/{choice}", tenant),
                (HttpMethod.Post, $"/repo/repurposing/connect-choices/{choice}/take", tenant),
            ],
            handler.Requests);
    }

    [Fact]
    public async Task A_catch_up_read_asks_only_after_the_last_log_seen()
    {
        var workflowId = Guid.NewGuid();
        var (repo, handler, _) = Build(_ => Json(Array.Empty<object>()));

        await ((IWorkflowStepLogStore)repo).ListAsync(Tenant, workflowId, 41, 200);

        Assert.Equal($"/repo/repurposing/workflows/{workflowId}/step-logs?after=41&limit=200", handler.Requests.Single().PathAndQuery);
    }

    [Fact]
    public async Task An_empty_tenant_is_refused_before_any_call()
    {
        var (repo, handler, _) = Build(_ => Json(Array.Empty<object>()));

        var result = await ((IHeldPostStore)repo).ListAsync(Guid.Empty, null, 50);

        Assert.Equal(RepurposingFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task No_log_line_carries_a_body()
    {
        const string Secret = "the person's own words";
        var (repo, _, log) = Build(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(Secret) });

        await ((IHeldPostStore)repo).ListAsync(Tenant, "draft", 50);

        Assert.NotEmpty(log.Lines);
        Assert.DoesNotContain(log.Lines, line => line.Contains(Secret, StringComparison.Ordinal) || line.Contains("draft", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_youtube_shorts_answers_go_with_its_schedule_and_come_back_on_the_post()
    {
        var post = Guid.NewGuid();
        var at = DateTimeOffset.Parse("2026-12-03T15:00:00Z");
        string? sent = null;
        var (repo, _, _) = Build(request =>
        {
            sent = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json(new HeldPost(post, Tenant, null, HeldPostPlatforms.YouTube, HeldPostTypes.ShortVideo, "A Short", "Its text.", Guid.NewGuid(), null, null,
                HeldPostStatuses.Scheduled, at, null, null, at, at, Guid.NewGuid(), YouTubePrivacy: YouTubePrivacies.Private, YouTubeMadeForKids: false,
                YouTubeAlteredContent: true));
        });

        var scheduled = await ((IHeldPostStore)repo).ScheduleAsync(Tenant, post, new ScheduleHeldPostCommand(Guid.NewGuid(), at, new YouTubeSettings(YouTubePrivacies.Private, false, true)));

        using var body = JsonDocument.Parse(sent!);
        var youTube = body.RootElement.GetProperty("youTube");
        Assert.Equal(("private", false, true), (youTube.GetProperty("privacy").GetString(), youTube.GetProperty("madeForKids").GetBoolean(), youTube.GetProperty("alteredContent").GetBoolean()));
        Assert.True(scheduled.IsSuccess, scheduled.Error);
        Assert.Equal((YouTubePrivacies.Private, (bool?)false, (bool?)true), (scheduled.Value!.YouTubePrivacy, scheduled.Value.YouTubeMadeForKids, scheduled.Value.YouTubeAlteredContent));
    }
}

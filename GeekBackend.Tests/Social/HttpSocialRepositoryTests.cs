using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.HttpClients;
using GeekApplication.Models.Social;
using Microsoft.Extensions.Logging;

namespace GeekBackend.Tests.Social;

/// <summary>
/// repo/social/* over HTTP: each status GeekRepository can answer becomes the failure code the
/// callers branch on, a store that is down is never an empty list, and no log line carries a body.
/// </summary>
public class HttpSocialRepositoryTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string PathAndQuery, string? Body)> Requests { get; } = new();

        /// <summary>The tenant header of each request, or null when it carried none.</summary>
        public List<string?> TenantHeaders { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery, body));
            TenantHeaders.Add(request.Headers.TryGetValues(HttpSocialRepository.TenantHeader, out var values) ? values.Single() : null);
            return respond(request);
        }
    }

    private sealed class CapturingLogger : ILogger<HttpSocialRepository>
    {
        public List<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + (exception?.ToString() ?? string.Empty));
    }

    private static (HttpSocialRepository Repo, StubHandler Handler, CapturingLogger Log) Build(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new StubHandler(respond);
        var log = new CapturingLogger();
        var client = new HttpClient(handler) { BaseAddress = new Uri("http://geek-repository.test/") };
        return (new HttpSocialRepository(client, log), handler, log);
    }

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static readonly string[] QuestionOnly = { ReplyCategories.Question };

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(value, WebJson), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Text(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };

    private static readonly Guid AccountId = Guid.Parse("7d6c1c5e-7c0a-4d6e-9a0c-2f0f7a3a9b11");

    [Fact]
    public async Task A_success_is_read_as_the_model()
    {
        var (repo, handler, _) = Build(_ => Json(new { id = AccountId, platform = "facebook", platformAccountId = "123", displayName = "Geek Page", status = "connected", sendsDisabled = false }));

        var result = await repo.GetAccountAsync(TestTenant.Id, AccountId);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal("Geek Page", result.Value!.DisplayName);
        Assert.Equal((HttpMethod.Get, $"/repo/social/accounts/{AccountId}", null), handler.Requests.Single());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "No such account.", SocialFailureCodes.NotFound)]
    [InlineData(HttpStatusCode.BadRequest, "displayName is required.", SocialFailureCodes.InvalidRequest)]
    [InlineData(HttpStatusCode.Conflict, "The draft is sent, not pending.", SocialFailureCodes.Conflict)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "The social store failed.", SocialFailureCodes.StoreUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError, "boom", SocialFailureCodes.StoreUnavailable)]
    [InlineData(HttpStatusCode.Unauthorized, "", SocialFailureCodes.StoreUnavailable)]
    public async Task Each_status_becomes_the_code_callers_branch_on(HttpStatusCode status, string body, string expected)
    {
        var (repo, _, _) = Build(_ => Text(status, body));

        var result = await repo.GetAccountAsync(TestTenant.Id, AccountId);

        Assert.False(result.IsSuccess);
        Assert.Equal(expected, result.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Fact]
    public async Task A_404_with_no_message_is_a_missing_route_not_a_missing_record()
    {
        var (repo, _, log) = Build(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await repo.GetAccountAsync(TestTenant.Id, AccountId);

        Assert.Equal(SocialFailureCodes.StoreUnavailable, result.ErrorCode);
        Assert.Single(log.Lines);
    }

    [Fact]
    public async Task An_unreachable_repository_is_store_unavailable()
    {
        var (repo, _, log) = Build(_ => throw new HttpRequestException("connection refused"));

        var result = await repo.ListAccountsAsync(TestTenant.Id);

        Assert.False(result.IsSuccess);
        Assert.Equal(SocialFailureCodes.StoreUnavailable, result.ErrorCode);
        Assert.Null(result.Value);
        Assert.Single(log.Lines);
    }

    [Fact]
    public async Task A_down_store_is_never_an_empty_list()
    {
        var (repo, _, _) = Build(_ => Text(HttpStatusCode.ServiceUnavailable, "The social store failed."));

        Assert.False((await repo.ListAccountsAsync(TestTenant.Id)).IsSuccess);
        Assert.False((await repo.ListPostsAsync(TestTenant.Id, AccountId, 10)).IsSuccess);
        Assert.False((await repo.ListDraftsAsync(TestTenant.Id, null, null, 10)).IsSuccess);
        Assert.False((await repo.ListAuditAsync(TestTenant.Id, null, 10)).IsSuccess);
        Assert.False((await repo.ListEventsAsync(TestTenant.Id, TriageOutcomes.Untriaged, null, 10)).IsSuccess);
    }

    [Fact]
    public async Task An_unparseable_or_empty_body_is_a_failure_and_the_log_has_no_body()
    {
        var (repo, _, log) = Build(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{ the comment: 'secret comment text' ", Encoding.UTF8, "application/json") });

        var result = await repo.GetEventAsync(TestTenant.Id, Guid.NewGuid());

        Assert.Equal(SocialFailureCodes.StoreUnavailable, result.ErrorCode);
        Assert.DoesNotContain(log.Lines, l => l.Contains("secret comment text", StringComparison.Ordinal));

        var (nullBody, _, _) = Build(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null", Encoding.UTF8, "application/json") });
        Assert.Equal(SocialFailureCodes.StoreUnavailable, (await nullBody.GetEventAsync(TestTenant.Id, Guid.NewGuid())).ErrorCode);
    }

    [Fact]
    public async Task A_refusal_logs_the_status_and_the_route_and_never_the_body_or_the_query()
    {
        var (repo, _, log) = Build(_ => Text(HttpStatusCode.ServiceUnavailable, "secret comment text"));

        await repo.ListDraftsAsync(TestTenant.Id, "pending", AccountId, 25);

        var line = Assert.Single(log.Lines);
        Assert.Contains("503", line, StringComparison.Ordinal);
        Assert.Contains("repo/social/drafts", line, StringComparison.Ordinal);
        Assert.DoesNotContain("secret comment text", line, StringComparison.Ordinal);
        Assert.DoesNotContain(AccountId.ToString(), line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recording_an_event_says_whether_this_call_stored_it(bool inserted)
    {
        var (repo, handler, _) = Build(_ => Json(new { inserted }));

        var result = await repo.RecordEventAsync(new EngagementEvent
        {
            Platform = SocialPlatforms.Facebook,
            PlatformEventId = "e1",
            PlatformAccountId = "123",
            Kind = EngagementKinds.CommentCreated,
            PlatformCommentId = "c1",
            OccurredAt = DateTime.UtcNow,
            ReceivedAt = DateTime.UtcNow,
        });

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(inserted, result.Value);
        Assert.Equal("/repo/social/events", handler.Requests.Single().PathAndQuery);
    }

    [Fact]
    public async Task Routes_and_queries_are_the_ones_GeekRepository_serves()
    {
        var (repo, handler, _) = Build(_ => Json(new List<object>()));
        var draft = Guid.NewGuid();

        await repo.ListDraftsAsync(TestTenant.Id, "pending", AccountId, 10);
        await repo.ListPostsAsync(TestTenant.Id, AccountId, 5);
        await repo.ListAuditAsync(TestTenant.Id, AccountId, 7);
        await repo.ListAuditAsync(TestTenant.Id, null, 7);
        await repo.ListEventsAsync(TestTenant.Id, TriageOutcomes.Untriaged, null, 50);
        await repo.ListEventsAsync(TestTenant.Id, TriageOutcomes.BlockedNoClearance, AccountId, 20);

        Assert.Equal(
            new[]
            {
                $"/repo/social/drafts?limit=10&status=pending&accountId={AccountId}",
                $"/repo/social/posts?accountId={AccountId}&limit=5",
                $"/repo/social/audit?limit=7&accountId={AccountId}",
                "/repo/social/audit?limit=7",
                "/repo/social/events?limit=50&triageState=untriaged",
                $"/repo/social/events?limit=20&triageState=blocked_no_clearance&accountId={AccountId}",
            },
            handler.Requests.Select(r => r.PathAndQuery).ToArray());

        var (post, postHandler, _) = Build(_ => Json(new { id = draft, status = "approved" }));
        await post.TransitionDraftAsync(TestTenant.Id, draft, new TransitionReplyDraftCommand { From = ReplyDraftStatuses.Pending, To = ReplyDraftStatuses.Approved, At = new DateTime(2026, 11, 9, 15, 0, 0, DateTimeKind.Utc) });
        var sent = postHandler.Requests.Single();
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal($"/repo/social/drafts/{draft}/transition", sent.PathAndQuery);
        using var json = JsonDocument.Parse(sent.Body!);
        Assert.Equal("pending", json.RootElement.GetProperty("from").GetString());
        Assert.Equal("approved", json.RootElement.GetProperty("to").GetString());
        Assert.EndsWith("Z", json.RootElement.GetProperty("at").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_kept_failure_names_its_tenant_in_the_header_only_and_one_for_no_tenant_sends_none()
    {
        var at = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);
        var (repo, handler, _) = Build(_ => Json(new { id = Guid.NewGuid(), step = "load the account", code = "store_unavailable", occurredAt = at }));

        Assert.True((await repo.RecordStepFailureAsync(new RecordSocialStepFailureCommand
        {
            TenantId = TestTenant.Id, Step = "load the account", Code = SocialFailureCodes.StoreUnavailable, At = at,
        })).IsSuccess);
        Assert.True((await repo.RecordStepFailureAsync(new RecordSocialStepFailureCommand
        {
            Step = "purge expired text", Code = SocialFailureCodes.StoreUnavailable, At = at,
        })).IsSuccess);

        Assert.All(handler.Requests, r => Assert.Equal((HttpMethod.Post, "/repo/social/status/failures"), (r.Method, r.PathAndQuery)));
        Assert.Equal(new[] { TestTenant.Id.ToString(), null }, handler.TenantHeaders);
        foreach (var request in handler.Requests)
        {
            using var json = JsonDocument.Parse(request.Body!);
            var named = json.RootElement.TryGetProperty("tenantId", out var tenant) && tenant.ValueKind != JsonValueKind.Null;
            Assert.False(named, "the body never names a tenant; only the header does");
        }
    }

    [Fact]
    public async Task A_tenant_status_is_read_for_that_tenant_and_comes_back_as_the_model()
    {
        var (repo, handler, _) = Build(_ => Json(new
        {
            comments = new { undecided = 1, replyNeeded = 2, noReplyNeeded = 0, blockedNoClearance = 4, failed = 0 },
            drafts = new { pending = 3, approved = 0, sending = 0, sent = 5, failed = 0, rejected = 0 },
            failures = new[] { new { id = Guid.NewGuid(), tenantId = (Guid?)null, step = "purge expired text", code = "store_unavailable", occurredAt = DateTime.UtcNow } },
        }));

        var read = await repo.GetTenantStatusAsync(TestTenant.Id, 50);

        Assert.True(read.IsSuccess);
        Assert.Equal((2, 4, 3, 5), (read.Value!.Comments.ReplyNeeded, read.Value.Comments.BlockedNoClearance, read.Value.Drafts.Pending, read.Value.Drafts.Sent));
        Assert.Null(Assert.Single(read.Value.Failures).TenantId);
        var sent = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Get, "/repo/social/status?failureLimit=50"), (sent.Method, sent.PathAndQuery));
        Assert.Equal(TestTenant.Id.ToString(), Assert.Single(handler.TenantHeaders));
    }

    [Fact]
    public async Task A_triage_outcome_is_posted_to_the_event_and_a_lost_race_is_a_conflict()
    {
        var eventId = Guid.NewGuid();
        var (repo, handler, _) = Build(_ => Json(new { id = eventId, triageOutcome = "reply_needed" }));

        var recorded = await repo.RecordTriageOutcomeAsync(TestTenant.Id, eventId, new RecordTriageOutcomeCommand { Outcome = TriageOutcomes.ReplyNeeded, At = new DateTime(2026, 11, 9, 15, 0, 0, DateTimeKind.Utc) });

        Assert.True(recorded.IsSuccess, recorded.Error);
        Assert.Equal(TriageOutcomes.ReplyNeeded, recorded.Value!.TriageOutcome);
        var sent = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal($"/repo/social/events/{eventId}/triage", sent.PathAndQuery);
        using var json = JsonDocument.Parse(sent.Body!);
        Assert.Equal("reply_needed", json.RootElement.GetProperty("outcome").GetString());

        var (loser, _, _) = Build(_ => Text(HttpStatusCode.Conflict, "The event's triage is already reply_needed."));
        var lost = await loser.RecordTriageOutcomeAsync(TestTenant.Id, eventId, new RecordTriageOutcomeCommand { Outcome = TriageOutcomes.NoReplyNeeded, At = DateTime.UtcNow });
        Assert.Equal(SocialFailureCodes.Conflict, lost.ErrorCode);
    }

    [Fact]
    public async Task A_refused_draft_travels_with_the_rules_it_broke()
    {
        var (repo, handler, _) = Build(_ => Json(new { id = Guid.NewGuid(), status = "rejected", reviewRefusal = new[] { ReviewRules.EmDash } }));

        var created = await repo.CreateDraftAsync(TestTenant.Id, new CreateReplyDraftCommand
        {
            EngagementEventId = Guid.NewGuid(),
            Category = ReplyCategories.Question,
            DraftText = "Thanks, that is a good point.",
            ReviewRefusal = new List<string> { ReviewRules.EmDash },
        });

        Assert.True(created.IsSuccess, created.Error);
        Assert.Equal(new[] { ReviewRules.EmDash }, created.Value!.ReviewRefusal);
        using var json = JsonDocument.Parse(handler.Requests.Single().Body!);
        Assert.Equal("em_dash", json.RootElement.GetProperty("reviewRefusal")[0].GetString());
    }

    [Fact]
    public async Task A_stored_credential_travels_as_bytes_and_comes_back_as_bytes()
    {
        var cipher = new byte[] { 9, 8, 7 };
        var (repo, _, _) = Build(_ => Json(new { accountId = AccountId, token = new { cipher = Convert.ToBase64String(cipher), iv = Convert.ToBase64String(new byte[12]), tag = Convert.ToBase64String(new byte[16]), expiresAt = (DateTime?)null } }));

        var result = await repo.GetCredentialAsync(TestTenant.Id, AccountId);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(cipher, result.Value!.Token.Cipher);
        Assert.Equal(12, result.Value.Token.Iv.Length);
        Assert.Equal(16, result.Value.Token.Tag.Length);
    }

    [Fact]
    public async Task Held_post_calls_go_to_the_routes_GeekRepository_serves_and_only_the_tenants_own_carry_the_tenant()
    {
        var held = Guid.NewGuid();
        var target = Guid.NewGuid();
        var (repo, handler, _) = Build(_ => Json(new { id = held, status = "queued", targets = new List<object>() }));
        var at = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

        await repo.HoldPostAsync(TestTenant.Id, new HoldPostCommand { ActorUserId = "u", Text = "t", PublishAt = at, At = at });
        await repo.CancelHeldPostAsync(TestTenant.Id, held, new HeldPostAtCommand { At = at });
        await repo.ClaimHeldPostAsync(held, new HeldPostAtCommand { At = at });
        await repo.RecordHeldTargetOutcomeAsync(held, target, new RecordHeldTargetOutcomeCommand { Status = SocialHeldTargetStatuses.Processing, At = at });
        await repo.FinishHeldPostAsync(held, new FinishHeldPostCommand { Status = SocialHeldPostStatuses.Failed, At = at });
        await repo.FailStaleHeldPostsAsync(new FailStaleHeldPostsCommand { ClaimedBefore = at, At = at });

        Assert.Equal(
            new[]
            {
                (HttpMethod.Post, "/repo/social/held-posts"),
                (HttpMethod.Post, $"/repo/social/held-posts/{held}/cancel"),
                (HttpMethod.Post, $"/repo/social/held-posts/{held}/claim"),
                (HttpMethod.Put, $"/repo/social/held-posts/{held}/targets/{target}"),
                (HttpMethod.Post, $"/repo/social/held-posts/{held}/finish"),
                (HttpMethod.Post, "/repo/social/held-posts/fail-stale"),
            },
            handler.Requests.Select(r => (r.Method, r.PathAndQuery)).ToArray());
        // Hold and cancel are a tenant's own; claim, outcome, finish and stale recovery are platform operations with no tenant.
        Assert.Equal(new string?[] { TestTenant.Id.ToString(), TestTenant.Id.ToString(), null, null, null, null }, handler.TenantHeaders.ToArray());
    }

    [Fact]
    public async Task A_post_listing_comes_back_with_its_targets_and_the_queued_listing_carries_no_tenant()
    {
        var held = Guid.NewGuid();
        var account = Guid.NewGuid();
        var (repo, handler, _) = Build(_ => Json(new List<object>
        {
            new
            {
                id = held, status = "queued", text = "Hi", publishAt = "2026-12-01T12:00:00Z",
                targets = new[] { new { id = Guid.NewGuid(), heldPostId = held, accountId = account, platform = "facebook", kind = "text", status = "queued" } },
            },
        }));

        var queued = await repo.ListQueuedHeldPostsAsync();
        var listed = await repo.ListHeldPostsAsync(TestTenant.Id, 20);

        Assert.True(queued.IsSuccess, queued.Error);
        var post = Assert.Single(listed.Value!);
        Assert.Equal(held, post.Id);
        Assert.Equal(account, Assert.Single(post.Targets).AccountId);
        Assert.Equal(new[] { "/repo/social/held-posts/queued", "/repo/social/held-posts?limit=20" }, handler.Requests.Select(r => r.PathAndQuery).ToArray());
        Assert.Equal(new string?[] { null, TestTenant.Id.ToString() }, handler.TenantHeaders.ToArray());
    }

    [Fact]
    public async Task A_cancel_that_lost_to_the_timer_is_a_conflict_the_caller_reads_not_a_failure_of_the_store()
    {
        var (repo, _, log) = Build(_ => Text(HttpStatusCode.Conflict, "The post is processing; only a queued post can be cancelled."));

        var result = await repo.CancelHeldPostAsync(TestTenant.Id, Guid.NewGuid(), new HeldPostAtCommand { At = DateTime.UtcNow });

        Assert.Equal(SocialFailureCodes.Conflict, result.ErrorCode);
        Assert.Contains("processing", result.Error);
        Assert.Empty(log.Lines);
    }

    [Fact]
    public async Task A_down_store_is_never_an_empty_list_of_queued_posts()
    {
        var (repo, _, _) = Build(_ => Text(HttpStatusCode.ServiceUnavailable, "The social store failed."));

        var queued = await repo.ListQueuedHeldPostsAsync();

        Assert.False(queued.IsSuccess);
        Assert.Equal(SocialFailureCodes.StoreUnavailable, queued.ErrorCode);
        Assert.Null(queued.Value);
    }

    [Fact]
    public async Task A_cancelled_call_is_a_cancellation_not_a_store_failure()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var (repo, _, _) = Build(_ => Json(new { }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repo.GetAccountAsync(TestTenant.Id, AccountId, cts.Token));
    }
}

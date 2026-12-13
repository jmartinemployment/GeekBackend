using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.Auth;
using GeekAPI.Controllers.Video;
using GeekAPI.HttpClients;
using GeekAPI.Services.Video;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Controllers.Video;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Video;
using GeekRepository.Infrastructure.Video;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Video;

/// <summary>
/// Track P4.2 &amp; P4.3: Per-tenant render quota enforcement, fair multi-tenant round-robin dispatch
/// migration verification, Standard Webhooks HMAC-SHA256 signing, CloudEvents 1.0 payload building,
/// fail-safe render completion outbox enqueue, and event-driven outbox delivery with backoff/dead-letter.
/// </summary>
public sealed class VideoQuotaAndBillingTests
{
    private const string TestWebhookSecret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";

    private static readonly Guid OwnerUser = Guid.Parse("11111111-0000-0000-0000-000000000401");
    private static readonly Guid EditorUser = Guid.Parse("22222222-0000-0000-0000-000000000405");
    private static readonly Guid GuestUser = Guid.Parse("22222222-0000-0000-0000-000000000402");
    private static readonly Guid DemoUser = Guid.Parse("33333333-0000-0000-0000-000000000403");
    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000040a");
    private static readonly Guid WorkspaceDemo = Guid.Parse("dddddddd-0000-0000-0000-00000000040d");

    private static DbContextOptions<VideoDbContext> InMemoryOptions(string dbName) =>
        new DbContextOptionsBuilder<VideoDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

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

    private static ClaimsPrincipal PrincipalFor(Guid userId) => new(
        new ClaimsIdentity([new Claim("sub", userId.ToString("D")), new Claim("scope", VideoAuthConstants.ManageScope)], "Bearer"));

    // ----- P4.2: Repository Quota Enforcement -----

    [Fact]
    public async Task EnqueueJob_enforces_maxConcurrentJobs_and_cancel_or_complete_frees_slot()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var workspace = Guid.NewGuid();
        var tenant = VideoTenant.For(workspace);

        await using var db = new VideoDbContext(InMemoryOptions(dbName), tenant);
        var projects = new VideoProjectsRepoController(db, tenant);
        var jobs = new VideoJobsRepoController(db, tenant);

        var projectId = Assert.IsType<VideoProjectDto>(Assert.IsType<CreatedResult>(
            await projects.CreateProject(new CreateVideoProjectCommand(VideoSourceTypes.Script, "Quota Concurrency Test"), CancellationToken.None)).Value).Id;

        // Default quota is 2 concurrent jobs.
        var initialUsage = Assert.IsType<TenantRenderUsageDto>(Assert.IsType<OkObjectResult>(
            await jobs.GetQuota(CancellationToken.None)).Value);
        Assert.Equal(2, initialUsage.MaxConcurrentJobs);
        Assert.Equal(20, initialUsage.DailyRenderLimit);
        Assert.Equal(200, initialUsage.MonthlyRenderLimit);
        Assert.Equal(0, initialUsage.ActiveJobs);
        Assert.Null(initialUsage.QuotaUpdatedAt);

        // Enqueue 2 concurrent jobs -> both succeed.
        var job1 = Assert.IsType<RenderJobDto>(Assert.IsType<CreatedResult>(await jobs.EnqueueJob(
            new EnqueueRenderJobCommand(projectId, RenderJobTypes.LongForm, new RenderSpecDto(Guid.Empty, workspace, projectId, null, RenderJobTypes.LongForm)),
            CancellationToken.None)).Value);
        var job2 = Assert.IsType<RenderJobDto>(Assert.IsType<CreatedResult>(await jobs.EnqueueJob(
            new EnqueueRenderJobCommand(projectId, RenderJobTypes.LongForm, new RenderSpecDto(Guid.Empty, workspace, projectId, null, RenderJobTypes.LongForm)),
            CancellationToken.None)).Value);

        // 3rd concurrent job -> 429 rate_limited naming concurrent limit.
        var rejected = Assert.IsType<ObjectResult>(await jobs.EnqueueJob(
            new EnqueueRenderJobCommand(projectId, RenderJobTypes.LongForm, new RenderSpecDto(Guid.Empty, workspace, projectId, null, RenderJobTypes.LongForm)),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status429TooManyRequests, rejected.StatusCode);
        var refusal = Assert.IsType<VideoRefusal>(rejected.Value);
        Assert.Equal(VideoFailureCodes.RateLimited, refusal.Code);
        Assert.Contains("Concurrent render limit", refusal.Message, StringComparison.OrdinalIgnoreCase);

        // Cancelling job1 frees its concurrency slot AND excludes it from daily/monthly render counts.
        Assert.IsType<OkObjectResult>(await jobs.CancelJob(job1.Id, CancellationToken.None));

        var usageAfterCancel = Assert.IsType<TenantRenderUsageDto>(Assert.IsType<OkObjectResult>(
            await jobs.GetQuota(CancellationToken.None)).Value);
        Assert.Equal(1, usageAfterCancel.ActiveJobs);
        Assert.Equal(1, usageAfterCancel.RendersToday);

        // Next job succeeds now that a slot is free.
        var job3 = Assert.IsType<RenderJobDto>(Assert.IsType<CreatedResult>(await jobs.EnqueueJob(
            new EnqueueRenderJobCommand(projectId, RenderJobTypes.LongForm, new RenderSpecDto(Guid.Empty, workspace, projectId, null, RenderJobTypes.LongForm)),
            CancellationToken.None)).Value);

        // Completing job2 frees another concurrency slot.
        var job2Row = await db.RenderJobs.SingleAsync(x => x.Id == job2.Id);
        job2Row.Status = RenderJobStatuses.Ready;
        job2Row.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var job4 = Assert.IsType<RenderJobDto>(Assert.IsType<CreatedResult>(await jobs.EnqueueJob(
            new EnqueueRenderJobCommand(projectId, RenderJobTypes.LongForm, new RenderSpecDto(Guid.Empty, workspace, projectId, null, RenderJobTypes.LongForm)),
            CancellationToken.None)).Value);
        Assert.NotEqual(job3.Id, job4.Id);
    }

    [Fact]
    public async Task EnqueueJob_enforces_dailyRenderLimit_and_monthlyRenderLimit()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var workspace = Guid.NewGuid();
        var tenant = VideoTenant.For(workspace);

        await using var db = new VideoDbContext(InMemoryOptions(dbName), tenant);
        var projects = new VideoProjectsRepoController(db, tenant);
        var jobs = new VideoJobsRepoController(db, tenant);

        var projectId = Assert.IsType<VideoProjectDto>(Assert.IsType<CreatedResult>(
            await projects.CreateProject(new CreateVideoProjectCommand(VideoSourceTypes.Script, "Daily & Monthly Quota Test"), CancellationToken.None)).Value).Id;

        // Set dailyRenderLimit = 1, maxConcurrentJobs = 5, monthlyRenderLimit = 10.
        var updatedDaily = Assert.IsType<TenantRenderQuotaDto>(Assert.IsType<OkObjectResult>(
            await jobs.UpsertQuota(new UpsertTenantRenderQuotaCommand(MaxConcurrentJobs: 5, DailyRenderLimit: 1, MonthlyRenderLimit: 10), CancellationToken.None)).Value);
        Assert.Equal(1, updatedDaily.DailyRenderLimit);

        // Seed 1 completed render created today.
        db.RenderJobs.Add(new RenderJobRow
        {
            Id = Guid.NewGuid(),
            VideoProjectId = projectId,
            JobType = RenderJobTypes.LongForm,
            RenderSpecJson = "{}",
            Status = RenderJobStatuses.Ready,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        // Attempting another job today hits daily limit -> 429 rate_limited.
        var dailyRejected = Assert.IsType<ObjectResult>(await jobs.EnqueueJob(
            new EnqueueRenderJobCommand(projectId, RenderJobTypes.LongForm, new RenderSpecDto(Guid.Empty, workspace, projectId, null, RenderJobTypes.LongForm)),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status429TooManyRequests, dailyRejected.StatusCode);
        var dailyRefusal = Assert.IsType<VideoRefusal>(dailyRejected.Value);
        Assert.Equal(VideoFailureCodes.RateLimited, dailyRefusal.Code);
        Assert.Contains("Daily render limit", dailyRefusal.Message, StringComparison.OrdinalIgnoreCase);

        // Now raise daily limit to 10 but cap monthly limit at 1.
        Assert.IsType<OkObjectResult>(await jobs.UpsertQuota(
            new UpsertTenantRenderQuotaCommand(MaxConcurrentJobs: 5, DailyRenderLimit: 10, MonthlyRenderLimit: 1),
            CancellationToken.None));

        var monthlyRejected = Assert.IsType<ObjectResult>(await jobs.EnqueueJob(
            new EnqueueRenderJobCommand(projectId, RenderJobTypes.LongForm, new RenderSpecDto(Guid.Empty, workspace, projectId, null, RenderJobTypes.LongForm)),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status429TooManyRequests, monthlyRejected.StatusCode);
        var monthlyRefusal = Assert.IsType<VideoRefusal>(monthlyRejected.Value);
        Assert.Equal(VideoFailureCodes.RateLimited, monthlyRefusal.Code);
        Assert.Contains("Monthly render limit", monthlyRefusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Api_quota_endpoints_enforce_rbac_validation_and_demo_refusal()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 14, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryQuotaAndOutboxRepo(clock);
        var workspaces = new StubWorkspaceStore();

        VideoProjectsController BuildController(Guid userId) => new(repo, workspaces, members: workspaces, clock: clock)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = PrincipalFor(userId) } },
        };

        // Owner can read usage and update quota.
        var ownerCtrl = BuildController(OwnerUser);
        var getRes = Assert.IsType<OkObjectResult>(await ownerCtrl.GetQuota(CancellationToken.None));
        var usage = Assert.IsType<TenantRenderUsageDto>(getRes.Value);
        Assert.Equal(VideoQuotaRules.DefaultMaxConcurrentJobs, usage.MaxConcurrentJobs);

        var putRes = Assert.IsType<OkObjectResult>(await ownerCtrl.UpsertQuota(
            new UpsertTenantRenderQuotaCommand(MaxConcurrentJobs: 4, DailyRenderLimit: 50, MonthlyRenderLimit: 500),
            CancellationToken.None));
        var saved = Assert.IsType<TenantRenderQuotaDto>(putRes.Value);
        Assert.Equal(4, saved.MaxConcurrentJobs);
        Assert.Equal(50, saved.DailyRenderLimit);
        Assert.Equal(500, saved.MonthlyRenderLimit);

        // Out-of-range quota returns 400 invalid_request.
        var badRes = Assert.IsType<ObjectResult>(await ownerCtrl.UpsertQuota(
            new UpsertTenantRenderQuotaCommand(MaxConcurrentJobs: 99, DailyRenderLimit: 50, MonthlyRenderLimit: 500),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status400BadRequest, badRes.StatusCode);

        // Editor can view quota (ViewRunsAndDrafts) but cannot update it (ManageBrandBrain -> 403).
        var editorCtrl = BuildController(EditorUser);
        Assert.IsType<OkObjectResult>(await editorCtrl.GetQuota(CancellationToken.None));
        var editorPut = Assert.IsType<ObjectResult>(await editorCtrl.UpsertQuota(
            new UpsertTenantRenderQuotaCommand(MaxConcurrentJobs: 3, DailyRenderLimit: 30, MonthlyRenderLimit: 300),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, editorPut.StatusCode);

        // ClientGuest is refused 403 on both GET and PUT.
        var guestCtrl = BuildController(GuestUser);
        var guestGet = Assert.IsType<ObjectResult>(await guestCtrl.GetQuota(CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, guestGet.StatusCode);
        var guestPut = Assert.IsType<ObjectResult>(await guestCtrl.UpsertQuota(
            new UpsertTenantRenderQuotaCommand(MaxConcurrentJobs: 3, DailyRenderLimit: 30, MonthlyRenderLimit: 300),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, guestPut.StatusCode);

        // Demo workspace refuses PUT /api/geek-video/quota with 403 demo_preview_only.
        var demoCtrl = BuildController(DemoUser);
        var demoPut = Assert.IsType<ObjectResult>(await demoCtrl.UpsertQuota(
            new UpsertTenantRenderQuotaCommand(MaxConcurrentJobs: 5, DailyRenderLimit: 50, MonthlyRenderLimit: 500),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, demoPut.StatusCode);
        var demoJson = JsonSerializer.Serialize(demoPut.Value);
        Assert.Contains(VideoFailureCodes.DemoPreviewOnly, demoJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenderJobService_prechecks_quota_and_returns_rate_limited_before_enqueuing()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 14, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryQuotaAndOutboxRepo(clock);
        var projectId = repo.SeedProjectWithStoryboard(WorkspaceA);
        repo.UsageOverride = new TenantRenderUsageDto(
            WorkspaceA,
            ActiveJobs: 2,
            RendersToday: 2,
            RendersThisMonth: 2,
            MaxConcurrentJobs: 2,
            DailyRenderLimit: 20,
            MonthlyRenderLimit: 200,
            QuotaUpdatedAt: clock.GetUtcNow());

        var service = new VideoRenderJobService(repo, clock: clock);
        var result = await service.EnqueueLongFormRenderAsync(WorkspaceA, projectId, isDemo: false);

        Assert.False(result.IsSuccess);
        Assert.Equal(VideoFailureCodes.RateLimited, result.ErrorCode);
        Assert.Contains("Concurrent render limit", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(repo.Jobs);
    }

    [Fact]
    public async Task HttpVideoRepository_propagates_429_rate_limited_refusal_cleanly()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { code = VideoFailureCodes.RateLimited, message = "Daily render limit reached." }),
                Encoding.UTF8,
                "application/json"),
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://repo.internal/") };
        var client = new HttpVideoRepository(http, NullLogger<HttpVideoRepository>.Instance);

        var res = await client.EnqueueRenderJobAsync(
            WorkspaceA,
            new EnqueueRenderJobCommand(
                Guid.NewGuid(),
                RenderJobTypes.LongForm,
                new RenderSpecDto(Guid.Empty, WorkspaceA, Guid.NewGuid(), null, RenderJobTypes.LongForm)));

        Assert.False(res.IsSuccess);
        Assert.Equal(VideoFailureCodes.RateLimited, res.ErrorCode);
        Assert.Equal("Daily render limit reached.", res.Error);
    }

    [Theory]
    [InlineData("/repo/video/quota", null, StatusCodes.Status400BadRequest, false)]
    [InlineData("/repo/video/billing-outbox/enqueue", null, StatusCodes.Status200OK, true)]
    [InlineData("/repo/video/billing-outbox/claim", null, StatusCodes.Status200OK, true)]
    [InlineData("/repo/video/billing-outbox/next-attempt", null, StatusCodes.Status200OK, true)]
    public async Task Middleware_enforces_workspace_on_quota_and_allows_cross_workspace_billing_outbox(
        string path,
        string? headerValue,
        int expectedStatus,
        bool shouldInvokeNext)
    {
        var nextCalled = false;
        var middleware = new VideoTenantMiddleware(ctx =>
        {
            nextCalled = true;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Path = path;
        if (headerValue is not null)
            context.Request.Headers[VideoTenantMiddleware.Header] = headerValue;

        var tenant = new VideoTenant();
        await using var db = new VideoDbContext(InMemoryOptions(Guid.NewGuid().ToString("N")), tenant);
        await middleware.InvokeAsync(context, tenant, db);

        Assert.Equal(expectedStatus, context.Response.StatusCode);
        Assert.Equal(shouldInvokeNext, nextCalled);
    }

    // ----- SQL Migration 0186 Verification -----

    [Fact]
    public void Migration_0186_enforces_rls_unique_render_job_security_definer_and_fair_round_robin_dispatch()
    {
        var sqlPath = Path.Combine(RepoRoot, "GeekRepository", "Migrations", "Sql", "0186_geek_video_quotas_and_billing_outbox.sql");
        var raw = File.ReadAllText(sqlPath);
        var sql = Regex.Replace(raw, @"--[^\n]*", string.Empty);
        var normalized = Regex.Replace(sql, @"\s+", " ");
        normalized = Regex.Replace(normalized, @"\(\s+", "(");
        normalized = Regex.Replace(normalized, @"\s+\)", ")");

        // Tables, bounds, idempotency, partial index
        Assert.Contains("CREATE TABLE IF NOT EXISTS geek_video.tenant_render_quotas", normalized, StringComparison.Ordinal);
        Assert.Contains("CHECK (max_concurrent_jobs BETWEEN 1 AND 50)", normalized, StringComparison.Ordinal);
        Assert.Contains("CHECK (daily_render_limit BETWEEN 1 AND 5000)", normalized, StringComparison.Ordinal);
        Assert.Contains("CHECK (monthly_render_limit BETWEEN 1 AND 100000)", normalized, StringComparison.Ordinal);

        Assert.Contains("CREATE TABLE IF NOT EXISTS geek_video.billing_outbox_events", normalized, StringComparison.Ordinal);
        Assert.Contains("UNIQUE (render_job_id)", normalized, StringComparison.Ordinal);
        Assert.Contains("CHECK (status IN ('pending', 'delivered', 'dead_letter'))", normalized, StringComparison.Ordinal);
        Assert.Contains("CREATE INDEX IF NOT EXISTS ix_billing_outbox_pending ON geek_video.billing_outbox_events (next_attempt_at ASC, created_at ASC) WHERE status = 'pending'", normalized, StringComparison.Ordinal);

        // Strict FORCE ROW LEVEL SECURITY + tenant_isolation policy + grants
        Assert.Contains("ENABLE ROW LEVEL SECURITY", sql, StringComparison.Ordinal);
        Assert.Contains("FORCE ROW LEVEL SECURITY", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE POLICY tenant_isolation ON geek_video.", sql, StringComparison.Ordinal);
        Assert.Contains("'tenant_render_quotas'", sql, StringComparison.Ordinal);
        Assert.Contains("'billing_outbox_events'", sql, StringComparison.Ordinal);
        Assert.Contains("GRANT SELECT, INSERT, UPDATE, DELETE ON geek_video.%I TO geek_video_app", sql, StringComparison.Ordinal);

        // Fair multi-tenant round-robin claim_next_render_job
        var claimStart = normalized.IndexOf("CREATE OR REPLACE FUNCTION geek_video.claim_next_render_job(p_worker_id text, p_lease_seconds integer)", StringComparison.Ordinal);
        Assert.True(claimStart >= 0, "Missing fair claim_next_render_job function.");
        var claimEnd = normalized.IndexOf("$$;", claimStart, StringComparison.Ordinal);
        var claimBody = normalized[claimStart..(claimEnd + 3)];
        Assert.Contains("RETURNS SETOF geek_video.render_jobs", claimBody, StringComparison.Ordinal);
        Assert.Contains("SECURITY DEFINER", claimBody, StringComparison.Ordinal);
        Assert.Contains("SET search_path = pg_catalog, geek_video", claimBody, StringComparison.Ordinal);
        Assert.Contains("coalesce(ac.active_count, 0) < coalesce(q.max_concurrent_jobs, 2)", claimBody, StringComparison.Ordinal);
        Assert.Contains("ORDER BY coalesce(ac.active_count, 0) ASC, coalesce(ls.last_claimed_at, 'epoch'::timestamptz) ASC, rj.created_at ASC, rj.id ASC", claimBody, StringComparison.Ordinal);
        Assert.Contains("FOR UPDATE OF rj SKIP LOCKED LIMIT 1", claimBody, StringComparison.Ordinal);

        // Narrow SECURITY DEFINER outbox functions
        var outboxFunctions = new[]
        {
            ("enqueue_billing_outbox_event(p_id uuid, p_workspace_id uuid, p_render_job_id uuid, p_event_type text, p_subject text, p_payload_json jsonb)", "enqueue_billing_outbox_event(uuid, uuid, uuid, text, text, jsonb)"),
            ("claim_pending_billing_outbox_events(p_limit integer, p_lease_seconds integer)", "claim_pending_billing_outbox_events(integer, integer)"),
            ("mark_billing_outbox_delivered(p_event_id uuid)", "mark_billing_outbox_delivered(uuid)"),
            ("mark_billing_outbox_failed(p_event_id uuid, p_error text, p_next_attempt_at timestamptz, p_dead_letter boolean)", "mark_billing_outbox_failed(uuid, text, timestamptz, boolean)"),
        };

        foreach (var (sig, grantSig) in outboxFunctions)
        {
            var start = normalized.IndexOf($"CREATE OR REPLACE FUNCTION geek_video.{sig}", StringComparison.Ordinal);
            Assert.True(start >= 0, $"Missing function {sig}");
            var end = normalized.IndexOf("$$;", start, StringComparison.Ordinal);
            var body = normalized[start..(end + 3)];
            Assert.Contains("SECURITY DEFINER", body, StringComparison.Ordinal);
            Assert.Contains("SET search_path = pg_catalog, geek_video", body, StringComparison.Ordinal);
            Assert.Contains($"REVOKE ALL ON FUNCTION geek_video.{grantSig} FROM PUBLIC", normalized, StringComparison.Ordinal);
            Assert.Contains($"GRANT EXECUTE ON FUNCTION geek_video.{grantSig} TO geek_video_app", normalized, StringComparison.Ordinal);
        }

        Assert.Contains("ON CONFLICT (render_job_id) DO NOTHING", normalized, StringComparison.Ordinal);
        Assert.Contains("FOR UPDATE SKIP LOCKED", normalized, StringComparison.Ordinal);
    }

    // ----- P4.3: Standard Webhooks Signer & CloudEvents 1.0 Builder -----

    [Fact]
    public void VideoWebhookSigner_signs_and_verifies_standard_webhooks_format()
    {
        var webhookId = "7a1d8b50-1234-4a5b-8c9d-0123456789ab";
        var timestamp = "1750000000";
        var body = "{\"specversion\":\"1.0\",\"type\":\"geek.video.render.completed.v1\"}";

        var signature = VideoWebhookSigner.Sign(TestWebhookSecret, webhookId, timestamp, body);
        Assert.StartsWith("v1,", signature, StringComparison.Ordinal);

        // Matches raw Standard Webhooks HMAC-SHA256 formula exactly.
        var key = Convert.FromBase64String(TestWebhookSecret["whsec_".Length..]);
        var expected = "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{webhookId}.{timestamp}.{body}")));
        Assert.Equal(expected, signature);

        // Valid round-trip & rotated multi-signature header.
        Assert.True(VideoWebhookSigner.Verify(TestWebhookSecret, webhookId, timestamp, body, signature));
        Assert.True(VideoWebhookSigner.Verify(TestWebhookSecret, webhookId, timestamp, body, $"v1,AAAA {signature}"));

        // Wrong secret, body, id, timestamp, or missing whsec_ prefix rejected.
        var otherSecret = "whsec_" + Convert.ToBase64String(new byte[24]);
        Assert.False(VideoWebhookSigner.Verify(otherSecret, webhookId, timestamp, body, signature));
        Assert.False(VideoWebhookSigner.Verify(TestWebhookSecret, webhookId, timestamp, body + " ", signature));
        Assert.False(VideoWebhookSigner.Verify(TestWebhookSecret, "other-id", timestamp, body, signature));
        Assert.False(VideoWebhookSigner.Verify(TestWebhookSecret, webhookId, "1750000001", body, signature));
        Assert.False(VideoWebhookSigner.Verify("not_prefixed_secret", webhookId, timestamp, body, signature));
        Assert.Throws<ArgumentException>(() => VideoWebhookSigner.Sign("missing_prefix", webhookId, timestamp, body));
    }

    [Fact]
    public void VideoAccountingEventBuilder_emits_valid_cloudevents_1_0_envelope_and_billable_seconds()
    {
        var jobId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var shortId = Guid.NewGuid();
        var outputMediaId = Guid.NewGuid();
        var completedAt = new DateTimeOffset(2026, 6, 15, 18, 30, 0, TimeSpan.Zero);

        var job = new RenderJobDto(
            Id: jobId,
            WorkspaceId: WorkspaceA,
            VideoProjectId: projectId,
            VideoShortId: shortId,
            JobType: RenderJobTypes.ShortRepurpose,
            RenderSpec: new RenderSpecDto(jobId, WorkspaceA, projectId, shortId, RenderJobTypes.ShortRepurpose),
            Status: RenderJobStatuses.Ready,
            ProgressPct: 100,
            WorkerId: "vps-worker-1",
            LeaseExpiresAt: null,
            LocalProjectPath: "/data/projects/1",
            OutputMediaId: outputMediaId,
            ThumbnailMediaId: null,
            ErrorMessage: null,
            CreatedAt: completedAt.AddMinutes(-1),
            UpdatedAt: completedAt,
            CompletedAt: completedAt);

        var built = VideoAccountingEventBuilder.BuildRenderCompleted(job, durationMs: 42_150, completedAtUtc: completedAt);
        Assert.Equal(jobId, built.EventId);
        Assert.Equal(WorkspaceA, built.WorkspaceId);
        Assert.Equal(jobId, built.RenderJobId);
        Assert.Equal("geek.video.render.completed.v1", built.EventType);
        Assert.Equal($"workspace/{WorkspaceA:D}/render-job/{jobId:D}", built.Subject);

        using var doc = JsonDocument.Parse(built.PayloadJson);
        var root = doc.RootElement;
        Assert.Equal("1.0", root.GetProperty("specversion").GetString());
        Assert.Equal(jobId.ToString("D"), root.GetProperty("id").GetString());
        Assert.Equal("https://geek-video.geekatyourspot.com", root.GetProperty("source").GetString());
        Assert.Equal("geek.video.render.completed.v1", root.GetProperty("type").GetString());
        Assert.Equal($"workspace/{WorkspaceA:D}/render-job/{jobId:D}", root.GetProperty("subject").GetString());
        Assert.Equal("application/json", root.GetProperty("datacontenttype").GetString());
        Assert.Equal(completedAt, root.GetProperty("time").GetDateTimeOffset());

        var data = root.GetProperty("data");
        Assert.Equal(WorkspaceA, data.GetProperty("workspaceId").GetGuid());
        Assert.Equal(jobId, data.GetProperty("renderJobId").GetGuid());
        Assert.Equal(projectId, data.GetProperty("videoProjectId").GetGuid());
        Assert.Equal(shortId, data.GetProperty("videoShortId").GetGuid());
        Assert.Equal(RenderJobTypes.ShortRepurpose, data.GetProperty("jobType").GetString());
        Assert.Equal(42_150, data.GetProperty("durationMs").GetInt32());
        Assert.Equal(43, data.GetProperty("billableSeconds").GetInt32());
        Assert.Equal(outputMediaId, data.GetProperty("outputMediaId").GetGuid());

        // Minimum billable seconds is 1 even for zero/null duration.
        var zeroDuration = VideoAccountingEventBuilder.BuildRenderCompleted(job, durationMs: null, completedAtUtc: completedAt);
        using var zeroDoc = JsonDocument.Parse(zeroDuration.PayloadJson);
        Assert.Equal(0, zeroDoc.RootElement.GetProperty("data").GetProperty("durationMs").GetInt32());
        Assert.Equal(1, zeroDoc.RootElement.GetProperty("data").GetProperty("billableSeconds").GetInt32());
    }

    [Fact]
    public void VideoAccountingWebhookOptions_validates_secret_prefix_and_reads_configuration()
    {
        var unconfigured = VideoAccountingWebhookOptions.FromConfiguration(new ConfigurationBuilder().Build(), _ => null);
        Assert.False(unconfigured.IsConfigured);
        Assert.Equal(8, unconfigured.MaxAttempts);

        var badSecret = VideoAccountingWebhookOptions.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GeekVideo:AccountingWebhook:Url"] = "https://accounting.example.com/webhooks/video",
                ["GeekVideo:AccountingWebhook:Secret"] = "not-whsec",
            }).Build(),
            _ => null);
        Assert.False(badSecret.IsConfigured);

        var configured = VideoAccountingWebhookOptions.FromConfiguration(
            null,
            key => key switch
            {
                VideoAccountingWebhookOptions.UrlEnv => "https://accounting.example.com/webhooks/video",
                VideoAccountingWebhookOptions.SecretEnv => TestWebhookSecret,
                VideoAccountingWebhookOptions.MaxAttemptsEnv => "5",
                _ => null,
            });
        Assert.True(configured.IsConfigured);
        Assert.Equal(new Uri("https://accounting.example.com/webhooks/video"), configured.WebhookUrl);
        Assert.Equal(5, configured.MaxAttempts);
    }

    // ----- P4.3: CompleteJobAsync Billing Outbox Hook (Idempotent, Demo-Skipping, Fail-Safe) -----

    [Fact]
    public async Task CompleteJobAsync_enqueues_billing_outbox_idempotently_skips_demo_and_is_fail_safe()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 16, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryQuotaAndOutboxRepo(clock);
        var workspaces = new StubWorkspaceStore();
        var signal = new VideoBillingOutboxSignal();
        var service = new VideoRenderJobService(repo, workspaces: workspaces, clock: clock, billingOutboxSignal: signal);

        // 1. Paying workspace render completion enqueues billing outbox event & signals dispatcher.
        var jobA = repo.SeedClaimedJob(WorkspaceA, "worker-1");
        var completedA = await service.CompleteJobAsync(
            jobA.Id,
            new CompleteRenderJobCommand("worker-1", Guid.NewGuid(), DurationMs: 65_200));
        Assert.True(completedA.IsSuccess);
        Assert.Single(repo.OutboxEvents);
        Assert.Equal(jobA.Id, repo.OutboxEvents[jobA.Id].RenderJobId);

        // Signal was notified (WaitAsync returns immediately).
        using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await signal.WaitAsync(TimeSpan.FromMilliseconds(50), waitCts.Token);

        // Duplicate outbox enqueue for same render_job_id is idempotent.
        var dupCmd = VideoAccountingEventBuilder.BuildRenderCompleted(completedA.Value!, 65_200, clock.GetUtcNow());
        var dupResult = await repo.EnqueueBillingOutboxEventAsync(dupCmd);
        Assert.True(dupResult.IsSuccess);
        Assert.Single(repo.OutboxEvents);

        // 2. Demo workspace completion skips billing outbox.
        var demoJob = repo.SeedClaimedJob(WorkspaceDemo, "worker-1");
        var completedDemo = await service.CompleteJobAsync(
            demoJob.Id,
            new CompleteRenderJobCommand("worker-1", Guid.NewGuid(), DurationMs: 12_000));
        Assert.True(completedDemo.IsSuccess);
        Assert.DoesNotContain(demoJob.Id, repo.OutboxEvents.Keys);

        // 3. Outbox StoreUnavailable never fails render completion.
        repo.OutboxEnqueueFailureCode = VideoFailureCodes.StoreUnavailable;
        var jobFailSafe1 = repo.SeedClaimedJob(WorkspaceA, "worker-1");
        var resFailSafe1 = await service.CompleteJobAsync(
            jobFailSafe1.Id,
            new CompleteRenderJobCommand("worker-1", Guid.NewGuid(), DurationMs: 15_000));
        Assert.True(resFailSafe1.IsSuccess);
        Assert.Equal(RenderJobStatuses.Ready, resFailSafe1.Value!.Status);

        // 4. Outbox exception never fails render completion.
        repo.OutboxEnqueueFailureCode = null;
        repo.ThrowOnOutboxEnqueue = true;
        var jobFailSafe2 = repo.SeedClaimedJob(WorkspaceA, "worker-1");
        var resFailSafe2 = await service.CompleteJobAsync(
            jobFailSafe2.Id,
            new CompleteRenderJobCommand("worker-1", Guid.NewGuid(), DurationMs: 15_000));
        Assert.True(resFailSafe2.IsSuccess);
        Assert.Equal(RenderJobStatuses.Ready, resFailSafe2.Value!.Status);
    }

    // ----- P4.3: VideoBillingOutboxDispatcher Delivery, Retry Backoff & Dead-Letter -----

    [Fact]
    public async Task Dispatcher_delivers_signed_cloudevents_retries_with_backoff_and_dead_letters_at_max_attempts()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 19, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryQuotaAndOutboxRepo(clock);
        var signal = new VideoBillingOutboxSignal();

        var deliveredRequests = new List<(string? ContentType, string? Id, string? Timestamp, string? Signature, string Body)>();
        var responseStatus = HttpStatusCode.OK;

        var handler = new StubHttpHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            req.Headers.TryGetValues("webhook-id", out var ids);
            req.Headers.TryGetValues("webhook-timestamp", out var timestamps);
            req.Headers.TryGetValues("webhook-signature", out var signatures);
            deliveredRequests.Add((
                req.Content.Headers.ContentType?.ToString(),
                ids?.FirstOrDefault(),
                timestamps?.FirstOrDefault(),
                signatures?.FirstOrDefault(),
                body));
            return new HttpResponseMessage(responseStatus);
        });

        var options = new VideoAccountingWebhookOptions(
            WebhookUrl: new Uri("https://accounting.example.com/webhooks/geek-video"),
            WebhookSecret: TestWebhookSecret,
            MaxAttempts: 3);

        var services = new ServiceCollection();
        services.AddSingleton<IVideoRepositoryClient>(repo);
        using var provider = services.BuildServiceProvider();
        var httpFactory = new SingleHandlerHttpClientFactory(handler);

        var dispatcher = new VideoBillingOutboxDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpFactory,
            options,
            signal,
            clock,
            NullLogger<VideoBillingOutboxDispatcher>.Instance);

        // 1. Happy path: 200 OK -> signed CloudEvents POST + marked delivered.
        var job1 = repo.SeedClaimedJob(WorkspaceA, "worker-1");
        await repo.EnqueueBillingOutboxEventAsync(
            VideoAccountingEventBuilder.BuildRenderCompleted(job1 with { OutputMediaId = Guid.NewGuid() }, 30_000, clock.GetUtcNow()));

        var batch1 = await dispatcher.ProcessPendingOnceAsync();
        Assert.Equal(1, batch1.DeliveredCount);
        Assert.Equal(0, batch1.FailedCount);
        Assert.Null(batch1.NextRetryDelay);
        Assert.Equal(BillingOutboxStatuses.Delivered, repo.OutboxEvents[job1.Id].Status);
        Assert.NotNull(repo.OutboxEvents[job1.Id].DeliveredAt);

        var sent = Assert.Single(deliveredRequests);
        Assert.Equal("application/cloudevents+json; charset=utf-8", sent.ContentType);
        Assert.Equal(job1.Id.ToString("D"), sent.Id);
        Assert.Equal(clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), sent.Timestamp);
        Assert.True(VideoWebhookSigner.Verify(TestWebhookSecret, sent.Id!, sent.Timestamp!, sent.Body, sent.Signature!));

        // 2. Transient 503 -> exponential backoff (15s, 30s) then dead_letter at attempt 3.
        responseStatus = HttpStatusCode.ServiceUnavailable;
        var job2 = repo.SeedClaimedJob(WorkspaceA, "worker-1");
        await repo.EnqueueBillingOutboxEventAsync(
            VideoAccountingEventBuilder.BuildRenderCompleted(job2 with { OutputMediaId = Guid.NewGuid() }, 10_000, clock.GetUtcNow()));

        // Attempt 1 -> pending, backoff 15s
        var fail1 = await dispatcher.ProcessPendingOnceAsync();
        Assert.Equal(1, fail1.FailedCount);
        Assert.Equal(0, fail1.DeadLetteredCount);
        Assert.Equal(TimeSpan.FromSeconds(15), fail1.NextRetryDelay);
        Assert.Equal(BillingOutboxStatuses.Pending, repo.OutboxEvents[job2.Id].Status);
        Assert.Equal(1, repo.OutboxEvents[job2.Id].Attempts);

        // Advance 15s -> Attempt 2 -> pending, backoff 30s
        clock.Advance(TimeSpan.FromSeconds(15));
        var fail2 = await dispatcher.ProcessPendingOnceAsync();
        Assert.Equal(1, fail2.FailedCount);
        Assert.Equal(TimeSpan.FromSeconds(30), fail2.NextRetryDelay);
        Assert.Equal(BillingOutboxStatuses.Pending, repo.OutboxEvents[job2.Id].Status);
        Assert.Equal(2, repo.OutboxEvents[job2.Id].Attempts);

        // Advance 30s -> Attempt 3 (reaches MaxAttempts = 3) -> dead_letter!
        clock.Advance(TimeSpan.FromSeconds(30));
        var fail3 = await dispatcher.ProcessPendingOnceAsync();
        Assert.Equal(0, fail3.FailedCount);
        Assert.Equal(1, fail3.DeadLetteredCount);
        Assert.Null(fail3.NextRetryDelay);
        Assert.Equal(BillingOutboxStatuses.DeadLetter, repo.OutboxEvents[job2.Id].Status);
        Assert.Equal(3, repo.OutboxEvents[job2.Id].Attempts);
        Assert.Contains("503", repo.OutboxEvents[job2.Id].LastError, StringComparison.Ordinal);

        // Verify backoff cap at 1 hour.
        Assert.Equal(TimeSpan.FromSeconds(15), VideoBillingOutboxDispatcher.ComputeBackoffDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(30), VideoBillingOutboxDispatcher.ComputeBackoffDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(60), VideoBillingOutboxDispatcher.ComputeBackoffDelay(3));
        Assert.Equal(TimeSpan.FromHours(1), VideoBillingOutboxDispatcher.ComputeBackoffDelay(12));
    }

    [Fact]
    public async Task Dispatcher_is_clean_noop_when_unconfigured()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 19, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryQuotaAndOutboxRepo(clock);
        var signal = new VideoBillingOutboxSignal();
        var httpCalls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            httpCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var services = new ServiceCollection();
        services.AddSingleton<IVideoRepositoryClient>(repo);
        using var provider = services.BuildServiceProvider();

        var dispatcher = new VideoBillingOutboxDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new SingleHandlerHttpClientFactory(handler),
            VideoAccountingWebhookOptions.Empty,
            signal,
            clock);

        var result = await dispatcher.ProcessPendingOnceAsync();
        Assert.Equal(BillingOutboxBatchResult.Idle, result);
        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task VideoJobsRepoController_billing_outbox_endpoints_handle_idempotency_claim_deliver_and_fail()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var tenant = new VideoTenant(); // Cross-workspace path has no active workspace header.

        await using var db = new VideoDbContext(InMemoryOptions(dbName), tenant);
        var controller = new VideoJobsRepoController(db, tenant);

        var jobId = Guid.NewGuid();
        var cmd = new EnqueueBillingOutboxEventCommand(
            WorkspaceA,
            jobId,
            VideoAccountingEventBuilder.RenderCompletedEventType,
            $"workspace/{WorkspaceA:D}/render-job/{jobId:D}",
            "{\"specversion\":\"1.0\"}",
            EventId: jobId);

        // First enqueue inserts; second enqueue for same render_job_id returns existing row idempotently.
        var first = Assert.IsType<VideoBillingOutboxEventDto>(Assert.IsType<OkObjectResult>(
            await controller.EnqueueBillingOutbox(cmd, CancellationToken.None)).Value);
        var duplicate = Assert.IsType<VideoBillingOutboxEventDto>(Assert.IsType<OkObjectResult>(
            await controller.EnqueueBillingOutbox(cmd with { EventId = Guid.NewGuid() }, CancellationToken.None)).Value);
        Assert.Equal(first.Id, duplicate.Id);
        Assert.Equal(1, await db.BillingOutboxEvents.IgnoreQueryFilters().CountAsync());

        // Claim bumps lease so an immediate second claim returns empty.
        var claimed1 = Assert.IsType<List<VideoBillingOutboxEventDto>>(Assert.IsType<OkObjectResult>(
            await controller.ClaimBillingOutbox(new ClaimPendingBillingOutboxCommand(10, 60), CancellationToken.None)).Value);
        Assert.Single(claimed1);

        var claimed2 = Assert.IsType<List<VideoBillingOutboxEventDto>>(Assert.IsType<OkObjectResult>(
            await controller.ClaimBillingOutbox(new ClaimPendingBillingOutboxCommand(10, 60), CancellationToken.None)).Value);
        Assert.Empty(claimed2);

        // Failure increments attempts and schedules retry; dead_letter transitions status; delivered marks delivered.
        var failed = Assert.IsType<VideoBillingOutboxEventDto>(Assert.IsType<OkObjectResult>(
            await controller.MarkBillingOutboxFailed(first.Id, new MarkBillingOutboxFailedCommand("HTTP 503", DateTimeOffset.UtcNow.AddSeconds(30), DeadLetter: false), CancellationToken.None)).Value);
        Assert.Equal(1, failed.Attempts);
        Assert.Equal(BillingOutboxStatuses.Pending, failed.Status);

        var delivered = Assert.IsType<VideoBillingOutboxEventDto>(Assert.IsType<OkObjectResult>(
            await controller.MarkBillingOutboxDelivered(first.Id, CancellationToken.None)).Value);
        Assert.Equal(BillingOutboxStatuses.Delivered, delivered.Status);
        Assert.NotNull(delivered.DeliveredAt);
        Assert.Null(delivered.LastError);

        // Next-attempt endpoint returns null once no pending rows remain.
        var nextAfterDelivered = Assert.IsType<BillingOutboxNextAttemptDto>(Assert.IsType<OkObjectResult>(
            await controller.GetNextBillingOutboxAttempt(CancellationToken.None)).Value);
        Assert.Null(nextAfterDelivered.NextAttemptAt);
    }

    [Fact]
    public async Task Dispatcher_preserves_pending_retry_schedule_across_preempting_events_startup_recovery_and_clean_shutdown()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 20, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryQuotaAndOutboxRepo(clock);
        var signal = new VideoBillingOutboxSignal();

        var failFirstJobId = Guid.Empty;
        var deliveredCount = 0;
        var deliverySignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new StubHttpHandler(req =>
        {
            req.Headers.TryGetValues("webhook-id", out var ids);
            var id = ids?.FirstOrDefault();
            if (failFirstJobId != Guid.Empty && string.Equals(id, failFirstJobId.ToString("D"), StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            Interlocked.Increment(ref deliveredCount);
            deliverySignal.TrySetResult();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var options = new VideoAccountingWebhookOptions(
            WebhookUrl: new Uri("https://accounting.example.com/webhooks/geek-video"),
            WebhookSecret: TestWebhookSecret,
            MaxAttempts: 5);

        var services = new ServiceCollection();
        services.AddSingleton<IVideoRepositoryClient>(repo);
        using var provider = services.BuildServiceProvider();

        var dispatcher = new VideoBillingOutboxDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new SingleHandlerHttpClientFactory(handler),
            options,
            signal,
            clock,
            NullLogger<VideoBillingOutboxDispatcher>.Instance);

        // 1. Event E1 fails at T=0 -> next_attempt_at = T+15s.
        var job1 = repo.SeedClaimedJob(WorkspaceA, "worker-1");
        failFirstJobId = job1.Id;
        await repo.EnqueueBillingOutboxEventAsync(
            VideoAccountingEventBuilder.BuildRenderCompleted(job1 with { OutputMediaId = Guid.NewGuid() }, 10_000, clock.GetUtcNow()));

        var batch1 = await dispatcher.ProcessPendingOnceAsync();
        Assert.Equal(1, batch1.FailedCount);
        Assert.Equal(TimeSpan.FromSeconds(15), batch1.NextRetryDelay);

        // At T=2s, Event E2 arrives and succeeds (preempting sleep). NextRetryDelay MUST still schedule E1 at T+15s (13s left).
        clock.Advance(TimeSpan.FromSeconds(2));
        var job2 = repo.SeedClaimedJob(WorkspaceA, "worker-1");
        await repo.EnqueueBillingOutboxEventAsync(
            VideoAccountingEventBuilder.BuildRenderCompleted(job2 with { OutputMediaId = Guid.NewGuid() }, 20_000, clock.GetUtcNow()));

        var batch2 = await dispatcher.ProcessPendingOnceAsync();
        Assert.Equal(1, batch2.DeliveredCount);
        Assert.Equal(0, batch2.FailedCount);
        Assert.Equal(TimeSpan.FromSeconds(13), batch2.NextRetryDelay);

        // 2. Startup recovery: 0 due events, but E1 is pending in the future (now + 13s) -> returns 13s, NOT null.
        var startupBatch = await dispatcher.ProcessPendingOnceAsync();
        Assert.Equal(0, startupBatch.ProcessedCount);
        Assert.Equal(TimeSpan.FromSeconds(13), startupBatch.NextRetryDelay);

        // 3. Transient failure querying next-attempt falls back cleanly instead of stranding retries.
        repo.NextAttemptFailureCode = VideoFailureCodes.StoreUnavailable;
        var transientFallback = await dispatcher.ProcessPendingOnceAsync();
        Assert.Equal(TimeSpan.FromSeconds(15), transientFallback.NextRetryDelay);
        repo.NextAttemptFailureCode = null;

        // Clear E1 by letting it succeed at T=15s -> queue empty -> NextRetryDelay becomes null (zero idle polling).
        failFirstJobId = Guid.Empty;
        clock.Advance(TimeSpan.FromSeconds(13));
        var clearedBatch = await dispatcher.ProcessPendingOnceAsync();
        Assert.Equal(1, clearedBatch.DeliveredCount);
        Assert.Null(clearedBatch.NextRetryDelay);

        // 4. ExecuteAsync wakes on signal.Notify(), delivers E3, and shuts down cleanly on CancellationToken.
        deliverySignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            var job3 = repo.SeedClaimedJob(WorkspaceA, "worker-1");
            await repo.EnqueueBillingOutboxEventAsync(
                VideoAccountingEventBuilder.BuildRenderCompleted(job3 with { OutputMediaId = Guid.NewGuid() }, 5_000, clock.GetUtcNow()));
            signal.Notify();

            using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await deliverySignal.Task.WaitAsync(waitCts.Token);
            Assert.True(Volatile.Read(ref deliveredCount) >= 3);
        }
        finally
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await dispatcher.StopAsync(stopCts.Token);
        }
    }

    [Fact]
    public void Migration_0187_and_EnqueueJob_advisory_lock_guard_quota_races_and_outbox_schedule()
    {
        // Verify forward SQL migration 0187
        var sqlPath = Path.Combine(RepoRoot, "GeekRepository", "Migrations", "Sql", "0187_geek_video_billing_outbox_next_attempt.sql");
        var sql = Regex.Replace(File.ReadAllText(sqlPath), @"--[^\n]*", string.Empty);
        var normalized = Regex.Replace(sql, @"\s+", " ");
        normalized = Regex.Replace(normalized, @"\(\s+", "(");
        normalized = Regex.Replace(normalized, @"\s+\)", ")");

        Assert.Contains("CREATE OR REPLACE FUNCTION geek_video.get_next_billing_outbox_attempt_at()", normalized, StringComparison.Ordinal);
        Assert.Contains("RETURNS timestamptz", normalized, StringComparison.Ordinal);
        Assert.Contains("SECURITY DEFINER", normalized, StringComparison.Ordinal);
        Assert.Contains("SET search_path = pg_catalog, geek_video", normalized, StringComparison.Ordinal);
        Assert.Contains("SELECT min(next_attempt_at) FROM geek_video.billing_outbox_events WHERE status = 'pending'", normalized, StringComparison.Ordinal);
        Assert.Contains("REVOKE ALL ON FUNCTION geek_video.get_next_billing_outbox_attempt_at() FROM PUBLIC", normalized, StringComparison.Ordinal);
        Assert.Contains("GRANT EXECUTE ON FUNCTION geek_video.get_next_billing_outbox_attempt_at() TO geek_video_app", normalized, StringComparison.Ordinal);

        // Verify VideoJobsRepoController.EnqueueJob acquires per-workspace pg_advisory_xact_lock BEFORE ComputeRenderUsageAsync
        var controllerPath = Path.Combine(RepoRoot, "GeekRepository", "Controllers", "Video", "VideoJobsRepoController.cs");
        var controllerSource = File.ReadAllText(controllerPath);
        var enqueueStart = controllerSource.IndexOf("public async Task<IActionResult> EnqueueJob(", StringComparison.Ordinal);
        Assert.True(enqueueStart >= 0, "EnqueueJob method not found.");
        var enqueueEnd = controllerSource.IndexOf("public async Task<IActionResult> ListJobs(", enqueueStart, StringComparison.Ordinal);
        Assert.True(enqueueEnd > enqueueStart);
        var enqueueBody = controllerSource[enqueueStart..enqueueEnd];

        var lockPos = enqueueBody.IndexOf("pg_advisory_xact_lock(hashtextextended(", StringComparison.Ordinal);
        var usagePos = enqueueBody.IndexOf("ComputeRenderUsageAsync(", StringComparison.Ordinal);
        Assert.True(lockPos >= 0, "EnqueueJob must acquire pg_advisory_xact_lock on relational databases.");
        Assert.True(usagePos > lockPos, "pg_advisory_xact_lock must run BEFORE ComputeRenderUsageAsync.");
    }

    // ----- Test Doubles -----

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubWorkspaceStore : IWorkspaceStore, IWorkspaceMemberStore
    {
        private static readonly Workspace AlphaWs = new(WorkspaceA, OwnerUser, "Alpha Studio", 10_000_000_000, DateTimeOffset.UnixEpoch, false);
        private static readonly Workspace DemoWs = new(WorkspaceDemo, DemoUser, "Demo Studio", StoreLimits.DefaultStorageQuotaBytes, DateTimeOffset.UnixEpoch, true);

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(ownerUserId switch
            {
                _ when ownerUserId == OwnerUser => Result<Workspace>.Success(AlphaWs),
                _ when ownerUserId == DemoUser => Result<Workspace>.Success(DemoWs),
                _ => Result<Workspace>.Failure("Not found.", StoreFailureCodes.NotFound),
            });

        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default)
        {
            if (userId == OwnerUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, OwnerUser, WorkspaceRoles.Owner, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == EditorUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, EditorUser, WorkspaceRoles.Editor, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == GuestUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, GuestUser, WorkspaceRoles.ClientGuest, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == DemoUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(DemoWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceDemo, DemoUser, WorkspaceRoles.Owner, DemoUser, DateTimeOffset.UnixEpoch))));
            return Task.FromResult(Result<WorkspaceMembership>.Failure("Not found.", StoreFailureCodes.NotFound));
        }

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(workspaceId switch
            {
                _ when workspaceId == WorkspaceA => Result<Workspace>.Success(AlphaWs),
                _ when workspaceId == WorkspaceDemo => Result<Workspace>.Success(DemoWs),
                _ => Result<Workspace>.Failure("Not found.", StoreFailureCodes.NotFound),
            });

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class InMemoryQuotaAndOutboxRepo(TimeProvider clock) : IVideoRepositoryClient
    {
        public Dictionary<Guid, VideoProjectDto> Projects { get; } = new();
        public Dictionary<Guid, VideoStoryboardDto> Storyboards { get; } = new();
        public Dictionary<Guid, RenderJobDto> Jobs { get; } = new();
        public Dictionary<Guid, TenantRenderQuotaDto> Quotas { get; } = new();
        public Dictionary<Guid, VideoBillingOutboxEventDto> OutboxEvents { get; } = new();

        public TenantRenderUsageDto? UsageOverride { get; set; }
        public string? OutboxEnqueueFailureCode { get; set; }
        public string? NextAttemptFailureCode { get; set; }
        public bool ThrowOnOutboxEnqueue { get; set; }

        public Guid SeedProjectWithStoryboard(Guid workspaceId)
        {
            var projectId = Guid.NewGuid();
            var now = clock.GetUtcNow();
            Projects[projectId] = new VideoProjectDto(
                projectId, workspaceId, VideoSourceTypes.Script, null, null, null, "Test Video",
                VideoContentAngles.ToolOverview, VideoProjectStatuses.StoryboardReady, 1,
                null, null, null, null, null, null, null, OwnerUser, now, now);
            Storyboards[projectId] = new VideoStoryboardDto(
                Guid.NewGuid(), workspaceId, projectId, "Clean Storyboard", "Helpful explanation for small businesses.",
                ["video"], VideoBrandRules.DefaultVoiceId, VideoBrandRules.DefaultCanvasColor, VideoAspectRatios.Landscape16x9,
                VideoBrandRules.DefaultFps,
                [new VideoSceneDto("scene-1", "Intro", "Welcome small businesses to a clear walkthrough.", VideoVisualPresets.LogoIntro)],
                GuardrailReportDto.Empty, 1, now);
            return projectId;
        }

        public RenderJobDto SeedClaimedJob(Guid workspaceId, string workerId)
        {
            var projectId = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            var now = clock.GetUtcNow();
            var job = new RenderJobDto(
                jobId, workspaceId, projectId, null, RenderJobTypes.LongForm,
                new RenderSpecDto(jobId, workspaceId, projectId, null, RenderJobTypes.LongForm),
                RenderJobStatuses.Claimed, 50, workerId, now.AddMinutes(3),
                null, null, null, null, now.AddMinutes(-1), now, null);
            Jobs[jobId] = job;
            return job;
        }

        public Task<Result<TenantRenderUsageDto>> GetRenderQuotaUsageAsync(Guid workspaceId, CancellationToken ct = default)
        {
            if (UsageOverride is not null && UsageOverride.WorkspaceId == workspaceId)
                return Task.FromResult(Result<TenantRenderUsageDto>.Success(UsageOverride));

            Quotas.TryGetValue(workspaceId, out var q);
            var active = Jobs.Values.Count(j => j.WorkspaceId == workspaceId && !RenderJobStatuses.IsTerminal(j.Status));
            return Task.FromResult(Result<TenantRenderUsageDto>.Success(new TenantRenderUsageDto(
                workspaceId,
                active,
                active,
                active,
                q?.MaxConcurrentJobs ?? VideoQuotaRules.DefaultMaxConcurrentJobs,
                q?.DailyRenderLimit ?? VideoQuotaRules.DefaultDailyRenderLimit,
                q?.MonthlyRenderLimit ?? VideoQuotaRules.DefaultMonthlyRenderLimit,
                q?.UpdatedAt)));
        }

        public Task<Result<TenantRenderQuotaDto>> UpsertRenderQuotaAsync(Guid workspaceId, UpsertTenantRenderQuotaCommand command, CancellationToken ct = default)
        {
            var dto = new TenantRenderQuotaDto(workspaceId, command.MaxConcurrentJobs, command.DailyRenderLimit, command.MonthlyRenderLimit, clock.GetUtcNow());
            Quotas[workspaceId] = dto;
            return Task.FromResult(Result<TenantRenderQuotaDto>.Success(dto));
        }

        public Task<Result<VideoBillingOutboxEventDto>> EnqueueBillingOutboxEventAsync(EnqueueBillingOutboxEventCommand command, CancellationToken ct = default)
        {
            if (ThrowOnOutboxEnqueue)
                throw new InvalidOperationException("Simulated outbox failure.");
            if (OutboxEnqueueFailureCode is not null)
                return Task.FromResult(Result<VideoBillingOutboxEventDto>.Failure("Outbox unavailable.", OutboxEnqueueFailureCode));

            if (OutboxEvents.TryGetValue(command.RenderJobId, out var existing))
                return Task.FromResult(Result<VideoBillingOutboxEventDto>.Success(existing));

            var now = clock.GetUtcNow();
            var created = new VideoBillingOutboxEventDto(
                command.EventId ?? Guid.NewGuid(),
                command.WorkspaceId,
                command.RenderJobId,
                command.EventType,
                command.Subject,
                command.PayloadJson,
                BillingOutboxStatuses.Pending,
                0,
                now,
                null,
                null,
                now,
                now);
            OutboxEvents[command.RenderJobId] = created;
            return Task.FromResult(Result<VideoBillingOutboxEventDto>.Success(created));
        }

        public Task<Result<IReadOnlyList<VideoBillingOutboxEventDto>>> ClaimPendingBillingOutboxEventsAsync(ClaimPendingBillingOutboxCommand command, CancellationToken ct = default)
        {
            var now = clock.GetUtcNow();
            var claimed = OutboxEvents.Values
                .Where(e => e.Status == BillingOutboxStatuses.Pending && e.NextAttemptAt <= now)
                .OrderBy(e => e.NextAttemptAt)
                .ThenBy(e => e.CreatedAt)
                .Take(command.Limit)
                .ToList();

            var updated = new List<VideoBillingOutboxEventDto>(claimed.Count);
            foreach (var ev in claimed)
            {
                var leased = ev with { NextAttemptAt = now.AddSeconds(command.LeaseSeconds), UpdatedAt = now };
                OutboxEvents[ev.RenderJobId] = leased;
                updated.Add(leased);
            }

            return Task.FromResult(Result<IReadOnlyList<VideoBillingOutboxEventDto>>.Success(updated));
        }

        public Task<Result<VideoBillingOutboxEventDto>> MarkBillingOutboxDeliveredAsync(Guid eventId, CancellationToken ct = default)
        {
            var found = OutboxEvents.Values.FirstOrDefault(e => e.Id == eventId);
            if (found is null)
                return Task.FromResult(Result<VideoBillingOutboxEventDto>.Failure("Not found.", VideoFailureCodes.NotFound));

            var now = clock.GetUtcNow();
            var delivered = found with { Status = BillingOutboxStatuses.Delivered, DeliveredAt = now, LastError = null, UpdatedAt = now };
            OutboxEvents[found.RenderJobId] = delivered;
            return Task.FromResult(Result<VideoBillingOutboxEventDto>.Success(delivered));
        }

        public Task<Result<VideoBillingOutboxEventDto>> MarkBillingOutboxFailedAsync(Guid eventId, MarkBillingOutboxFailedCommand command, CancellationToken ct = default)
        {
            var found = OutboxEvents.Values.FirstOrDefault(e => e.Id == eventId);
            if (found is null)
                return Task.FromResult(Result<VideoBillingOutboxEventDto>.Failure("Not found.", VideoFailureCodes.NotFound));

            var now = clock.GetUtcNow();
            var failed = found with
            {
                Attempts = found.Attempts + 1,
                LastError = command.Error,
                Status = command.DeadLetter ? BillingOutboxStatuses.DeadLetter : BillingOutboxStatuses.Pending,
                NextAttemptAt = command.DeadLetter ? found.NextAttemptAt : command.NextAttemptAt,
                UpdatedAt = now,
            };
            OutboxEvents[found.RenderJobId] = failed;
            return Task.FromResult(Result<VideoBillingOutboxEventDto>.Success(failed));
        }

        public Task<Result<DateTimeOffset?>> GetNextBillingOutboxAttemptAtAsync(CancellationToken ct = default)
        {
            if (NextAttemptFailureCode is not null)
                return Task.FromResult(Result<DateTimeOffset?>.Failure("Outbox unavailable.", NextAttemptFailureCode));

            var next = OutboxEvents.Values
                .Where(e => e.Status == BillingOutboxStatuses.Pending)
                .Select(e => (DateTimeOffset?)e.NextAttemptAt)
                .Min();
            return Task.FromResult(Result<DateTimeOffset?>.Success(next));
        }

        public Task<Result<TenantBrandDto>> GetBrandAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<TenantBrandDto>.Failure("Not found.", VideoFailureCodes.NotFound));

        public Task<Result<VideoProjectDto>> GetProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Projects.TryGetValue(projectId, out var p) && p.WorkspaceId == workspaceId
                ? Result<VideoProjectDto>.Success(p)
                : Result<VideoProjectDto>.Failure("Not found.", VideoFailureCodes.NotFound));

        public Task<Result<VideoStoryboardDto>> GetStoryboardAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Storyboards.TryGetValue(projectId, out var s) && s.WorkspaceId == workspaceId
                ? Result<VideoStoryboardDto>.Success(s)
                : Result<VideoStoryboardDto>.Failure("Not found.", VideoFailureCodes.NotFound));

        public Task<Result<RenderJobDto>> EnqueueRenderJobAsync(Guid workspaceId, EnqueueRenderJobCommand command, CancellationToken ct = default)
        {
            var now = clock.GetUtcNow();
            var jobId = command.JobId ?? Guid.NewGuid();
            var dto = new RenderJobDto(
                jobId, workspaceId, command.VideoProjectId, command.VideoShortId, command.JobType,
                command.RenderSpec, RenderJobStatuses.Queued, 0, null, null, command.LocalProjectPath,
                null, null, null, now, now, null);
            Jobs[jobId] = dto;
            return Task.FromResult(Result<RenderJobDto>.Success(dto));
        }

        public Task<Result<RenderJobDto>> CompleteRenderJobAsync(Guid jobId, CompleteRenderJobCommand command, CancellationToken ct = default)
        {
            if (!Jobs.TryGetValue(jobId, out var job))
                return Task.FromResult(Result<RenderJobDto>.Failure("Not found.", VideoFailureCodes.NotFound));
            var now = clock.GetUtcNow();
            var done = job with
            {
                Status = RenderJobStatuses.Ready,
                ProgressPct = 100,
                OutputMediaId = command.OutputMediaId,
                ThumbnailMediaId = command.ThumbnailMediaId ?? job.ThumbnailMediaId,
                LocalProjectPath = command.LocalProjectPath ?? job.LocalProjectPath,
                LeaseExpiresAt = null,
                CompletedAt = now,
                UpdatedAt = now,
            };
            Jobs[jobId] = done;
            return Task.FromResult(Result<RenderJobDto>.Success(done));
        }

        public Task<Result<TenantBrandDto>> UpsertBrandAsync(Guid workspaceId, UpsertTenantBrandCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<PublicTenantThemeDto>> ResolveBrandByHostAsync(string host, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VideoProjectDto>>> ListProjectsAsync(Guid workspaceId, string? status = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoProjectDto>> CreateProjectAsync(Guid workspaceId, CreateVideoProjectCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoProjectDto>> UpdateProjectAsync(Guid workspaceId, Guid projectId, UpdateVideoProjectCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoProjectDto>> SetProjectYouTubeAsync(Guid workspaceId, Guid projectId, SetVideoProjectYouTubeCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoStoryboardDto>> UpsertStoryboardAsync(Guid workspaceId, Guid projectId, UpsertVideoStoryboardCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VideoShortDto>>> ListShortsAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoShortDto>> GetShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoShortDto>> CreateShortAsync(Guid workspaceId, Guid projectId, CreateVideoShortCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoShortDto>> UpdateShortAsync(Guid workspaceId, Guid projectId, Guid shortId, UpdateVideoShortCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RenderJobDto>>> ListRenderJobsAsync(Guid workspaceId, Guid? projectId = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> GetRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> CancelRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto?>> ClaimNextRenderJobAsync(ClaimNextRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> ClaimRenderJobAsync(Guid jobId, ClaimRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> GetWorkerRenderJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> ExtendRenderJobLeaseAsync(Guid jobId, ExtendRenderJobLeaseCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> FailRenderJobAsync(Guid jobId, FailRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }
}

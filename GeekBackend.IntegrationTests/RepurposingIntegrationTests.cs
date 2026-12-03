extern alias GeekRepo;

using System.Text.Json;
using GeekApplication.Models.Repurposing;
using GeekRepo::GeekRepository.Infrastructure;
using GeekRepo::GeekRepository.Repositories.Repurposing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace GeekBackend.IntegrationTests;

/// <summary>
/// geek_repurposing against a real Postgres: a workflow starts at the step its source runs first; another tenant's workflow, log or
/// post answers not found; two claims of one workflow have one winner; a worker whose lease lapsed is refused every write and its
/// open logs are closed when the next worker claims; a media server report moves only a workflow waiting at that step; the drafts
/// and the completed state are written together; the database itself refuses a post pointing at another tenant's workflow; and a
/// file is referenced exactly while a workflow or an unpublished post needs it. Runs only with TEST_DATABASE_URL set; without a
/// database each test returns at once and proves nothing.
/// </summary>
public sealed class RepurposingIntegrationTests
{
    private static readonly JsonElement Input = JsonDocument.Parse("""{"brief":"input"}""").RootElement;
    private static readonly JsonElement Output = JsonDocument.Parse("""{"segments":[{"start_ms":0,"end_ms":1000,"text":"Hello."}]}""").RootElement;
    private static readonly JsonElement NoToolCalls = JsonDocument.Parse("[]").RootElement;
    private static readonly JsonElement Slides = JsonDocument.Parse("""[{"title":"One","lines":["A line."]}]""").RootElement;

    private static NpgsqlConnectionFactory Db() => new(IntegrationTestConfig.DatabaseUrl!);

    private static RepurposeWorkflowRepository Workflows() => new(Db(), NullLogger<RepurposeWorkflowRepository>.Instance);
    private static WorkflowStepLogRepository StepLogs() => new(Db(), NullLogger<WorkflowStepLogRepository>.Instance);
    private static HeldPostRepository HeldPosts() => new(Db(), NullLogger<HeldPostRepository>.Instance);
    private static RepurposingTenantRepository Tenants() => new(Db(), NullLogger<RepurposingTenantRepository>.Instance);
    private static RepurposingCtaRepository Ctas() => new(Db(), NullLogger<RepurposingCtaRepository>.Instance);

    private static string NewLock() => "worker-" + Guid.NewGuid().ToString("N")[..12];

    private static async Task<Guid> NewTenantAsync()
    {
        var created = await Tenants().CreateAsync(new CreateRepurposingTenantCommand(Guid.NewGuid(), "Repurposing test tenant"));
        Assert.True(created.IsSuccess, created.Error);
        return created.Value!.Id;
    }

    private static async Task<RepurposeWorkflow> NewTextWorkflowAsync(Guid tenant)
    {
        var created = await Workflows().CreateAsync(tenant, new CreateRepurposeWorkflowCommand(RepurposeSourceTypes.Text, null, null, null, "Some text to repurpose.", "A title"));
        Assert.True(created.IsSuccess, created.Error);
        return created.Value!;
    }

    private static async Task<(RepurposeWorkflow Workflow, string Lock)> ClaimedAsync(Guid tenant)
    {
        var workflow = await NewTextWorkflowAsync(tenant);
        var lockId = NewLock();
        var claim = await Workflows().ClaimAsync(workflow.Id, new ClaimWorkflowCommand(lockId, 90));
        Assert.True(claim.IsSuccess, claim.Error);
        Assert.Equal(WorkflowClaimOutcomes.Claimed, claim.Value!.Outcome);
        return (claim.Value.Workflow!, lockId);
    }

    /// <summary>Makes a workflow's lease lapse, as a worker that stopped renewing leaves it.</summary>
    private static async Task LapseAsync(Guid workflowId)
    {
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE geek_repurposing.repurpose_workflows SET locked_until = now() - interval '1 second' WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", workflowId);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task A_workflow_starts_at_the_step_its_source_runs_first_and_is_queued()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var tenant = await NewTenantAsync();

        var text = await NewTextWorkflowAsync(tenant);
        var video = await Workflows().CreateAsync(tenant, new(RepurposeSourceTypes.Video, null, null, Guid.NewGuid(), null, null));
        var project = await Workflows().CreateAsync(tenant, new(RepurposeSourceTypes.RagProject, Guid.NewGuid(), "An angle", null, null, null));

        Assert.Equal((RepurposeWorkflowStatuses.Queued, RepurposeWorkflowSteps.IngestionAgent), (text.Status, text.CurrentStep));
        Assert.Equal(RepurposeWorkflowSteps.VpsTranscription, video.Value!.CurrentStep);
        Assert.Equal(RepurposeWorkflowSteps.IngestionAgent, project.Value!.CurrentStep);
        Assert.Equal("An angle", project.Value.RagAngle);
        Assert.Null(project.Value.RagPageId);

        var page = Guid.NewGuid();
        var fromPage = await Workflows().CreateAsync(tenant, new(RepurposeSourceTypes.RagProject, Guid.NewGuid(), null, null, null, null, page));
        Assert.Equal((page, RepurposeWorkflowSteps.IngestionAgent), (fromPage.Value!.RagPageId!.Value, fromPage.Value.CurrentStep));
    }

    [Fact]
    public async Task Another_tenants_workflow_log_and_post_answer_not_found()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var owner = await NewTenantAsync();
        var stranger = await NewTenantAsync();
        var workflow = await NewTextWorkflowAsync(owner);

        Assert.Equal(RepurposingFailureCodes.NotFound, (await Workflows().GetAsync(stranger, workflow.Id)).ErrorCode);
        Assert.Equal(RepurposingFailureCodes.NotFound, (await StepLogs().ListAsync(stranger, workflow.Id, null, 50)).ErrorCode);
        Assert.DoesNotContain((await Workflows().ListAsync(stranger, 200)).Value!, w => w.Id == workflow.Id);
        Assert.Equal(RepurposingFailureCodes.NotFound, (await HeldPosts().GetAsync(stranger, Guid.NewGuid())).ErrorCode);
    }

    [Fact]
    public async Task Two_claims_of_one_workflow_have_one_winner_and_the_loser_learns_when_the_lease_lapses()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var workflow = await NewTextWorkflowAsync(await NewTenantAsync());

        var claims = await Task.WhenAll(
            Workflows().ClaimAsync(workflow.Id, new ClaimWorkflowCommand(NewLock(), 90)),
            Workflows().ClaimAsync(workflow.Id, new ClaimWorkflowCommand(NewLock(), 90)));

        Assert.All(claims, c => Assert.True(c.IsSuccess, c.Error));
        Assert.Single(claims, c => c.Value!.Outcome == WorkflowClaimOutcomes.Claimed);
        var lost = Assert.Single(claims, c => c.Value!.Outcome == WorkflowClaimOutcomes.Held);
        Assert.NotNull(lost.Value!.LockedUntil);
    }

    [Fact]
    public async Task A_worker_whose_lease_lapsed_is_refused_every_write_once_another_claims_and_its_open_logs_are_closed()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var (workflow, first) = await ClaimedAsync(await NewTenantAsync());
        var log = await StepLogs().StartAsync(workflow.Id, new(first, RepurposeWorkflowSteps.IngestionAgent, "source_brief_agent", 1, Input, null, null));
        Assert.True(log.IsSuccess, log.Error);

        await LapseAsync(workflow.Id);
        var second = NewLock();
        var reclaimed = await Workflows().ClaimAsync(workflow.Id, new ClaimWorkflowCommand(second, 90));
        Assert.Equal(WorkflowClaimOutcomes.Claimed, reclaimed.Value!.Outcome);

        Assert.Equal(RepurposingFailureCodes.LockLost, (await Workflows().RenewLockAsync(workflow.Id, new(first, 90))).ErrorCode);
        Assert.Equal(RepurposingFailureCodes.LockLost, (await Workflows().AdvanceAsync(workflow.Id, new(
            first, RepurposeWorkflowSteps.IngestionAgent, RepurposeWorkflowSteps.ParallelGeneration, 90, Input, null, null, null, null))).ErrorCode);
        Assert.Equal(RepurposingFailureCodes.LockLost, (await Workflows().FailAsync(workflow.Id, new(first, RepurposeWorkflowSteps.IngestionAgent, "late"))).ErrorCode);
        Assert.Equal(RepurposingFailureCodes.LockLost, (await StepLogs().StartAsync(workflow.Id, new(first, RepurposeWorkflowSteps.IngestionAgent, "source_brief_agent", 1, Input, null, null))).ErrorCode);

        var timeline = (await StepLogs().ListAsync(workflow.TenantId, workflow.Id, null, 50)).Value!;
        var closed = Assert.Single(timeline);
        Assert.Equal(WorkflowStepLogStatuses.Failed, closed.Status);
        Assert.StartsWith("Interrupted", closed.ErrorDetails);
        Assert.Equal(RepurposingFailureCodes.Conflict, (await StepLogs().FinishAsync(workflow.Id, log.Value!.Id, new(
            second, WorkflowStepLogStatuses.Succeeded, Output, NoToolCalls, null, null, null, 10, null))).ErrorCode);
    }

    [Fact]
    public async Task A_step_moves_forward_once_keeps_the_hold_and_a_released_workflow_is_claimable_at_once()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var (workflow, lockId) = await ClaimedAsync(await NewTenantAsync());

        var advanced = await Workflows().AdvanceAsync(workflow.Id, new(
            lockId, RepurposeWorkflowSteps.IngestionAgent, RepurposeWorkflowSteps.ParallelGeneration, 90, Input, null, null, null, null));
        Assert.True(advanced.IsSuccess, advanced.Error);
        Assert.Equal(RepurposeWorkflowStatuses.InProgress, advanced.Value!.Status);
        Assert.Equal("input", advanced.Value.ContentBrief!.Value.GetProperty("brief").GetString());

        var again = await Workflows().AdvanceAsync(workflow.Id, new(
            lockId, RepurposeWorkflowSteps.IngestionAgent, RepurposeWorkflowSteps.ParallelGeneration, 90, null, null, null, null, null));
        Assert.Equal(RepurposingFailureCodes.Conflict, again.ErrorCode);

        var released = await Workflows().ReleaseAsync(workflow.Id, new(lockId));
        Assert.Equal((RepurposeWorkflowStatuses.Queued, (string?)null), (released.Value!.Status, released.Value.WorkerLockId));
        var next = await Workflows().ClaimAsync(workflow.Id, new ClaimWorkflowCommand(NewLock(), 90));
        Assert.Equal(WorkflowClaimOutcomes.Claimed, next.Value!.Outcome);
        Assert.Equal(RepurposeWorkflowSteps.ParallelGeneration, next.Value.Workflow!.CurrentStep);
    }

    [Fact]
    public async Task A_media_server_report_moves_only_a_workflow_waiting_at_that_step_and_closes_the_steps_log()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var tenant = await NewTenantAsync();
        var created = await Workflows().CreateAsync(tenant, new(RepurposeSourceTypes.Video, null, null, Guid.NewGuid(), null, null));
        var lockId = NewLock();
        Assert.Equal(WorkflowClaimOutcomes.Claimed, (await Workflows().ClaimAsync(created.Value!.Id, new ClaimWorkflowCommand(lockId, 90))).Value!.Outcome);
        var log = await StepLogs().StartAsync(created.Value.Id, new(lockId, RepurposeWorkflowSteps.VpsTranscription, "vps_transcription", 1, Input, null, null));
        Assert.True(log.IsSuccess, log.Error);
        var waiting = await Workflows().WaitForVpsAsync(created.Value.Id, new(lockId, RepurposeWorkflowSteps.VpsTranscription));
        Assert.Equal(RepurposeWorkflowStatuses.WaitingForVps, waiting.Value!.Status);
        Assert.Equal(WorkflowClaimOutcomes.NotClaimable, (await Workflows().ClaimAsync(created.Value.Id, new ClaimWorkflowCommand(NewLock(), 90))).Value!.Outcome);

        var wrongStep = await Workflows().ResumeAfterVpsAsync(tenant, created.Value.Id, new(
            RepurposeWorkflowSteps.VpsFfmpegSlicing, RepurposeWorkflowSteps.ChannelQaAgent, log.Value!.Id, Output, 1200, null));
        Assert.Equal(RepurposingFailureCodes.Conflict, wrongStep.ErrorCode);
        var otherTenant = await Workflows().ResumeAfterVpsAsync(await NewTenantAsync(), created.Value.Id, new(
            RepurposeWorkflowSteps.VpsTranscription, RepurposeWorkflowSteps.IngestionAgent, log.Value.Id, Output, 1200, null));
        Assert.Equal(RepurposingFailureCodes.NotFound, otherTenant.ErrorCode);

        var resumed = await Workflows().ResumeAfterVpsAsync(tenant, created.Value.Id, new(
            RepurposeWorkflowSteps.VpsTranscription, RepurposeWorkflowSteps.IngestionAgent, log.Value.Id, Output, 1200, null));
        Assert.True(resumed.IsSuccess, resumed.Error);
        Assert.Equal((RepurposeWorkflowStatuses.Queued, RepurposeWorkflowSteps.IngestionAgent), (resumed.Value!.Status, resumed.Value.CurrentStep));
        var closed = Assert.Single((await StepLogs().ListAsync(tenant, created.Value.Id, null, 50)).Value!);
        Assert.Equal((WorkflowStepLogStatuses.Succeeded, 1200), (closed.Status, closed.DurationMs!.Value));
    }

    [Fact]
    public async Task The_drafts_and_the_completed_state_are_written_together_and_only_at_the_planner_step()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var (workflow, lockId) = await ClaimedAsync(await NewTenantAsync());
        NewHeldPost[] drafts =
        [
            new(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, null, "A post.", null, null),
            new(HeldPostPlatforms.LinkedIn, HeldPostTypes.CarouselPdf, "Slides", "The carousel's text.", null, Slides),
        ];

        var early = await Workflows().CompleteWithHeldPostsAsync(workflow.Id, new(lockId, drafts));
        Assert.Equal(RepurposingFailureCodes.Conflict, early.ErrorCode);
        Assert.Empty((await HeldPosts().ListAsync(workflow.TenantId, null, 50)).Value!);

        foreach (var (from, to) in new[]
                 {
                     (RepurposeWorkflowSteps.IngestionAgent, RepurposeWorkflowSteps.ParallelGeneration),
                     (RepurposeWorkflowSteps.ParallelGeneration, RepurposeWorkflowSteps.ChannelQaAgent),
                     (RepurposeWorkflowSteps.ChannelQaAgent, RepurposeWorkflowSteps.PlannerInsertion),
                 })
        {
            Assert.True((await Workflows().AdvanceAsync(workflow.Id, new(lockId, from, to, 90, null, null, null, null, null))).IsSuccess);
        }

        var completed = await Workflows().CompleteWithHeldPostsAsync(workflow.Id, new(lockId, drafts));
        Assert.True(completed.IsSuccess, completed.Error);
        Assert.Equal(2, completed.Value!.Count);
        Assert.All(completed.Value, p => Assert.Equal((HeldPostStatuses.Draft, (Guid?)workflow.Id), (p.Status, p.WorkflowId)));
        var done = (await Workflows().GetAsync(workflow.TenantId, workflow.Id)).Value!;
        Assert.Equal((RepurposeWorkflowStatuses.Completed, RepurposeWorkflowSteps.Done), (done.Status, done.CurrentStep));
        Assert.NotNull(done.CompletedAt);
        Assert.Equal(RepurposingFailureCodes.LockLost, (await Workflows().CompleteWithHeldPostsAsync(workflow.Id, new(lockId, drafts))).ErrorCode);
    }

    [Fact]
    public async Task The_database_refuses_a_post_that_points_at_another_tenants_workflow()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var owner = await NewTenantAsync();
        var stranger = await NewTenantAsync();
        var workflow = await NewTextWorkflowAsync(owner);

        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO geek_repurposing.held_posts (tenant_id, workflow_id, platform, post_type, body_text)
            VALUES (@tenant, @workflow, 'linkedin', 'authority_post', 'Crossing tenants.')
            """, conn);
        cmd.Parameters.AddWithValue("tenant", stranger);
        cmd.Parameters.AddWithValue("workflow", workflow.Id);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, refused.SqlState);
        Assert.Equal("fk_held_posts_workflow_tenant", refused.ConstraintName);
    }

    [Fact]
    public async Task A_file_is_referenced_while_a_workflow_or_an_unpublished_post_needs_it()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var tenant = await NewTenantAsync();
        var source = Guid.NewGuid();
        var video = await Workflows().CreateAsync(tenant, new(RepurposeSourceTypes.Video, null, null, source, null, null));
        Assert.True(video.IsSuccess, video.Error);

        Assert.True((await Workflows().IsMediaReferencedAsync(tenant, source)).Value!.Referenced);
        Assert.False((await Workflows().IsMediaReferencedAsync(await NewTenantAsync(), source)).Value!.Referenced);
        Assert.False((await Workflows().IsMediaReferencedAsync(tenant, Guid.NewGuid())).Value!.Referenced);
    }

    [Fact]
    public async Task A_draft_is_edited_and_deleted_only_while_it_is_a_draft()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var (workflow, lockId) = await ClaimedAsync(await NewTenantAsync());
        foreach (var (from, to) in new[]
                 {
                     (RepurposeWorkflowSteps.IngestionAgent, RepurposeWorkflowSteps.ParallelGeneration),
                     (RepurposeWorkflowSteps.ParallelGeneration, RepurposeWorkflowSteps.PlannerInsertion),
                 })
        {
            Assert.True((await Workflows().AdvanceAsync(workflow.Id, new(lockId, from, to, 90, null, null, null, null, null))).IsSuccess);
        }
        var posts = await Workflows().CompleteWithHeldPostsAsync(workflow.Id, new(lockId,
            [new NewHeldPost(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, null, "First text.", null, null,
                JsonDocument.Parse("""["accounting","monthEnd","finance"]""").RootElement)]));
        var post = Assert.Single(posts.Value!);
        Assert.Equal(["accounting", "monthEnd", "finance"], post.Hashtags!.Value.EnumerateArray().Select(t => t.GetString()));

        var edited = await HeldPosts().UpdateDraftAsync(workflow.TenantId, post.Id, new("A title", "Second text.", null,
            JsonDocument.Parse("""["accounting","close","finance","controller"]""").RootElement));
        Assert.Equal(("A title", "Second text."), (edited.Value!.Title, edited.Value.BodyText));
        Assert.Equal(4, edited.Value.Hashtags!.Value.GetArrayLength());
        Assert.Equal(RepurposingFailureCodes.InvalidRequest,
            (await HeldPosts().UpdateDraftAsync(workflow.TenantId, post.Id, new(null, "Text.", Slides))).ErrorCode);

        Assert.True((await HeldPosts().DeleteAsync(workflow.TenantId, post.Id)).Value);
        Assert.Equal(RepurposingFailureCodes.NotFound, (await HeldPosts().GetAsync(workflow.TenantId, post.Id)).ErrorCode);
    }

    [Fact]
    public async Task A_tenants_cta_library_is_read_edited_and_emptied_by_that_tenant_alone()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var owner = await NewTenantAsync();
        var stranger = await NewTenantAsync();

        var audit = await Ctas().CreateAsync(owner, new SaveRepurposingCtaCommand(
            "Infrastructure audit", "Offer the audit to a reader weighing their systems.", "https://www.geekatyourspot.com/architectural-infrastructure-audit", true));
        var paused = await Ctas().CreateAsync(owner, new SaveRepurposingCtaCommand(
            "Booking", "Offer a call.", "https://www.geekatyourspot.com/booking", false));
        Assert.True(audit.IsSuccess, audit.Error);
        Assert.True(paused.IsSuccess, paused.Error);

        Assert.Equal(2, (await Ctas().ListAsync(owner, activeOnly: false, 200)).Value!.Count);
        Assert.Equal(audit.Value!.Id, Assert.Single((await Ctas().ListAsync(owner, activeOnly: true, 200)).Value!).Id);
        Assert.Empty((await Ctas().ListAsync(stranger, activeOnly: false, 200)).Value!);

        Assert.Equal(RepurposingFailureCodes.NotFound, (await Ctas().GetAsync(stranger, audit.Value.Id)).ErrorCode);
        Assert.Equal(RepurposingFailureCodes.NotFound, (await Ctas().UpdateAsync(stranger, audit.Value.Id,
            new SaveRepurposingCtaCommand("Taken", "Taken.", "https://example.test/", true))).ErrorCode);
        Assert.Equal(RepurposingFailureCodes.NotFound, (await Ctas().DeleteAsync(stranger, audit.Value.Id)).ErrorCode);

        var edited = await Ctas().UpdateAsync(owner, audit.Value.Id, new SaveRepurposingCtaCommand(
            "Infrastructure audit", "Offer the audit.", "https://www.geekatyourspot.com/architectural-infrastructure-audit", false));
        Assert.Equal(("Offer the audit.", false), (edited.Value!.Purpose, edited.Value.IsActive));
        Assert.True(edited.Value.UpdatedAt >= audit.Value.UpdatedAt);

        Assert.True((await Ctas().DeleteAsync(owner, audit.Value.Id)).Value);
        Assert.Equal(RepurposingFailureCodes.NotFound, (await Ctas().GetAsync(owner, audit.Value.Id)).ErrorCode);
    }

    [Fact]
    public async Task The_database_refuses_a_cta_whose_address_is_not_https()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var tenant = await NewTenantAsync();

        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO geek_repurposing.ctas (tenant_id, label, purpose, target_url) VALUES (@tenant, 'Audit', 'Book it.', 'http://example.test/')", conn);
        cmd.Parameters.AddWithValue("tenant", tenant);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
        Assert.Equal("ck_ctas_target_url", refused.ConstraintName);
    }

    // ----- Step 6: accounts, scheduling and sending -----

    private static HeldPostSendingRepository Sending() => new(Db());
    private static SocialAccountRepository Accounts() => new(Db(), NullLogger<SocialAccountRepository>.Instance);

    /// <summary>A completed text run's drafts, written as the planner step writes them.</summary>
    private static async Task<IReadOnlyList<HeldPost>> DraftsAsync(Guid tenant, params NewHeldPost[] drafts)
    {
        var (workflow, lockId) = await ClaimedAsync(tenant);
        Assert.True((await Workflows().AdvanceAsync(workflow.Id, new(lockId, RepurposeWorkflowSteps.IngestionAgent, RepurposeWorkflowSteps.ParallelGeneration, 90, null, null, null, null, null))).IsSuccess);
        Assert.True((await Workflows().AdvanceAsync(workflow.Id, new(lockId, RepurposeWorkflowSteps.ParallelGeneration, RepurposeWorkflowSteps.PlannerInsertion, 90, null, null, null, null, null))).IsSuccess);
        var posts = await Workflows().CompleteWithHeldPostsAsync(workflow.Id, new(lockId, drafts));
        Assert.True(posts.IsSuccess, posts.Error);
        return posts.Value!;
    }

    private static NewHeldPost LinkedInPost() =>
        new(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, null, "A post.", null, null, JsonDocument.Parse("""["accounting","close","finance"]""").RootElement);

    private static async Task<SocialAccount> ConnectedAsync(Guid tenant, string platform, string? platformAccountId = null)
    {
        var account = await Accounts().ConnectAsync(tenant, new ConnectSocialAccountCommand(
            platform, platformAccountId ?? Guid.NewGuid().ToString("N"), "An account", "cipher-access", "cipher-refresh", null, null));
        Assert.True(account.IsSuccess, account.Error);
        return account.Value!;
    }

    [Fact]
    public async Task A_post_is_scheduled_through_its_networks_account_claimed_once_and_finished_by_its_sender()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var tenant = await NewTenantAsync();
        var posts = await DraftsAsync(tenant, LinkedInPost(),
            new NewHeldPost(HeldPostPlatforms.LinkedIn, HeldPostTypes.Article, "An article", "The article.", null, null, null));
        var post = posts.Single(p => p.PostType == HeldPostTypes.AuthorityPost);
        var article = posts.Single(p => p.PostType == HeldPostTypes.Article);
        var linkedIn = await ConnectedAsync(tenant, SocialAccountPlatforms.LinkedInMember);
        var youTube = await ConnectedAsync(tenant, SocialAccountPlatforms.YouTube);
        var at = DateTimeOffset.UtcNow.AddHours(1);

        Assert.Equal(RepurposingFailureCodes.InvalidRequest, (await HeldPosts().ScheduleAsync(tenant, post.Id, new(youTube.Id, at))).ErrorCode);
        Assert.Equal(RepurposingFailureCodes.InvalidRequest, (await HeldPosts().ScheduleAsync(tenant, article.Id, new(linkedIn.Id, at))).ErrorCode);
        Assert.Equal(RepurposingFailureCodes.InvalidRequest, (await HeldPosts().ScheduleAsync(tenant, post.Id, new(linkedIn.Id, DateTimeOffset.UtcNow.AddMinutes(-1)))).ErrorCode);
        Assert.Equal(RepurposingFailureCodes.NotFound, (await HeldPosts().ScheduleAsync(await NewTenantAsync(), post.Id, new(linkedIn.Id, at))).ErrorCode);

        var scheduled = await HeldPosts().ScheduleAsync(tenant, post.Id, new(linkedIn.Id, at));
        Assert.True(scheduled.IsSuccess, scheduled.Error);
        Assert.Equal((HeldPostStatuses.Scheduled, (Guid?)linkedIn.Id), (scheduled.Value!.Status, scheduled.Value.AccountId));
        var time = scheduled.Value.ScheduledFor!.Value;
        var forSender = await Sending().ListForSenderAsync();
        Assert.True(forSender.IsSuccess, forSender.Error);
        Assert.Contains(forSender.Value!, p => p.Id == post.Id && p.Status == HeldPostStatuses.Scheduled);

        Assert.Equal(RepurposingFailureCodes.Conflict, (await Sending().ClaimAsync(post.Id, new("sender-1", time.AddMinutes(5), 90))).ErrorCode);
        var claimed = await Sending().ClaimAsync(post.Id, new("sender-1", time, 90));
        Assert.True(claimed.IsSuccess, claimed.Error);
        Assert.Equal(HeldPostStatuses.Publishing, claimed.Value!.Post.Status);
        Assert.Equal(("cipher-access", "cipher-refresh"), (claimed.Value.Account.AccessToken, claimed.Value.Account.RefreshToken));
        Assert.Equal(RepurposingFailureCodes.Conflict, (await Sending().ClaimAsync(post.Id, new("sender-2", time, 90))).ErrorCode);
        Assert.Equal(RepurposingFailureCodes.LockLost, (await Sending().RenewClaimAsync(post.Id, new("sender-2", 90))).ErrorCode);
        Assert.Equal(RepurposingFailureCodes.Conflict, (await HeldPosts().UnscheduleAsync(tenant, post.Id)).ErrorCode);
        Assert.Equal(RepurposingFailureCodes.Conflict, (await Accounts().DisconnectAsync(tenant, linkedIn.Id)).ErrorCode);

        var published = await Sending().FinishAsync(post.Id, new("sender-1", HeldPostStatuses.Published, "urn:li:share:7", null));
        Assert.True(published.IsSuccess, published.Error);
        Assert.Equal((HeldPostStatuses.Published, "urn:li:share:7"), (published.Value!.Status, published.Value.PlatformPostId));
        Assert.NotNull(published.Value.PublishedAt);
        Assert.Equal(RepurposingFailureCodes.LockLost, (await Sending().FinishAsync(post.Id, new("sender-1", HeldPostStatuses.Failed, null, "Again."))).ErrorCode);
    }

    [Fact]
    public async Task A_reel_is_scheduled_half_an_hour_ahead_and_an_account_that_cannot_renew_only_before_its_access_ends()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var tenant = await NewTenantAsync();
        var posts = await DraftsAsync(tenant, LinkedInPost(),
            new NewHeldPost(HeldPostPlatforms.Instagram, HeldPostTypes.ShortVideo, null, "A Reel.", Guid.NewGuid(), null, null));
        var post = posts.Single(p => p.Platform == HeldPostPlatforms.LinkedIn);
        var reel = posts.Single(p => p.Platform == HeldPostPlatforms.Instagram);
        var instagram = await ConnectedAsync(tenant, SocialAccountPlatforms.Instagram);
        var accessEnds = DateTimeOffset.UtcNow.AddHours(2);
        var linkedIn = await Accounts().ConnectAsync(tenant, new ConnectSocialAccountCommand(
            SocialAccountPlatforms.LinkedInMember, Guid.NewGuid().ToString("N"), "No renewal", "cipher-access", null, accessEnds, null));
        Assert.True(linkedIn.IsSuccess, linkedIn.Error);

        var soon = await HeldPosts().ScheduleAsync(tenant, reel.Id, new(instagram.Id, DateTimeOffset.UtcNow.AddMinutes(20)));
        Assert.Equal(RepurposingFailureCodes.InvalidRequest, soon.ErrorCode);
        Assert.StartsWith("A Reel is scheduled at least 30 minutes ahead", soon.Error, StringComparison.Ordinal);
        Assert.True((await HeldPosts().ScheduleAsync(tenant, reel.Id, new(instagram.Id, DateTimeOffset.UtcNow.AddMinutes(40)))).IsSuccess);

        var late = await HeldPosts().ScheduleAsync(tenant, post.Id, new(linkedIn.Value!.Id, accessEnds.AddMinutes(1)));
        Assert.Equal(RepurposingFailureCodes.InvalidRequest, late.ErrorCode);
        Assert.StartsWith("The account's access ends", late.Error, StringComparison.Ordinal);
        Assert.True((await HeldPosts().ScheduleAsync(tenant, post.Id, new(linkedIn.Value.Id, accessEnds.AddMinutes(-10)))).IsSuccess);
    }

    [Fact]
    public async Task A_platform_account_belongs_to_one_tenant_and_a_disconnect_returns_its_scheduled_posts_to_draft()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var owner = await NewTenantAsync();
        var stranger = await NewTenantAsync();
        var page = "urn:li:organization:" + Guid.NewGuid().ToString("N");
        var account = await ConnectedAsync(owner, SocialAccountPlatforms.LinkedInOrganization, page);

        var taken = await Accounts().ConnectAsync(stranger, new(SocialAccountPlatforms.LinkedInOrganization, page, "Theirs", "cipher", null, null, null));
        Assert.Equal(RepurposingFailureCodes.Conflict, taken.ErrorCode);
        Assert.Empty((await Accounts().ListAsync(stranger)).Value!);

        var marked = await Accounts().MarkNeedsReconnectAsync(account.Id, new("LinkedIn refused the renewal."));
        Assert.Equal(SocialAccountStatuses.NeedsReconnect, marked.Value!.Status);
        var again = await Accounts().ConnectAsync(owner, new(SocialAccountPlatforms.LinkedInOrganization, page, "Ours", "cipher-2", null, null, null));
        Assert.Equal((account.Id, SocialAccountStatuses.Connected, "Ours", false), (again.Value!.Id, again.Value.Status, again.Value.DisplayName, again.Value.CanRenew));

        var post = (await DraftsAsync(owner, LinkedInPost())).Single();
        Assert.True((await HeldPosts().ScheduleAsync(owner, post.Id, new(account.Id, DateTimeOffset.UtcNow.AddHours(2)))).IsSuccess);

        var gone = await Accounts().DisconnectAsync(owner, account.Id);
        Assert.True(gone.IsSuccess, gone.Error);
        Assert.Equal([post.Id], gone.Value!.UnscheduledPostIds);
        var draft = (await HeldPosts().GetAsync(owner, post.Id)).Value!;
        Assert.Equal((HeldPostStatuses.Draft, (Guid?)null, (DateTimeOffset?)null), (draft.Status, draft.AccountId, draft.ScheduledFor));
        Assert.Equal(RepurposingFailureCodes.NotFound, (await Accounts().GetTokensAsync(owner, account.Id)).ErrorCode);
    }

    [Fact]
    public async Task A_send_whose_hold_lapsed_is_failed_and_a_renewal_writes_once()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var tenant = await NewTenantAsync();
        var account = await ConnectedAsync(tenant, SocialAccountPlatforms.LinkedInMember);
        var post = (await DraftsAsync(tenant, LinkedInPost())).Single();
        var time = (await HeldPosts().ScheduleAsync(tenant, post.Id, new(account.Id, DateTimeOffset.UtcNow.AddHours(1)))).Value!.ScheduledFor!.Value;
        Assert.True((await Sending().ClaimAsync(post.Id, new("sender-1", time, 15))).IsSuccess);

        await using (var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl))
        {
            await conn.OpenAsync();
            await using var lapse = new NpgsqlCommand("UPDATE geek_repurposing.held_posts SET claimed_until = now() - interval '1 minute' WHERE id = @id", conn);
            lapse.Parameters.AddWithValue("id", post.Id);
            await lapse.ExecuteNonQueryAsync();
        }

        var failed = await Sending().FailStaleAsync(new("GeekAPI stopped while this was being sent. It may have been published."));
        var stale = Assert.Single(failed.Value!, p => p.Id == post.Id);
        Assert.Equal(HeldPostStatuses.Failed, stale.Status);

        var tokens = (await Accounts().GetTokensForSenderAsync(account.Id)).Value!;
        var renewed = await Accounts().RenewAsync(account.Id, new(tokens.UpdatedAt, "cipher-new", null, DateTimeOffset.UtcNow.AddHours(1), null));
        Assert.True(renewed.IsSuccess, renewed.Error);
        Assert.Equal(("cipher-new", "cipher-refresh"), (renewed.Value!.AccessToken, renewed.Value.RefreshToken));
        Assert.Equal(RepurposingFailureCodes.Conflict, (await Accounts().RenewAsync(account.Id, new(tokens.UpdatedAt, "cipher-other", null, null, null))).ErrorCode);
    }
}

using System.Data;
using System.Text.Json;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using GeekRepository.Repositories.Repurposing;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// Every refusal the geek_repurposing stores make before they touch the database, proved with a connection factory that throws if
/// it is asked for a connection: a request that cannot be right comes back invalid_request and never opens one. What the database
/// itself enforces (the claim race, the lock-guarded writes, the composite tenant keys, the checks) needs a real Postgres and is in
/// GeekBackend.IntegrationTests/RepurposingIntegrationTests.cs.
/// </summary>
public sealed class RepurposingRepositoryValidationTests
{
    private sealed class NoDatabase : IDbConnectionFactory
    {
        public IDbConnection CreateConnection() => throw new InvalidOperationException("This call must be refused before it asks for a connection.");
    }

    private static readonly Guid Tenant = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Workflow = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Media = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement;
    private static readonly JsonElement EmptyArray = JsonDocument.Parse("[]").RootElement;
    private static readonly JsonElement AString = JsonDocument.Parse("\"text\"").RootElement;
    private const string Lock = "worker-1";

    private static RepurposeWorkflowRepository Workflows() => new(new NoDatabase(), NullLogger<RepurposeWorkflowRepository>.Instance);
    private static WorkflowStepLogRepository StepLogs() => new(new NoDatabase(), NullLogger<WorkflowStepLogRepository>.Instance);
    private static HeldPostRepository HeldPosts() => new(new NoDatabase(), NullLogger<HeldPostRepository>.Instance);
    private static RepurposingTenantRepository Tenants() => new(new NoDatabase(), NullLogger<RepurposingTenantRepository>.Instance);

    private static async Task AssertInvalid<T>(Task<Result<T>> call)
    {
        var result = await call;
        Assert.False(result.IsSuccess);
        Assert.Equal(RepurposingFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    // ----- The first step comes from the source -----

    [Theory]
    [InlineData(RepurposeSourceTypes.RagProject, RepurposeWorkflowSteps.IngestionAgent)]
    [InlineData(RepurposeSourceTypes.Text, RepurposeWorkflowSteps.IngestionAgent)]
    [InlineData(RepurposeSourceTypes.Video, RepurposeWorkflowSteps.VpsTranscription)]
    public void A_workflow_starts_at_the_step_its_source_runs_first(string sourceType, string firstStep) =>
        Assert.Equal(firstStep, RepurposeWorkflowSteps.FirstFor(sourceType));

    [Fact]
    public void A_word_that_is_not_a_source_has_no_first_step() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => RepurposeWorkflowSteps.FirstFor("podcast"));

    // ----- Tenants -----

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000", "Geek @ Your Spot")]
    [InlineData("66666666-6666-6666-6666-666666666666", "")]
    [InlineData("66666666-6666-6666-6666-666666666666", "   ")]
    [InlineData("66666666-6666-6666-6666-666666666666", "Tab\tin name")]
    public Task A_tenant_needs_an_owner_and_a_plain_name(string owner, string name) =>
        AssertInvalid(Tenants().CreateAsync(new CreateRepurposingTenantCommand(Guid.Parse(owner), name)));

    [Fact]
    public Task A_tenant_name_is_at_most_255_characters() =>
        AssertInvalid(Tenants().CreateAsync(new CreateRepurposingTenantCommand(Guid.NewGuid(), new string('a', 256))));

    [Fact]
    public Task A_tenant_is_found_only_by_a_real_owner() => AssertInvalid(Tenants().GetByOwnerAsync(Guid.Empty));

    // ----- Creating a workflow -----

    public static TheoryData<CreateRepurposeWorkflowCommand> BadSources => new()
    {
        new("podcast", null, null, null, "text", null),
        new(RepurposeSourceTypes.RagProject, null, null, null, null, null),
        new(RepurposeSourceTypes.RagProject, Guid.NewGuid(), null, null, "and text too", null),
        new(RepurposeSourceTypes.RagProject, Guid.NewGuid(), null, Guid.NewGuid(), null, null),
        new(RepurposeSourceTypes.RagProject, Guid.Empty, null, null, null, null),
        new(RepurposeSourceTypes.Video, null, null, null, null, null),
        new(RepurposeSourceTypes.Video, null, null, Guid.Empty, null, null),
        new(RepurposeSourceTypes.Video, null, "an angle", Guid.NewGuid(), null, null),
        new(RepurposeSourceTypes.Text, null, null, null, "   ", null),
        new(RepurposeSourceTypes.Text, Guid.NewGuid(), null, null, "text", null),
        new(RepurposeSourceTypes.Text, null, null, null, "text", new string('t', 256)),
        new(RepurposeSourceTypes.Text, null, null, null, "nul\0inside", null),
        new(RepurposeSourceTypes.Text, null, null, null, "text", null, Guid.NewGuid()),
        new(RepurposeSourceTypes.Video, null, null, Guid.NewGuid(), null, null, Guid.NewGuid()),
        new(RepurposeSourceTypes.RagProject, Guid.NewGuid(), null, null, null, null, Guid.Empty),
    };

    [Theory]
    [MemberData(nameof(BadSources))]
    public Task A_workflow_names_exactly_the_source_its_type_takes(CreateRepurposeWorkflowCommand command) =>
        AssertInvalid(Workflows().CreateAsync(Tenant, command));

    [Fact]
    public Task A_workflow_needs_a_tenant() =>
        AssertInvalid(Workflows().CreateAsync(Guid.Empty, new(RepurposeSourceTypes.Text, null, null, null, "text", null)));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(201)]
    public Task A_list_is_1_to_200_rows_and_zero_is_never_read_as_the_default(int limit) =>
        AssertInvalid(Workflows().ListAsync(Tenant, limit));

    // ----- Claiming and holding -----

    [Theory]
    [InlineData("", 90)]
    [InlineData("   ", 90)]
    [InlineData("worker\n1", 90)]
    [InlineData(Lock, 14)]
    [InlineData(Lock, 3601)]
    public Task A_claim_needs_a_plain_lock_id_and_a_lease_of_15_to_3600_seconds(string lockId, int leaseSeconds) =>
        AssertInvalid(Workflows().ClaimAsync(Workflow, new ClaimWorkflowCommand(lockId, leaseSeconds)));

    [Fact]
    public Task A_lock_id_is_at_most_64_characters() =>
        AssertInvalid(Workflows().ClaimAsync(Workflow, new ClaimWorkflowCommand(new string('w', 65), 90)));

    [Theory]
    [InlineData(RepurposingLimits.MinLeaseSeconds - 1)]
    [InlineData(RepurposingLimits.MaxLeaseSeconds + 1)]
    public Task A_claim_needs_a_lease_in_range(int leaseSeconds) =>
        AssertInvalid(Workflows().ClaimAsync(Workflow, new ClaimWorkflowCommand(Lock, leaseSeconds)));

    // ----- Moving a workflow -----

    [Theory]
    [InlineData(RepurposeWorkflowSteps.ParallelGeneration, RepurposeWorkflowSteps.IngestionAgent)]
    [InlineData(RepurposeWorkflowSteps.IngestionAgent, RepurposeWorkflowSteps.IngestionAgent)]
    [InlineData(RepurposeWorkflowSteps.PlannerInsertion, RepurposeWorkflowSteps.Done)]
    [InlineData(RepurposeWorkflowSteps.Pending, RepurposeWorkflowSteps.Pending)]
    [InlineData("ingestion", RepurposeWorkflowSteps.ParallelGeneration)]
    public Task A_workflow_only_moves_forward_and_reaches_done_only_by_completing(string from, string to) =>
        AssertInvalid(Workflows().AdvanceAsync(Workflow, new AdvanceWorkflowCommand(Lock, from, to, 90, null, null, null, null, null)));

    [Fact]
    public Task Each_output_is_a_json_object() =>
        AssertInvalid(Workflows().AdvanceAsync(Workflow, new AdvanceWorkflowCommand(
            Lock, RepurposeWorkflowSteps.IngestionAgent, RepurposeWorkflowSteps.ParallelGeneration, 90, AString, null, null, null, null)));

    [Fact]
    public Task A_derived_media_id_cannot_be_empty() =>
        AssertInvalid(Workflows().AdvanceAsync(Workflow, new AdvanceWorkflowCommand(
            Lock, RepurposeWorkflowSteps.ParallelGeneration, RepurposeWorkflowSteps.VpsFfmpegSlicing, 90, null, null, null, null, [Guid.Empty])));

    [Theory]
    [InlineData(RepurposeWorkflowSteps.IngestionAgent)]
    [InlineData(RepurposeWorkflowSteps.ParallelGeneration)]
    [InlineData(RepurposeWorkflowSteps.PlannerInsertion)]
    public Task A_workflow_waits_for_the_media_server_only_at_a_step_the_server_runs(string step) =>
        AssertInvalid(Workflows().WaitForVpsAsync(Workflow, new WaitForVpsCommand(Lock, step)));

    [Fact]
    public Task A_wait_writes_only_json_objects() =>
        AssertInvalid(Workflows().WaitForVpsAsync(Workflow, new WaitForVpsCommand(Lock, RepurposeWorkflowSteps.ChannelQaAgent, VideoOutputs: AString)));

    [Theory]
    [InlineData(RepurposeWorkflowSteps.IngestionAgent, "")]
    [InlineData("nowhere", "The brief failed.")]
    public Task A_failure_says_where_and_what(string step, string error) =>
        AssertInvalid(Workflows().FailAsync(Workflow, new FailWorkflowCommand(Lock, step, error)));

    [Fact]
    public Task A_release_needs_the_lock() =>
        AssertInvalid(Workflows().ReleaseAsync(Workflow, new ReleaseWorkflowCommand("")));

    // ----- The media server's reports -----

    public static TheoryData<ResumeAfterVpsCommand> BadResumes => new()
    {
        new(RepurposeWorkflowSteps.IngestionAgent, RepurposeWorkflowSteps.ParallelGeneration, Guid.NewGuid(), EmptyObject, 10, null),
        new(RepurposeWorkflowSteps.VpsTranscription, RepurposeWorkflowSteps.Done, Guid.NewGuid(), EmptyObject, 10, null),
        new(RepurposeWorkflowSteps.VpsFfmpegSlicing, RepurposeWorkflowSteps.IngestionAgent, Guid.NewGuid(), EmptyObject, 10, null),
        new(RepurposeWorkflowSteps.VpsTranscription, RepurposeWorkflowSteps.IngestionAgent, Guid.Empty, EmptyObject, 10, null),
        new(RepurposeWorkflowSteps.VpsTranscription, RepurposeWorkflowSteps.IngestionAgent, Guid.NewGuid(), default, 10, null),
        new(RepurposeWorkflowSteps.VpsTranscription, RepurposeWorkflowSteps.IngestionAgent, Guid.NewGuid(), EmptyObject, -1, null),
        new(RepurposeWorkflowSteps.VpsFfmpegSlicing, RepurposeWorkflowSteps.ChannelQaAgent, Guid.NewGuid(), EmptyObject, 10, [Guid.Empty]),
    };

    [Theory]
    [MemberData(nameof(BadResumes))]
    public Task A_report_names_a_server_step_a_forward_step_the_open_log_and_its_output(ResumeAfterVpsCommand command) =>
        AssertInvalid(Workflows().ResumeAfterVpsAsync(Tenant, Workflow, command));

    public static TheoryData<ExpireVpsWaitCommand> BadExpiries => new()
    {
        new ExpireVpsWaitCommand(RepurposeWorkflowSteps.IngestionAgent, DateTimeOffset.Parse("2026-12-01T09:00:00Z"), "Too long."),
        new ExpireVpsWaitCommand(RepurposeWorkflowSteps.VpsTranscription, default, "Too long."),
        new ExpireVpsWaitCommand(RepurposeWorkflowSteps.VpsFfmpegSlicing, DateTimeOffset.Parse("2026-12-01T09:00:00Z"), " "),
    };

    [Theory]
    [MemberData(nameof(BadExpiries))]
    public Task An_expiry_names_a_server_step_when_the_wait_began_and_why(ExpireVpsWaitCommand command) =>
        AssertInvalid(Workflows().ExpireVpsWaitAsync(Workflow, command));

    [Fact]
    public Task An_expiry_names_a_workflow() =>
        AssertInvalid(Workflows().ExpireVpsWaitAsync(Guid.Empty, new ExpireVpsWaitCommand(RepurposeWorkflowSteps.VpsTranscription, DateTimeOffset.Parse("2026-12-01T09:00:00Z"), "Too long.")));

    [Fact]
    public Task A_failure_report_says_what_failed() =>
        AssertInvalid(Workflows().FailAfterVpsAsync(Tenant, Workflow, new FailAfterVpsCommand(RepurposeWorkflowSteps.VpsTranscription, Guid.NewGuid(), " ")));

    // ----- Completing with drafts -----

    private static NewHeldPost Post(string platform, string type, string body = "A draft.", Guid? media = null, JsonElement? slides = null, string? tags = null) =>
        new(platform, type, null, body, media, slides, tags is null ? null : JsonDocument.Parse(tags).RootElement);

    public static TheoryData<NewHeldPost> BadDrafts => new()
    {
        Post(HeldPostPlatforms.YouTube, HeldPostTypes.Article),
        Post(HeldPostPlatforms.Facebook, HeldPostTypes.AuthorityPost),
        Post(HeldPostPlatforms.LinkedIn, HeldPostTypes.ShortVideo, media: Media),
        Post(HeldPostPlatforms.LinkedIn, HeldPostTypes.ShortScript),
        Post(HeldPostPlatforms.LinkedIn, HeldPostTypes.CarouselPdf),
        Post(HeldPostPlatforms.LinkedIn, HeldPostTypes.CarouselPdf, slides: EmptyObject),
        Post(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, slides: EmptyArray),
        Post(HeldPostPlatforms.YouTube, HeldPostTypes.ShortVideo),
        Post(HeldPostPlatforms.YouTube, HeldPostTypes.ShortVideo, media: Guid.Empty),
        Post(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, body: "  "),
        Post("tiktok", HeldPostTypes.ShortVideo, media: Media),
        Post(HeldPostPlatforms.LinkedIn, "thread"),
        Post(HeldPostPlatforms.LinkedIn, HeldPostTypes.Article, tags: "[\"one\",\"two\",\"three\"]"),
        Post(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, tags: "[\"one\",\"two\"]"),
        Post(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, tags: "[\"one\",\"#two\",\"three\"]"),
        Post(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, tags: "[\"one\",\"One\",\"three\"]"),
        Post(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, tags: "{\"one\":1}"),
    };

    [Theory]
    [MemberData(nameof(BadDrafts))]
    public Task A_draft_fits_its_network_and_carries_what_its_kind_needs(NewHeldPost post) =>
        AssertInvalid(Workflows().CompleteWithHeldPostsAsync(Workflow, new CompleteWorkflowCommand(Lock, [post])));

    [Fact]
    public Task A_workflow_completes_with_at_least_one_draft() =>
        AssertInvalid(Workflows().CompleteWithHeldPostsAsync(Workflow, new CompleteWorkflowCommand(Lock, [])));

    [Fact]
    public void Each_kind_of_post_goes_to_the_networks_that_take_it()
    {
        Assert.True(HeldPostTypes.Fits(HeldPostTypes.Article, HeldPostPlatforms.LinkedIn));
        Assert.True(HeldPostTypes.Fits(HeldPostTypes.AuthorityPost, HeldPostPlatforms.LinkedIn));
        Assert.True(HeldPostTypes.Fits(HeldPostTypes.CarouselPdf, HeldPostPlatforms.LinkedIn));
        Assert.True(HeldPostTypes.Fits(HeldPostTypes.ShortScript, HeldPostPlatforms.YouTube));
        Assert.True(HeldPostTypes.Fits(HeldPostTypes.ShortVideo, HeldPostPlatforms.YouTube));
        Assert.True(HeldPostTypes.Fits(HeldPostTypes.ShortVideo, HeldPostPlatforms.Facebook));
        Assert.True(HeldPostTypes.Fits(HeldPostTypes.ShortVideo, HeldPostPlatforms.Instagram));
        Assert.False(HeldPostTypes.Fits(HeldPostTypes.ShortVideo, HeldPostPlatforms.LinkedIn));
        Assert.False(HeldPostTypes.Fits(HeldPostTypes.Article, HeldPostPlatforms.YouTube));
    }

    // ----- Media -----

    [Fact]
    public Task A_media_check_names_its_tenant_and_file() => AssertInvalid(Workflows().IsMediaReferencedAsync(Tenant, Guid.Empty));

    // ----- Step logs -----

    public static TheoryData<StartStepLogCommand> BadStarts => new()
    {
        new("", RepurposeWorkflowSteps.IngestionAgent, "rag_brief_agent", 1, EmptyObject, null, null),
        new(Lock, RepurposeWorkflowSteps.Done, "rag_brief_agent", 1, EmptyObject, null, null),
        new(Lock, RepurposeWorkflowSteps.Pending, "rag_brief_agent", 1, EmptyObject, null, null),
        new(Lock, RepurposeWorkflowSteps.IngestionAgent, "  ", 1, EmptyObject, null, null),
        new(Lock, RepurposeWorkflowSteps.IngestionAgent, new string('a', 49), 1, EmptyObject, null, null),
        new(Lock, RepurposeWorkflowSteps.IngestionAgent, "rag_brief_agent", 0, EmptyObject, null, null),
        new(Lock, RepurposeWorkflowSteps.IngestionAgent, "rag_brief_agent", 1, default, null, null),
        new(Lock, RepurposeWorkflowSteps.IngestionAgent, "rag_brief_agent", 1, EmptyObject, null, new string('m', 65)),
    };

    [Theory]
    [MemberData(nameof(BadStarts))]
    public Task A_log_is_started_for_a_running_step_by_a_named_agent_with_its_input(StartStepLogCommand command) =>
        AssertInvalid(StepLogs().StartAsync(Workflow, command));

    public static TheoryData<FinishStepLogCommand> BadFinishes => new()
    {
        new(Lock, WorkflowStepLogStatuses.Started, null, EmptyArray, null, null, null, null, null),
        new(Lock, "done", null, EmptyArray, null, null, null, null, null),
        new(Lock, WorkflowStepLogStatuses.Succeeded, null, EmptyObject, null, null, null, null, null),
        new(Lock, WorkflowStepLogStatuses.Succeeded, null, default, null, null, null, null, null),
        new(Lock, WorkflowStepLogStatuses.Failed, null, EmptyArray, null, null, null, null, " "),
        new(Lock, WorkflowStepLogStatuses.Succeeded, null, EmptyArray, null, null, null, null, "an error on a success"),
        new(Lock, WorkflowStepLogStatuses.Succeeded, null, EmptyArray, null, -1, null, null, null),
        new(Lock, WorkflowStepLogStatuses.Succeeded, null, EmptyArray, null, null, null, -5, null),
        new("", WorkflowStepLogStatuses.Succeeded, null, EmptyArray, null, null, null, null, null),
    };

    [Theory]
    [MemberData(nameof(BadFinishes))]
    public Task A_log_finishes_succeeded_or_failed_with_its_tool_calls_and_a_failure_says_why(FinishStepLogCommand command) =>
        AssertInvalid(StepLogs().FinishAsync(Workflow, Guid.NewGuid(), command));

    [Theory]
    [InlineData(-1L, 50)]
    [InlineData(null, 0)]
    public Task A_timeline_read_has_a_position_and_a_size_in_range(long? after, int limit) =>
        AssertInvalid(StepLogs().ListAsync(Tenant, Workflow, after, limit));

    // ----- Held posts -----

    [Fact]
    public Task A_post_list_filters_only_on_a_real_status() => AssertInvalid(HeldPosts().ListAsync(Tenant, "archived", 50));

    [Fact]
    public Task An_edit_keeps_some_text() =>
        AssertInvalid(HeldPosts().UpdateDraftAsync(Tenant, Guid.NewGuid(), new UpdateHeldPostDraftCommand(null, "   ", null)));

    [Fact]
    public Task An_edit_gives_slides_as_an_array() =>
        AssertInvalid(HeldPosts().UpdateDraftAsync(Tenant, Guid.NewGuid(), new UpdateHeldPostDraftCommand(null, "Text.", EmptyObject)));

    [Fact]
    public Task A_post_is_deleted_by_its_tenant_and_id() => AssertInvalid(HeldPosts().DeleteAsync(Guid.Empty, Guid.NewGuid()));

    // ----- CTA library -----

    private static RepurposingCtaRepository Ctas() => new(new NoDatabase(), NullLogger<RepurposingCtaRepository>.Instance);

    private const string Assessment = "https://www.geekatyourspot.com/architectural-infrastructure-audit";

    public static TheoryData<SaveRepurposingCtaCommand> BadCtas => new()
    {
        new("", "Book the audit.", Assessment, true),
        new("Audit", "   ", Assessment, true),
        new(new string('l', 121), "Book the audit.", Assessment, true),
        new("Tab\tlabel", "Book the audit.", Assessment, true),
        new("Audit", new string('p', 501), Assessment, true),
        new("Audit", "Nul\0inside", Assessment, true),
        new("Audit", "Book the audit.", "", true),
        new("Audit", "Book the audit.", "http://www.geekatyourspot.com/architectural-infrastructure-audit", true),
        new("Audit", "Book the audit.", "/architectural-infrastructure-audit", true),
        new("Audit", "Book the audit.", "www.geekatyourspot.com/audit", true),
        new("Audit", "Book the audit.", "mailto:jeff@example.test", true),
        new("Audit", "Book the audit.", "https://www.geekatyourspot.com/" + new string('a', 2048), true),
    };

    [Theory]
    [MemberData(nameof(BadCtas))]
    public Task A_cta_has_a_label_a_purpose_and_an_absolute_https_address(SaveRepurposingCtaCommand command) =>
        AssertInvalid(Ctas().CreateAsync(Tenant, command));

    [Fact]
    public Task An_edit_is_checked_as_a_new_cta_is() =>
        AssertInvalid(Ctas().UpdateAsync(Tenant, Guid.NewGuid(), new SaveRepurposingCtaCommand("Audit", "Book the audit.", "ftp://example.test/x", true)));

    [Fact]
    public Task A_cta_belongs_to_a_tenant() =>
        AssertInvalid(Ctas().CreateAsync(Guid.Empty, new SaveRepurposingCtaCommand("Audit", "Book the audit.", Assessment, true)));

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public Task A_library_read_is_1_to_200_rows(int limit) => AssertInvalid(Ctas().ListAsync(Tenant, activeOnly: true, limit));

    [Fact]
    public void A_cta_is_stored_trimmed_with_its_address_in_one_form()
    {
        var problem = RepurposingCtaRepository.Checked(
            new SaveRepurposingCtaCommand("  Audit  ", "  Book the audit.  ", "  HTTPS://WWW.GeekAtYourSpot.com/architectural-infrastructure-audit  ", false),
            out var stored);

        Assert.Null(problem);
        Assert.Equal(new SaveRepurposingCtaCommand("Audit", "Book the audit.", Assessment, false), stored);
    }

    // ----- Scheduling, sending and accounts (Step 6) -----

    private static HeldPostSendingRepository Sending() => new(new NoDatabase());
    private static SocialAccountRepository Accounts() => new(new NoDatabase(), NullLogger<SocialAccountRepository>.Instance);
    private static readonly DateTimeOffset Later = DateTimeOffset.Parse("2026-12-03T15:00:00Z");

    private static ConnectChoiceRepository Choices() => new(new NoDatabase());

    [Fact]
    public async Task A_held_choice_names_its_tenant_a_platform_an_offer_and_when_it_lapses_before_any_connection_is_asked_for()
    {
        await AssertInvalid(Choices().HoldAsync(Guid.Empty, new HoldConnectChoiceCommand(SocialAccountPlatforms.Facebook, "sealed", Later)));
        await AssertInvalid(Choices().HoldAsync(Tenant, new HoldConnectChoiceCommand("myspace", "sealed", Later)));
        await AssertInvalid(Choices().HoldAsync(Tenant, new HoldConnectChoiceCommand(SocialAccountPlatforms.Facebook, " ", Later)));
        await AssertInvalid(Choices().HoldAsync(Tenant, new HoldConnectChoiceCommand(SocialAccountPlatforms.Facebook, "sealed", default)));
        await AssertInvalid(Choices().HoldAsync(Tenant, new HoldConnectChoiceCommand(
            SocialAccountPlatforms.Facebook, new string('s', ConnectChoiceRepository.LongestSealedOffers + 1), Later)));
        await AssertInvalid(Choices().GetAsync(Tenant, Guid.Empty));
        await AssertInvalid(Choices().GetAsync(Guid.Empty, Workflow));
        await AssertInvalid(Choices().TakeAsync(Tenant, Guid.Empty));
        await AssertInvalid(Choices().TakeAsync(Guid.Empty, Workflow));
        Assert.Null(ConnectChoiceRepository.HoldProblem(new HoldConnectChoiceCommand(
            SocialAccountPlatforms.LinkedInOrganization, new string('s', ConnectChoiceRepository.LongestSealedOffers), Later)));
    }

    [Fact]
    public async Task A_schedule_names_an_account_and_a_time()
    {
        await AssertInvalid(HeldPosts().ScheduleAsync(Tenant, Workflow, new ScheduleHeldPostCommand(Guid.Empty, Later)));
        await AssertInvalid(HeldPosts().ScheduleAsync(Tenant, Workflow, new ScheduleHeldPostCommand(Guid.NewGuid(), default)));
        await AssertInvalid(HeldPosts().UnscheduleAsync(Guid.Empty, Workflow));
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("friends")]
    [InlineData("Public")]
    [InlineData("")]
    public async Task A_schedules_youtube_privacy_is_one_youtube_has_and_the_refusal_asks_the_question(string privacy)
    {
        var refused = await HeldPosts().ScheduleAsync(Tenant, Workflow, new ScheduleHeldPostCommand(Guid.NewGuid(), Later, new YouTubeSettings(privacy, false, false)));

        Assert.Equal((RepurposingFailureCodes.InvalidRequest, YouTubeShortRules.PrivacyQuestion), (refused.ErrorCode, refused.Error));
    }

    [Theory]
    [InlineData("""{"accountId":"8d4c6a1e-0000-0000-0000-000000000001","scheduledFor":"2026-12-03T15:00:00Z","youTube":{"privacy":"public","alteredContent":false}}""")]
    [InlineData("""{"accountId":"8d4c6a1e-0000-0000-0000-000000000001","scheduledFor":"2026-12-03T15:00:00Z","youTube":{"privacy":"public","madeForKids":false}}""")]
    [InlineData("""{"accountId":"8d4c6a1e-0000-0000-0000-000000000001","scheduledFor":"2026-12-03T15:00:00Z","youTube":{"madeForKids":false,"alteredContent":false}}""")]
    [InlineData("""{"accountId":"8d4c6a1e-0000-0000-0000-000000000001","scheduledFor":"2026-12-03T15:00:00Z","youTube":{"privacy":"public","madeForKids":null,"alteredContent":false}}""")]
    public void A_youtube_answer_left_out_of_the_body_is_refused_as_it_is_read_never_read_as_false(string body) =>
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<ScheduleHeldPostCommand>(body, Web));

    [Fact]
    public void A_body_with_every_youtube_answer_reads_them_as_given_and_one_without_youtube_carries_none()
    {
        var command = JsonSerializer.Deserialize<ScheduleHeldPostCommand>(
            """{"accountId":"8d4c6a1e-0000-0000-0000-000000000001","scheduledFor":"2026-12-03T15:00:00Z","youTube":{"privacy":"unlisted","madeForKids":true,"alteredContent":false}}""",
            Web)!;
        Assert.Equal(new YouTubeSettings(YouTubePrivacies.Unlisted, true, false), command.YouTube);

        var plain = JsonSerializer.Deserialize<ScheduleHeldPostCommand>("""{"accountId":"8d4c6a1e-0000-0000-0000-000000000001","scheduledFor":"2026-12-03T15:00:00Z"}""", Web)!;
        Assert.Null(plain.YouTube);
    }

    [Fact]
    public void A_youtube_shorts_words_are_held_to_youtubes_limits_and_refused_never_shortened()
    {
        Assert.Null(YouTubeShortRules.WordsProblem(new string('t', 100), new string('d', 5000)));
        Assert.Null(YouTubeShortRules.TitleProblem(string.Concat(Enumerable.Repeat("\U0001F600", 100))));
        Assert.Contains("at most 100 characters and this one has 101", YouTubeShortRules.TitleProblem(new string('t', 101)), StringComparison.Ordinal);
        Assert.Contains("needs a title", YouTubeShortRules.TitleProblem("  "), StringComparison.Ordinal);
        Assert.Contains("needs a title", YouTubeShortRules.TitleProblem(null), StringComparison.Ordinal);
        Assert.Contains("< or >", YouTubeShortRules.TitleProblem("A <b> title"), StringComparison.Ordinal);
        Assert.Contains("at most 5000 bytes", YouTubeShortRules.DescriptionProblem(new string('é', 2501)), StringComparison.Ordinal);
        Assert.Contains("< or >", YouTubeShortRules.DescriptionProblem("a -> b"), StringComparison.Ordinal);
    }

    [Fact]
    public void Each_unanswered_youtube_question_is_named_by_itself()
    {
        Assert.Equal(YouTubeShortRules.PrivacyQuestion, YouTubeShortRules.AnswersProblem(null, true, true));
        Assert.Equal(YouTubeShortRules.PrivacyQuestion, YouTubeShortRules.AnswersProblem("everyone", true, true));
        Assert.Equal(YouTubeShortRules.MadeForKidsQuestion, YouTubeShortRules.AnswersProblem(YouTubePrivacies.Private, null, true));
        Assert.Equal(YouTubeShortRules.AlteredContentQuestion, YouTubeShortRules.AnswersProblem(YouTubePrivacies.Private, false, null));
        Assert.Null(YouTubeShortRules.AnswersProblem(YouTubePrivacies.Public, false, false));
        Assert.StartsWith("Say whether the video is made for kids.", YouTubeShortRules.MadeForKidsQuestion, StringComparison.Ordinal);
    }

    public static TheoryData<ClaimHeldPostCommand> BadClaims => new()
    {
        new ClaimHeldPostCommand(" ", Later, 90),
        new ClaimHeldPostCommand(new string('c', 65), Later, 90),
        new ClaimHeldPostCommand("sender-1", Later, 5),
        new ClaimHeldPostCommand("sender-1", Later, 3601),
        new ClaimHeldPostCommand("sender-1", default, 90),
    };

    [Theory]
    [MemberData(nameof(BadClaims))]
    public Task A_claim_names_its_sender_a_lease_and_the_posts_time(ClaimHeldPostCommand command) =>
        AssertInvalid(Sending().ClaimAsync(Workflow, command));

    public static TheoryData<FinishHeldPostCommand> BadSendOutcomes => new()
    {
        new FinishHeldPostCommand("sender-1", HeldPostStatuses.Scheduled, null, null),
        new FinishHeldPostCommand("sender-1", HeldPostStatuses.Published, "urn:li:share:1", "But it failed."),
        new FinishHeldPostCommand("sender-1", HeldPostStatuses.Published, " ", null),
        new FinishHeldPostCommand("sender-1", HeldPostStatuses.Failed, null, " "),
        new FinishHeldPostCommand("sender-1", HeldPostStatuses.Failed, "urn:li:share:1", "LinkedIn refused it."),
        new FinishHeldPostCommand("", HeldPostStatuses.Failed, null, "LinkedIn refused it."),
    };

    [Theory]
    [MemberData(nameof(BadSendOutcomes))]
    public Task A_sent_post_is_published_with_no_error_or_failed_with_one(FinishHeldPostCommand command) =>
        AssertInvalid(Sending().FinishAsync(Workflow, command));

    [Fact]
    public async Task A_preparation_a_read_and_a_stale_sweep_say_what_they_need()
    {
        await AssertInvalid(Sending().PrepareAsync(Workflow, new PrepareHeldPostCommand(Later, " ")));
        await AssertInvalid(Sending().PrepareAsync(Workflow, new PrepareHeldPostCommand(default, "17900000000000001")));
        await AssertInvalid(Sending().ReadScheduledAsync(Workflow, new ReadScheduledHeldPostCommand(default)));
        await AssertInvalid(Sending().FailStaleAsync(new FailStaleHeldPostsCommand(" ")));
    }

    public static TheoryData<ConnectSocialAccountCommand> BadConnects => new()
    {
        new ConnectSocialAccountCommand("linkedin", "123", "A Page", "cipher", null, null, null),
        new ConnectSocialAccountCommand(SocialAccountPlatforms.YouTube, " ", "A channel", "cipher", null, null, null),
        new ConnectSocialAccountCommand(SocialAccountPlatforms.YouTube, "UC1", " ", "cipher", null, null, null),
        new ConnectSocialAccountCommand(SocialAccountPlatforms.YouTube, "UC1", "A channel\n", "cipher", null, null, null),
        new ConnectSocialAccountCommand(SocialAccountPlatforms.YouTube, "UC1", "A channel", " ", null, null, null),
        new ConnectSocialAccountCommand(SocialAccountPlatforms.YouTube, "UC1", "A channel", "cipher", " ", null, null),
        new ConnectSocialAccountCommand(SocialAccountPlatforms.LinkedInMember, "abc", "A person", "cipher", null, null, Later),
    };

    [Theory]
    [MemberData(nameof(BadConnects))]
    public Task A_connect_names_a_platform_an_account_a_name_and_its_tokens(ConnectSocialAccountCommand command) =>
        AssertInvalid(Accounts().ConnectAsync(Tenant, command));

    [Fact]
    public async Task A_renewal_and_a_problem_say_what_they_need()
    {
        await AssertInvalid(Accounts().RenewAsync(Workflow, new RenewSocialAccountCommand(default, "cipher", null, null, null)));
        await AssertInvalid(Accounts().RenewAsync(Workflow, new RenewSocialAccountCommand(Later, " ", null, null, null)));
        await AssertInvalid(Accounts().MarkNeedsReconnectAsync(Workflow, new SocialAccountProblemCommand(" ")));
        await AssertInvalid(Accounts().DisconnectAsync(Tenant, Guid.Empty));
    }

    [Fact]
    public void A_post_for_linkedin_goes_through_either_linkedin_account_and_each_other_network_through_its_own()
    {
        Assert.Equal(HeldPostPlatforms.LinkedIn, SocialAccountPlatforms.Network(SocialAccountPlatforms.LinkedInOrganization));
        Assert.Equal(HeldPostPlatforms.LinkedIn, SocialAccountPlatforms.Network(SocialAccountPlatforms.LinkedInMember));
        Assert.Equal(HeldPostPlatforms.Instagram, SocialAccountPlatforms.Network(SocialAccountPlatforms.Instagram));
        Assert.DoesNotContain(HeldPostTypes.Article, HeldPostTypes.Publishable);
        Assert.DoesNotContain(HeldPostTypes.ShortScript, HeldPostTypes.Publishable);
    }
}

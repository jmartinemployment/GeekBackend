using System.Data;
using System.Text.Json;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using GeekRepository.Repositories.ContentCreator.MultiAgent;
using GeekRepository.Repositories.Publishing;
using GeekRepository.Repositories.Workspaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// Every refusal the workspace, Content Creator and Publishing stores make before they touch the database, proved with a connection
/// factory that throws if it is asked for a connection: a request that cannot be right comes back invalid_request and never opens one.
/// What only the database enforces (the claim race, the lock-guarded writes, the composite workspace keys) is not exercised here, since
/// no test opens a database; the schema parity tests hold 0113's checks to the code's vocabulary.
/// </summary>
public sealed class StoreValidationTests
{
    private sealed class NoDatabase : IDbConnectionFactory
    {
        public IDbConnection CreateConnection() => throw new InvalidOperationException("This call must be refused before it asks for a connection.");
    }

    private static readonly Guid Workspace = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Workflow = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Media = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement;
    private static readonly JsonElement EmptyArray = JsonDocument.Parse("[]").RootElement;
    private static readonly JsonElement AString = JsonDocument.Parse("\"text\"").RootElement;
    private const string Lock = "worker-1";

    private static AgentRunRepository Workflows() => new(new NoDatabase(), NullLogger<AgentRunRepository>.Instance);
    private static AgentRunStepRepository StepLogs() => new(new NoDatabase(), NullLogger<AgentRunStepRepository>.Instance);
    private static PostRepository Posts() => new(new NoDatabase(), NullLogger<PostRepository>.Instance);
    private static GeekWorkspaceRepository Workspaces() => new(new NoDatabase(), NullLogger<GeekWorkspaceRepository>.Instance);

    private static async Task AssertInvalid<T>(Task<Result<T>> call)
    {
        var result = await call;
        Assert.False(result.IsSuccess);
        Assert.Equal(StoreFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    // ----- The first step comes from the source -----

    [Theory]
    [InlineData(AgentRunSourceTypes.RagProject, AgentRunSteps.IngestionAgent)]
    [InlineData(AgentRunSourceTypes.Text, AgentRunSteps.IngestionAgent)]
    [InlineData(AgentRunSourceTypes.Video, AgentRunSteps.VpsTranscription)]
    public void A_workflow_starts_at_the_step_its_source_runs_first(string sourceType, string firstStep) =>
        Assert.Equal(firstStep, AgentRunSteps.FirstFor(sourceType));

    [Fact]
    public void A_word_that_is_not_a_source_has_no_first_step() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => AgentRunSteps.FirstFor("podcast"));

    // ----- Workspaces -----

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000", "Geek @ Your Spot")]
    [InlineData("66666666-6666-6666-6666-666666666666", "")]
    [InlineData("66666666-6666-6666-6666-666666666666", "   ")]
    [InlineData("66666666-6666-6666-6666-666666666666", "Tab\tin name")]
    public Task A_workspace_needs_an_owner_and_a_plain_name(string owner, string name) =>
        AssertInvalid(Workspaces().CreateAsync(new CreateWorkspaceCommand(Guid.Parse(owner), name, false)));

    [Fact]
    public Task A_workspace_name_is_at_most_255_characters() =>
        AssertInvalid(Workspaces().CreateAsync(new CreateWorkspaceCommand(Guid.NewGuid(), new string('a', 256), false)));

    [Fact]
    public Task A_workspace_is_found_only_by_a_real_owner() => AssertInvalid(Workspaces().GetByOwnerAsync(Guid.Empty));

    // ----- Creating a workflow -----

    public static TheoryData<CreateAgentRunCommand> BadSources => new()
    {
        new(AgentRunMethods.Repurpose, "podcast", null, null, null, "text", null),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.RagProject, null, null, null, null, null),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.RagProject, Guid.NewGuid(), null, null, "and text too", null),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.RagProject, Guid.NewGuid(), null, Guid.NewGuid(), null, null),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.RagProject, Guid.Empty, null, null, null, null),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.Video, null, null, null, null, null),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.Video, null, null, Guid.Empty, null, null),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.Video, null, "an angle", Guid.NewGuid(), null, null),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.Text, null, null, null, "   ", null),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.Text, Guid.NewGuid(), null, null, "text", null),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.Text, null, null, null, "text", new string('t', 256)),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.Text, null, null, null, "nul\0inside", null),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.Text, null, null, null, "text", null, Guid.NewGuid()),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.Video, null, null, Guid.NewGuid(), null, null, Guid.NewGuid()),
        new(AgentRunMethods.Repurpose, AgentRunSourceTypes.RagProject, Guid.NewGuid(), null, null, null, null, Guid.Empty),
        new("long_form", AgentRunSourceTypes.Text, null, null, null, "text", null),
        new("", AgentRunSourceTypes.Text, null, null, null, "text", null),
    };

    [Theory]
    [MemberData(nameof(BadSources))]
    public Task A_run_has_a_known_method_and_names_exactly_the_source_its_type_takes(CreateAgentRunCommand command) =>
        AssertInvalid(Workflows().CreateAsync(Workspace, command));

    [Fact]
    public Task A_workflow_needs_a_workspace() =>
        AssertInvalid(Workflows().CreateAsync(Guid.Empty, new(AgentRunMethods.Repurpose, AgentRunSourceTypes.Text, null, null, null, "text", null)));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(201)]
    public Task A_list_is_1_to_200_rows_and_zero_is_never_read_as_the_default(int limit) =>
        AssertInvalid(Workflows().ListAsync(Workspace, limit));

    // ----- Claiming and holding -----

    [Theory]
    [InlineData("", 90)]
    [InlineData("   ", 90)]
    [InlineData("worker\n1", 90)]
    [InlineData(Lock, 14)]
    [InlineData(Lock, 3601)]
    public Task A_claim_needs_a_plain_lock_id_and_a_lease_of_15_to_3600_seconds(string lockId, int leaseSeconds) =>
        AssertInvalid(Workflows().ClaimAsync(Workflow, new ClaimAgentRunCommand(lockId, leaseSeconds)));

    [Fact]
    public Task A_lock_id_is_at_most_64_characters() =>
        AssertInvalid(Workflows().ClaimAsync(Workflow, new ClaimAgentRunCommand(new string('w', 65), 90)));

    [Theory]
    [InlineData(StoreLimits.MinLeaseSeconds - 1)]
    [InlineData(StoreLimits.MaxLeaseSeconds + 1)]
    public Task A_claim_needs_a_lease_in_range(int leaseSeconds) =>
        AssertInvalid(Workflows().ClaimAsync(Workflow, new ClaimAgentRunCommand(Lock, leaseSeconds)));

    // ----- Moving a workflow -----

    [Theory]
    [InlineData(AgentRunSteps.ParallelGeneration, AgentRunSteps.IngestionAgent)]
    [InlineData(AgentRunSteps.IngestionAgent, AgentRunSteps.IngestionAgent)]
    [InlineData(AgentRunSteps.PlannerInsertion, AgentRunSteps.Done)]
    [InlineData(AgentRunSteps.Pending, AgentRunSteps.Pending)]
    [InlineData("ingestion", AgentRunSteps.ParallelGeneration)]
    public Task A_workflow_only_moves_forward_and_reaches_done_only_by_completing(string from, string to) =>
        AssertInvalid(Workflows().AdvanceAsync(Workflow, new AdvanceAgentRunCommand(Lock, from, to, 90, null, null, null, null, null)));

    [Fact]
    public Task Each_output_is_a_json_object() =>
        AssertInvalid(Workflows().AdvanceAsync(Workflow, new AdvanceAgentRunCommand(
            Lock, AgentRunSteps.IngestionAgent, AgentRunSteps.ParallelGeneration, 90, AString, null, null, null, null)));

    [Fact]
    public Task A_derived_media_id_cannot_be_empty() =>
        AssertInvalid(Workflows().AdvanceAsync(Workflow, new AdvanceAgentRunCommand(
            Lock, AgentRunSteps.ParallelGeneration, AgentRunSteps.VpsFfmpegSlicing, 90, null, null, null, null, [Guid.Empty])));

    [Theory]
    [InlineData(AgentRunSteps.IngestionAgent)]
    [InlineData(AgentRunSteps.ParallelGeneration)]
    [InlineData(AgentRunSteps.PlannerInsertion)]
    public Task A_workflow_waits_for_the_media_server_only_at_a_step_the_server_runs(string step) =>
        AssertInvalid(Workflows().WaitForVpsAsync(Workflow, new WaitForVpsCommand(Lock, step)));

    [Fact]
    public Task A_wait_writes_only_json_objects() =>
        AssertInvalid(Workflows().WaitForVpsAsync(Workflow, new WaitForVpsCommand(Lock, AgentRunSteps.ChannelQaAgent, VideoOutputs: AString)));

    [Theory]
    [InlineData(AgentRunSteps.IngestionAgent, "")]
    [InlineData("nowhere", "The brief failed.")]
    public Task A_failure_says_where_and_what(string step, string error) =>
        AssertInvalid(Workflows().FailAsync(Workflow, new FailAgentRunCommand(Lock, step, error)));

    [Fact]
    public Task A_release_needs_the_lock() =>
        AssertInvalid(Workflows().ReleaseAsync(Workflow, new ReleaseAgentRunCommand("")));

    // ----- The media server's reports -----

    public static TheoryData<ResumeAfterVpsCommand> BadResumes => new()
    {
        new(AgentRunSteps.IngestionAgent, AgentRunSteps.ParallelGeneration, Guid.NewGuid(), EmptyObject, 10, null),
        new(AgentRunSteps.VpsTranscription, AgentRunSteps.Done, Guid.NewGuid(), EmptyObject, 10, null),
        new(AgentRunSteps.VpsFfmpegSlicing, AgentRunSteps.IngestionAgent, Guid.NewGuid(), EmptyObject, 10, null),
        new(AgentRunSteps.VpsTranscription, AgentRunSteps.IngestionAgent, Guid.Empty, EmptyObject, 10, null),
        new(AgentRunSteps.VpsTranscription, AgentRunSteps.IngestionAgent, Guid.NewGuid(), default, 10, null),
        new(AgentRunSteps.VpsTranscription, AgentRunSteps.IngestionAgent, Guid.NewGuid(), EmptyObject, -1, null),
        new(AgentRunSteps.VpsFfmpegSlicing, AgentRunSteps.ChannelQaAgent, Guid.NewGuid(), EmptyObject, 10, [Guid.Empty]),
    };

    [Theory]
    [MemberData(nameof(BadResumes))]
    public Task A_report_names_a_server_step_a_forward_step_the_open_log_and_its_output(ResumeAfterVpsCommand command) =>
        AssertInvalid(Workflows().ResumeAfterVpsAsync(Workspace, Workflow, command));

    public static TheoryData<ExpireVpsWaitCommand> BadExpiries => new()
    {
        new ExpireVpsWaitCommand(AgentRunSteps.IngestionAgent, DateTimeOffset.Parse("2026-12-01T09:00:00Z"), "Too long."),
        new ExpireVpsWaitCommand(AgentRunSteps.VpsTranscription, default, "Too long."),
        new ExpireVpsWaitCommand(AgentRunSteps.VpsFfmpegSlicing, DateTimeOffset.Parse("2026-12-01T09:00:00Z"), " "),
    };

    [Theory]
    [MemberData(nameof(BadExpiries))]
    public Task An_expiry_names_a_server_step_when_the_wait_began_and_why(ExpireVpsWaitCommand command) =>
        AssertInvalid(Workflows().ExpireVpsWaitAsync(Workflow, command));

    [Fact]
    public Task An_expiry_names_a_workflow() =>
        AssertInvalid(Workflows().ExpireVpsWaitAsync(Guid.Empty, new ExpireVpsWaitCommand(AgentRunSteps.VpsTranscription, DateTimeOffset.Parse("2026-12-01T09:00:00Z"), "Too long.")));

    [Fact]
    public Task A_failure_report_says_what_failed() =>
        AssertInvalid(Workflows().FailAfterVpsAsync(Workspace, Workflow, new FailAfterVpsCommand(AgentRunSteps.VpsTranscription, Guid.NewGuid(), " ")));

    // ----- Completing with drafts -----

    private static NewAgentRunDraft Post(string platform, string type, string body = "A draft.", Guid? media = null, JsonElement? slides = null, string? tags = null) =>
        new(platform, type, null, body, media, slides, tags is null ? null : JsonDocument.Parse(tags).RootElement);

    public static TheoryData<NewAgentRunDraft> BadDrafts => new()
    {
        Post(PostPlatforms.YouTube, PostTypes.Article),
        Post(PostPlatforms.Instagram, PostTypes.AuthorityPost),
        Post(PostPlatforms.MetaAds, PostTypes.AuthorityPost),
        Post(PostPlatforms.Facebook, PostTypes.CarouselPdf, media: Media, slides: EmptyArray),
        Post(PostPlatforms.Facebook, PostTypes.AuthorityPost, tags: "[\"one\",\"two\",\"three\"]"),
        Post(PostPlatforms.LinkedIn, PostTypes.Graphic),
        Post(PostPlatforms.YouTube, PostTypes.Graphic, media: Media),
        Post(PostPlatforms.Instagram, PostTypes.Graphic, media: Media, tags: "[\"one\",\"two\",\"three\"]"),
        Post(PostPlatforms.LinkedIn, PostTypes.AuthorityPost) with { LinkUrl = "ftp://site.test/close" },
        Post(PostPlatforms.LinkedIn, PostTypes.AuthorityPost) with { LinkUrl = "https://site.test/a page" },
        Post(PostPlatforms.LinkedIn, PostTypes.AuthorityPost) with { LinkUrl = "/close-faster" },
        Post(PostPlatforms.LinkedIn, PostTypes.AuthorityPost) with { LinkUrl = "https://site.test/" + new string('a', 2031) },
        Post(PostPlatforms.LinkedIn, PostTypes.ShortVideo),
        Post(PostPlatforms.Facebook, PostTypes.VideoLongForm, media: Media),
        Post(PostPlatforms.YouTube, PostTypes.VideoLongForm),
        Post(PostPlatforms.LinkedIn, PostTypes.ShortScript),
        Post(PostPlatforms.LinkedIn, PostTypes.CarouselPdf),
        Post(PostPlatforms.LinkedIn, PostTypes.CarouselPdf, slides: EmptyObject),
        Post(PostPlatforms.LinkedIn, PostTypes.CarouselPdf, slides: EmptyArray),
        Post(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, slides: EmptyArray),
        Post(PostPlatforms.YouTube, PostTypes.ShortVideo),
        Post(PostPlatforms.YouTube, PostTypes.ShortVideo, media: Guid.Empty),
        Post(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, body: "  "),
        Post("tiktok", PostTypes.ShortVideo, media: Media),
        Post(PostPlatforms.LinkedIn, "thread"),
        Post(PostPlatforms.LinkedIn, PostTypes.Article, tags: "[\"one\",\"two\",\"three\"]"),
        Post(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, tags: "[\"one\",\"two\"]"),
        Post(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, tags: "[\"one\",\"#two\",\"three\"]"),
        Post(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, tags: "[\"one\",\"One\",\"three\"]"),
        Post(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, tags: "{\"one\":1}"),
    };

    [Theory]
    [MemberData(nameof(BadDrafts))]
    public Task A_draft_fits_its_network_and_carries_what_its_kind_needs(NewAgentRunDraft post) =>
        AssertInvalid(Workflows().CompleteWithDraftsAsync(Workflow, new CompleteAgentRunCommand(Lock, [post])));

    [Fact]
    public void A_text_post_for_facebook_and_a_graphic_for_each_place_with_their_links_are_drafts()
    {
        Assert.Null(AgentRunDraftRepository.NewDraftProblem(Post(PostPlatforms.Facebook, PostTypes.AuthorityPost) with { LinkUrl = "https://site.test/close" }));
        foreach (var place in new[] { PostPlatforms.LinkedIn, PostPlatforms.Facebook, PostPlatforms.Instagram, PostPlatforms.MetaAds, PostPlatforms.GoogleAds })
            Assert.Null(AgentRunDraftRepository.NewDraftProblem(Post(place, PostTypes.Graphic, media: Media) with { LinkUrl = "https://site.test/close" }));
        Assert.Equal("Only a LinkedIn post has hashtags.",
            AgentRunDraftRepository.NewDraftProblem(Post(PostPlatforms.Facebook, PostTypes.AuthorityPost, tags: "[\"one\",\"two\",\"three\"]")));
        Assert.Equal("A graphic names its file on the media server.", AgentRunDraftRepository.NewDraftProblem(Post(PostPlatforms.LinkedIn, PostTypes.Graphic)));
        Assert.Equal("A link is an absolute http or https address.",
            AgentRunDraftRepository.NewDraftProblem(Post(PostPlatforms.LinkedIn, PostTypes.AuthorityPost) with { LinkUrl = "ftp://site.test/close" }));
    }

    [Fact]
    public void Manual_carousel_pdf_and_multi_image_carousel_drafts_validate_against_stored_media_rules()
    {
        var slide1 = Guid.NewGuid();
        var slide2 = Guid.NewGuid();

        Assert.Null(AgentRunDraftRepository.NewDraftProblem(Post(PostPlatforms.LinkedIn, PostTypes.CarouselPdf, media: Media)));
        Assert.Equal("A carousel names its PDF on the media server.",
            AgentRunDraftRepository.NewDraftProblem(Post(PostPlatforms.LinkedIn, PostTypes.CarouselPdf)));

        Assert.Null(AgentRunDraftRepository.NewDraftProblem(
            Post(PostPlatforms.Instagram, PostTypes.CarouselImages, media: slide1) with { SlideMediaIds = [slide1, slide2] }));
        Assert.Null(AgentRunDraftRepository.NewDraftProblem(
            Post(PostPlatforms.Facebook, PostTypes.CarouselImages, media: slide1) with { SlideMediaIds = [slide1, slide2] }));

        Assert.Equal("A photo carousel takes 2 to 10 slide images.",
            AgentRunDraftRepository.NewDraftProblem(Post(PostPlatforms.Instagram, PostTypes.CarouselImages) with { SlideMediaIds = [slide1] }));
        Assert.Equal("Every carousel slide media id must be a non-empty UUID.",
            AgentRunDraftRepository.NewDraftProblem(Post(PostPlatforms.Instagram, PostTypes.CarouselImages) with { SlideMediaIds = [slide1, Guid.Empty] }));
        Assert.Equal("Only a carousel has slides.",
            AgentRunDraftRepository.NewDraftProblem(Post(PostPlatforms.LinkedIn, PostTypes.AuthorityPost) with { SlideMediaIds = [slide1, slide2] }));
    }

    [Fact]
    public Task A_workflow_completes_with_at_least_one_draft() =>
        AssertInvalid(Workflows().CompleteWithDraftsAsync(Workflow, new CompleteAgentRunCommand(Lock, [])));

    [Fact]
    public void Each_kind_of_post_goes_to_the_networks_that_take_it()
    {
        Assert.True(PostTypes.Fits(PostTypes.Article, PostPlatforms.LinkedIn));
        Assert.True(PostTypes.Fits(PostTypes.AuthorityPost, PostPlatforms.LinkedIn));
        Assert.True(PostTypes.Fits(PostTypes.CarouselPdf, PostPlatforms.LinkedIn));
        Assert.True(PostTypes.Fits(PostTypes.ShortScript, PostPlatforms.YouTube));
        Assert.True(PostTypes.Fits(PostTypes.ShortVideo, PostPlatforms.YouTube));
        Assert.True(PostTypes.Fits(PostTypes.ShortVideo, PostPlatforms.Facebook));
        Assert.True(PostTypes.Fits(PostTypes.ShortVideo, PostPlatforms.Instagram));
        Assert.True(PostTypes.Fits(PostTypes.ShortVideo, PostPlatforms.LinkedIn));
        Assert.True(PostTypes.Fits(PostTypes.VideoLongForm, PostPlatforms.YouTube));
        Assert.False(PostTypes.Fits(PostTypes.VideoLongForm, PostPlatforms.LinkedIn));
        Assert.False(PostTypes.Fits(PostTypes.Article, PostPlatforms.YouTube));
        Assert.True(PostTypes.Fits(PostTypes.AuthorityPost, PostPlatforms.Facebook));
        Assert.False(PostTypes.Fits(PostTypes.AuthorityPost, PostPlatforms.Instagram));
        Assert.True(PostTypes.Fits(PostTypes.AuthorityPost, PostPlatforms.Threads));
        Assert.True(PostTypes.Fits(PostTypes.CarouselImages, PostPlatforms.Threads));
        Assert.True(PostTypes.Fits(PostTypes.ShortVideo, PostPlatforms.Threads));
        // Google Business Profile takes the daily posts' graphics (0127), copied out until an account of it can be connected.
        Assert.Equal(
            [PostPlatforms.LinkedIn, PostPlatforms.Facebook, PostPlatforms.Instagram, PostPlatforms.Threads, PostPlatforms.MetaAds, PostPlatforms.GoogleAds, PostPlatforms.GoogleBusiness],
            PostPlatforms.All.Where(place => PostTypes.Fits(PostTypes.Graphic, place)).OrderBy(place => Array.IndexOf(
                [PostPlatforms.LinkedIn, PostPlatforms.Facebook, PostPlatforms.Instagram, PostPlatforms.Threads, PostPlatforms.MetaAds, PostPlatforms.GoogleAds, PostPlatforms.GoogleBusiness], place)));
        Assert.True(PostTypes.TakesHashtags(PostTypes.AuthorityPost, PostPlatforms.LinkedIn));
        Assert.False(PostTypes.TakesHashtags(PostTypes.AuthorityPost, PostPlatforms.Facebook));
        Assert.False(PostTypes.TakesHashtags(PostTypes.Graphic, PostPlatforms.LinkedIn));
    }

    // ----- Media -----

    private static MediaReferenceRepository References() => new(new NoDatabase());

    [Fact]
    public async Task A_media_check_names_its_workspace_and_file()
    {
        await AssertInvalid(References().IsMediaReferencedAsync(Workspace, Guid.Empty));
        await AssertInvalid(References().IsMediaReferencedAsync(Guid.Empty, Media));
        await AssertInvalid(References().ListStagedUsesAsync(Guid.Empty));
    }

    // ----- Step logs -----

    public static TheoryData<StartAgentRunStepCommand> BadStarts => new()
    {
        new("", AgentRunSteps.IngestionAgent, "rag_brief_agent", 1, EmptyObject, null, null),
        new(Lock, AgentRunSteps.Done, "rag_brief_agent", 1, EmptyObject, null, null),
        new(Lock, AgentRunSteps.Pending, "rag_brief_agent", 1, EmptyObject, null, null),
        new(Lock, AgentRunSteps.IngestionAgent, "  ", 1, EmptyObject, null, null),
        new(Lock, AgentRunSteps.IngestionAgent, new string('a', 49), 1, EmptyObject, null, null),
        new(Lock, AgentRunSteps.IngestionAgent, "rag_brief_agent", 0, EmptyObject, null, null),
        new(Lock, AgentRunSteps.IngestionAgent, "rag_brief_agent", 1, default, null, null),
        new(Lock, AgentRunSteps.IngestionAgent, "rag_brief_agent", 1, EmptyObject, null, new string('m', 65)),
    };

    [Theory]
    [MemberData(nameof(BadStarts))]
    public Task A_log_is_started_for_a_running_step_by_a_named_agent_with_its_input(StartAgentRunStepCommand command) =>
        AssertInvalid(StepLogs().StartAsync(Workflow, command));

    public static TheoryData<FinishAgentRunStepCommand> BadFinishes => new()
    {
        new(Lock, AgentRunStepStatuses.Started, null, EmptyArray, null, null, null, null, null),
        new(Lock, "done", null, EmptyArray, null, null, null, null, null),
        new(Lock, AgentRunStepStatuses.Succeeded, null, EmptyObject, null, null, null, null, null),
        new(Lock, AgentRunStepStatuses.Succeeded, null, default, null, null, null, null, null),
        new(Lock, AgentRunStepStatuses.Failed, null, EmptyArray, null, null, null, null, " "),
        new(Lock, AgentRunStepStatuses.Succeeded, null, EmptyArray, null, null, null, null, "an error on a success"),
        new(Lock, AgentRunStepStatuses.Succeeded, null, EmptyArray, null, -1, null, null, null),
        new(Lock, AgentRunStepStatuses.Succeeded, null, EmptyArray, null, null, null, -5, null),
        new("", AgentRunStepStatuses.Succeeded, null, EmptyArray, null, null, null, null, null),
    };

    [Theory]
    [MemberData(nameof(BadFinishes))]
    public Task A_log_finishes_succeeded_or_failed_with_its_tool_calls_and_a_failure_says_why(FinishAgentRunStepCommand command) =>
        AssertInvalid(StepLogs().FinishAsync(Workflow, Guid.NewGuid(), command));

    [Theory]
    [InlineData(-1L, 50)]
    [InlineData(null, 0)]
    public Task A_timeline_read_has_a_position_and_a_size_in_range(long? after, int limit) =>
        AssertInvalid(StepLogs().ListAsync(Workspace, Workflow, after, limit));

    // ----- Drafts -----

    private static AgentRunDraftRepository Drafts() => new(new NoDatabase(), NullLogger<AgentRunDraftRepository>.Instance);

    [Fact]
    public Task An_edit_keeps_some_text() =>
        AssertInvalid(Drafts().UpdateAsync(Workspace, Guid.NewGuid(), new UpdateDraftCommand(null, "   ", null)));

    [Fact]
    public Task An_edit_gives_slides_as_an_array() =>
        AssertInvalid(Drafts().UpdateAsync(Workspace, Guid.NewGuid(), new UpdateDraftCommand(null, "Text.", EmptyObject)));

    [Fact]
    public Task An_edit_names_no_empty_pdf() =>
        AssertInvalid(Drafts().UpdateAsync(Workspace, Guid.NewGuid(), new UpdateDraftCommand(null, "Text.", EmptyArray, PdfMediaId: Guid.Empty)));

    [Fact]
    public Task An_edit_names_a_new_pdf_only_with_the_slides_it_was_drawn_from() =>
        AssertInvalid(Drafts().UpdateAsync(Workspace, Guid.NewGuid(), new UpdateDraftCommand(null, "Text.", null, PdfMediaId: Media)));

    [Fact]
    public Task An_edits_title_is_at_most_255_characters() =>
        AssertInvalid(Drafts().UpdateAsync(Workspace, Guid.NewGuid(), new UpdateDraftCommand(new string('t', 256), "Text.", null)));

    [Fact]
    public async Task A_draft_is_read_and_deleted_by_its_workspace_and_id()
    {
        await AssertInvalid(Drafts().DeleteAsync(Guid.Empty, Guid.NewGuid()));
        await AssertInvalid(Drafts().DeleteAsync(Workspace, Guid.Empty));
        await AssertInvalid(Drafts().GetAsync(Guid.Empty, Guid.NewGuid()));
        await AssertInvalid(Drafts().ListAsync(Workspace, 0));
    }

    // ----- A project's mark -----

    private static ProjectMarkRepository Marks() => new(new NoDatabase(), NullLogger<ProjectMarkRepository>.Instance);

    [Fact]
    public async Task A_mark_is_a_picture_of_a_kept_type_within_its_size_with_the_prompt_it_was_made_from()
    {
        SaveProjectMarkCommand[] bad =
        [
            new([], "image/webp", "A wordmark."),
            new(new byte[ProjectMarkLimits.MaxImageBytes + 1], "image/webp", "A wordmark."),
            new([1, 2, 3], "image/gif", "A wordmark."),
            new([1, 2, 3], "image/webp", "  "),
            new([1, 2, 3], "image/webp", new string('p', ProjectMarkLimits.MaxPromptCharacters + 1)),
            new([1, 2, 3], "image/webp", "nul\0inside"),
        ];
        foreach (var command in bad) await AssertInvalid(Marks().SaveAsync(Workspace, Guid.NewGuid(), command));
        Assert.Null(ProjectMarkLimits.Problem(new SaveProjectMarkCommand([1, 2, 3], "image/webp", "A wordmark.")));
    }

    [Fact]
    public async Task A_mark_is_read_and_kept_by_its_workspace_and_project()
    {
        await AssertInvalid(Marks().GetAsync(Guid.Empty, Guid.NewGuid()));
        await AssertInvalid(Marks().GetAsync(Workspace, Guid.Empty));
        await AssertInvalid(Marks().SaveAsync(Guid.Empty, Guid.NewGuid(), new SaveProjectMarkCommand([1], "image/webp", "A wordmark.")));
    }

    // ----- Posts -----

    [Fact]
    public Task A_post_list_filters_only_on_a_real_status() => AssertInvalid(Posts().ListAsync(Workspace, "archived", 50));

    [Fact]
    public Task A_draft_is_no_longer_a_post_status() => AssertInvalid(Posts().ListAsync(Workspace, "draft", 50));

    [Fact]
    public Task A_post_is_deleted_by_its_workspace_and_id() => AssertInvalid(Posts().DeleteAsync(Guid.Empty, Guid.NewGuid()));

    // ----- CTA library -----

    private static CtaRepository Ctas() => new(new NoDatabase(), NullLogger<CtaRepository>.Instance);

    private const string Assessment = "https://www.geekatyourspot.com/architectural-infrastructure-audit";

    public static TheoryData<SaveCtaCommand> BadCtas => new()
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
    public Task A_cta_has_a_label_a_purpose_and_an_absolute_https_address(SaveCtaCommand command) =>
        AssertInvalid(Ctas().CreateAsync(Workspace, command));

    [Fact]
    public Task An_edit_is_checked_as_a_new_cta_is() =>
        AssertInvalid(Ctas().UpdateAsync(Workspace, Guid.NewGuid(), new SaveCtaCommand("Audit", "Book the audit.", "ftp://example.test/x", true)));

    [Fact]
    public Task A_cta_belongs_to_a_workspace() =>
        AssertInvalid(Ctas().CreateAsync(Guid.Empty, new SaveCtaCommand("Audit", "Book the audit.", Assessment, true)));

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public Task A_library_read_is_1_to_200_rows(int limit) => AssertInvalid(Ctas().ListAsync(Workspace, activeOnly: true, limit));

    [Fact]
    public void A_cta_is_stored_trimmed_with_its_address_in_one_form()
    {
        var problem = CtaRepository.Checked(
            new SaveCtaCommand("  Audit  ", "  Book the audit.  ", "  HTTPS://WWW.GeekAtYourSpot.com/architectural-infrastructure-audit  ", false),
            out var stored);

        Assert.Null(problem);
        Assert.Equal(new SaveCtaCommand("Audit", "Book the audit.", Assessment, false), stored);
    }

    // ----- Scheduling, sending and accounts (Step 6) -----

    private static PostSendingRepository Sending() => new(new NoDatabase());
    private static SocialAccountRepository Accounts() => new(new NoDatabase(), NullLogger<SocialAccountRepository>.Instance);
    private static readonly DateTimeOffset Later = DateTimeOffset.Parse("2026-12-03T15:00:00Z");

    private static ConnectChoiceRepository Choices() => new(new NoDatabase());

    [Fact]
    public async Task A_held_choice_names_its_workspace_a_platform_an_offer_and_when_it_lapses_before_any_connection_is_asked_for()
    {
        await AssertInvalid(Choices().HoldAsync(Guid.Empty, new HoldConnectChoiceCommand(SocialAccountPlatforms.Facebook, "sealed", Later)));
        await AssertInvalid(Choices().HoldAsync(Workspace, new HoldConnectChoiceCommand("myspace", "sealed", Later)));
        await AssertInvalid(Choices().HoldAsync(Workspace, new HoldConnectChoiceCommand(SocialAccountPlatforms.Facebook, " ", Later)));
        await AssertInvalid(Choices().HoldAsync(Workspace, new HoldConnectChoiceCommand(SocialAccountPlatforms.Facebook, "sealed", default)));
        await AssertInvalid(Choices().HoldAsync(Workspace, new HoldConnectChoiceCommand(
            SocialAccountPlatforms.Facebook, new string('s', ConnectChoiceRepository.LongestSealedOffers + 1), Later)));
        await AssertInvalid(Choices().GetAsync(Workspace, Guid.Empty));
        await AssertInvalid(Choices().GetAsync(Guid.Empty, Workflow));
        await AssertInvalid(Choices().TakeAsync(Workspace, Guid.Empty));
        await AssertInvalid(Choices().TakeAsync(Guid.Empty, Workflow));
        Assert.Null(ConnectChoiceRepository.HoldProblem(new HoldConnectChoiceCommand(
            SocialAccountPlatforms.LinkedInOrganization, new string('s', ConnectChoiceRepository.LongestSealedOffers), Later)));
    }

    private static NewPostCommand LinkedInPost(Guid? draft = null, Guid? account = null, DateTimeOffset? at = null) => new(
        draft ?? Guid.NewGuid(), PostPlatforms.LinkedIn, PostTypes.AuthorityPost, null, "Words.", null, null, null, account ?? Guid.NewGuid(), at ?? Later);

    private static NewPostCommand Short(YouTubeSettings? youTube) => new(
        Guid.NewGuid(), PostPlatforms.YouTube, PostTypes.ShortVideo, "A Short", "Its text.", Media, null, null, Guid.NewGuid(), Later, youTube);

    public static TheoryData<NewPostCommand> BadPosts => new()
    {
        LinkedInPost(draft: Guid.Empty),
        LinkedInPost(account: Guid.Empty),
        LinkedInPost(at: default(DateTimeOffset)),
        LinkedInPost() with { Platform = "myspace" },
        LinkedInPost() with { PostType = PostTypes.Article },
        LinkedInPost() with { PostType = PostTypes.ShortScript, Platform = PostPlatforms.YouTube },
        LinkedInPost() with { Platform = PostPlatforms.YouTube },
        LinkedInPost() with { BodyText = "  " },
        LinkedInPost() with { BodyText = "nul\0inside" },
        LinkedInPost() with { Title = new string('t', 256) },
        LinkedInPost() with { CarouselSlides = EmptyArray },
        LinkedInPost() with { PostType = PostTypes.CarouselPdf },
        LinkedInPost() with { PostType = PostTypes.CarouselPdf, CarouselSlides = EmptyObject },
        LinkedInPost() with { PostType = PostTypes.CarouselPdf, CarouselSlides = EmptyArray },
        LinkedInPost() with { Hashtags = AString },
        LinkedInPost() with { MediaId = Guid.Empty },
        LinkedInPost() with { Platform = PostPlatforms.Instagram },
        LinkedInPost() with { Platform = PostPlatforms.Facebook, Hashtags = JsonDocument.Parse("[\"one\",\"two\",\"three\"]").RootElement },
        LinkedInPost() with { PostType = PostTypes.Graphic },
        LinkedInPost() with { PostType = PostTypes.Graphic, Platform = PostPlatforms.MetaAds, MediaId = Media },
        LinkedInPost() with { PostType = PostTypes.Graphic, Platform = PostPlatforms.GoogleAds, MediaId = Media },
        LinkedInPost() with { LinkUrl = "javascript:alert(1)" },
        Short(new YouTubeSettings(YouTubePrivacies.Public, false, false)) with { MediaId = null },
    };

    [Theory]
    [MemberData(nameof(BadPosts))]
    public Task A_post_is_a_sent_kind_for_its_network_with_a_draft_an_account_and_a_time(NewPostCommand command) =>
        AssertInvalid(Posts().CreateAsync(Workspace, command));

    [Fact]
    public Task A_post_needs_a_workspace() => AssertInvalid(Posts().CreateAsync(Guid.Empty, LinkedInPost()));

    [Fact]
    public void A_post_written_whole_has_no_problem()
    {
        Assert.Null(PostRepository.NewPostProblem(LinkedInPost()));
        Assert.Null(PostRepository.NewPostProblem(Short(new YouTubeSettings(YouTubePrivacies.Public, false, false))));
        Assert.Null(PostRepository.NewPostProblem(LinkedInPost() with { Platform = PostPlatforms.Facebook, LinkUrl = "https://site.test/close" }));
        foreach (var place in new[] { PostPlatforms.LinkedIn, PostPlatforms.Facebook, PostPlatforms.Instagram })
            Assert.Null(PostRepository.NewPostProblem(LinkedInPost() with { Platform = place, PostType = PostTypes.Graphic, MediaId = Media, LinkUrl = "https://site.test/close" }));
    }

    [Theory]
    [InlineData(PostPlatforms.MetaAds, "An ad for Meta is not posted: copy its words and its files into Meta Ads Manager.")]
    [InlineData(PostPlatforms.GoogleAds, "An ad for Google is not posted: copy its words and its files into Google Ads.")]
    public void An_ad_is_never_a_post_and_the_refusal_says_where_it_is_copied(string place, string refusal) =>
        Assert.Equal(refusal, PostRepository.NewPostProblem(LinkedInPost() with { Platform = place, PostType = PostTypes.Graphic, MediaId = Media }));

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("friends")]
    [InlineData("Public")]
    [InlineData("")]
    public async Task A_shorts_youtube_privacy_is_one_youtube_has_and_the_refusal_asks_the_question(string privacy)
    {
        var refused = await Posts().CreateAsync(Workspace, Short(new YouTubeSettings(privacy, false, false)));

        Assert.Equal((StoreFailureCodes.InvalidRequest, YouTubeShortRules.PrivacyQuestion), (refused.ErrorCode, refused.Error));
    }

    [Fact]
    public async Task A_short_without_youtubes_answers_is_refused_with_the_first_question()
    {
        var refused = await Posts().CreateAsync(Workspace, Short(null));

        Assert.Equal((StoreFailureCodes.InvalidRequest, YouTubeShortRules.PrivacyQuestion), (refused.ErrorCode, refused.Error));
    }

    [Fact]
    public async Task Youtubes_answers_on_any_post_but_a_short_are_refused()
    {
        var refused = await Posts().CreateAsync(Workspace, LinkedInPost() with { YouTube = new YouTubeSettings(YouTubePrivacies.Public, false, false) });

        Assert.StartsWith("Only a YouTube video is asked YouTube's questions", refused.Error, StringComparison.Ordinal);
    }

    private const string PostBody = """
        "draftId":"8d4c6a1e-0000-0000-0000-000000000002","platform":"youtube","postType":"short_video","title":"A Short","bodyText":"Its text.",
        "mediaId":"8d4c6a1e-0000-0000-0000-000000000003","accountId":"8d4c6a1e-0000-0000-0000-000000000001","scheduledFor":"2026-12-03T15:00:00Z"
        """;

    [Theory]
    [InlineData("""{"privacy":"public","alteredContent":false}""")]
    [InlineData("""{"privacy":"public","madeForKids":false}""")]
    [InlineData("""{"madeForKids":false,"alteredContent":false}""")]
    [InlineData("""{"privacy":"public","madeForKids":null,"alteredContent":false}""")]
    public void A_youtube_answer_left_out_of_the_body_is_refused_as_it_is_read_never_read_as_false(string youTube) =>
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<NewPostCommand>("{" + PostBody + ",\"youTube\":" + youTube + "}", Web));

    [Fact]
    public void A_body_with_every_youtube_answer_reads_them_as_given_and_one_without_youtube_carries_none()
    {
        var command = JsonSerializer.Deserialize<NewPostCommand>(
            "{" + PostBody + ""","youTube":{"privacy":"unlisted","madeForKids":true,"alteredContent":false}}""", Web)!;
        Assert.Equal(new YouTubeSettings(YouTubePrivacies.Unlisted, true, false), command.YouTube);

        var plain = JsonSerializer.Deserialize<NewPostCommand>("{" + PostBody + "}", Web)!;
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

    public static TheoryData<ClaimPostCommand> BadClaims => new()
    {
        new ClaimPostCommand(" ", Later, 90),
        new ClaimPostCommand(new string('c', 65), Later, 90),
        new ClaimPostCommand("sender-1", Later, 5),
        new ClaimPostCommand("sender-1", Later, 3601),
        new ClaimPostCommand("sender-1", default, 90),
    };

    [Theory]
    [MemberData(nameof(BadClaims))]
    public Task A_claim_names_its_sender_a_lease_and_the_posts_time(ClaimPostCommand command) =>
        AssertInvalid(Sending().ClaimAsync(Workflow, command));

    public static TheoryData<FinishPostCommand> BadSendOutcomes => new()
    {
        new FinishPostCommand("sender-1", PostStatuses.Scheduled, null, null),
        new FinishPostCommand("sender-1", PostStatuses.Published, "urn:li:share:1", "But it failed."),
        new FinishPostCommand("sender-1", PostStatuses.Published, " ", null),
        new FinishPostCommand("sender-1", PostStatuses.Failed, null, " "),
        new FinishPostCommand("sender-1", PostStatuses.Failed, "urn:li:share:1", "LinkedIn refused it."),
        new FinishPostCommand("", PostStatuses.Failed, null, "LinkedIn refused it."),
        new FinishPostCommand("sender-1", PostStatuses.NotSent, null, "It was a demo post."),
        new FinishPostCommand("sender-1", PostStatuses.NotSent, "urn:li:share:1", null),
        new FinishPostCommand("sender-1", PostStatuses.Published, "urn:li:share:1", null, PostFailureKinds.Other),
        new FinishPostCommand("sender-1", PostStatuses.NotSent, null, null, PostFailureKinds.MissedTime),
        new FinishPostCommand("sender-1", PostStatuses.Failed, null, "LinkedIn refused it.", "unknown_kind"),
    };

    [Theory]
    [MemberData(nameof(BadSendOutcomes))]
    public Task A_sent_post_is_published_with_no_error_failed_with_one_or_not_sent_with_neither(FinishPostCommand command) =>
        AssertInvalid(Sending().FinishAsync(Workflow, command));

    [Fact]
    public async Task A_preparation_a_read_and_a_stale_sweep_say_what_they_need()
    {
        await AssertInvalid(Sending().PrepareAsync(Workflow, new PreparePostCommand(Later, " ")));
        await AssertInvalid(Sending().PrepareAsync(Workflow, new PreparePostCommand(default, "17900000000000001")));
        await AssertInvalid(Sending().ReadScheduledAsync(Workflow, new ReadScheduledPostCommand(default)));
        await AssertInvalid(Sending().FailStaleAsync(new FailStalePostsCommand(" ")));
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
        AssertInvalid(Accounts().ConnectAsync(Workspace, command));

    [Theory]
    [InlineData("linkedin", "Juniper Ledger")]
    [InlineData(SocialAccountPlatforms.Facebook, " ")]
    [InlineData(SocialAccountPlatforms.Facebook, "Juniper\tLedger")]
    public Task A_demo_connection_names_a_platform_and_a_plain_name(string platform, string name) =>
        AssertInvalid(Accounts().ConnectDemoAsync(Workspace, new ConnectDemoAccountCommand(platform, name)));

    [Fact]
    public Task A_demo_connections_name_is_at_most_255_characters() =>
        AssertInvalid(Accounts().ConnectDemoAsync(Workspace, new ConnectDemoAccountCommand(SocialAccountPlatforms.Instagram, new string('a', 256))));

    [Fact]
    public Task Marking_a_workspace_as_the_demos_needs_the_workspace() =>
        AssertInvalid(Workspaces().MarkDemoAsync(Guid.Empty));

    [Fact]
    public Task Recording_the_demos_copy_as_done_needs_the_workspace() =>
        AssertInvalid(Workspaces().MarkDemoFilledAsync(Guid.Empty));

    [Fact]
    public async Task A_renewal_and_a_problem_say_what_they_need()
    {
        await AssertInvalid(Accounts().RenewAsync(Workflow, new RenewSocialAccountCommand(default, "cipher", null, null, null)));
        await AssertInvalid(Accounts().RenewAsync(Workflow, new RenewSocialAccountCommand(Later, " ", null, null, null)));
        await AssertInvalid(Accounts().MarkNeedsReconnectAsync(Workflow, new SocialAccountProblemCommand(" ")));
        await AssertInvalid(Accounts().DisconnectAsync(Workspace, Guid.Empty));
    }

    [Fact]
    public void A_post_for_linkedin_goes_through_either_linkedin_account_and_each_other_network_through_its_own()
    {
        Assert.Equal(PostPlatforms.LinkedIn, SocialAccountPlatforms.Network(SocialAccountPlatforms.LinkedInOrganization));
        Assert.Equal(PostPlatforms.LinkedIn, SocialAccountPlatforms.Network(SocialAccountPlatforms.LinkedInMember));
        Assert.Equal(PostPlatforms.Instagram, SocialAccountPlatforms.Network(SocialAccountPlatforms.Instagram));
        Assert.DoesNotContain(PostTypes.Article, PostTypes.Publishable);
        Assert.DoesNotContain(PostTypes.ShortScript, PostTypes.Publishable);
    }

    // ----- The Media Library -----

    private static MediaLibraryRepository Libraries() => new(new NoDatabase(), NullLogger<MediaLibraryRepository>.Instance);
    private static StagedMediaRepository Staged() => new(new NoDatabase(), NullLogger<StagedMediaRepository>.Instance);

    public static TheoryData<SetMediaLibraryCommand> BadLocations => new()
    {
        new SetMediaLibraryCommand(null, "vol"),
        new SetMediaLibraryCommand(" ", "vol"),
        new SetMediaLibraryCommand(new string('a', MediaLibraryLimits.MaxLocationCharacters + 1), "vol"),
        new SetMediaLibraryCommand("/Volumes/Seagate\nlibrary", "vol"),
        new SetMediaLibraryCommand("/Volumes/Seagate/library", null),
        new SetMediaLibraryCommand("/Volumes/Seagate/library", " "),
        new SetMediaLibraryCommand("/Volumes/Seagate/library", new string('v', MediaLibraryLimits.MaxVolumeIdCharacters + 1)),
    };

    [Theory]
    [MemberData(nameof(BadLocations))]
    public Task A_library_location_is_a_folders_path_and_its_drives_identity_within_their_widths(SetMediaLibraryCommand command) =>
        AssertInvalid(Libraries().SetAsync(Workspace, command));

    [Fact]
    public async Task A_library_location_is_read_and_set_for_a_named_workspace_only()
    {
        await AssertInvalid(Libraries().GetAsync(Guid.Empty));
        await AssertInvalid(Libraries().SetAsync(Guid.Empty, new SetMediaLibraryCommand("/Volumes/Seagate/library", "vol")));
        await AssertInvalid(Libraries().SetAsync(Workspace, null!));
    }

    public static TheoryData<RecordUploadCommand> BadUploads => new()
    {
        new RecordUploadCommand(Guid.Empty, MediaFileKinds.Video, "talk.mp4", "video/mp4", null),
        new RecordUploadCommand(Media, "audio", "talk.mp3", "audio/mpeg", null),
        new RecordUploadCommand(Media, MediaFileKinds.Video, " ", "video/mp4", null),
        new RecordUploadCommand(Media, MediaFileKinds.Video, new string('a', MediaLibraryLimits.MaxNameCharacters + 1), "video/mp4", null),
        new RecordUploadCommand(Media, MediaFileKinds.Video, "talk\u0001.mp4", "video/mp4", null),
        new RecordUploadCommand(Media, MediaFileKinds.Video, "talk.mp4", " ", null),
        new RecordUploadCommand(Media, MediaFileKinds.Video, "talk.mp4", new string('a', MediaLibraryLimits.MaxContentTypeCharacters + 1), null),
        new RecordUploadCommand(Media, MediaFileKinds.Video, "talk.mp4", "video/mp4", " "),
        new RecordUploadCommand(Media, MediaFileKinds.Video, "talk.mp4", "video/mp4", "/Volumes/Seagate/library/video/talk.mp4"),
        new RecordUploadCommand(Media, MediaFileKinds.Video, "talk.mp4", "video/mp4", "E:\\library\\talk.mp4"),
        new RecordUploadCommand(Media, MediaFileKinds.Video, "talk.mp4", "video/mp4", "video/../../talk.mp4"),
    };

    [Theory]
    [MemberData(nameof(BadUploads))]
    public Task A_persons_file_is_recorded_only_with_its_id_kind_plain_name_and_type_and_a_library_name_inside_the_library(RecordUploadCommand command) =>
        AssertInvalid(Staged().RecordUploadAsync(Workspace, command));

    private static MadeMedia Clip(Guid? id = null, string kind = MediaFileKinds.Video) => new(id ?? Guid.NewGuid(), kind, "Talk.mp4 (clip 1)", "video/mp4");

    public static TheoryData<RecordMadeMediaCommand> BadMade => new()
    {
        new RecordMadeMediaCommand(Workflow, []),
        new RecordMadeMediaCommand(Workflow, Enumerable.Range(0, StagedMediaRepository.MaxMadeFiles + 1).Select(_ => Clip()).ToList()),
        new RecordMadeMediaCommand(Guid.Empty, [Clip()]),
        new RecordMadeMediaCommand(Workflow, [Clip(Guid.Empty)]),
        new RecordMadeMediaCommand(Workflow, [Clip(Media), Clip(Media)]),
        new RecordMadeMediaCommand(Workflow, [Clip(kind: "audio")]),
        new RecordMadeMediaCommand(Workflow, [new MadeMedia(Media, MediaFileKinds.Video, "", "video/mp4")]),
    };

    [Theory]
    [MemberData(nameof(BadMade))]
    public Task Files_ai_made_are_recorded_one_to_fifty_at_a_time_each_named_once_and_plainly(RecordMadeMediaCommand command) =>
        AssertInvalid(Staged().RecordMadeAsync(Workspace, command));

    public static TheoryData<RecordDrawnMediaCommand> BadDrawn => new()
    {
        new RecordDrawnMediaCommand(Guid.Empty, Workflow, MediaFileKinds.Pdf, "Shorter close.pdf", "application/pdf"),
        new RecordDrawnMediaCommand(Media, Guid.Empty, MediaFileKinds.Pdf, "Shorter close.pdf", "application/pdf"),
        new RecordDrawnMediaCommand(Media, Workflow, "deck", "Shorter close.pdf", "application/pdf"),
        new RecordDrawnMediaCommand(Media, Workflow, MediaFileKinds.Pdf, " ", "application/pdf"),
        new RecordDrawnMediaCommand(Media, Workflow, MediaFileKinds.Pdf, "Shorter\u0001close.pdf", "application/pdf"),
        new RecordDrawnMediaCommand(Media, Workflow, MediaFileKinds.Pdf, "Shorter close.pdf", " "),
    };

    [Theory]
    [MemberData(nameof(BadDrawn))]
    public Task A_file_geekapi_drew_is_recorded_only_with_its_id_a_run_if_any_its_kind_and_a_plain_name_and_type(RecordDrawnMediaCommand command) =>
        AssertInvalid(Staged().RecordDrawnAsync(Workspace, command));

    [Fact]
    public async Task Each_call_on_one_staged_file_names_its_workspace_and_the_file()
    {
        await AssertInvalid(Staged().RecordDrawnAsync(Guid.Empty, new RecordDrawnMediaCommand(Media, null, MediaFileKinds.Pdf, "Shorter close.pdf", "application/pdf")));
        await AssertInvalid(Staged().RecordDrawnAsync(Workspace, null!));
        await AssertInvalid(Staged().DiscardDrawnAsync(Guid.Empty, Media));
        await AssertInvalid(Staged().DiscardDrawnAsync(Workspace, Guid.Empty));

        foreach (var (workspace, media) in new[] { (Guid.Empty, Media), (Workspace, Guid.Empty) })
        {
            await AssertInvalid(Staged().GetAsync(workspace, media));
            await AssertInvalid(Staged().MarkStoredAsync(workspace, media));
            await AssertInvalid(Staged().MarkSavedAsync(workspace, media, new MarkSavedCommand("video/talk.mp4")));
            await AssertInvalid(Staged().MarkStagingDeletedAsync(workspace, media));
        }

        await AssertInvalid(Staged().RecordUploadAsync(Guid.Empty, new RecordUploadCommand(Media, MediaFileKinds.Video, "talk.mp4", "video/mp4", null)));
        await AssertInvalid(Staged().RecordMadeAsync(Guid.Empty, new RecordMadeMediaCommand(Workflow, [Clip()])));
        await AssertInvalid(Staged().ListUnsavedAsync(Guid.Empty));
        await AssertInvalid(Staged().RecordUploadAsync(Workspace, null!));
        await AssertInvalid(Staged().RecordMadeAsync(Workspace, null!));
        await AssertInvalid(Staged().MarkSavedAsync(Workspace, Media, null!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("/video/talk.mp4")]
    [InlineData("\\video\\talk.mp4")]
    [InlineData("C:talk.mp4")]
    [InlineData("..")]
    [InlineData("video/.../talk.mp4")]
    [InlineData("video/talk\t.mp4")]
    [InlineData("video/")]
    public Task A_saved_name_is_a_file_inside_the_library(string? libraryName) =>
        AssertInvalid(Staged().MarkSavedAsync(Workspace, Media, new MarkSavedCommand(libraryName)));

    [Theory]
    [InlineData("video/talk.mp4")]
    [InlineData("video\\2026\\talk.mp4")]
    [InlineData("Images/..hidden.png")]
    [InlineData("video/talk..mp4")]
    [InlineData("Documents/carousel 1.pdf")]
    public void A_name_inside_the_library_is_taken_however_its_separators_are_written(string libraryName) =>
        Assert.Null(MediaLibraryLimits.LibraryNameProblem(libraryName));
}

using System.Text.Json;
using System.Text.Json.Nodes;
using GeekAPI.HttpClients;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Tools;
using GeekAPI.Services.Social.Graphics;
using GeekAPI.Services.Workflow.Domain.Enums;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekBackend.Tests.Scheduling;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.SemanticKernel;
using static GeekBackend.Tests.Repurposing.RepurposeOrchestratorTests;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The durable half: a claimed workflow goes through its phases and leaves its drafts; a phase's outputs are written when it ends,
/// extending the lease; a phase still running at its limit is stopped and fails the workflow; a step that cannot go on fails the
/// workflow with its reason; a lost lock stops it without writing; a shutdown releases it; a held lock is looked at again when it
/// lapses; a claim or a failure GeekRepository answers with an error stops GeekAPI. Also the tools' arguments as the model sends them, and the article's schema as offered.
/// </summary>
public class RepurposeWorkerTests
{
    private static readonly Guid Owner = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");

    private sealed class Store(AgentRun workflow) : IAgentRunStore
    {
        public AgentRun Workflow { get; private set; } = workflow;
        public string ClaimOutcome { get; init; } = AgentRunClaimOutcomes.Claimed;
        public DateTimeOffset? HeldUntil { get; init; }
        public string? AdvanceRefusal { get; init; }
        public string? ClaimRefusal { get; init; }
        public string? FailRefusal { get; init; }
        public List<ClaimAgentRunCommand> Claims { get; } = [];
        public List<AdvanceAgentRunCommand> Advances { get; } = [];
        public List<FailAgentRunCommand> Fails { get; } = [];
        public List<ReleaseAgentRunCommand> Releases { get; } = [];
        public CompleteAgentRunCommand? Completed { get; private set; }

        /// <summary>
        /// The media records the completion's one write marks each drawn file stored in (a carousel's PDF, a graphic's picture, once each
        /// however many drafts name it), as the repository's transaction does.
        /// </summary>
        public StagedFiles Staged { get; init; } = new();
        public string? CompleteRefusal { get; init; }
        public Action<string>? Timeline { get; init; }

        public Task<Result<AgentRunClaim>> ClaimAsync(Guid runId, ClaimAgentRunCommand command, CancellationToken ct = default)
        {
            Claims.Add(command);
            if (ClaimRefusal is { } code) return Task.FromResult(Result<AgentRunClaim>.Failure("GeekRepository did not answer.", code));
            return Task.FromResult(Result<AgentRunClaim>.Success(ClaimOutcome == AgentRunClaimOutcomes.Claimed
                ? new AgentRunClaim(ClaimOutcome, Workflow with { WorkerLockId = command.LockId }, DateTimeOffset.UtcNow.AddSeconds(command.LeaseSeconds), AgentRunStatuses.InProgress)
                : new AgentRunClaim(ClaimOutcome, null, HeldUntil, Workflow.Status)));
        }

        public Task<Result<AgentRun>> AdvanceAsync(Guid runId, AdvanceAgentRunCommand command, CancellationToken ct = default)
        {
            if (AdvanceRefusal is { } code) return Task.FromResult(Result<AgentRun>.Failure("Refused.", code));
            Advances.Add(command);
            Workflow = Workflow with
            {
                CurrentStep = command.ToStep,
                ContentBrief = command.ContentBrief ?? Workflow.ContentBrief,
                EditorialOutputs = command.EditorialOutputs ?? Workflow.EditorialOutputs,
                VideoOutputs = command.VideoOutputs ?? Workflow.VideoOutputs,
                QaReport = command.QaReport ?? Workflow.QaReport,
            };
            return Task.FromResult(Result<AgentRun>.Success(Workflow));
        }

        public Task<Result<AgentRun>> FailAsync(Guid runId, FailAgentRunCommand command, CancellationToken ct = default)
        {
            Fails.Add(command);
            return Task.FromResult(FailRefusal is { } code
                ? Result<AgentRun>.Failure("GeekRepository did not answer.", code)
                : Result<AgentRun>.Success(Workflow with { Status = AgentRunStatuses.Failed }));
        }

        public Task<Result<AgentRun>> ReleaseAsync(Guid runId, ReleaseAgentRunCommand command, CancellationToken ct = default)
        {
            Releases.Add(command);
            return Task.FromResult(Result<AgentRun>.Success(Workflow));
        }

        public Task<Result<IReadOnlyList<AgentRunDraft>>> CompleteWithDraftsAsync(Guid runId, CompleteAgentRunCommand command, CancellationToken ct = default)
        {
            Timeline?.Invoke("complete");
            if (CompleteRefusal is { } refusal) return Task.FromResult(Result<IReadOnlyList<AgentRunDraft>>.Failure("Refused.", refusal));
            var marked = new HashSet<Guid>();
            foreach (var draft in command.Drafts.Where(d => d.PostType is PostTypes.CarouselPdf or PostTypes.Graphic))
            {
                var kind = draft.PostType == PostTypes.CarouselPdf ? MediaFileKinds.Pdf : MediaFileKinds.Image;
                if (draft.MediaId is not { } named
                    || (marked.Add(named) && !Staged.MarkDrawnStored(Workflow.WorkspaceId, named, runId, kind)))
                    return Task.FromResult(Result<IReadOnlyList<AgentRunDraft>>.Failure("A drawn file is not waiting for its draft.", StoreFailureCodes.Conflict));
                // An Ad's kept picture is marked stored the same way, once (GeekRepository's AgentRunRepository does the same).
                if (draft.PictureMediaId is { } picture && marked.Add(picture) && !Staged.MarkDrawnStored(Workflow.WorkspaceId, picture, runId, MediaFileKinds.Image))
                    return Task.FromResult(Result<IReadOnlyList<AgentRunDraft>>.Failure("A drawn picture is not waiting for its draft.", StoreFailureCodes.Conflict));
            }

            Completed = command;
            return Task.FromResult(Result<IReadOnlyList<AgentRunDraft>>.Success(command.Drafts.Select(d => new AgentRunDraft(
                Guid.NewGuid(), Workflow.WorkspaceId, runId, Workflow.Method, d.Platform, d.PostType, d.Title, d.BodyText, d.MediaId, d.CarouselSlides,
                d.Hashtags, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, d.LinkUrl, d.Graphic, d.PictureMediaId)).ToList()));
        }

        public Task<Result<AgentRun>> CreateAsync(Guid workspaceId, CreateAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> GetAsync(Guid workspaceId, Guid runId, CancellationToken ct = default) => throw new NotSupportedException();
        /// <summary>The workspace's other runs, listed with this one as GeekRepository lists a workspace's runs.</summary>
        public List<AgentRun> Others { get; init; } = [];

        public Task<Result<IReadOnlyList<AgentRun>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<AgentRun>>.Success(Others.Append(Workflow).Where(r => r.WorkspaceId == workspaceId).OrderByDescending(r => r.CreatedAt).Take(limit).ToList()));

        public Task<Result<IReadOnlyList<RecoverableAgentRun>>> ListRecoverableAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> ExpireVpsWaitAsync(Guid runId, ExpireVpsWaitCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public List<WaitForVpsCommand> Waits { get; } = [];

        public Task<Result<AgentRun>> WaitForVpsAsync(Guid runId, WaitForVpsCommand command, CancellationToken ct = default)
        {
            Waits.Add(command);
            Workflow = Workflow with { Status = AgentRunStatuses.WaitingForVps, WorkerLockId = null };
            return Task.FromResult(Result<AgentRun>.Success(Workflow));
        }

        public Task<Result<AgentRun>> ResumeAfterVpsAsync(Guid workspaceId, Guid runId, ResumeAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> FailAfterVpsAsync(Guid workspaceId, Guid runId, FailAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Workspaces(bool demo = false, bool ragOwner = false) : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<Workspace>.Success(new Workspace(workspaceId, Owner, "Geek", 1, DateTimeOffset.UtcNow, demo, null,
                ragOwner ? DateTimeOffset.UtcNow : null)));
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Ctas : ICtaStore
    {
        public Task<Result<IReadOnlyList<Cta>>> ListAsync(Guid workspaceId, bool activeOnly, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<Cta>>.Success(
                [new Cta(CtaId, workspaceId, "Close review", "Offer a review of the close.", "https://site.test/review", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]));
        public Task<Result<Cta>> GetAsync(Guid workspaceId, Guid ctaId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Cta>> CreateAsync(Guid workspaceId, SaveCtaCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Cta>> UpdateAsync(Guid workspaceId, Guid ctaId, SaveCtaCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid ctaId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class NoProjects : IGccOwnProjectRepository
    {
        public Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(GccViewer viewer, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GccProjectDto?> GetAsync(Guid projectId, GccViewer viewer, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>A media server these runs never reach: a text run has no step on it.</summary>
    private sealed class NoMediaServer : GeekAPI.Services.ContentCreator.MultiAgent.Media.IVpsMediaClient
    {
        public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> UploadAsync(Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<GeekAPI.Services.ContentCreator.MultiAgent.Media.WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<GeekAPI.Services.ContentCreator.MultiAgent.Media.ClipCut> cuts, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>A media server that takes every transcription; the uploads it was asked for are kept.</summary>
    private sealed class TakingMediaServer : GeekAPI.Services.ContentCreator.MultiAgent.Media.IVpsMediaClient
    {
        public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> UploadAsync(Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public List<Guid> Queued { get; } = [];
        public Task<Result<GeekAPI.Services.ContentCreator.MultiAgent.Media.WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct)
        {
            Queued.Add(mediaId);
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<GeekAPI.Services.ContentCreator.MultiAgent.Media.ClipCut> cuts, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Notices : IAgentRunNotifier
    {
        public List<(string Status, string Step)> Progress { get; } = [];
        public Task RunProgressAsync(Guid workspaceId, Guid runId, string status, string currentStep, long? stepLogSeq, CancellationToken ct)
        {
            lock (Progress) Progress.Add((status, currentStep));
            return Task.CompletedTask;
        }
        public List<(Guid Media, string Kind, string Origin)> Made { get; } = [];
        public Action<string>? Timeline { get; set; }
        public Task MediaStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => Task.CompletedTask;
        public Task MediaMadeAsync(Guid workspaceId, Guid mediaId, string kind, string origin, CancellationToken ct)
        {
            Timeline?.Invoke("media-made");
            lock (Made) Made.Add((mediaId, kind, origin));
            return Task.CompletedTask;
        }
        public Task DraftUpdatedAsync(Guid workspaceId, Guid draftId, CancellationToken ct) => throw new NotSupportedException();
        public Task DraftRemovedAsync(Guid workspaceId, Guid draftId, CancellationToken ct) => throw new NotSupportedException();
    }

    private static AgentRun TextWorkflow(string step, RepurposeOutputs? stored = null) => new(
        Guid.NewGuid(), WorkspaceId, AgentRunMethods.Repurpose, AgentRunSourceTypes.Text, null, null, null, null, SourceText, "Closing faster",
        AgentRunStatuses.Queued, step,
        stored?.Brief is null ? null : stored.BriefJson(), stored?.TextPosts is null ? null : stored.EditorialJson(), stored?.Scripts is null ? null : stored.VideoJson(),
        null, [], null, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    private static readonly RepurposeWorkerSettings Settings = new(RepurposeWorkerSettings.DefaultPhaseLimit, TimeSpan.Zero, 1);

    private static (RepurposeWorkflowProcessor Processor, Notices Notices) Processor(
        Store store, RoutedModel model, GeekAPI.Services.ContentCreator.MultiAgent.Media.IVpsMediaClient? media = null, TimeProvider? clock = null, Stops? stops = null,
        StagingServer? pdfServer = null, IGccOwnProjectRepository? projects = null, bool ragOwner = true, bool demo = false,
        ImageGeneratorServer? images = null, ChosenLogos? logos = null, PublishedPages? pages = null)
    {
        var (orchestrator, _) = Build(model);
        var notices = new Notices();
        var server = pdfServer ?? new StagingServer();
        var drawn = CarouselPdfKit.Drawn(store.Staged, server);
        logos ??= ChosenLogos.WhiteOn(server);
        var processor = new RepurposeWorkflowProcessor(
            store, new Workspaces(demo, ragOwner), new Ctas(), projects ?? new NoProjects(),
            new HttpGccRepository(new HttpClient(), NullLogger<HttpGccRepository>.Instance), new RagLibraryToolsTests.FakeRag(), orchestrator,
            new RepurposeVpsHandoff(store, new RecordedStepLogs(), media ?? new NoMediaServer(), notices, new WatchedWaits(), new StagingCalls(), NullLogger<RepurposeVpsHandoff>.Instance), notices,
            new StagingCalls(), CarouselPdfKit.Pdfs(drawn), GraphicsKit.Graphics(drawn, logos, images), drawn, pages ?? new PublishedPages(),
            Settings, clock ?? TimeProvider.System, stops ?? new Stops(),
            NullLogger<RepurposeWorkflowProcessor>.Instance);
        notices.Timeline = store.Timeline;
        return (processor, notices);
    }

    [Fact]
    public async Task A_text_run_goes_from_its_brief_to_its_drafts_writing_each_phase_when_it_ends()
    {
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator,
                RoutedModel.Turn(Delegate(RepurposeSpecialists.SourceBrief)), RoutedModel.Submit(Done),
                RoutedModel.Turn(Delegate(RepurposeSpecialists.Article), Delegate(RepurposeSpecialists.Script)),
                RoutedModel.Turn(Delegate(RepurposeSpecialists.TextPost), Delegate(RepurposeSpecialists.Carousel)),
                RoutedModel.Submit(Done))
            .On(RepurposeSpecialists.SourceBrief, RoutedModel.Submit(TextBrief))
            .On(RepurposeSpecialists.Article, RoutedModel.Submit(ArticleJson))
            .On(RepurposeSpecialists.Script, RoutedModel.Submit(Scripts(ScriptJson)))
            .On(RepurposeSpecialists.TextPost, RoutedModel.Submit(Posts(PostJson)))
            .On(RepurposeSpecialists.Carousel, RoutedModel.Submit(Carousels(CarouselJson)));
        var store = new Store(TextWorkflow(AgentRunSteps.IngestionAgent));
        var (processor, notices) = Processor(store, model);

        var outcome = await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Null(outcome.LookAgainAt);
        Assert.Empty(store.Fails);
        Assert.Equal(
            [(AgentRunSteps.IngestionAgent, AgentRunSteps.ParallelGeneration),
             (AgentRunSteps.ParallelGeneration, AgentRunSteps.ChannelQaAgent),
             (AgentRunSteps.ChannelQaAgent, AgentRunSteps.PlannerInsertion)],
            store.Advances.Select(a => (a.FromStep, a.ToStep)));
        Assert.NotNull(store.Advances[0].ContentBrief);
        Assert.Null(store.Advances[0].EditorialOutputs);
        Assert.True(store.Advances[2].QaReport!.Value.GetProperty("passed").GetBoolean());

        var posts = store.Completed!.Drafts;
        Assert.Equal([PostTypes.Article, PostTypes.AuthorityPost, PostTypes.CarouselPdf, PostTypes.ShortScript], posts.Select(p => p.PostType));
        Assert.EndsWith("Close review", posts[0].BodyText, StringComparison.Ordinal);
        Assert.Equal("Why the close drags", posts[0].Title);
        Assert.Equal(["accounting", "monthEnd", "finance"], posts[1].Hashtags!.Value.EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(6, posts[2].CarouselSlides!.Value.GetArrayLength());
        Assert.StartsWith("Hook: Your close takes 9 days.", posts[3].BodyText, StringComparison.Ordinal);
        Assert.Equal((AgentRunStatuses.Completed, AgentRunSteps.Done), notices.Progress[^1]);
    }

    // ----- A project run, written from the project's Content Creator brief (Geek-Social-v2 plans/screens.md, Stage 1 item 4) -----

    private static readonly Guid TheProject = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b");

    /// <summary>The site crawl's run: its last digit names the page the fake RAG library returns, p-1.</summary>
    private static readonly Guid SiteRun = Guid.Parse("51700000-0000-4000-8000-000000000001");

    /// <summary>The owner's one project, its site crawled and indexed, no partners or competitors, and the Content Creator brief given.</summary>
    private sealed class OneProject(string? brief) : IGccOwnProjectRepository
    {
        public string? Brief { get; set; } = brief;
        public Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(GccViewer viewer, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GccProjectDto?> GetAsync(Guid projectId, GccViewer viewer, CancellationToken ct = default) =>
            Task.FromResult(projectId == TheProject && viewer.UserId == Owner
                ? ProjectBriefTests.Project(TheProject, Brief, SiteRun) with { PartnerUrls = [], CompetitorUrls = [] }
                : null);
    }

    private static AgentRun ProjectWorkflow() => new(
        Guid.NewGuid(), WorkspaceId, AgentRunMethods.Repurpose, AgentRunSourceTypes.RagProject, TheProject, null, null, null, null, null,
        AgentRunStatuses.Queued, AgentRunSteps.IngestionAgent, null, null, null, null, [], null, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    /// <summary>The brief the RAG brief agent writes, citing the one passage the fake library confirms.</summary>
    private const string RagBriefJson =
        """{"angle":"Daily matching","audience":"Owners who keep their own books","keyPoints":["Match daily","Close sooner","Reconcile every day"],"citationIds":["c1"],"quotableMoments":[]}""";

    private static string FirstMessage(RoutedModel model, string agent) =>
        string.Join("\n", model.Requests.First(r => r.Agent == agent).Request.Messages.OfType<ToolTurnUserMessage>().Select(m => m.Text));

    [Fact]
    public async Task A_project_run_writes_its_brief_and_every_piece_from_the_projects_content_creator_brief()
    {
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator,
                RoutedModel.Turn(Delegate(RepurposeSpecialists.RagBrief)), RoutedModel.Submit(Done),
                RoutedModel.Turn(Delegate(RepurposeSpecialists.Article), Delegate(RepurposeSpecialists.Script)),
                RoutedModel.Turn(Delegate(RepurposeSpecialists.TextPost), Delegate(RepurposeSpecialists.Carousel)),
                RoutedModel.Submit(Done))
            .On(RepurposeSpecialists.RagBrief,
                RoutedModel.Turn(("rag-search_passages", """{"need":"closing faster","corpus":"site"}""")),
                RoutedModel.Turn(("rag-verify_quotes", """{"quotes":[{"pageId":"p-1","quote":"Daily matching cut the close to 4 days."}]}""")),
                RoutedModel.Submit(RagBriefJson))
            .On(RepurposeSpecialists.Article, RoutedModel.Submit(ArticleJson))
            .On(RepurposeSpecialists.Script, RoutedModel.Submit(Scripts(ScriptJson)))
            .On(RepurposeSpecialists.TextPost, RoutedModel.Submit(Posts(PostJson)))
            .On(RepurposeSpecialists.Carousel, RoutedModel.Submit(Carousels(CarouselJson)));
        var store = new Store(ProjectWorkflow());
        var (processor, _) = Processor(store, model, projects: new OneProject(ProjectBriefTests.Finished));

        await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Empty(store.Fails);
        Assert.Equal([PostTypes.Article, PostTypes.AuthorityPost, PostTypes.CarouselPdf, PostTypes.ShortScript], store.Completed!.Drafts.Select(d => d.PostType));

        // The brief agent and every writer are shown the project's brief, its framing put to their kind of piece.
        foreach (var (agent, framing) in new[]
        {
            (RepurposeSpecialists.RagBrief, "Cover these in your own prose"),
            (RepurposeSpecialists.Article, "Cover these in your own prose"),
            (RepurposeSpecialists.TextPost, "This piece is short"),
            (RepurposeSpecialists.Carousel, "A slide is a few short lines"),
            (RepurposeSpecialists.Script, "This piece is short"),
        })
        {
            var message = FirstMessage(model, agent);
            Assert.Contains(RepurposeOrchestrator.ProjectBriefHeading, message, StringComparison.Ordinal);
            Assert.Contains(ProjectBriefTests.CoreProblem, message, StringComparison.Ordinal);
            Assert.Contains("E-E-A-T signals to demonstrate: first-hand experience, expertise.", message, StringComparison.Ordinal);
            Assert.Contains(framing, message, StringComparison.Ordinal);
        }

        // The brief as it read at ingestion is kept with the run's brief, and the 9 days the post and the script state are the operator's own.
        Assert.Equal(ProjectBriefTests.Finished, store.Advances[0].ContentBrief!.Value.GetProperty("projectBriefJson").GetString());
        Assert.True(store.Advances[2].QaReport!.Value.GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task A_project_run_whose_brief_was_emptied_after_its_start_fails_at_ingestion_naming_the_fields_and_asks_no_model()
    {
        var model = new RoutedModel();
        var store = new Store(ProjectWorkflow());
        var (processor, _) = Processor(store, model, projects: new OneProject(ProjectBriefTests.Unfinished));

        await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Equal("Finish this project's brief in Content Creator: Buying stage, Tone of voice.", Assert.Single(store.Fails).Error);
        Assert.Empty(model.Requests);
    }

    [Theory]
    [InlineData(true, "Finish this project's brief in Content Creator: Buying stage, Tone of voice.")]
    [InlineData(false, "The RAG library is not available to this workspace.")]
    public async Task The_demo_accounts_project_run_passes_the_rag_check_at_ingestion_and_any_other_workspace_but_the_owners_stops_there(
        bool demo, string failure)
    {
        // No RAG owner is set. The demo's run gets past the RAG check to its brief, which is unfinished here, so it stops there instead.
        var model = new RoutedModel();
        var store = new Store(ProjectWorkflow());
        var (processor, _) = Processor(store, model, projects: new OneProject(ProjectBriefTests.Unfinished), ragOwner: false, demo: demo);

        await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Equal(failure, Assert.Single(store.Fails).Error);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task A_project_run_stored_without_its_content_creator_brief_fails_its_next_phase_rather_than_write_without_it()
    {
        var model = new RoutedModel();
        var stored = new RepurposeOutputs
        {
            Brief = new ContentBrief("Daily matching", "Owners", ["Match daily", "Close sooner", "Reconcile every day"], [], []),
        };
        var store = new Store(ProjectWorkflow() with { CurrentStep = AgentRunSteps.ParallelGeneration, ContentBrief = stored.BriefJson() });
        var (processor, _) = Processor(store, model, projects: new OneProject(ProjectBriefTests.Finished));

        await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Equal("The project's Content Creator brief was not kept with the run's brief.", Assert.Single(store.Fails).Error);
        Assert.Empty(model.Requests);
    }

    // ----- The carousel's PDF, drawn once at the last step (media-library.md, 1b) -----

    /// <summary>The media server's report route, as the media server calls it.</summary>
    private static GeekAPI.Controllers.ContentCreator.MultiAgent.MediaServerInternalController Reports(StagedFiles staged, RepurposingMediaTests.Heard heard)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Items[GeekAPI.Auth.ApiCallerKeys.CallerItem] = GeekAPI.Services.ContentCreator.MultiAgent.Media.RepurposingMediaSettings.Caller;
        return new GeekAPI.Controllers.ContentCreator.MultiAgent.MediaServerInternalController(
            staged, null!, heard, new RepurposeWorkQueue(), new StagingServer(), new StagingCalls(),
            NullLogger<GeekAPI.Controllers.ContentCreator.MultiAgent.MediaServerInternalController>.Instance)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = context },
        };
    }

    [Fact]
    public async Task A_runs_carousel_pdf_is_recorded_and_uploaded_and_only_once_its_draft_names_it_is_it_stored_and_announced()
    {
        var order = new List<string>();
        var staged = new StagedFiles { Timeline = order.Add };
        var heard = new RepurposingMediaTests.Heard();
        Microsoft.AspNetCore.Mvc.IActionResult? reported = null;
        StagedMedia? asReported = null;
        var server = new StagingServer { Timeline = order.Add };
        // The media server's own media_stored report, sent as it stores the upload: before the draft is written.
        server.Stored = async (workspace, media) =>
        {
            reported = await Reports(staged, heard).MediaEvents(
                new(GeekAPI.Controllers.ContentCreator.MultiAgent.MediaServerInternalController.MediaStoredEvent, workspace, media), default);
            asReported = staged.Row(media);
        };
        var store = new Store(TextWorkflow(AgentRunSteps.PlannerInsertion, Written())) { Staged = staged, Timeline = order.Add };
        var (processor, notices) = Processor(store, new RoutedModel(), pdfServer: server);

        await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Empty(store.Fails);
        Assert.Equal(["record-drawn", "upload", "stored", "complete", "drawn-stored", "media-made"], order);

        // The report was accepted and changed nothing: the row was not yet stored, and nobody was told of it.
        Assert.Equal(202, Assert.IsType<Microsoft.AspNetCore.Mvc.AcceptedResult>(reported).StatusCode);
        Assert.Null(asReported!.StoredAt);
        Assert.Empty(heard.Stored);

        var pdf = Assert.Single(staged.Rows);
        Assert.Equal((MediaFileKinds.Pdf, MediaOrigins.Ai, (Guid?)store.Workflow.Id, "application/pdf"), (pdf.Kind, pdf.Origin, pdf.RunId, pdf.ContentType));
        Assert.NotNull(pdf.StoredAt);
        Assert.Equal(pdf.Id, store.Completed!.Drafts.Single(d => d.PostType == PostTypes.CarouselPdf).MediaId);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(server.Bytes(pdf.Id)!, 0, 4));
        Assert.Equal([(pdf.Id, MediaFileKinds.Pdf, MediaOrigins.Ai)], notices.Made);
        Assert.Equal((AgentRunStatuses.Completed, AgentRunSteps.Done), notices.Progress[^1]);
    }

    [Fact]
    public async Task A_carousel_pdf_the_media_server_will_not_take_fails_the_step_and_leaves_nothing_written()
    {
        var server = new StagingServer { UploadFailure = StoreFailureCodes.MediaUnavailable };
        var store = new Store(TextWorkflow(AgentRunSteps.PlannerInsertion, Written()));
        var (processor, notices) = Processor(store, new RoutedModel(), pdfServer: server);

        await processor.ProcessAsync(store.Workflow.Id, default);

        var fail = Assert.Single(store.Fails);
        Assert.Equal(AgentRunSteps.PlannerInsertion, fail.FailureStep);
        Assert.Equal("The carousel's PDF could not be put on the media server: The media server did not store the file (HTTP 507).", fail.Error);
        Assert.Null(store.Completed);
        Assert.Equal(["record-drawn", "discard-drawn"], store.Staged.Calls);
        Assert.Empty(store.Staged.Rows);
        Assert.Equal(Assert.Single(server.Uploads).Media, Assert.Single(server.Deleted).Media);
        Assert.Empty(notices.Made);
        Assert.Equal(AgentRunStatuses.Failed, notices.Progress[^1].Status);
    }

    [Fact]
    public async Task A_carousel_pdf_that_cannot_be_drawn_fails_the_step_before_anything_is_recorded()
    {
        var written = Written();
        written.Carousels = [written.Carousels![0] with { Slides = [] }];
        var server = new StagingServer();
        var store = new Store(TextWorkflow(AgentRunSteps.PlannerInsertion, written));
        var (processor, notices) = Processor(store, new RoutedModel(), pdfServer: server);

        await processor.ProcessAsync(store.Workflow.Id, default);

        var fail = Assert.Single(store.Fails);
        Assert.StartsWith("The carousel's PDF could not be drawn (ArgumentException: A carousel has slides.", fail.Error, StringComparison.Ordinal);
        Assert.Null(store.Completed);
        Assert.Empty(store.Staged.Calls);
        Assert.Empty(server.Uploads);
        Assert.Empty(notices.Made);
    }

    [Fact]
    public async Task Drafts_the_store_will_not_write_take_the_staged_pdf_back_and_announce_nothing()
    {
        var server = new StagingServer();
        var store = new Store(TextWorkflow(AgentRunSteps.PlannerInsertion, Written())) { CompleteRefusal = StoreFailureCodes.StoreUnavailable };
        var (processor, notices) = Processor(store, new RoutedModel(), pdfServer: server);

        await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.StartsWith("Its drafts could not be stored:", Assert.Single(store.Fails).Error, StringComparison.Ordinal);
        var upload = Assert.Single(server.Uploads);
        Assert.Equal(["record-drawn", "discard-drawn"], store.Staged.Calls);
        Assert.Empty(store.Staged.Rows);
        Assert.Equal([(WorkspaceId, upload.Media)], server.Deleted);
        Assert.Null(server.Bytes(upload.Media));
        Assert.Empty(notices.Made);
    }

    [Fact]
    public void The_cta_frozen_at_qa_is_what_the_article_draft_closes_on()
    {
        var stored = Written();
        stored.Cta = new ChosenCta(CtaId.ToString(), "Book the close review", "https://site.test/review");
        var workflow = TextWorkflow(AgentRunSteps.PlannerInsertion, stored);

        var posts = RepurposeWorkflowProcessor.DraftsOf(workflow, RepurposeOutputs.From(workflow), RunPieces.Of(workflow), [Guid.NewGuid()], []);

        Assert.EndsWith("Book the close review", posts[0].BodyText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pieces_still_failing_after_their_revision_fail_the_workflow_at_qa_with_the_rules_they_broke()
    {
        var stored = Written();
        stored.TextPosts = [new TextPostOutput(RepurposingSchemas.Parse<LinkedInPostOutput>(JsonDocument.Parse(BadPostJson).RootElement, "text_post_agent"), null)];
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator, RoutedModel.Turn(Delegate(RepurposeSpecialists.ChannelQa)), RoutedModel.Turn(Revise(RepurposeSpecialists.TextPost)), RoutedModel.Submit(Done))
            .On(RepurposeSpecialists.ChannelQa, RoutedModel.Submit("""{"revisions":[{"agent":"text_post_agent","instructions":"Use a full stop."}]}"""))
            .On(RepurposeSpecialists.TextPost, RoutedModel.Submit(Posts(BadPostJson)));
        var store = new Store(TextWorkflow(AgentRunSteps.ChannelQaAgent, stored));
        var (processor, notices) = Processor(store, model);

        await processor.ProcessAsync(store.Workflow.Id, default);

        var fail = Assert.Single(store.Fails);
        Assert.Equal(AgentRunSteps.ChannelQaAgent, fail.FailureStep);
        Assert.Contains("after their one revision", fail.Error, StringComparison.Ordinal);
        Assert.Contains("text_post_agent em_dash", fail.Error, StringComparison.Ordinal);
        Assert.Empty(store.Advances);
        Assert.Null(store.Completed);
        Assert.Equal(AgentRunStatuses.Failed, notices.Progress[^1].Status);
    }

    [Fact]
    public async Task A_lock_lost_at_a_write_stops_the_run_without_writing_a_failure()
    {
        var store = new Store(TextWorkflow(AgentRunSteps.ChannelQaAgent, Written())) { AdvanceRefusal = StoreFailureCodes.LockLost };
        var (processor, _) = Processor(store, new RoutedModel());

        await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Empty(store.Fails);
        Assert.Empty(store.Releases);
    }

    [Fact]
    public async Task A_workflow_another_worker_holds_is_looked_at_again_when_its_lease_lapses()
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(42);
        var model = new RoutedModel();
        var store = new Store(TextWorkflow(AgentRunSteps.IngestionAgent)) { ClaimOutcome = AgentRunClaimOutcomes.Held, HeldUntil = until };
        var (processor, _) = Processor(store, model);

        var outcome = await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Equal(until, outcome.LookAgainAt);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task A_shutdown_mid_phase_releases_the_workflow_and_writes_no_failure()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator, RoutedModel.Turn(Delegate(RepurposeSpecialists.SourceBrief)))
            .OnCancellable(RepurposeSpecialists.SourceBrief, async (_, ct) =>
            {
                asked.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException("Unreachable.");
            });
        var store = new Store(TextWorkflow(AgentRunSteps.IngestionAgent));
        var (processor, _) = Processor(store, model);
        using var stopping = new CancellationTokenSource();

        var run = processor.ProcessAsync(store.Workflow.Id, stopping.Token);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stopping.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(store.Releases);
        Assert.Empty(store.Fails);
        Assert.Empty(store.Advances);
    }

    [Fact]
    public async Task A_video_run_at_its_transcription_is_handed_to_the_media_server_and_the_worker_lets_go()
    {
        var run = TextWorkflow(AgentRunSteps.VpsTranscription) with { SourceType = AgentRunSourceTypes.Video, SourceMediaId = Guid.NewGuid() };
        var store = new Store(run);
        var server = new TakingMediaServer();
        var (processor, _) = Processor(store, new RoutedModel(), server);

        await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Equal(AgentRunSteps.VpsTranscription, Assert.Single(store.Waits).Step);
        Assert.Equal(run.SourceMediaId, Assert.Single(server.Queued));
        Assert.Empty(store.Fails);
        Assert.Empty(store.Releases);
    }

    [Fact]
    public async Task A_video_run_at_its_cutting_with_no_shorts_fails_saying_so_and_sends_no_job()
    {
        var store = new Store(TextWorkflow(AgentRunSteps.VpsFfmpegSlicing) with { SourceType = AgentRunSourceTypes.Video, SourceMediaId = Guid.NewGuid() });
        var server = new TakingMediaServer();
        var (processor, _) = Processor(store, new RoutedModel(), server);

        await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Equal("The run has no Shorts to cut.", Assert.Single(store.Fails).Error);
        Assert.Empty(store.Waits);
    }

    // ----- timers and settings -----

    [Fact]
    public void A_lease_timer_wakes_once_just_past_the_lapse_and_a_later_one_replaces_it()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-02T12:00:00Z"));
        var queue = new RepurposeWorkQueue();
        using var timers = new RepurposeLeaseTimers(queue, clock);
        var workflow = Guid.NewGuid();

        timers.LookAgainAt(workflow, clock.GetUtcNow().AddSeconds(5));
        timers.LookAgainAt(workflow, clock.GetUtcNow().AddSeconds(20));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.False(queue.Reader.TryRead(out _));

        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.True(queue.Reader.TryRead(out var woken));
        Assert.Equal(workflow, woken);
        Assert.False(queue.Reader.TryRead(out _));
        Assert.Equal(0, timers.Armed);
    }

    [Fact]
    public async Task Each_claim_and_each_phases_write_sets_the_lease_past_the_phases_limit()
    {
        var generating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator, RoutedModel.Turn(Delegate(RepurposeSpecialists.SourceBrief)), RoutedModel.Submit(Done))
            .On(RepurposeSpecialists.SourceBrief, RoutedModel.Submit(TextBrief))
            .OnCancellable(RepurposeSpecialists.Orchestrator, async (_, ct) =>
            {
                // The second phase's first turn: the first phase has been written by now.
                generating.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException("Unreachable.");
            });
        var store = new Store(TextWorkflow(AgentRunSteps.IngestionAgent));
        var (processor, _) = Processor(store, model);
        using var stopping = new CancellationTokenSource();

        var run = processor.ProcessAsync(store.Workflow.Id, stopping.Token);
        await generating.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stopping.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(Settings.LeaseSeconds, Assert.Single(store.Claims).LeaseSeconds);
        Assert.Equal(Settings.LeaseSeconds, Assert.Single(store.Advances).LeaseSeconds);
        Assert.Equal((int)(Settings.PhaseLimit + RepurposeWorkerSettings.LeaseMargin).TotalSeconds, Settings.LeaseSeconds);
    }

    [Fact]
    public async Task A_phase_still_running_at_its_limit_is_stopped_and_fails_the_workflow_saying_so()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator, RoutedModel.Turn(Delegate(RepurposeSpecialists.SourceBrief)))
            .OnCancellable(RepurposeSpecialists.SourceBrief, async (_, ct) =>
            {
                asked.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException("Unreachable.");
            });
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new Store(TextWorkflow(AgentRunSteps.IngestionAgent));
        var (processor, notices) = Processor(store, model, clock: clock);

        var run = processor.ProcessAsync(store.Workflow.Id, default);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(Settings.PhaseLimit - TimeSpan.FromSeconds(1));
        Assert.False(run.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        var fail = Assert.Single(store.Fails);
        Assert.Equal(
            (AgentRunSteps.IngestionAgent, "The ingestion_agent phase was still running after 45 minutes, its limit, so it was stopped."),
            (fail.FailureStep, fail.Error));
        Assert.Empty(store.Advances);
        Assert.Empty(store.Releases);
        Assert.Equal(AgentRunStatuses.Failed, notices.Progress[^1].Status);
    }

    [Fact]
    public async Task A_claim_geekrepository_answers_with_an_error_stops_geekapi_and_runs_nothing()
    {
        var model = new RoutedModel();
        var store = new Store(TextWorkflow(AgentRunSteps.IngestionAgent)) { ClaimRefusal = StoreFailureCodes.StoreUnavailable };
        var stops = new Stops();
        var (processor, _) = Processor(store, model, stops: stops);

        var outcome = await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Null(outcome.LookAgainAt);
        Assert.Equal(
            ($"Workflow {store.Workflow.Id} could not be claimed, so it did not run; GeekAPI's next start takes it back", "GeekRepository did not answer."),
            Assert.Single(stops.Stopped));
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task A_failure_geekrepository_cannot_write_stops_geekapi_and_sets_no_timer()
    {
        var store = new Store(TextWorkflow(AgentRunSteps.IngestionAgent) with { CurrentStep = "no_such_step" })
        {
            FailRefusal = StoreFailureCodes.StoreUnavailable,
        };
        var stops = new Stops();
        var (processor, _) = Processor(store, new RoutedModel(), stops: stops);

        var outcome = await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Null(outcome.LookAgainAt);
        Assert.Single(store.Fails);
        var (what, error) = Assert.Single(stops.Stopped);
        Assert.Equal(
            $"Workflow {store.Workflow.Id} failed at no_such_step (The worker has no phase for step no_such_step.) and the failure could not be written; GeekAPI's next start takes it back",
            what);
        Assert.Equal("GeekRepository did not answer.", error);
    }

    [Fact]
    public void A_lease_covers_its_phase_and_stays_within_the_hour_geekrepository_holds()
    {
        var settings = RepurposeWorkerSettings.From(_ => null);

        Assert.Equal(TimeSpan.FromMinutes(45), settings.PhaseLimit);
        Assert.Equal(47 * 60, settings.LeaseSeconds);
        Assert.InRange(settings.LeaseSeconds, StoreLimits.MinLeaseSeconds, StoreLimits.MaxLeaseSeconds);
        Assert.Throws<InvalidOperationException>(() => new RepurposeWorkerSettings(TimeSpan.FromMinutes(59), TimeSpan.Zero, 1));
        Assert.Throws<InvalidOperationException>(() => new RepurposeWorkerSettings(TimeSpan.Zero, TimeSpan.Zero, 1));
    }

    [Fact]
    public void The_sweep_waits_out_railways_overlap_and_draining_and_three_minutes()
    {
        var settings = RepurposeWorkerSettings.From(name => name switch
        {
            "RAILWAY_DEPLOYMENT_OVERLAP_SECONDS" => "20",
            "RAILWAY_DEPLOYMENT_DRAINING_SECONDS" => "30",
            _ => null,
        });

        Assert.Equal(TimeSpan.FromSeconds(20 + 30 + 180), settings.SweepDelay);
        Assert.Equal(TimeSpan.FromSeconds(180), RepurposeWorkerSettings.From(_ => null).SweepDelay);
        Assert.Throws<InvalidOperationException>(() => RepurposeWorkerSettings.From(name => name == "RAILWAY_DEPLOYMENT_DRAINING_SECONDS" ? "soon" : null));
    }

    // ----- tools as the model calls them -----

    private sealed class OneAgentModel(params ToolTurnReply[] turns) : IContentGenerationProvider, IToolCallingProvider
    {
        private readonly Queue<ToolTurnReply> _turns = new(turns);
        public List<ToolTurnRequest> Requests { get; } = [];
        public LlmProviderType ProviderType => LlmProviderType.OpenAi;
        public string ModelFor(ChatCompletionRequest request) => "gpt-4.1";
        public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ToolTurnReply> CompleteTurnAsync(ToolTurnRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(_turns.Dequeue());
        }
    }

    // ----- Stage 2: what a run makes and where it goes (Geek-Social-v2 plans/screens.md, Stage 2) -----

    private static readonly Guid LinkPage = Guid.Parse("cccccccc-0000-0000-0000-0000000000c9");
    private const string PageLink = "https://juniperledger.example/close-faster";

    private static RunPieces Asked(string sourceType, string counts, string places, Guid? linkPageId = null, Guid? ctaId = null) =>
        RunPieces.Check(sourceType,
            counts.Split(',').Select(c => c.Split('=')).ToDictionary(c => c[0], c => int.Parse(c[1])),
            places.Split(','), linkPageId, ctaId).Pieces ?? throw new InvalidOperationException("The test's pieces are not a run's.");

    private const string FacebookPostJson = """{"text":"The close took 9 days. Daily matching cut it to 4 days."}""";

    private static string TextPosts(int count) =>
        $$"""{"posts":[{{string.Join(",", Enumerable.Repeat($$"""{"linkedin":{{PostJson}},"facebook":{{FacebookPostJson}}}""", count))}}]}""";

    private const string GraphicJson = """
        {"headline":"Close in 4 days","orangeWords":"4 days","line":"Reconcile every day.","violatorWords":"4 days",
         "picturePrompt":"The robot at a desk sorting invoices into a tray.",
         "captions":{"linkedin":"Daily matching cut the close to 4 days.","facebook":"Daily matching cut the close to 4 days.","instagram":"Daily matching cut the close to 4 days. The link is in our bio."},
         "ads":{"meta_ads":{"primaryText":"Daily matching cut the close to 4 days.","headline":"Close in 4 days"},
                "google_ads":{"headline":"Close in 4 days","longHeadline":"Reconcile daily and close in 4 days","description":"Daily matching cut the close to 4 days."}}}
        """;

    private static string Graphics(int count) => $$"""{"graphics":[{{string.Join(",", Enumerable.Repeat(GraphicJson, count))}}]}""";

    [Fact]
    public async Task A_run_with_counts_and_places_leaves_a_draft_for_every_piece_on_every_place_with_its_link_and_its_files()
    {
        var pieces = Asked(AgentRunSourceTypes.RagProject, "text_post=6,graphic=4,carousel=2,video_script=1", "linkedin,facebook,instagram,meta_ads,google_ads", LinkPage, CtaId);
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator,
                RoutedModel.Turn(Delegate(RepurposeSpecialists.RagBrief)), RoutedModel.Submit(Done),
                RoutedModel.Turn(Delegate(RepurposeSpecialists.Article), Delegate(RepurposeSpecialists.Script)),
                RoutedModel.Turn(Delegate(RepurposeSpecialists.TextPost), Delegate(RepurposeSpecialists.Ad), Delegate(RepurposeSpecialists.Carousel)),
                RoutedModel.Submit(Done))
            .On(RepurposeSpecialists.RagBrief,
                RoutedModel.Turn(("rag-search_passages", """{"need":"closing faster","corpus":"site"}""")),
                RoutedModel.Turn(("rag-verify_quotes", """{"quotes":[{"pageId":"p-1","quote":"Daily matching cut the close to 4 days."}]}""")),
                RoutedModel.Submit(RagBriefJson))
            .On(RepurposeSpecialists.Article, RoutedModel.Submit(ArticleJson))
            .On(RepurposeSpecialists.Script, RoutedModel.Submit(Scripts(ScriptJson)))
            .On(RepurposeSpecialists.TextPost, RoutedModel.Submit(TextPosts(6)))
            .On(RepurposeSpecialists.Ad, RoutedModel.Submit(Graphics(4)))
            .On(RepurposeSpecialists.Carousel, RoutedModel.Submit(Carousels(CarouselJson, CarouselJson)));
        var store = new Store(ProjectWorkflow() with { Pieces = pieces.ToJson() });
        var server = new StagingServer();
        var images = new ImageGeneratorServer();
        var logos = ChosenLogos.WhiteOn(server);
        var pages = new PublishedPages(PageLink);
        var (processor, notices) = Processor(store, model, pdfServer: server, projects: new OneProject(ProjectBriefTests.Finished), images: images, logos: logos, pages: pages);

        await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Empty(store.Fails);
        Assert.Equal((Owner.ToString(), TheProject, LinkPage), Assert.Single(pages.Asked));
        var brief = store.Advances[0].ContentBrief!.Value;
        Assert.Equal(PageLink, brief.GetProperty("link").GetString());
        Assert.Equal(["starburst", "ribbon", "badge", "speech-bubble"], brief.GetProperty("violators").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal("https://site.test/review", brief.GetProperty("adsCta").GetProperty("targetUrl").GetString());

        // Exactly item 5's drafts, in order: the article; each text post on LinkedIn (with its tags) and Facebook (without); each graphic on
        // the three social places and as an ad at each of its four sizes; each carousel with its PDF; the script.
        var drafts = store.Completed!.Drafts;
        var expected = new List<(string Platform, string Type, string? Link, bool Tags, bool File)> { (PostPlatforms.LinkedIn, PostTypes.Article, null, false, false) };
        for (var i = 0; i < 6; i++)
        {
            expected.Add((PostPlatforms.LinkedIn, PostTypes.AuthorityPost, PageLink, true, false));
            expected.Add((PostPlatforms.Facebook, PostTypes.AuthorityPost, PageLink, false, false));
        }
        for (var i = 0; i < 4; i++)
        {
            foreach (var place in new[] { PostPlatforms.LinkedIn, PostPlatforms.Facebook, PostPlatforms.Instagram })
                expected.Add((place, PostTypes.Graphic, PageLink, false, true));
            foreach (var place in new[] { PostPlatforms.MetaAds, PostPlatforms.MetaAds, PostPlatforms.GoogleAds, PostPlatforms.GoogleAds })
                expected.Add((place, PostTypes.Graphic, "https://site.test/review", false, true));
        }
        expected.Add((PostPlatforms.LinkedIn, PostTypes.CarouselPdf, null, false, true));
        expected.Add((PostPlatforms.LinkedIn, PostTypes.CarouselPdf, null, false, true));
        expected.Add((PostPlatforms.YouTube, PostTypes.ShortScript, null, false, false));
        Assert.Equal(expected, drafts.Select(d => (d.Platform, d.PostType, d.LinkUrl, d.Hashtags is not null, d.MediaId is not null)));
        Assert.All(drafts.Where(d => d.Hashtags is not null), d => Assert.Equal(["accounting", "monthEnd", "finance"], d.Hashtags!.Value.EnumerateArray().Select(t => t.GetString())));

        // The ads' words are laid out by code, one draft per size, and the Instagram caption points to the bio.
        var firstGraphic = drafts.Skip(13).Take(7).ToList();
        Assert.Equal("Daily matching cut the close to 4 days. The link is in our bio.", firstGraphic[2].BodyText);
        Assert.Equal(
            [
                "Meta ads, 1080 by 1080\n\nPrimary text: Daily matching cut the close to 4 days.\nHeadline: Close in 4 days",
                "Meta ads, 1080 by 1920\n\nPrimary text: Daily matching cut the close to 4 days.\nHeadline: Close in 4 days",
                "Google ads, 1200 by 628\n\nHeadline: Close in 4 days\nLong headline: Reconcile daily and close in 4 days\nDescription: Daily matching cut the close to 4 days.",
                "Google ads, 1200 by 1200\n\nHeadline: Close in 4 days\nLong headline: Reconcile daily and close in 4 days\nDescription: Daily matching cut the close to 4 days.",
            ],
            firstGraphic.Skip(3).Select(d => d.BodyText));
        Assert.All(firstGraphic, d => Assert.Equal("Close in 4 days", d.Title));

        // One file for each size and foot a graphic is drawn with: the three social places share the square with the page's address; the
        // ads' four sizes carry the CTA's. One PDF per carousel. Each is staged once, marked stored by the drafts' one write, and announced.
        var socialFiles = firstGraphic.Take(3).Select(d => d.MediaId).Distinct().ToList();
        Assert.Single(socialFiles);
        Assert.Equal(5, firstGraphic.Select(d => d.MediaId).Distinct().Count());
        var pdfs = drafts.Where(d => d.PostType == PostTypes.CarouselPdf).Select(d => d.MediaId!.Value).ToList();
        Assert.Equal(2, pdfs.Distinct().Count());
        var files = drafts.Where(d => d.MediaId is not null).Select(d => d.MediaId!.Value).Distinct().ToList();
        Assert.Equal(22, files.Count);
        Assert.All(files, file => Assert.NotNull(store.Staged.Row(file)!.StoredAt));
        Assert.Equal(20, store.Staged.Rows.Count(r => r.Kind == MediaFileKinds.Image && r.ContentType == "image/jpeg" && r.Origin == MediaOrigins.Ai && r.RunId == store.Workflow.Id));
        Assert.Equal(2, notices.Made.Count(m => m.Kind == MediaFileKinds.Pdf));
        Assert.Equal(24, notices.Made.Count(m => m.Kind == MediaFileKinds.Image));
        Assert.Equal(26, server.Uploads.Count);

        // Each Ad's picture is kept as a stored file (one WebP per Ad), and each Ad's social drafts keep it with what the Ad is made of,
        // so it is drawn again to the rules of the account it is posted to (Step 2a, Phase E). The paid ads' drafts keep neither.
        var pictures = store.Staged.Rows.Where(r => r.ContentType == "image/webp" && r.RunId == store.Workflow.Id).ToList();
        Assert.Equal(4, pictures.Count);
        Assert.All(pictures, picture => Assert.NotNull(picture.StoredAt));
        var socialAds = drafts.Where(d => d.PostType == PostTypes.Graphic && d.Platform is PostPlatforms.LinkedIn or PostPlatforms.Facebook or PostPlatforms.Instagram).ToList();
        Assert.Equal(12, socialAds.Count);
        Assert.All(socialAds, d => Assert.Contains(d.PictureMediaId!.Value, pictures.Select(picture => picture.Id)));
        Assert.All(socialAds, d => Assert.Equal(GeekAPI.Services.ContentCreator.MultiAgent.Agents.GraphicTargets.Printed(PageLink), d.Graphic!.Value.GetProperty("target").GetString()));
        Assert.All(drafts.Where(d => d.Platform is PostPlatforms.MetaAds or PostPlatforms.GoogleAds), d => Assert.Null(d.PictureMediaId));

        // A picture per graphic from the Robot by OpenAI, and no mark made: every Ad carries the workspace's white logo, read from the
        // media server (Step 2a, Phase D).
        var asked = images.Asked;
        Assert.Equal(4, asked.Count);
        Assert.All(asked, call => Assert.Equal("openai", call.GetProperty("provider").GetString()));
        Assert.All(asked, call => Assert.True(call.TryGetProperty("referenceImageBase64", out _)));
        Assert.Contains(logos.WhiteMediaId, server.Fetched.Select(fetched => fetched.Media));
        Assert.Equal((AgentRunStatuses.Completed, AgentRunSteps.Done), notices.Progress[^1]);
    }

    private static AgentRun EarlierRun(TimeSpan before, string status, params string[] violators) =>
        TextWorkflow(AgentRunSteps.Done) with
        {
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow - before,
            ContentBrief = JsonSerializer.SerializeToElement(new { brief = new { angle = "a" }, violators = violators.Length == 0 ? null : violators }),
        };

    [Fact]
    public async Task Each_graphics_violator_takes_its_turn_carrying_on_from_the_workspaces_last_run_with_graphics_that_did_not_fail()
    {
        // The first takes the check mark, which carries no words; the others carry theirs.
        static string OnLinkedIn(string? violatorWords) =>
            """{"headline":"Close in 4 days","orangeWords":"4 days","line":"Reconcile every day.","violatorWords":"""
            + (violatorWords is null ? "null" : $"\"{violatorWords}\"")
            + ""","picturePrompt":"The robot at a desk.","captions":{"linkedin":"Daily matching cut it to 4 days."}}""";
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator,
                RoutedModel.Turn(Delegate(RepurposeSpecialists.SourceBrief)), RoutedModel.Submit(Done),
                RoutedModel.Turn(Delegate(RepurposeSpecialists.Article)), RoutedModel.Turn(Delegate(RepurposeSpecialists.Ad)), RoutedModel.Submit(Done))
            .On(RepurposeSpecialists.SourceBrief, RoutedModel.Submit(TextBrief))
            .On(RepurposeSpecialists.Article, RoutedModel.Submit(ArticleJson))
            .On(RepurposeSpecialists.Ad, RoutedModel.Submit($$"""{"graphics":[{{OnLinkedIn(null)}},{{OnLinkedIn("4 days")}},{{OnLinkedIn("4 days")}}]}"""));
        var workflow = TextWorkflow(AgentRunSteps.IngestionAgent) with { Pieces = Asked(AgentRunSourceTypes.Text, "graphic=3", "linkedin").ToJson() };
        var store = new Store(workflow)
        {
            Others =
            [
                EarlierRun(TimeSpan.FromHours(3), AgentRunStatuses.Completed, "starburst", "ribbon", "badge", "speech-bubble", "arrow"),
                EarlierRun(TimeSpan.FromHours(2), AgentRunStatuses.Failed, "check-mark"),
                EarlierRun(TimeSpan.FromHours(1), AgentRunStatuses.Completed),
                EarlierRun(TimeSpan.FromHours(-1), AgentRunStatuses.Completed, "badge"),
            ],
        };
        var images = new ImageGeneratorServer();
        var (processor, _) = Processor(store, model, images: images);

        await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Empty(store.Fails);
        var brief = store.Advances[0].ContentBrief!.Value;
        Assert.Equal(["check-mark", "starburst", "ribbon"], brief.GetProperty("violators").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(RepurposeWorkflowProcessor.GeekAtYourSpot, brief.GetProperty("brand").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, brief.GetProperty("link").ValueKind);

        // A run from text carries the workspace's white logo, like any other: no mark is made, and each call is a picture from the Robot.
        var graphics = store.Completed!.Drafts.Where(d => d.PostType == PostTypes.Graphic).ToList();
        Assert.Equal(3, graphics.Count);
        Assert.All(graphics, d => Assert.Equal((PostPlatforms.LinkedIn, (string?)null), (d.Platform, d.LinkUrl)));
        Assert.Equal(3, images.Asked.Count);
        Assert.All(images.Asked, call => Assert.Equal(Convert.ToBase64String(SocialGraphicRenderer.Robot), call.GetProperty("referenceImageBase64").GetString()));
    }

    [Fact]
    public void A_workspaces_first_graphic_starts_at_the_starburst_and_the_turns_go_round()
    {
        Assert.Equal("starburst", SocialGraphicRenderer.ViolatorAfter(null));
        Assert.Equal(
            ["ribbon", "badge", "speech-bubble", "arrow", "check-mark", "starburst"],
            new[] { "starburst", "ribbon", "badge", "speech-bubble", "arrow", "check-mark" }.Select(SocialGraphicRenderer.ViolatorAfter));
        Assert.DoesNotContain(SocialGraphicRenderer.NoShape, SocialGraphicRenderer.Violators);
    }

    /// <summary>A run that passed QA with 2 graphics on LinkedIn and Meta ads and one carousel, its brief keeping the link, the violators, the ads' CTA and its brand.</summary>
    private static AgentRun PassedWithGraphics(RepurposeOutputs written)
    {
        var pieces = Asked(AgentRunSourceTypes.RagProject, "text_post=1,graphic=2,carousel=1", "linkedin,meta_ads", LinkPage, CtaId);
        written.Link = PageLink;
        written.Violators = ["starburst", "ribbon"];
        written.AdsCta = new ChosenCta(CtaId.ToString(), "Close review", "https://site.test/review", "Offer a review of the close.");
        written.Brand = new RunBrand(TheProject, "Juniper Ledger", "https://juniperledger.example");
        var graphic = RepurposingSchemas.Parse<GraphicsOutput>(JsonDocument.Parse(Graphics(1)).RootElement, "graphic_agent").Graphics[0];
        written.Graphics = [graphic with { Violator = "starburst" }, graphic with { Violator = "ribbon" }];
        written.Scripts = null;
        return ProjectWorkflow() with
        {
            CurrentStep = AgentRunSteps.PlannerInsertion,
            Pieces = pieces.ToJson(),
            ContentBrief = written.BriefJson(),
            EditorialOutputs = written.EditorialJson(),
            VideoOutputs = written.VideoJson(),
        };
    }

    [Fact]
    public async Task A_graphic_that_cannot_be_made_fails_the_step_and_takes_back_every_file_staged_before_it()
    {
        var server = new StagingServer();
        // No mark is made any more (every Ad carries the chosen white logo), so Ad 2's picture is the Image Generator's second call.
        var images = new ImageGeneratorServer { FailCall = 2 };
        var store = new Store(PassedWithGraphics(Written()));
        var (processor, notices) = Processor(store, new RoutedModel(), pdfServer: server, images: images);

        await processor.ProcessAsync(store.Workflow.Id, default);

        var fail = Assert.Single(store.Fails);
        Assert.Equal(AgentRunSteps.PlannerInsertion, fail.FailureStep);
        Assert.StartsWith("Ad 2's picture could not be made by the Image Generator: image-generator returned 500", fail.Error, StringComparison.Ordinal);
        Assert.Null(store.Completed);
        // The carousel's PDF, Ad 1's kept picture and its three files (its square, and its Meta ad's two sizes) were staged, and all are
        // taken back.
        Assert.Equal(5, server.Uploads.Count);
        Assert.Equal(server.Uploads.Select(u => u.Media).Order(), server.Deleted.Select(d => d.Media).Order());
        Assert.Empty(store.Staged.Rows);
        Assert.Empty(notices.Made);
        Assert.Equal(2, images.Asked.Count);
    }

    [Fact]
    public async Task Every_ad_carries_the_workspaces_white_logo_read_from_the_media_server_and_no_mark_is_made()
    {
        var server = new StagingServer();
        var images = new ImageGeneratorServer();
        var logos = ChosenLogos.WhiteOn(server);
        var store = new Store(PassedWithGraphics(Written()));
        var (processor, _) = Processor(store, new RoutedModel(), pdfServer: server, images: images, logos: logos);

        await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Empty(store.Fails);
        Assert.Contains(logos.WhiteMediaId, server.Fetched.Select(fetched => fetched.Media));
        Assert.Equal(2, images.Asked.Count);
        var robot = Convert.ToBase64String(SocialGraphicRenderer.Robot);
        Assert.All(images.Asked, call =>
        {
            Assert.Equal(robot, call.GetProperty("referenceImageBase64").GetString());
            Assert.StartsWith("Make a picture with the robot in the reference image", call.GetProperty("prompt").GetString(), StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task An_avif_white_logo_is_turned_into_png_to_be_drawn()
    {
        var server = new StagingServer();
        using var avif = new ImageMagick.MagickImage(GeekBackend.Tests.Social.SocialGraphicRendererTests.WebpPicture);
        var logos = ChosenLogos.WhiteOn(server, contentType: GeekApplication.Models.Workspaces.WorkspaceLogoLimits.Avif, bytes: avif.ToByteArray(ImageMagick.MagickFormat.Avif));
        var store = new Store(PassedWithGraphics(Written()));
        var (processor, _) = Processor(store, new RoutedModel(), pdfServer: server, logos: logos);

        await processor.ProcessAsync(store.Workflow.Id, default);

        Assert.Empty(store.Fails);
        Assert.NotNull(store.Completed);
    }

    [Fact]
    public async Task With_no_white_logo_chosen_the_drawing_fails_saying_where_to_choose_it()
    {
        var store = new Store(PassedWithGraphics(Written()));
        var (processor, _) = Processor(store, new RoutedModel(), logos: new ChosenLogos());

        await processor.ProcessAsync(store.Workflow.Id, default);

        var fail = Assert.Single(store.Fails);
        Assert.Equal("Ads carry your white logo, and none is chosen. Choose it in Media Library settings, then write the pieces again.", fail.Error);
    }

    private sealed class OneAgentFactory(OneAgentModel model) : IContentProviderFactory
    {
        public IContentGenerationProvider Get(LlmProviderType providerType) => model;
        public IContentGenerationProvider GetDefault() => model;
    }

    private static ToolTurnReply Reply(string name, string args) =>
        new(null, [new LlmToolCall(Guid.NewGuid().ToString("N"), name, args)], "gpt-4.1", 1, 1, "tool_calls");

    private static AgentRunInput Input() => new(Guid.NewGuid(), "lock", AgentRunSteps.ParallelGeneration, 1, JsonDocument.Parse("{}").RootElement, "Write.", null);

    [Fact]
    public async Task Slides_sent_as_the_model_writes_them_are_read_by_name()
    {
        var model = new OneAgentModel(
            Reply("channel-fit_slides", """{"title":"Shorter close","slides":[{"heading":"Step 1","body":"Reconcile."},{"heading":"Step 2","body":"Close."}]}"""),
            Reply("result-submit", $$"""{"output":{{CarouselJson}}}"""));
        var runner = new RepurposeAgentRunner(new OneAgentFactory(model), RepurposingAgentSettings.From(_ => "OpenAi"), new RecordedStepLogs(), TimeProvider.System);
        var brief = Written().Brief!;

        await runner.RunAsync(RepurposeSpecialists.CarouselSpec(new BriefTools(brief, SourceText), new ChannelTools(new Fits(2)), 1, false), Input(), default);

        var fitted = JsonDocument.Parse(model.Requests[1].Messages.OfType<ToolTurnResultMessage>().Single().Content).RootElement;
        Assert.Equal(2, fitted.GetProperty("slides").GetInt32());
        Assert.Equal([2], fitted.GetProperty("tooFull").EnumerateArray().Select(n => n.GetInt32()));
    }

    [Fact]
    public async Task The_article_is_offered_its_section_schema_with_the_definitions_at_the_top_of_the_tool()
    {
        var model = new OneAgentModel(Reply("result-submit", $$"""{"output":{{ArticleJson}}}"""));
        var runner = new RepurposeAgentRunner(new OneAgentFactory(model), RepurposingAgentSettings.From(_ => "OpenAi"), new RecordedStepLogs(), TimeProvider.System);
        var brief = Written().Brief!;

        await runner.RunAsync(RepurposeSpecialists.ArticleSpec(new BriefTools(brief, SourceText), new CtaTools([]), false), Input(), default);

        var submit = JsonNode.Parse(model.Requests[0].Tools.Single(t => t.Name == "result-submit").InputSchemaJson)!;
        Assert.NotNull(submit["$defs"]!["section"]);
        Assert.Null(submit["properties"]!["output"]!["$defs"]);
        Assert.Equal("#/$defs/section", submit["properties"]!["output"]!["properties"]!["lede"]!["$ref"]!.GetValue<string>());
    }

    [Fact]
    public void The_source_and_cta_tools_say_only_what_the_run_holds()
    {
        var source = new SourceTools(SourceText);
        Assert.True(JsonDocument.Parse(source.CheckQuote("reconcile every  day, not every month.".Replace("reconcile", "Reconcile", StringComparison.Ordinal))).RootElement.GetProperty("found").GetBoolean());
        Assert.False(JsonDocument.Parse(source.CheckQuote("Reconcile every week.")).RootElement.GetProperty("found").GetBoolean());
        Assert.Equal(1, JsonDocument.Parse(source.FindInSource("matching")).RootElement.GetProperty("matches").GetArrayLength());
        Assert.Throws<ToolRefusedException>(() => source.ReadSource(SourceText.Length, 10));

        var ctas = JsonDocument.Parse(new CtaTools(
            [new Cta(CtaId, WorkspaceId, "Close review", "Offer a review.", "https://site.test/review", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]).ListCtas()).RootElement;
        var listed = ctas.GetProperty("ctas")[0];
        Assert.Equal(CtaId.ToString(), listed.GetProperty("id").GetString());
        Assert.False(listed.TryGetProperty("targetUrl", out _));

        var brief = new BriefTools(Written().Brief!, SourceText);
        Assert.Equal(["70%"], JsonDocument.Parse(brief.CheckFigures("It took 9 days for 70% of firms.")).RootElement.GetProperty("unsupported").EnumerateArray().Select(f => f.GetString()));
        Assert.Throws<ToolRefusedException>(() => brief.Citation("c1"));
    }

    [Fact]
    public void A_script_draft_reads_as_the_author_records_it()
    {
        var script = RepurposingSchemas.Parse<ScriptOutput>(JsonDocument.Parse(ScriptJson).RootElement, "script_agent");

        Assert.Equal(
            "Hook: Your close takes 9 days.\n\n1. Daily matching cut it to 4 days.\n   B-roll: Spreadsheet\n\n2. Reconcile every day.\n   B-roll: Calendar\n\nClose: Read the whole piece.",
            RepurposeWorkflowProcessor.ScriptText(script));
    }
}

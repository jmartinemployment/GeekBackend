using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Repurposing;
using GeekAPI.HttpClients;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Repurposing;
using GeekAPI.Services.Repurposing.Agents;
using GeekAPI.Services.Repurposing.Media;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static GeekBackend.Tests.Repurposing.RepurposeOrchestratorTests;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// A video run from end to end, the test the video source opened on: the worker hands the transcription to the media server, whose
/// report resumes the run at its brief; the brief is written from the transcript with its quotes' times read off it by code; the
/// pieces and 3 to 5 Shorts are written; the Shorts are cut by the media server, whose report sends the run to QA; and the drafts
/// carry one Short per clip. A QA revision that moves a Short to other segments has the clips cut again before the drafts are written.
/// </summary>
public sealed class RepurposingVideoRunTests
{
    private static readonly Guid Owner = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid Upload = Guid.Parse("dddddddd-0000-0000-0000-00000000000d");

    internal const string Segments = """
        [{"startMs":0,"endMs":3000,"text":"Our close took 9 days."},
         {"startMs":3000,"endMs":7500,"text":"We cut it to 4 days by matching invoices daily."},
         {"startMs":7500,"endMs":11000,"text":"Reconcile every day, not every month."},
         {"startMs":11000,"endMs":40000,"text":"Start with one account at a time."},
         {"startMs":40000,"endMs":95000,"text":"Pick the account with the most invoices first."}]
        """;

    internal const string ShortsJson = """
        {"cuts":[{"firstSegment":0,"lastSegment":1,"title":"From 9 days to 4","caption":"Matching invoices daily cut the close to 4 days."},
                 {"firstSegment":2,"lastSegment":2,"title":"Reconcile every day","caption":"Not every month."},
                 {"firstSegment":3,"lastSegment":3,"title":"One account at a time","caption":"Where to start."}]}
        """;

    /// <summary>The third Short runs over segments 3 and 4: 84 seconds, too long for a Short.</summary>
    private static readonly string TooLongShortsJson = ShortsJson.Replace("""{"firstSegment":3,"lastSegment":3""", """{"firstSegment":3,"lastSegment":4""", StringComparison.Ordinal);

    // ----- the stores and the media server -----

    private sealed class Logs : IWorkflowStepLogStore
    {
        private readonly List<WorkflowStepLog> _logs = [];

        public Task<Result<WorkflowStepLog>> StartAsync(Guid workflowId, StartStepLogCommand command, CancellationToken ct = default)
        {
            var log = new WorkflowStepLog(Guid.NewGuid(), _logs.Count + 1, workflowId, RepurposeOrchestratorTests.Tenant, command.Step, command.AgentName,
                command.AttemptNumber, WorkflowStepLogStatuses.Started, command.InputPayload, null, command.QaCritique, JsonDocument.Parse("[]").RootElement,
                null, null, null, null, null, DateTimeOffset.UtcNow, null);
            _logs.Add(log);
            return Task.FromResult(Result<WorkflowStepLog>.Success(log));
        }

        /// <summary>What GeekRepository's resume does to the step's open log: closed as succeeded, with the server's output.</summary>
        public void Close(Guid id, JsonElement output)
        {
            var at = _logs.FindIndex(l => l.Id == id && l.Status == WorkflowStepLogStatuses.Started);
            Assert.True(at >= 0, "The report names no open log.");
            _logs[at] = _logs[at] with { Status = WorkflowStepLogStatuses.Succeeded, OutputPayload = output.Clone() };
        }

        public Task<Result<WorkflowStepLog>> FinishAsync(Guid workflowId, Guid stepLogId, FinishStepLogCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<IReadOnlyList<WorkflowStepLog>>> ListAsync(Guid tenantId, Guid workflowId, long? afterSeq, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<WorkflowStepLog>>.Success(_logs.Where(l => afterSeq is null || l.Seq > afterSeq).Take(limit).ToList()));
    }

    /// <summary>The workflow store, holding its rules where the run depends on them: a claim only when queued, a write only under the lock and at its step.</summary>
    private sealed class Store(RepurposeWorkflow workflow, Logs logs) : IRepurposeWorkflowStore
    {
        public RepurposeWorkflow Workflow { get; private set; } = workflow;
        public List<(string From, string To)> Moves { get; } = [];
        public List<WaitForVpsCommand> Waits { get; } = [];
        public List<string> Failures { get; } = [];
        public CompleteWorkflowCommand? Completed { get; private set; }

        public Task<Result<WorkflowClaim>> ClaimAsync(Guid workflowId, ClaimWorkflowCommand command, CancellationToken ct = default)
        {
            if (Workflow.Status != RepurposeWorkflowStatuses.Queued)
                return Task.FromResult(Result<WorkflowClaim>.Success(new WorkflowClaim(WorkflowClaimOutcomes.NotClaimable, null, null, Workflow.Status)));
            Workflow = Workflow with { Status = RepurposeWorkflowStatuses.InProgress, WorkerLockId = command.LockId };
            return Task.FromResult(Result<WorkflowClaim>.Success(new WorkflowClaim(WorkflowClaimOutcomes.Claimed, Workflow, DateTimeOffset.UtcNow.AddSeconds(90), Workflow.Status)));
        }

        public Task<Result<WorkflowLease>> RenewLockAsync(Guid workflowId, RenewWorkflowLockCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<WorkflowLease>.Success(new WorkflowLease(DateTimeOffset.UtcNow.AddSeconds(90))));

        private bool Holds(string lockId, string step) =>
            Workflow.Status == RepurposeWorkflowStatuses.InProgress && Workflow.WorkerLockId == lockId && Workflow.CurrentStep == step;

        public Task<Result<RepurposeWorkflow>> AdvanceAsync(Guid workflowId, AdvanceWorkflowCommand command, CancellationToken ct = default)
        {
            if (!Holds(command.LockId, command.FromStep)) return Task.FromResult(Result<RepurposeWorkflow>.Failure("Not held.", RepurposingFailureCodes.LockLost));
            Moves.Add((command.FromStep, command.ToStep));
            Workflow = Workflow with
            {
                CurrentStep = command.ToStep,
                ContentBrief = command.ContentBrief?.Clone() ?? Workflow.ContentBrief,
                EditorialOutputs = command.EditorialOutputs?.Clone() ?? Workflow.EditorialOutputs,
                VideoOutputs = command.VideoOutputs?.Clone() ?? Workflow.VideoOutputs,
                QaReport = command.QaReport?.Clone() ?? Workflow.QaReport,
            };
            return Task.FromResult(Result<RepurposeWorkflow>.Success(Workflow));
        }

        public Task<Result<RepurposeWorkflow>> WaitForVpsAsync(Guid workflowId, WaitForVpsCommand command, CancellationToken ct = default)
        {
            if (!Holds(command.LockId, command.Step)) return Task.FromResult(Result<RepurposeWorkflow>.Failure("Not held.", RepurposingFailureCodes.LockLost));
            Waits.Add(command);
            Workflow = Workflow with
            {
                Status = RepurposeWorkflowStatuses.WaitingForVps,
                WorkerLockId = null,
                EditorialOutputs = command.EditorialOutputs?.Clone() ?? Workflow.EditorialOutputs,
                VideoOutputs = command.VideoOutputs?.Clone() ?? Workflow.VideoOutputs,
                QaReport = command.QaReport?.Clone() ?? Workflow.QaReport,
            };
            return Task.FromResult(Result<RepurposeWorkflow>.Success(Workflow));
        }

        public Task<Result<RepurposeWorkflow>> ResumeAfterVpsAsync(Guid tenantId, Guid workflowId, ResumeAfterVpsCommand command, CancellationToken ct = default)
        {
            if (Workflow.Status != RepurposeWorkflowStatuses.WaitingForVps || Workflow.CurrentStep != command.FromStep)
                return Task.FromResult(Result<RepurposeWorkflow>.Failure("Not waiting.", RepurposingFailureCodes.Conflict));
            Moves.Add((command.FromStep, command.ToStep));
            logs.Close(command.StepLogId, command.Output);
            Workflow = Workflow with { Status = RepurposeWorkflowStatuses.Queued, CurrentStep = command.ToStep, DerivedMediaIds = command.DerivedMediaIds ?? Workflow.DerivedMediaIds };
            return Task.FromResult(Result<RepurposeWorkflow>.Success(Workflow));
        }

        public Task<Result<RepurposeWorkflow>> FailAfterVpsAsync(Guid tenantId, Guid workflowId, FailAfterVpsCommand command, CancellationToken ct = default)
        {
            Failures.Add(command.Error);
            Workflow = Workflow with { Status = RepurposeWorkflowStatuses.Failed };
            return Task.FromResult(Result<RepurposeWorkflow>.Success(Workflow));
        }

        public Task<Result<RepurposeWorkflow>> FailAsync(Guid workflowId, FailWorkflowCommand command, CancellationToken ct = default)
        {
            Failures.Add(command.Error);
            Workflow = Workflow with { Status = RepurposeWorkflowStatuses.Failed };
            return Task.FromResult(Result<RepurposeWorkflow>.Success(Workflow));
        }

        public Task<Result<IReadOnlyList<HeldPost>>> CompleteWithHeldPostsAsync(Guid workflowId, CompleteWorkflowCommand command, CancellationToken ct = default)
        {
            Completed = command;
            Workflow = Workflow with { Status = RepurposeWorkflowStatuses.Completed, CurrentStep = RepurposeWorkflowSteps.Done };
            return Task.FromResult(Result<IReadOnlyList<HeldPost>>.Success(command.Posts.Select(p => new HeldPost(
                Guid.NewGuid(), Workflow.TenantId, workflowId, p.Platform, p.PostType, p.Title, p.BodyText, p.MediaId, p.CarouselSlides, p.Hashtags,
                HeldPostStatuses.Draft, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)).ToList()));
        }

        public Task<Result<RepurposeWorkflow>> GetAsync(Guid tenantId, Guid workflowId, CancellationToken ct = default) =>
            Task.FromResult(Result<RepurposeWorkflow>.Success(Workflow));

        public Task<Result<RepurposeWorkflow>> ReleaseAsync(Guid workflowId, ReleaseWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> CreateAsync(Guid tenantId, CreateRepurposeWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RepurposeWorkflow>>> ListAsync(Guid tenantId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RecoverableWorkflow>>> ListRecoverableAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ExpireVpsWaitAsync(Guid workflowId, ExpireVpsWaitCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid tenantId, Guid mediaId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>The media server: it takes every job, and holds the upload and the clips the test says it cut.</summary>
    private sealed class MediaServer : IVpsMediaClient
    {
        public List<(Guid StepLog, Guid Media)> Transcriptions { get; } = [];
        public List<(Guid StepLog, IReadOnlyList<ClipCut> Cuts)> Slices { get; } = [];
        public List<MediaItem> Files { get; } = [new(Upload, MediaKinds.Source, "video/mp4", 1_000, "Talk.mp4", DateTimeOffset.UtcNow, null)];

        public Task<Result<bool>> QueueTranscriptionAsync(Guid tenantId, Guid workflowId, Guid stepLogId, Guid mediaId, CancellationToken ct)
        {
            Transcriptions.Add((stepLogId, mediaId));
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<bool>> QueueSliceAsync(Guid tenantId, Guid workflowId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct)
        {
            Slices.Add((stepLogId, cuts));
            return Task.FromResult(Result<bool>.Success(true));
        }

        /// <summary>The clips of the last slice job, as the server would store them; their ids in the job's order.</summary>
        public IReadOnlyList<Guid> Cut()
        {
            var ids = Slices[^1].Cuts.Select(_ => Guid.NewGuid()).ToList();
            Files.AddRange(ids.Select((id, i) => new MediaItem(id, MediaKinds.Derived, "video/mp4", 100, $"Talk.mp4 (clip {i + 1})", DateTimeOffset.UtcNow, null)));
            return ids;
        }

        public Task<Result<TenantMedia>> ListAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(Result<TenantMedia>.Success(new TenantMedia(Files, Files.Sum(f => f.Bytes))));

        public Task<Result<bool>> DeleteAsync(Guid tenantId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Notices : IRepurposeProgressNotifier, IPublishingNotifier
    {
        public List<(string Status, string Step)> Progress { get; } = [];
        public Task WorkflowProgressAsync(Guid tenantId, Guid workflowId, string status, string currentStep, long? stepLogSeq, CancellationToken ct)
        {
            lock (Progress) Progress.Add((status, currentStep));
            return Task.CompletedTask;
        }
        public Task MediaStoredAsync(Guid tenantId, Guid mediaId, CancellationToken ct) => Task.CompletedTask;
        public Task PostUpdatedAsync(Guid workspaceId, Guid postId, string status, CancellationToken ct) => Task.CompletedTask;

        public Task PostRemovedAsync(Guid workspaceId, Guid postId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Tenants : IRepurposingTenantStore
    {
        public Task<Result<RepurposingTenant>> GetAsync(Guid tenantId, CancellationToken ct = default) =>
            Task.FromResult(Result<RepurposingTenant>.Success(new RepurposingTenant(tenantId, Owner, "Geek", 1, DateTimeOffset.UtcNow)));
        public Task<Result<RepurposingTenant>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposingTenant>> CreateAsync(CreateRepurposingTenantCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Ctas : IRepurposingCtaStore
    {
        public Task<Result<IReadOnlyList<RepurposingCta>>> ListAsync(Guid tenantId, bool activeOnly, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<RepurposingCta>>.Success(
                [new RepurposingCta(Cta, tenantId, "Close review", "Offer a review of the close.", "https://site.test/review", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]));
        public Task<Result<RepurposingCta>> GetAsync(Guid tenantId, Guid ctaId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposingCta>> CreateAsync(Guid tenantId, SaveRepurposingCtaCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposingCta>> UpdateAsync(Guid tenantId, Guid ctaId, SaveRepurposingCtaCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteAsync(Guid tenantId, Guid ctaId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class NoProjects : IGccOwnProjectRepository
    {
        public Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(string userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GccProjectDto?> GetAsync(Guid projectId, string userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed record Harness(RepurposeWorkflowProcessor Processor, RepurposingMediaInternalController Reports, Store Store, MediaServer Media, RepurposeWorkQueue Queue);

    private static Harness Build(RoutedModel model)
    {
        var logs = new Logs();
        var workflow = new RepurposeWorkflow(
            Guid.NewGuid(), RepurposeOrchestratorTests.Tenant, RepurposeSourceTypes.Video, null, null, null, Upload, null, "Closing faster",
            RepurposeWorkflowStatuses.Queued, RepurposeWorkflowSteps.VpsTranscription, null, null, null, null, [], null, null, null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        var store = new Store(workflow, logs);
        var media = new MediaServer();
        var notices = new Notices();
        var queue = new RepurposeWorkQueue();
        var (orchestrator, _) = RepurposeOrchestratorTests.Build(model);
        var processor = new RepurposeWorkflowProcessor(
            store, new Tenants(), new Ctas(), RepurposingRagAccess.From(_ => null), new NoProjects(),
            new HttpGccRepository(new HttpClient(), NullLogger<HttpGccRepository>.Instance), new RagLibraryToolsTests.FakeRag(), orchestrator,
            new RepurposeVpsHandoff(store, logs, media, notices, new WatchedWaits(), NullLogger<RepurposeVpsHandoff>.Instance), notices, notices,
            new RepurposeWorkerSettings(90, TimeSpan.FromSeconds(30), TimeSpan.Zero, 1), TimeProvider.System, NullLogger<RepurposeWorkflowProcessor>.Instance);

        var context = new DefaultHttpContext();
        context.Items[ApiCallerKeys.CallerItem] = RepurposingMediaSettings.Caller;
        var reports = new RepurposingMediaInternalController(new Tenants(), store, notices, queue, NullLogger<RepurposingMediaInternalController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
        return new Harness(processor, reports, store, media, queue);
    }

    private static async Task ReportAsync(Harness h, string type, Guid stepLog, string? segments = null, IReadOnlyList<Guid>? clips = null)
    {
        var answer = await h.Reports.MediaEvents(new RepurposingMediaInternalController.MediaEvent(
            type, RepurposeOrchestratorTests.Tenant, WorkflowId: h.Store.Workflow.Id, StepLogId: stepLog, State: "completed",
            Segments: segments is null ? null : JsonDocument.Parse(segments).RootElement, Language: "en", MediaDurationMs: 95_000, DurationMs: 1_000,
            DerivedMediaIds: clips), default);
        Assert.IsType<AcceptedResult>(answer);
        Assert.True(h.Queue.Reader.TryRead(out var woken));
        Assert.Equal(h.Store.Workflow.Id, woken);
    }

    private static RoutedModel Writers(RoutedModel model, string shorts) => model
        .On(RepurposeSpecialists.SourceBrief, RoutedModel.Submit(TextBrief))
        .On(RepurposeSpecialists.Article, RoutedModel.Submit(ArticleJson))
        .On(RepurposeSpecialists.Shorts, RoutedModel.Submit(shorts))
        .On(RepurposeSpecialists.Post, RoutedModel.Submit(PostJson))
        .On(RepurposeSpecialists.Carousel, RoutedModel.Submit(CarouselJson));

    private static readonly Func<GeekAPI.Services.Workflow.Providers.ToolTurnRequest, Task<GeekAPI.Services.Workflow.Providers.ToolTurnReply>>[] Ingestion =
        [RoutedModel.Turn(Delegate(RepurposeSpecialists.SourceBrief)), RoutedModel.Submit(Done)];

    private static readonly Func<GeekAPI.Services.Workflow.Providers.ToolTurnRequest, Task<GeekAPI.Services.Workflow.Providers.ToolTurnReply>>[] Generation =
    [
        RoutedModel.Turn(Delegate(RepurposeSpecialists.Article), Delegate(RepurposeSpecialists.Shorts)),
        RoutedModel.Turn(Delegate(RepurposeSpecialists.Post), Delegate(RepurposeSpecialists.Carousel)),
        RoutedModel.Submit(Done),
    ];

    [Fact]
    public async Task A_video_run_goes_from_its_upload_through_transcription_and_cutting_to_one_short_per_clip_in_the_planner()
    {
        var model = Writers(new RoutedModel().On(RepurposeSpecialists.Orchestrator, [.. Ingestion, .. Generation]), ShortsJson);
        var h = Build(model);

        // The worker hands the transcription over and lets go.
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);
        var transcription = Assert.Single(h.Media.Transcriptions);
        Assert.Equal(Upload, transcription.Media);
        Assert.Equal(RepurposeWorkflowStatuses.WaitingForVps, h.Store.Workflow.Status);

        // The server's transcript resumes the run at its brief; the brief, the pieces and the Shorts are written; the Shorts go to be cut.
        await ReportAsync(h, "transcription", transcription.StepLog, Segments);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);
        var slice = Assert.Single(h.Media.Slices);
        Assert.Equal([new ClipCut(0, 7500), new ClipCut(7500, 11000), new ClipCut(11000, 40000)], slice.Cuts);
        Assert.Equal(RepurposeWorkflowSteps.VpsFfmpegSlicing, h.Store.Workflow.CurrentStep);
        var brief = RepurposeOutputs.From(h.Store.Workflow).Brief!;
        Assert.Equal((7500, 11000), (brief.QuotableMoments[0].StartMs, brief.QuotableMoments[0].EndMs));

        // The clips resume it at QA, which passes, and the drafts carry one Short per clip, in order.
        var clips = h.Media.Cut();
        await ReportAsync(h, "slice", slice.StepLog, clips: clips);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);

        Assert.Empty(h.Store.Failures);
        Assert.Equal(
            [(RepurposeWorkflowSteps.VpsTranscription, RepurposeWorkflowSteps.IngestionAgent),
             (RepurposeWorkflowSteps.IngestionAgent, RepurposeWorkflowSteps.ParallelGeneration),
             (RepurposeWorkflowSteps.ParallelGeneration, RepurposeWorkflowSteps.VpsFfmpegSlicing),
             (RepurposeWorkflowSteps.VpsFfmpegSlicing, RepurposeWorkflowSteps.ChannelQaAgent),
             (RepurposeWorkflowSteps.ChannelQaAgent, RepurposeWorkflowSteps.PlannerInsertion)],
            h.Store.Moves);
        var posts = h.Store.Completed!.Posts;
        Assert.Equal(
            [HeldPostTypes.Article, HeldPostTypes.AuthorityPost, HeldPostTypes.CarouselPdf, HeldPostTypes.ShortVideo, HeldPostTypes.ShortVideo, HeldPostTypes.ShortVideo],
            posts.Select(p => p.PostType));
        var shorts = posts.Where(p => p.PostType == HeldPostTypes.ShortVideo).ToList();
        Assert.Equal(clips, shorts.Select(p => p.MediaId!.Value));
        Assert.Equal(["From 9 days to 4", "Reconcile every day", "One account at a time"], shorts.Select(p => p.Title));
        Assert.All(shorts, p => Assert.Equal(HeldPostPlatforms.YouTube, p.Platform));
        Assert.DoesNotContain(posts, p => p.PostType == HeldPostTypes.ShortScript);
    }

    [Fact]
    public async Task A_qa_revision_that_moves_a_short_has_the_clips_cut_again_before_the_drafts_are_written()
    {
        var model = Writers(new RoutedModel().On(RepurposeSpecialists.Orchestrator,
            [.. Ingestion, .. Generation,
             RoutedModel.Turn(Delegate(RepurposeSpecialists.ChannelQa)), RoutedModel.Turn(Revise(RepurposeSpecialists.Shorts)), RoutedModel.Submit(Done)]), TooLongShortsJson)
            .On(RepurposeSpecialists.ChannelQa, RoutedModel.Submit("""{"revisions":[{"agent":"shorts_agent","instructions":"End Short 3 at segment 3."}]}"""))
            .On(RepurposeSpecialists.Shorts, RoutedModel.Submit(ShortsJson));
        var h = Build(model);

        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);
        await ReportAsync(h, "transcription", h.Media.Transcriptions[^1].StepLog, Segments);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);
        Assert.Equal(new ClipCut(11000, 95000), h.Media.Slices[0].Cuts[2]);
        var first = h.Media.Cut();
        await ReportAsync(h, "slice", h.Media.Slices[0].StepLog, clips: first);

        // QA fails the 84-second Short, the Shorts agent moves it, and the run waits at QA while the clips are cut again.
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);
        Assert.Equal(2, h.Media.Slices.Count);
        Assert.Equal(new ClipCut(11000, 40000), h.Media.Slices[1].Cuts[2]);
        var recut = h.Store.Waits[^1];
        Assert.Equal(RepurposeWorkflowSteps.ChannelQaAgent, recut.Step);
        Assert.True(recut.QaReport!.Value.GetProperty("passed").GetBoolean());
        Assert.Equal(3, recut.VideoOutputs!.Value.GetProperty("shorts").GetProperty("cuts")[2].GetProperty("lastSegment").GetInt32());

        // The new clips go to the planner; the first cut's clips are no longer the run's.
        var second = h.Media.Cut();
        await ReportAsync(h, "slice", h.Media.Slices[1].StepLog, clips: second);
        Assert.Equal((RepurposeWorkflowSteps.ChannelQaAgent, RepurposeWorkflowSteps.PlannerInsertion), h.Store.Moves[^1]);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);

        Assert.Empty(h.Store.Failures);
        Assert.Equal(second, h.Store.Completed!.Posts.Where(p => p.PostType == HeldPostTypes.ShortVideo).Select(p => p.MediaId!.Value));
        Assert.DoesNotContain(h.Store.Workflow.DerivedMediaIds, first.Contains);
    }

    [Fact]
    public async Task A_short_whose_clip_is_gone_from_the_media_server_fails_the_run_before_any_draft_is_written()
    {
        var model = Writers(new RoutedModel().On(RepurposeSpecialists.Orchestrator, [.. Ingestion, .. Generation]), ShortsJson);
        var h = Build(model);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);
        await ReportAsync(h, "transcription", h.Media.Transcriptions[^1].StepLog, Segments);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);
        var clips = h.Media.Cut();
        await ReportAsync(h, "slice", h.Media.Slices[^1].StepLog, clips: clips);
        h.Media.Files.RemoveAll(f => f.MediaId == clips[1]);

        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);

        Assert.Null(h.Store.Completed);
        Assert.Contains("not on the media server", Assert.Single(h.Store.Failures), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cut_report_with_fewer_clips_than_shorts_fails_the_run()
    {
        var model = Writers(new RoutedModel().On(RepurposeSpecialists.Orchestrator, [.. Ingestion, .. Generation]), ShortsJson);
        var h = Build(model);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);
        await ReportAsync(h, "transcription", h.Media.Transcriptions[^1].StepLog, Segments);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);

        var answer = await h.Reports.MediaEvents(new RepurposingMediaInternalController.MediaEvent(
            "slice", RepurposeOrchestratorTests.Tenant, WorkflowId: h.Store.Workflow.Id, StepLogId: h.Media.Slices[^1].StepLog, State: "completed",
            DerivedMediaIds: [Guid.NewGuid(), Guid.NewGuid()]), default);

        Assert.IsType<AcceptedResult>(answer);
        Assert.Equal("The media server cut 2 clips for 3 Shorts.", Assert.Single(h.Store.Failures));
        Assert.Equal(RepurposeWorkflowStatuses.Failed, h.Store.Workflow.Status);
    }

    [Fact]
    public async Task A_cut_report_for_a_run_not_waiting_for_its_cuts_is_a_conflict_and_changes_nothing()
    {
        var h = Build(new RoutedModel());

        var answer = await h.Reports.MediaEvents(new RepurposingMediaInternalController.MediaEvent(
            "slice", RepurposeOrchestratorTests.Tenant, WorkflowId: h.Store.Workflow.Id, StepLogId: Guid.NewGuid(), State: "completed",
            DerivedMediaIds: [Guid.NewGuid()]), default);

        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsAssignableFrom<ObjectResult>(answer).StatusCode);
        Assert.Empty(h.Store.Moves);
        Assert.Empty(h.Store.Failures);
    }
}

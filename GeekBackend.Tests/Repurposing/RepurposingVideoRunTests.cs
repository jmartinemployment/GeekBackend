using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.ContentCreator.MultiAgent;
using GeekAPI.HttpClients;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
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

    private sealed class Logs : IAgentRunStepStore
    {
        private readonly List<AgentRunStep> _logs = [];

        public Task<Result<AgentRunStep>> StartAsync(Guid runId, StartAgentRunStepCommand command, CancellationToken ct = default)
        {
            var log = new AgentRunStep(Guid.NewGuid(), _logs.Count + 1, runId, RepurposeOrchestratorTests.WorkspaceId, command.Step, command.AgentName,
                command.AttemptNumber, AgentRunStepStatuses.Started, command.InputPayload, null, command.QaCritique, JsonDocument.Parse("[]").RootElement,
                null, null, null, null, null, DateTimeOffset.UtcNow, null);
            _logs.Add(log);
            return Task.FromResult(Result<AgentRunStep>.Success(log));
        }

        /// <summary>What GeekRepository's resume does to the step's open log: closed as succeeded, with the server's output.</summary>
        public void Close(Guid id, JsonElement output)
        {
            var at = _logs.FindIndex(l => l.Id == id && l.Status == AgentRunStepStatuses.Started);
            Assert.True(at >= 0, "The report names no open log.");
            _logs[at] = _logs[at] with { Status = AgentRunStepStatuses.Succeeded, OutputPayload = output.Clone() };
        }

        public Task<Result<AgentRunStep>> FinishAsync(Guid runId, Guid stepLogId, FinishAgentRunStepCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<IReadOnlyList<AgentRunStep>>> ListAsync(Guid workspaceId, Guid runId, long? afterSeq, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<AgentRunStep>>.Success(_logs.Where(l => afterSeq is null || l.Seq > afterSeq).Take(limit).ToList()));
    }

    /// <summary>The workflow store, holding its rules where the run depends on them: a claim only when queued, a write only under the lock and at its step.</summary>
    private sealed class Store(AgentRun workflow, Logs logs) : IAgentRunStore
    {
        public AgentRun Workflow { get; private set; } = workflow;
        public List<(string From, string To)> Moves { get; } = [];
        public List<WaitForVpsCommand> Waits { get; } = [];
        public List<string> Failures { get; } = [];
        public CompleteAgentRunCommand? Completed { get; private set; }

        /// <summary>The media records the completion's one write marks the carousel's PDF stored in, as the repository's transaction does.</summary>
        public StagedFiles? Staged { get; set; }

        public Task<Result<AgentRunClaim>> ClaimAsync(Guid runId, ClaimAgentRunCommand command, CancellationToken ct = default)
        {
            if (Workflow.Status != AgentRunStatuses.Queued)
                return Task.FromResult(Result<AgentRunClaim>.Success(new AgentRunClaim(AgentRunClaimOutcomes.NotClaimable, null, null, Workflow.Status)));
            Workflow = Workflow with { Status = AgentRunStatuses.InProgress, WorkerLockId = command.LockId };
            return Task.FromResult(Result<AgentRunClaim>.Success(new AgentRunClaim(AgentRunClaimOutcomes.Claimed, Workflow, DateTimeOffset.UtcNow.AddSeconds(90), Workflow.Status)));
        }


        private bool Holds(string lockId, string step) =>
            Workflow.Status == AgentRunStatuses.InProgress && Workflow.WorkerLockId == lockId && Workflow.CurrentStep == step;

        public Task<Result<AgentRun>> AdvanceAsync(Guid runId, AdvanceAgentRunCommand command, CancellationToken ct = default)
        {
            if (!Holds(command.LockId, command.FromStep)) return Task.FromResult(Result<AgentRun>.Failure("Not held.", StoreFailureCodes.LockLost));
            Moves.Add((command.FromStep, command.ToStep));
            Workflow = Workflow with
            {
                CurrentStep = command.ToStep,
                ContentBrief = command.ContentBrief?.Clone() ?? Workflow.ContentBrief,
                EditorialOutputs = command.EditorialOutputs?.Clone() ?? Workflow.EditorialOutputs,
                VideoOutputs = command.VideoOutputs?.Clone() ?? Workflow.VideoOutputs,
                QaReport = command.QaReport?.Clone() ?? Workflow.QaReport,
            };
            return Task.FromResult(Result<AgentRun>.Success(Workflow));
        }

        public Task<Result<AgentRun>> WaitForVpsAsync(Guid runId, WaitForVpsCommand command, CancellationToken ct = default)
        {
            if (!Holds(command.LockId, command.Step)) return Task.FromResult(Result<AgentRun>.Failure("Not held.", StoreFailureCodes.LockLost));
            Waits.Add(command);
            Workflow = Workflow with
            {
                Status = AgentRunStatuses.WaitingForVps,
                WorkerLockId = null,
                EditorialOutputs = command.EditorialOutputs?.Clone() ?? Workflow.EditorialOutputs,
                VideoOutputs = command.VideoOutputs?.Clone() ?? Workflow.VideoOutputs,
                QaReport = command.QaReport?.Clone() ?? Workflow.QaReport,
            };
            return Task.FromResult(Result<AgentRun>.Success(Workflow));
        }

        /// <summary>When set, a resume is refused with this code, as a store that cannot be reached would.</summary>
        public string? ResumeRefusal { get; set; }

        public Task<Result<AgentRun>> ResumeAfterVpsAsync(Guid workspaceId, Guid runId, ResumeAfterVpsCommand command, CancellationToken ct = default)
        {
            if (ResumeRefusal is { } refusal) return Task.FromResult(Result<AgentRun>.Failure("The store could not be reached.", refusal));
            if (Workflow.Status != AgentRunStatuses.WaitingForVps || Workflow.CurrentStep != command.FromStep)
                return Task.FromResult(Result<AgentRun>.Failure("Not waiting.", StoreFailureCodes.Conflict));
            Moves.Add((command.FromStep, command.ToStep));
            logs.Close(command.StepLogId, command.Output);
            Workflow = Workflow with { Status = AgentRunStatuses.Queued, CurrentStep = command.ToStep, DerivedMediaIds = command.DerivedMediaIds ?? Workflow.DerivedMediaIds };
            return Task.FromResult(Result<AgentRun>.Success(Workflow));
        }

        public Task<Result<AgentRun>> FailAfterVpsAsync(Guid workspaceId, Guid runId, FailAfterVpsCommand command, CancellationToken ct = default)
        {
            Failures.Add(command.Error);
            Workflow = Workflow with { Status = AgentRunStatuses.Failed };
            return Task.FromResult(Result<AgentRun>.Success(Workflow));
        }

        public Task<Result<AgentRun>> FailAsync(Guid runId, FailAgentRunCommand command, CancellationToken ct = default)
        {
            Failures.Add(command.Error);
            Workflow = Workflow with { Status = AgentRunStatuses.Failed };
            return Task.FromResult(Result<AgentRun>.Success(Workflow));
        }

        public Task<Result<IReadOnlyList<AgentRunDraft>>> CompleteWithDraftsAsync(Guid runId, CompleteAgentRunCommand command, CancellationToken ct = default)
        {
            foreach (var pdf in command.Drafts.Where(d => d.PostType == PostTypes.CarouselPdf).Select(d => d.MediaId))
            {
                if (pdf is not { } named || Staged?.MarkDrawnStored(Workflow.WorkspaceId, named, runId) != true)
                    return Task.FromResult(Result<IReadOnlyList<AgentRunDraft>>.Failure("The carousel's PDF is not waiting for its draft.", StoreFailureCodes.Conflict));
            }

            Completed = command;
            Workflow = Workflow with { Status = AgentRunStatuses.Completed, CurrentStep = AgentRunSteps.Done };
            return Task.FromResult(Result<IReadOnlyList<AgentRunDraft>>.Success(command.Drafts.Select(d => new AgentRunDraft(
                Guid.NewGuid(), Workflow.WorkspaceId, runId, Workflow.Method, d.Platform, d.PostType, d.Title, d.BodyText, d.MediaId, d.CarouselSlides,
                d.Hashtags, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, d.LinkUrl)).ToList()));
        }

        public Task<Result<AgentRun>> GetAsync(Guid workspaceId, Guid runId, CancellationToken ct = default) =>
            Task.FromResult(Result<AgentRun>.Success(Workflow));

        public Task<Result<AgentRun>> ReleaseAsync(Guid runId, ReleaseAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> CreateAsync(Guid workspaceId, CreateAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<AgentRun>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RecoverableAgentRun>>> ListRecoverableAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> ExpireVpsWaitAsync(Guid runId, ExpireVpsWaitCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>The media server: it takes every job, and holds the upload and the clips the test says it cut.</summary>
    private sealed class MediaServer : IVpsMediaClient
    {
        public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> UploadAsync(Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public List<(Guid StepLog, Guid Media)> Transcriptions { get; } = [];
        public List<(Guid StepLog, IReadOnlyList<ClipCut> Cuts)> Slices { get; } = [];
        public List<MediaItem> Files { get; } = [new(Upload, MediaKinds.Source, "video/mp4", 1_000, "Talk.mp4", DateTimeOffset.UtcNow)];

        public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct)
        {
            Transcriptions.Add((stepLogId, mediaId));
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct)
        {
            Slices.Add((stepLogId, cuts));
            return Task.FromResult(Result<bool>.Success(true));
        }

        /// <summary>The clips of the last slice job, as the server would store them; their ids in the job's order.</summary>
        public IReadOnlyList<Guid> Cut()
        {
            var ids = Slices[^1].Cuts.Select(_ => Guid.NewGuid()).ToList();
            Files.AddRange(ids.Select((id, i) => new MediaItem(id, MediaKinds.Derived, "video/mp4", 100, $"Talk.mp4 (clip {i + 1})", DateTimeOffset.UtcNow)));
            return ids;
        }

        /// <summary>When set, the list fails with this code.</summary>
        public string? ListFailure { get; set; }

        public Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct) =>
            Task.FromResult(ListFailure is null
                ? Result<WorkspaceMedia>.Success(new WorkspaceMedia(Files, Files.Sum(f => f.Bytes)))
                : Result<WorkspaceMedia>.Failure("The media server could not be reached just now.", ListFailure));

        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Notices : IAgentRunNotifier
    {
        public List<(string Status, string Step)> Progress { get; } = [];
        public Task RunProgressAsync(Guid workspaceId, Guid runId, string status, string currentStep, long? stepLogSeq, CancellationToken ct)
        {
            lock (Progress) Progress.Add((status, currentStep));
            return Task.CompletedTask;
        }
        public Task MediaStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => Task.CompletedTask;

        /// <summary>Each AI-made file announced, in order.</summary>
        public List<(Guid Media, string Kind, string Origin)> Made { get; } = [];

        public Task MediaMadeAsync(Guid workspaceId, Guid mediaId, string kind, string origin, CancellationToken ct)
        {
            lock (Made) Made.Add((mediaId, kind, origin));
            return Task.CompletedTask;
        }

        public Task DraftUpdatedAsync(Guid workspaceId, Guid draftId, CancellationToken ct) => throw new NotSupportedException();
        public Task DraftRemovedAsync(Guid workspaceId, Guid draftId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Workspaces : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<Workspace>.Success(new Workspace(workspaceId, Owner, "Geek", 1, DateTimeOffset.UtcNow, false)));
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

    private sealed record Harness(
        RepurposeWorkflowProcessor Processor, MediaServerInternalController Reports, Store Store, MediaServer Media, RepurposeWorkQueue Queue,
        StagedFiles Records, StagingCalls Staging, Notices Notices);

    private static Harness Build(RoutedModel model)
    {
        var logs = new Logs();
        var workflow = new AgentRun(
            Guid.NewGuid(), RepurposeOrchestratorTests.WorkspaceId, AgentRunMethods.Repurpose, AgentRunSourceTypes.Video, null, null, null, Upload, null, "Closing faster",
            AgentRunStatuses.Queued, AgentRunSteps.VpsTranscription, null, null, null, null, [], null, null, null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        var store = new Store(workflow, logs);
        var media = new MediaServer();
        var notices = new Notices();
        var queue = new RepurposeWorkQueue();
        var records = new StagedFiles();
        store.Staged = records;
        var staging = new StagingCalls();
        var (orchestrator, _) = RepurposeOrchestratorTests.Build(model);
        var mediaServer = new StagingServer();
        var drawn = CarouselPdfKit.Drawn(records, mediaServer);
        var processor = new RepurposeWorkflowProcessor(
            store, new Workspaces(), new Ctas(), new NoProjects(),
            new HttpGccRepository(new HttpClient(), NullLogger<HttpGccRepository>.Instance), new RagLibraryToolsTests.FakeRag(), orchestrator,
            new RepurposeVpsHandoff(store, logs, media, notices, new WatchedWaits(), staging, NullLogger<RepurposeVpsHandoff>.Instance), notices, staging,
            CarouselPdfKit.Pdfs(drawn), GraphicsKit.Graphics(drawn, ChosenLogos.WhiteOn(mediaServer)), drawn, new PublishedPages(),
            new RepurposeWorkerSettings(RepurposeWorkerSettings.DefaultPhaseLimit, TimeSpan.Zero, 1), TimeProvider.System, new Stops(), NullLogger<RepurposeWorkflowProcessor>.Instance);

        var context = new DefaultHttpContext();
        context.Items[ApiCallerKeys.CallerItem] = RepurposingMediaSettings.Caller;
        var reports = new MediaServerInternalController(records, store, notices, queue, media, staging, NullLogger<MediaServerInternalController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
        return new Harness(processor, reports, store, media, queue, records, staging, notices);
    }

    private static async Task ReportAsync(Harness h, string type, Guid stepLog, string? segments = null, IReadOnlyList<Guid>? clips = null)
    {
        var answer = await h.Reports.MediaEvents(new MediaServerInternalController.MediaEvent(
            type, RepurposeOrchestratorTests.WorkspaceId, RunId: h.Store.Workflow.Id, StepLogId: stepLog, State: "completed",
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
        .On(RepurposeSpecialists.TextPost, RoutedModel.Submit(Posts(PostJson)))
        .On(RepurposeSpecialists.Carousel, RoutedModel.Submit(Carousels(CarouselJson)));

    private static readonly Func<GeekAPI.Services.Workflow.Providers.ToolTurnRequest, Task<GeekAPI.Services.Workflow.Providers.ToolTurnReply>>[] Ingestion =
        [RoutedModel.Turn(Delegate(RepurposeSpecialists.SourceBrief)), RoutedModel.Submit(Done)];

    private static readonly Func<GeekAPI.Services.Workflow.Providers.ToolTurnRequest, Task<GeekAPI.Services.Workflow.Providers.ToolTurnReply>>[] Generation =
    [
        RoutedModel.Turn(Delegate(RepurposeSpecialists.Article), Delegate(RepurposeSpecialists.Shorts)),
        RoutedModel.Turn(Delegate(RepurposeSpecialists.TextPost), Delegate(RepurposeSpecialists.Carousel)),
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
        Assert.Equal(AgentRunStatuses.WaitingForVps, h.Store.Workflow.Status);

        // The server's transcript resumes the run at its brief; the brief, the pieces and the Shorts are written; the Shorts go to be cut.
        await ReportAsync(h, "transcription", transcription.StepLog, Segments);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);
        var slice = Assert.Single(h.Media.Slices);
        Assert.Equal([new ClipCut(0, 7500), new ClipCut(7500, 11000), new ClipCut(11000, 40000)], slice.Cuts);
        Assert.Equal(AgentRunSteps.VpsFfmpegSlicing, h.Store.Workflow.CurrentStep);
        var brief = RepurposeOutputs.From(h.Store.Workflow).Brief!;
        Assert.Equal((7500, 11000), (brief.QuotableMoments[0].StartMs, brief.QuotableMoments[0].EndMs));

        // The clips resume it at QA, which passes, and the drafts carry one Short per clip, in order.
        var clips = h.Media.Cut();
        await ReportAsync(h, "slice", slice.StepLog, clips: clips);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);

        Assert.Empty(h.Store.Failures);
        Assert.Equal(
            [(AgentRunSteps.VpsTranscription, AgentRunSteps.IngestionAgent),
             (AgentRunSteps.IngestionAgent, AgentRunSteps.ParallelGeneration),
             (AgentRunSteps.ParallelGeneration, AgentRunSteps.VpsFfmpegSlicing),
             (AgentRunSteps.VpsFfmpegSlicing, AgentRunSteps.ChannelQaAgent),
             (AgentRunSteps.ChannelQaAgent, AgentRunSteps.PlannerInsertion)],
            h.Store.Moves);
        var posts = h.Store.Completed!.Drafts;
        Assert.Equal(
            [PostTypes.Article, PostTypes.AuthorityPost, PostTypes.CarouselPdf, PostTypes.ShortVideo, PostTypes.ShortVideo, PostTypes.ShortVideo],
            posts.Select(p => p.PostType));
        var shorts = posts.Where(p => p.PostType == PostTypes.ShortVideo).ToList();
        Assert.Equal(clips, shorts.Select(p => p.MediaId!.Value));
        Assert.Equal(["From 9 days to 4", "Reconcile every day", "One account at a time"], shorts.Select(p => p.Title));
        Assert.All(shorts, p => Assert.Equal(PostPlatforms.YouTube, p.Platform));
        Assert.DoesNotContain(posts, p => p.PostType == PostTypes.ShortScript);

        // Each clip was recorded as the run's AI-made video, named as the media server lists it, and announced so the app saves it.
        Assert.Equal(clips, clips.Select(id => h.Records.Row(id)!.Id));
        Assert.All(clips.Select((id, i) => (Row: h.Records.Row(id)!, Index: i)), clip =>
        {
            Assert.Equal((MediaFileKinds.Video, MediaOrigins.Ai, (Guid?)h.Store.Workflow.Id), (clip.Row.Kind, clip.Row.Origin, clip.Row.RunId));
            Assert.Equal(($"Talk.mp4 (clip {clip.Index + 1})", "video/mp4"), (clip.Row.Name, clip.Row.ContentType));
            Assert.NotNull(clip.Row.StoredAt);
            Assert.Null(clip.Row.SavedToLibraryAt);
        });
        // The carousel's PDF, drawn for the run and named by its draft, is stored and announced last, after the drafts are written.
        var pdf = posts.Single(p => p.PostType == PostTypes.CarouselPdf).MediaId!.Value;
        Assert.Equal((MediaFileKinds.Pdf, MediaOrigins.Ai, (Guid?)h.Store.Workflow.Id), (h.Records.Row(pdf)!.Kind, h.Records.Row(pdf)!.Origin, h.Records.Row(pdf)!.RunId));
        Assert.NotNull(h.Records.Row(pdf)!.StoredAt);
        Assert.Equal(clips.Select(id => (id, MediaFileKinds.Video, MediaOrigins.Ai)).Append((pdf, MediaFileKinds.Pdf, MediaOrigins.Ai)), h.Notices.Made);

        // The finished run puts its source and its clips to the staging rule.
        Assert.Equal(clips.Prepend(Upload).Select(id => (RepurposeOrchestratorTests.WorkspaceId, id)), h.Staging.Asked);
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
        Assert.Equal(AgentRunSteps.ChannelQaAgent, recut.Step);
        Assert.True(recut.QaReport!.Value.GetProperty("passed").GetBoolean());
        Assert.Equal(3, recut.VideoOutputs!.Value.GetProperty("shorts").GetProperty("cuts")[2].GetProperty("lastSegment").GetInt32());

        // The new clips go to the planner; the first cut's clips are no longer the run's.
        var second = h.Media.Cut();
        await ReportAsync(h, "slice", h.Media.Slices[1].StepLog, clips: second);
        Assert.Equal((AgentRunSteps.ChannelQaAgent, AgentRunSteps.PlannerInsertion), h.Store.Moves[^1]);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);

        Assert.Empty(h.Store.Failures);
        Assert.Equal(second, h.Store.Completed!.Drafts.Where(p => p.PostType == PostTypes.ShortVideo).Select(p => p.MediaId!.Value));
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
        // The failed run puts its source and its clips to the staging rule.
        Assert.Equal(clips.Prepend(Upload).Select(id => (RepurposeOrchestratorTests.WorkspaceId, id)), h.Staging.Asked);
    }

    [Fact]
    public async Task A_cut_report_with_fewer_clips_than_shorts_fails_the_run()
    {
        var model = Writers(new RoutedModel().On(RepurposeSpecialists.Orchestrator, [.. Ingestion, .. Generation]), ShortsJson);
        var h = Build(model);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);
        await ReportAsync(h, "transcription", h.Media.Transcriptions[^1].StepLog, Segments);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);

        var answer = await h.Reports.MediaEvents(new MediaServerInternalController.MediaEvent(
            "slice", RepurposeOrchestratorTests.WorkspaceId, RunId: h.Store.Workflow.Id, StepLogId: h.Media.Slices[^1].StepLog, State: "completed",
            DerivedMediaIds: [Guid.NewGuid(), Guid.NewGuid()]), default);

        Assert.IsType<AcceptedResult>(answer);
        Assert.Equal("The media server cut 2 clips for 3 Shorts.", Assert.Single(h.Store.Failures));
        Assert.Equal(AgentRunStatuses.Failed, h.Store.Workflow.Status);
        Assert.Empty(h.Records.Rows);
        // The failed run puts its upload to the staging rule.
        Assert.Contains((RepurposeOrchestratorTests.WorkspaceId, Upload), h.Staging.Asked);
    }

    /// <summary>A run cut and waiting for its clips' report, with the clips the media server stored.</summary>
    private static async Task<(Harness H, IReadOnlyList<Guid> Clips)> CutAsync()
    {
        var model = Writers(new RoutedModel().On(RepurposeSpecialists.Orchestrator, [.. Ingestion, .. Generation]), ShortsJson);
        var h = Build(model);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);
        await ReportAsync(h, "transcription", h.Media.Transcriptions[^1].StepLog, Segments);
        await h.Processor.ProcessAsync(h.Store.Workflow.Id, default);
        return (h, h.Media.Cut());
    }

    private static Task<IActionResult> SliceReportAsync(Harness h, IReadOnlyList<Guid> clips) =>
        h.Reports.MediaEvents(new MediaServerInternalController.MediaEvent(
            "slice", RepurposeOrchestratorTests.WorkspaceId, RunId: h.Store.Workflow.Id, StepLogId: h.Media.Slices[^1].StepLog, State: "completed",
            DerivedMediaIds: clips), default);

    [Fact]
    public async Task A_cut_report_whose_clips_the_media_server_cannot_list_is_503_and_nothing_is_written()
    {
        var (h, clips) = await CutAsync();
        h.Media.ListFailure = StoreFailureCodes.MediaUnavailable;
        var moves = h.Store.Moves.Count;

        var answer = await SliceReportAsync(h, clips);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsAssignableFrom<ObjectResult>(answer).StatusCode);
        Assert.Empty(h.Records.Rows);
        Assert.Empty(h.Notices.Made);
        Assert.Equal(moves, h.Store.Moves.Count);
        Assert.Empty(h.Store.Failures);
        Assert.False(h.Queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task A_cut_report_whose_clips_cannot_be_recorded_is_503_and_the_run_does_not_move()
    {
        var (h, clips) = await CutAsync();
        h.Records.WriteRefusal = StoreFailureCodes.StoreUnavailable;
        var moves = h.Store.Moves.Count;

        var answer = await SliceReportAsync(h, clips);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsAssignableFrom<ObjectResult>(answer).StatusCode);
        Assert.Empty(h.Notices.Made);
        Assert.Equal(moves, h.Store.Moves.Count);
        Assert.Empty(h.Store.Failures);
    }

    [Fact]
    public async Task A_cut_report_naming_a_file_the_server_does_not_list_as_a_clip_fails_the_run_and_records_nothing()
    {
        var (h, clips) = await CutAsync();

        var answer = await SliceReportAsync(h, [clips[0], Upload, clips[2]]);

        Assert.IsType<AcceptedResult>(answer);
        Assert.Equal($"The media server reported clip {Upload}, which it does not list as a clip.", Assert.Single(h.Store.Failures));
        Assert.Empty(h.Records.Rows);
        Assert.Empty(h.Notices.Made);
    }

    [Fact]
    public async Task A_cut_report_sent_again_after_the_run_could_not_move_records_each_clip_once()
    {
        var (h, clips) = await CutAsync();
        h.Store.ResumeRefusal = StoreFailureCodes.StoreUnavailable;
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsAssignableFrom<ObjectResult>(await SliceReportAsync(h, clips)).StatusCode);
        Assert.Equal(clips.Order(), h.Records.Rows.Select(r => r.Id).Order());

        h.Store.ResumeRefusal = null;
        Assert.IsType<AcceptedResult>(await SliceReportAsync(h, clips));

        Assert.True(h.Queue.Reader.TryRead(out _));
        Assert.Equal(clips.Order(), h.Records.Rows.Select(r => r.Id).Order());
        Assert.All(h.Records.Rows, r => Assert.Equal(h.Store.Workflow.Id, r.RunId));
        // Each report announces its clips; the app's save of a clip already saved under the same name is 204, so a second notice is harmless.
        Assert.Equal([.. clips, .. clips], h.Notices.Made.Select(m => m.Media));
    }

    [Fact]
    public async Task A_cut_report_for_a_run_not_waiting_for_its_cuts_is_a_conflict_and_changes_nothing()
    {
        var h = Build(new RoutedModel());

        var answer = await h.Reports.MediaEvents(new MediaServerInternalController.MediaEvent(
            "slice", RepurposeOrchestratorTests.WorkspaceId, RunId: h.Store.Workflow.Id, StepLogId: Guid.NewGuid(), State: "completed",
            DerivedMediaIds: [Guid.NewGuid()]), default);

        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsAssignableFrom<ObjectResult>(answer).StatusCode);
        Assert.Empty(h.Store.Moves);
        Assert.Empty(h.Store.Failures);
    }
}

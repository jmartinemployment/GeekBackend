using System.Text;
using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.ContentCreator.MultiAgent.Tools;
using GeekAPI.Services.Scheduling;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.MultiAgent;

/// <summary>How one claim of a workflow came out, for the worker: nothing more to do, or a lock held until a time it should look again.</summary>
public sealed record ProcessOutcome(DateTimeOffset? LookAgainAt)
{
    public static readonly ProcessOutcome Finished = new((DateTimeOffset?)null);
}

/// <summary>
/// The worker's limits: how long one phase may run, how long a claim lasts, and when the one sweep after a start runs. Nothing renews a
/// lease on a timer: each claim and each phase's write sets it to <see cref="LeaseSeconds"/>, which is the phase's limit plus
/// <see cref="LeaseMargin"/>, so a lease never lapses while a phase runs. A phase that reaches its limit is stopped and the run fails
/// saying so.
/// </summary>
public sealed record RepurposeWorkerSettings(TimeSpan PhaseLimit, TimeSpan SweepDelay, int MaxConcurrentRuns)
{
    /// <summary>
    /// The longest one phase runs. The orchestrator takes at most <see cref="Agents.RepurposeOrchestrator.MaxOrchestratorRounds"/>
    /// rounds and each writer at most <see cref="Agents.RepurposeSpecialists.WritingRounds"/>, each model call held to its provider's
    /// own time limit; a phase that is still going after this long has stopped making progress.
    /// </summary>
    public static readonly TimeSpan DefaultPhaseLimit = TimeSpan.FromMinutes(45);

    /// <summary>What a lease covers past its phase: the failure written when the limit stops the phase, and the clocks of two services.</summary>
    public static readonly TimeSpan LeaseMargin = TimeSpan.FromMinutes(2);

    /// <summary>The lease each claim and each phase's write sets; GeekRepository holds a lease to at most an hour.</summary>
    public int LeaseSeconds { get; } = LeaseFor(PhaseLimit);

    private static int LeaseFor(TimeSpan phaseLimit)
    {
        var seconds = (int)Math.Ceiling((phaseLimit + LeaseMargin).TotalSeconds);
        return phaseLimit > TimeSpan.Zero && seconds <= StoreLimits.MaxLeaseSeconds
            ? seconds
            : throw new InvalidOperationException(
                $"A phase limit of {phaseLimit} needs a lease of {seconds} seconds; GeekRepository holds a lease to between 1 and {StoreLimits.MaxLeaseSeconds} seconds.");
    }

    /// <summary>
    /// The longest a run waits for the media server before <see cref="RepurposeVpsWatchdog"/> fails it. The server runs one job at a
    /// time and only while the RAG indexer does not hold the work-mode lock, so a job can queue for hours behind an index and a long
    /// video's transcription; a day is past any of that.
    /// </summary>
    public static readonly TimeSpan DefaultMaxVpsWait = TimeSpan.FromHours(24);

    public TimeSpan MaxVpsWait { get; init; } = DefaultMaxVpsWait;

    /// <summary>
    /// Past the time an outgoing instance can still run after this one starts: Railway's overlap and draining (its own service
    /// variables, RAILWAY_DEPLOYMENT_OVERLAP_SECONDS and RAILWAY_DEPLOYMENT_DRAINING_SECONDS; unset counts as none), plus this margin, so
    /// the outgoing instance has released what it held at its shutdown. A lease it could not release is waited for with a timer at
    /// its lapse.
    /// </summary>
    public static readonly TimeSpan SweepMargin = TimeSpan.FromSeconds(180);

    public static RepurposeWorkerSettings From(Func<string, string?> readEnvironment)
    {
        static int Seconds(Func<string, string?> read, string name)
        {
            var value = read(name);
            if (string.IsNullOrWhiteSpace(value)) return 0;
            return int.TryParse(value.Trim(), out var seconds) && seconds >= 0
                ? seconds
                : throw new InvalidOperationException($"{name} is \"{value}\"; it is a whole number of seconds.");
        }

        var outgoing = TimeSpan.FromSeconds(Seconds(readEnvironment, "RAILWAY_DEPLOYMENT_OVERLAP_SECONDS") + Seconds(readEnvironment, "RAILWAY_DEPLOYMENT_DRAINING_SECONDS"));
        return new RepurposeWorkerSettings(DefaultPhaseLimit, outgoing + SweepMargin, MaxConcurrentRuns: 3);
    }
}

/// <summary>
/// One workflow, claimed and taken through its phases by the durable half of the run (plan, Step 2). It owns the state, the lease and
/// the step boundaries; each agent phase is handed to <see cref="RepurposeOrchestrator"/>. A phase's outputs are written once, when it
/// ends, and that write extends the lease for the next phase. A phase runs under <see cref="RepurposeWorkerSettings.PhaseLimit"/>, and a
/// step that cannot go on fails the workflow with its reason. A lost lock, found at a write, stops the run without writing anything:
/// another worker holds it. A shutdown stops the phase and releases the workflow, which closes its open step logs, so the next start
/// runs the phase again from its beginning. When GeekRepository answers a claim or a failure with an error, GeekAPI stops
/// (<see cref="IStopGeekApi"/>) and the next start's sweep takes the workflow back.
/// </summary>
public sealed class RepurposeWorkflowProcessor(
    IAgentRunStore workflows,
    IWorkspaceStore workspaces,
    ICtaStore ctas,
    RepurposingRagAccess ragAccess,
    IGccOwnProjectRepository ownProjects,
    HttpGccRepository projects,
    IGeekCrawlerRagClient rag,
    RepurposeOrchestrator orchestrator,
    RepurposeVpsHandoff vps,
    IAgentRunNotifier notifier,
    IMediaStaging staging,
    CarouselPdfs carouselPdfs,
    RepurposeWorkerSettings settings,
    TimeProvider clock,
    IStopGeekApi stop,
    ILogger<RepurposeWorkflowProcessor> logger)
{
    /// <summary>The workflow as last written, so a failure is recorded at the step it happened in.</summary>
    private AgentRun? _current;

    /// <summary>How long a release or a failure is given to be written once the worker is stopping.</summary>
    private static readonly TimeSpan FinalWrite = TimeSpan.FromSeconds(10);

    public async Task<ProcessOutcome> ProcessAsync(Guid runId, CancellationToken stopping)
    {
        var lockId = $"{Environment.MachineName}:{Guid.NewGuid():N}";
        var claim = await workflows.ClaimAsync(runId, new ClaimAgentRunCommand(lockId, settings.LeaseSeconds), stopping).ConfigureAwait(false);
        if (!claim.IsSuccess)
        {
            if (claim.ErrorCode == StoreFailureCodes.NotFound) return ProcessOutcome.Finished;
            stop.Stop($"Workflow {runId} could not be claimed, so it did not run; GeekAPI's next start takes it back", claim.Error!);
            return ProcessOutcome.Finished;
        }

        switch (claim.Value!.Outcome)
        {
            case AgentRunClaimOutcomes.Held:
                return new ProcessOutcome(claim.Value.LockedUntil ?? clock.GetUtcNow().AddSeconds(settings.LeaseSeconds));
            case AgentRunClaimOutcomes.NotClaimable:
                return ProcessOutcome.Finished;
        }

        var workflow = claim.Value.Run ?? throw new InvalidOperationException("A claimed run comes back with its row.");
        try
        {
            return await RunAsync(workflow, lockId, stopping).ConfigureAwait(false);
        }
        catch (RepurposeStepException ex) when (ex.LockLost)
        {
            logger.LogWarning("Workflow {RunId}'s lock was lost at a write; another worker holds it.", runId);
            return ProcessOutcome.Finished;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            await ReleaseAsync(runId, lockId).ConfigureAwait(false);
            return ProcessOutcome.Finished;
        }
        catch (Exception ex)
        {
            // Everything else, a cancellation that is not the shutdown (a call's own time limit) among it, is a fault.
            return await FailAsync(_current ?? workflow, lockId, ex).ConfigureAwait(false);
        }
    }

    /// <summary>The phases from wherever the workflow stands, each run under its limit and written when it ends.</summary>
    private async Task<ProcessOutcome> RunAsync(AgentRun workflow, string lockId, CancellationToken ct)
    {
        await NotifyAsync(workflow, ct).ConfigureAwait(false);
        for (AgentRun? next = workflow; next is not null;)
        {
            workflow = next;
            _current = workflow;
            using var limit = new CancellationTokenSource(settings.PhaseLimit, clock);
            using var phase = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
            try
            {
                next = await PhaseAsync(workflow, lockId, phase.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new RepurposeStepException(
                    $"The {workflow.CurrentStep} phase was still running after {settings.PhaseLimit.TotalMinutes:0} minutes, its limit, so it was stopped.");
            }

            if (next is not null) await NotifyAsync(next, ct).ConfigureAwait(false);
        }

        return ProcessOutcome.Finished;
    }

    /// <summary>
    /// The phase the workflow stands at: the workflow as its outputs were written, extending the lease, or null when the workflow has
    /// left this worker (handed to the media server, or completed).
    /// </summary>
    private async Task<AgentRun?> PhaseAsync(AgentRun workflow, string lockId, CancellationToken ct)
    {
        var step = workflow.CurrentStep;
        var outputs = RepurposeOutputs.From(workflow);
        switch (step)
        {
            case AgentRunSteps.VpsTranscription:
                // The media server has the workflow from here; its report queues it again at the brief.
                await vps.TranscribeAsync(workflow, lockId, ct).ConfigureAwait(false);
                return null;
            case AgentRunSteps.IngestionAgent:
            {
                var run = await ContextAsync(workflow, lockId, outputs, ingestion: true, ct).ConfigureAwait(false);
                await orchestrator.IngestAsync(run, outputs, ct).ConfigureAwait(false);
                return await AdvanceAsync(workflow, lockId, AgentRunSteps.ParallelGeneration, outputs.BriefJson(), null, null, null, ct).ConfigureAwait(false);
            }
            case AgentRunSteps.ParallelGeneration:
            {
                var run = await ContextAsync(workflow, lockId, outputs, ingestion: false, ct).ConfigureAwait(false);
                await orchestrator.GenerateAsync(run, outputs, ct).ConfigureAwait(false);
                // A video run's Shorts are cut before they are checked, so the check sees the clips the drafts will carry.
                var next = run.IsVideoRun ? AgentRunSteps.VpsFfmpegSlicing : AgentRunSteps.ChannelQaAgent;
                return await AdvanceAsync(workflow, lockId, next, null, outputs.EditorialJson(), outputs.VideoJson(), null, ct).ConfigureAwait(false);
            }
            case AgentRunSteps.VpsFfmpegSlicing:
                // The media server has the workflow from here; its report queues it again at the QA step.
                await vps.SliceAsync(workflow, new WaitForVpsCommand(lockId, step), ClipCuts(outputs), ct).ConfigureAwait(false);
                return null;
            case AgentRunSteps.ChannelQaAgent:
            {
                var run = await ContextAsync(workflow, lockId, outputs, ingestion: false, ct).ConfigureAwait(false);
                var cut = outputs.Shorts;
                var outcome = await orchestrator.QaAsync(run, outputs, ct).ConfigureAwait(false);
                if (!outcome.Passed)
                {
                    throw new RepurposeStepException("The pieces still break the rules"
                        + (outcome.Instructions is null ? "" : " after their one revision")
                        + ": " + string.Join("; ", outcome.Final.Violations.Select(v => $"{v.Agent} {v.Rule}" + (v.Text is null ? "" : $" (\"{v.Text}\")"))));
                }

                var report = JsonSerializer.SerializeToElement(new
                {
                    passed = true,
                    first = outcome.First.Violations,
                    revisions = outcome.Instructions?.Revisions ?? [],
                    final = outcome.Final.Violations,
                }, Web);
                if (run.IsVideoRun && CutsChanged(cut, outputs.Shorts))
                {
                    // A revision moved a Short to other segments: the clips are cut again before the drafts are written. The revised
                    // pieces and the report are written as the workflow is released; the server's report queues it at the planner.
                    await vps.SliceAsync(workflow, new WaitForVpsCommand(lockId, step, outputs.EditorialJson(), outputs.VideoJson(), report), ClipCuts(outputs), ct)
                        .ConfigureAwait(false);
                    return null;
                }

                return await AdvanceAsync(workflow, lockId, AgentRunSteps.PlannerInsertion, null, outputs.EditorialJson(), outputs.VideoJson(), report, ct).ConfigureAwait(false);
            }
            case AgentRunSteps.PlannerInsertion:
            {
                if (workflow.SourceType == AgentRunSourceTypes.Video)
                    await vps.CheckClipsAsync(workflow, (outputs.Shorts ?? throw new RepurposeStepException("The run has no Shorts to hold.")).Cuts.Count, ct).ConfigureAwait(false);
                // The carousel's PDF is drawn once, here (media-library.md, 1b): recorded not yet stored, and put on the media server. One
                // that cannot be drawn or uploaded fails the step; nothing draws one later.
                var carousel = outputs.Carousel ?? throw new RepurposeStepException("The run has no carousel to hold.");
                var pdf = await carouselPdfs.StageAsync(workflow.WorkspaceId, workflow.Id, carousel.Title, carousel.Slides, ct).ConfigureAwait(false);
                if (!pdf.IsSuccess) throw new RepurposeStepException(pdf.Error!);
                var pdfId = pdf.Value;

                // The drafts, the carousel's naming its PDF, and the PDF marked stored: one write. Short of it the PDF is taken back; a
                // write whose answer was lost keeps it, since its draft names it.
                Result<IReadOnlyList<AgentRunDraft>> completed;
                try
                {
                    completed = await workflows.CompleteWithDraftsAsync(workflow.Id, new CompleteAgentRunCommand(lockId, DraftsOf(workflow, outputs, pdfId)), ct)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    await carouselPdfs.AbandonAsync(workflow.WorkspaceId, pdfId, CancellationToken.None).ConfigureAwait(false);
                    throw;
                }

                if (!completed.IsSuccess)
                {
                    await carouselPdfs.AbandonAsync(workflow.WorkspaceId, pdfId, CancellationToken.None).ConfigureAwait(false);
                    throw Unwritten("Its drafts", completed);
                }

                // Only now, with its draft naming it and the row stored, is the PDF announced: the app saves it into Documents.
                await notifier.MediaMadeAsync(workflow.WorkspaceId, pdfId, MediaFileKinds.Pdf, MediaOrigins.Ai, ct).ConfigureAwait(false);
                await notifier.RunProgressAsync(workflow.WorkspaceId, workflow.Id, AgentRunStatuses.Completed, AgentRunSteps.Done, null, ct).ConfigureAwait(false);
                // The run has finished: its source, and any clip no draft holds, may go from staging. The rule never fails the run.
                await staging.ClearRunAsync(workflow, CancellationToken.None).ConfigureAwait(false);
                return null;
            }
            default:
                throw new RepurposeStepException($"The worker has no phase for step {step}.");
        }
    }

    /// <summary>
    /// What the run stands on, read by code before each agent phase: the workspace and whether it is the RAG owner's (whose writing rules
    /// are his alone) or otherwise may use the RAG library (the demo account's), the source, the active CTA library, and at ingestion of
    /// a project run the project's indexed crawls, its Content Creator brief (refused when unfinished) and the page it starts from. A
    /// project run whose workspace has lost RAG access stops here.
    /// </summary>
    private async Task<RepurposeRunContext> ContextAsync(AgentRun workflow, string lockId, RepurposeOutputs outputs, bool ingestion, CancellationToken ct)
    {
        var workspace = await workspaces.GetAsync(workflow.WorkspaceId, ct).ConfigureAwait(false);
        if (!workspace.IsSuccess) throw new RepurposeStepException($"The workspace could not be read: {workspace.Error}");
        var owner = workspace.Value!.OwnerUserId;
        var ragOwner = ragAccess.Allows(owner);
        var ragLibrary = ragOwner || workspace.Value.Demo;

        var active = await ctas.ListAsync(workflow.WorkspaceId, activeOnly: true, StoreLimits.MaxListLimit, ct).ConfigureAwait(false);
        if (!active.IsSuccess) throw new RepurposeStepException($"The CTA library could not be read: {active.Error}");

        string sourceText;
        string? sourceTitle;
        ProjectCorpora? corpora = null;
        Transcript? transcript = null;
        switch (workflow.SourceType)
        {
            case AgentRunSourceTypes.Text:
                sourceText = string.IsNullOrWhiteSpace(workflow.SourceText)
                    ? throw new RepurposeStepException("A text run has no text.")
                    : workflow.SourceText;
                sourceTitle = workflow.SourceTitle;
                break;
            case AgentRunSourceTypes.RagProject:
                if (!ragLibrary) throw new RepurposeStepException("The RAG library is not available to this workspace.");
                var projectId = workflow.RagProjectId ?? throw new RepurposeStepException("A project run names no project.");
                if (ingestion)
                {
                    corpora = await ProjectCorpora.LoadAsync(ownProjects, rag, owner, projectId, ct).ConfigureAwait(false);
                    // The brief may have changed since the start checked it: the run is written from it as it reads now, or not at all.
                    if (ProjectBrief.FinishOf(corpora.BriefJson).Refusal is { } unfinished) throw new RepurposeStepException(unfinished);
                    outputs.ProjectBriefJson = corpora.BriefJson;
                    if (workflow.RagPageId is { } pageId) outputs.Page = await PageAsync(projectId, pageId, ct).ConfigureAwait(false);
                }
                else if (workflow.RagPageId is not null && outputs.Page is null)
                {
                    throw new RepurposeStepException("The page this run starts from was not kept with its brief.");
                }

                if (outputs.ProjectBriefJson is null)
                    throw new RepurposeStepException("The project's Content Creator brief was not kept with the run's brief.");
                sourceText = outputs.Page?.Text ?? "";
                sourceTitle = outputs.Page?.Title;
                break;
            case AgentRunSourceTypes.Video:
                // The transcript is read from its step's log once, at ingestion, and kept with the brief for every later phase.
                if (ingestion) outputs.Transcript = await vps.TranscriptAsync(workflow, ct).ConfigureAwait(false);
                transcript = outputs.Transcript ?? throw new RepurposeStepException("The video's transcript was not kept with its brief.");
                sourceText = transcript.Text;
                sourceTitle = workflow.SourceTitle;
                break;
            default:
                throw new RepurposeStepException($"A {workflow.SourceType} run has no source the worker can read.");
        }

        return new RepurposeRunContext(workflow, lockId, ragOwner, sourceText, sourceTitle, corpora, active.Value!, transcript, outputs.ProjectBriefJson);
    }

    /// <summary>The published page a run starts from, read as Content Creator's own Repurpose reads it. A read that fails raises; a page that cannot be read refuses the run.</summary>
    private async Task<StartingPage> PageAsync(Guid projectId, Guid pageId, CancellationToken ct)
    {
        var page = (await projects.ListProjectArtifactsAsync(projectId, ct).ConfigureAwait(false)).FirstOrDefault(a => a.Id == pageId)
            ?? throw new RepurposeStepException("The page this run starts from is no longer on the project.");
        var written = (await projects.ListVersionsAsync(pageId, ct).ConfigureAwait(false)).FirstOrDefault();
        var (source, refusal) = GccRepurpose.SourceOf(page, written?.BodyDocumentJson);
        return source is null
            ? throw new RepurposeStepException(refusal ?? "The page has no text to write from.")
            : new StartingPage(pageId, source.Title, source.Text);
    }

    /// <summary>
    /// The drafts a run leaves in the planner, all from code: the article (its CTA attached as a closing link, as it was frozen when the
    /// run passed), the post with its hashtags, the carousel and its slides, and the script to record, or a video run's Shorts, each
    /// with its clip.
    /// </summary>
    internal static IReadOnlyList<NewAgentRunDraft> DraftsOf(AgentRun workflow, RepurposeOutputs outputs, Guid carouselPdf)
    {
        var drafts = new List<NewAgentRunDraft>();
        if (outputs.Article is { } article)
        {
            var document = outputs.Cta is { } cta ? ContentDocumentText.AppendClosingLink(article.Document, cta.Label, cta.TargetUrl) : article.Document;
            var title = new[] { article.Lede.Heading, workflow.SourceTitle, article.Sections.FirstOrDefault()?.Heading }
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t) && t.Trim().Length <= 255);
            drafts.Add(new NewAgentRunDraft(PostPlatforms.LinkedIn, PostTypes.Article, title, ContentDocumentText.Flatten(document), null, null));
        }

        var post = outputs.Post ?? throw new RepurposeStepException("The run has no LinkedIn post to hold.");
        drafts.Add(new NewAgentRunDraft(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, null, post.Text, null, null,
            JsonSerializer.SerializeToElement(post.Hashtags, Web)));

        var carousel = outputs.Carousel ?? throw new RepurposeStepException("The run has no carousel to hold.");
        drafts.Add(new NewAgentRunDraft(PostPlatforms.LinkedIn, PostTypes.CarouselPdf, carousel.Title, carousel.Title, carouselPdf,
            JsonSerializer.SerializeToElement(carousel.Slides, Web)));

        if (workflow.SourceType == AgentRunSourceTypes.Video)
        {
            // One Short for each clip, in the manifest's order, which is the order the media server reported the clips in.
            var shorts = outputs.Shorts ?? throw new RepurposeStepException("The run has no Shorts to hold.");
            if (workflow.DerivedMediaIds.Count != shorts.Cuts.Count)
                throw new RepurposeStepException($"The run has {workflow.DerivedMediaIds.Count} clips for {shorts.Cuts.Count} Shorts.");
            for (var i = 0; i < shorts.Cuts.Count; i++)
                drafts.Add(new NewAgentRunDraft(PostPlatforms.YouTube, PostTypes.ShortVideo, shorts.Cuts[i].Title, shorts.Cuts[i].Caption, workflow.DerivedMediaIds[i], null));
            return drafts;
        }

        var script = outputs.Script ?? throw new RepurposeStepException("The run has no script to hold.");
        drafts.Add(new NewAgentRunDraft(PostPlatforms.YouTube, PostTypes.ShortScript, script.Hook.Length <= 255 ? script.Hook : null, ScriptText(script), null, null));
        return drafts;
    }

    /// <summary>Where each Short starts and ends in the video, in the manifest's order, read off the transcript.</summary>
    internal static IReadOnlyList<ClipCut> ClipCuts(RepurposeOutputs outputs)
    {
        var shorts = outputs.Shorts ?? throw new RepurposeStepException("The run has no Shorts to cut.");
        var transcript = outputs.Transcript ?? throw new RepurposeStepException("The video's transcript was not kept with its brief.");
        return shorts.Cuts.Select((cut, i) => transcript.SpanOf(cut.FirstSegment, cut.LastSegment) is { } span
                ? new ClipCut(span.StartMs, span.EndMs)
                : throw new RepurposeStepException($"Short {i + 1} names segments {cut.FirstSegment} to {cut.LastSegment}, which the transcript does not have."))
            .ToList();
    }

    /// <summary>Whether a revision moved any Short to other segments, so its clips must be cut again. A change of title or caption does not.</summary>
    internal static bool CutsChanged(ShortsOutput? cut, ShortsOutput? revised) =>
        cut is null || revised is null
            ? cut is not null || revised is not null
            : cut.Cuts.Count != revised.Cuts.Count
              || cut.Cuts.Zip(revised.Cuts).Any(pair => pair.First.FirstSegment != pair.Second.FirstSegment || pair.First.LastSegment != pair.Second.LastSegment);

    /// <summary>A script as the author reads it to record: the hook, each beat with its B-roll, and the close. Plain text, laid out by code.</summary>
    internal static string ScriptText(ScriptOutput script)
    {
        var text = new StringBuilder("Hook: ").Append(script.Hook.Trim()).Append("\n\n");
        for (var i = 0; i < script.Beats.Count; i++)
            text.Append(i + 1).Append(". ").Append(script.Beats[i].Spoken.Trim()).Append("\n   B-roll: ").Append(script.Beats[i].BRoll.Trim()).Append("\n\n");
        return text.Append("Close: ").Append(script.Close.Trim()).ToString();
    }

    private async Task<AgentRun> AdvanceAsync(
        AgentRun workflow, string lockId, string to, JsonElement? brief, JsonElement? editorial, JsonElement? video, JsonElement? qa, CancellationToken ct)
    {
        var advanced = await workflows.AdvanceAsync(workflow.Id, new AdvanceAgentRunCommand(
            lockId, workflow.CurrentStep, to, settings.LeaseSeconds, brief, editorial, video, qa, null), ct).ConfigureAwait(false);
        return advanced.IsSuccess ? advanced.Value! : throw Unwritten($"The {workflow.CurrentStep} phase's outputs", advanced);
    }

    private static RepurposeStepException Unwritten<T>(string what, Result<T> result) =>
        new($"{what} could not be stored: {result.Error}", result.ErrorCode == StoreFailureCodes.LockLost);

    /// <summary>
    /// Fails the workflow with the reason. When GeekRepository answers the failure with an error, GeekAPI stops, and the next start's
    /// sweep takes the workflow back once its lease has lapsed.
    /// </summary>
    private async Task<ProcessOutcome> FailAsync(AgentRun workflow, string lockId, Exception ex)
    {
        var reason = ex is RepurposeStepException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
        if (ex is not RepurposeStepException) logger.LogError(ex, "Workflow {RunId} failed at {Step} on a fault.", workflow.Id, workflow.CurrentStep);

        using var write = new CancellationTokenSource(FinalWrite);
        var step = workflow.CurrentStep;
        var failed = await workflows.FailAsync(workflow.Id, new FailAgentRunCommand(lockId, step, reason), write.Token).ConfigureAwait(false);
        if (failed.IsSuccess)
        {
            await notifier.RunProgressAsync(workflow.WorkspaceId, workflow.Id, AgentRunStatuses.Failed, step, null, write.Token).ConfigureAwait(false);
            await staging.ClearRunAsync(failed.Value!, CancellationToken.None).ConfigureAwait(false);
            return ProcessOutcome.Finished;
        }

        if (failed.ErrorCode == StoreFailureCodes.LockLost) return ProcessOutcome.Finished;
        stop.Stop($"Workflow {workflow.Id} failed at {step} ({reason}) and the failure could not be written; GeekAPI's next start takes it back", failed.Error!);
        return ProcessOutcome.Finished;
    }

    private async Task ReleaseAsync(Guid runId, string lockId)
    {
        using var write = new CancellationTokenSource(FinalWrite);
        try
        {
            var released = await workflows.ReleaseAsync(runId, new ReleaseAgentRunCommand(lockId), write.Token).ConfigureAwait(false);
            if (!released.IsSuccess && released.ErrorCode != StoreFailureCodes.LockLost)
                logger.LogError("Workflow {RunId} could not be released at shutdown: {Error}. Its lease lapses and the next start takes it.", runId, released.Error);
        }
        catch (OperationCanceledException ex)
        {
            logger.LogError(ex, "Workflow {RunId} could not be released in time at shutdown. Its lease lapses and the next start takes it.", runId);
        }
    }

    private Task NotifyAsync(AgentRun workflow, CancellationToken ct) =>
        notifier.RunProgressAsync(workflow.WorkspaceId, workflow.Id, workflow.Status, workflow.CurrentStep, null, ct);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}

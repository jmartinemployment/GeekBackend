using System.Text;
using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Repurposing.Agents;
using GeekAPI.Services.Repurposing.Media;
using GeekAPI.Services.Repurposing.Tools;
using GeekAPI.Services.Scheduling;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;

namespace GeekAPI.Services.Repurposing;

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
        return phaseLimit > TimeSpan.Zero && seconds <= RepurposingLimits.MaxLeaseSeconds
            ? seconds
            : throw new InvalidOperationException(
                $"A phase limit of {phaseLimit} needs a lease of {seconds} seconds; GeekRepository holds a lease to between 1 and {RepurposingLimits.MaxLeaseSeconds} seconds.");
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
    IRepurposeWorkflowStore workflows,
    IRepurposingTenantStore tenants,
    IRepurposingCtaStore ctas,
    RepurposingRagAccess ragAccess,
    IGccOwnProjectRepository ownProjects,
    HttpGccRepository projects,
    IGeekCrawlerRagClient rag,
    RepurposeOrchestrator orchestrator,
    RepurposeVpsHandoff vps,
    IRepurposeProgressNotifier notifier,
    IPublishingNotifier posts,
    RepurposeWorkerSettings settings,
    TimeProvider clock,
    IStopGeekApi stop,
    ILogger<RepurposeWorkflowProcessor> logger)
{
    /// <summary>The workflow as last written, so a failure is recorded at the step it happened in.</summary>
    private RepurposeWorkflow? _current;

    /// <summary>How long a release or a failure is given to be written once the worker is stopping.</summary>
    private static readonly TimeSpan FinalWrite = TimeSpan.FromSeconds(10);

    public async Task<ProcessOutcome> ProcessAsync(Guid workflowId, CancellationToken stopping)
    {
        var lockId = $"{Environment.MachineName}:{Guid.NewGuid():N}";
        var claim = await workflows.ClaimAsync(workflowId, new ClaimWorkflowCommand(lockId, settings.LeaseSeconds), stopping).ConfigureAwait(false);
        if (!claim.IsSuccess)
        {
            if (claim.ErrorCode == RepurposingFailureCodes.NotFound) return ProcessOutcome.Finished;
            stop.Stop($"Workflow {workflowId} could not be claimed, so it did not run; GeekAPI's next start takes it back", claim.Error!);
            return ProcessOutcome.Finished;
        }

        switch (claim.Value!.Outcome)
        {
            case WorkflowClaimOutcomes.Held:
                return new ProcessOutcome(claim.Value.LockedUntil ?? clock.GetUtcNow().AddSeconds(settings.LeaseSeconds));
            case WorkflowClaimOutcomes.NotClaimable:
                return ProcessOutcome.Finished;
        }

        var workflow = claim.Value.Workflow ?? throw new InvalidOperationException("A claimed workflow comes back with its row.");
        try
        {
            return await RunAsync(workflow, lockId, stopping).ConfigureAwait(false);
        }
        catch (RepurposeStepException ex) when (ex.LockLost)
        {
            logger.LogWarning("Workflow {WorkflowId}'s lock was lost at a write; another worker holds it.", workflowId);
            return ProcessOutcome.Finished;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            await ReleaseAsync(workflowId, lockId).ConfigureAwait(false);
            return ProcessOutcome.Finished;
        }
        catch (Exception ex)
        {
            // Everything else, a cancellation that is not the shutdown (a call's own time limit) among it, is a fault.
            return await FailAsync(_current ?? workflow, lockId, ex).ConfigureAwait(false);
        }
    }

    /// <summary>The phases from wherever the workflow stands, each run under its limit and written when it ends.</summary>
    private async Task<ProcessOutcome> RunAsync(RepurposeWorkflow workflow, string lockId, CancellationToken ct)
    {
        await NotifyAsync(workflow, ct).ConfigureAwait(false);
        for (RepurposeWorkflow? next = workflow; next is not null;)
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
    private async Task<RepurposeWorkflow?> PhaseAsync(RepurposeWorkflow workflow, string lockId, CancellationToken ct)
    {
        var step = workflow.CurrentStep;
        var outputs = RepurposeOutputs.From(workflow);
        switch (step)
        {
            case RepurposeWorkflowSteps.VpsTranscription:
                // The media server has the workflow from here; its report queues it again at the brief.
                await vps.TranscribeAsync(workflow, lockId, ct).ConfigureAwait(false);
                return null;
            case RepurposeWorkflowSteps.IngestionAgent:
            {
                var run = await ContextAsync(workflow, lockId, outputs, ingestion: true, ct).ConfigureAwait(false);
                await orchestrator.IngestAsync(run, outputs, ct).ConfigureAwait(false);
                return await AdvanceAsync(workflow, lockId, RepurposeWorkflowSteps.ParallelGeneration, outputs.BriefJson(), null, null, null, ct).ConfigureAwait(false);
            }
            case RepurposeWorkflowSteps.ParallelGeneration:
            {
                var run = await ContextAsync(workflow, lockId, outputs, ingestion: false, ct).ConfigureAwait(false);
                await orchestrator.GenerateAsync(run, outputs, ct).ConfigureAwait(false);
                // A video run's Shorts are cut before they are checked, so the check sees the clips the drafts will carry.
                var next = run.IsVideoRun ? RepurposeWorkflowSteps.VpsFfmpegSlicing : RepurposeWorkflowSteps.ChannelQaAgent;
                return await AdvanceAsync(workflow, lockId, next, null, outputs.EditorialJson(), outputs.VideoJson(), null, ct).ConfigureAwait(false);
            }
            case RepurposeWorkflowSteps.VpsFfmpegSlicing:
                // The media server has the workflow from here; its report queues it again at the QA step.
                await vps.SliceAsync(workflow, new WaitForVpsCommand(lockId, step), ClipCuts(outputs), ct).ConfigureAwait(false);
                return null;
            case RepurposeWorkflowSteps.ChannelQaAgent:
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

                return await AdvanceAsync(workflow, lockId, RepurposeWorkflowSteps.PlannerInsertion, null, outputs.EditorialJson(), outputs.VideoJson(), report, ct).ConfigureAwait(false);
            }
            case RepurposeWorkflowSteps.PlannerInsertion:
            {
                if (workflow.SourceType == RepurposeSourceTypes.Video)
                    await vps.CheckClipsAsync(workflow, (outputs.Shorts ?? throw new RepurposeStepException("The run has no Shorts to hold.")).Cuts.Count, ct).ConfigureAwait(false);
                var completed = await workflows.CompleteWithHeldPostsAsync(workflow.Id, new CompleteWorkflowCommand(lockId, PostsOf(workflow, outputs)), ct).ConfigureAwait(false);
                if (!completed.IsSuccess) throw Unwritten("Its drafts", completed);
                foreach (var post in completed.Value!)
                    await posts.PostUpdatedAsync(workflow.TenantId, post.Id, post.Status, ct).ConfigureAwait(false);
                await notifier.WorkflowProgressAsync(workflow.TenantId, workflow.Id, RepurposeWorkflowStatuses.Completed, RepurposeWorkflowSteps.Done, null, ct).ConfigureAwait(false);
                return null;
            }
            default:
                throw new RepurposeStepException($"The worker has no phase for step {step}.");
        }
    }

    /// <summary>
    /// What the run stands on, read by code before each agent phase: the tenant and whether it is the RAG owner's, the source, the
    /// active CTA library, and at ingestion of a project run the project's indexed crawls and the page it starts from. A project run whose
    /// tenant has lost RAG access stops here.
    /// </summary>
    private async Task<RepurposeRunContext> ContextAsync(RepurposeWorkflow workflow, string lockId, RepurposeOutputs outputs, bool ingestion, CancellationToken ct)
    {
        var tenant = await tenants.GetAsync(workflow.TenantId, ct).ConfigureAwait(false);
        if (!tenant.IsSuccess) throw new RepurposeStepException($"The workspace could not be read: {tenant.Error}");
        var owner = tenant.Value!.OwnerUserId;
        var ragOwner = ragAccess.Allows(owner);

        var active = await ctas.ListAsync(workflow.TenantId, activeOnly: true, RepurposingLimits.MaxListLimit, ct).ConfigureAwait(false);
        if (!active.IsSuccess) throw new RepurposeStepException($"The CTA library could not be read: {active.Error}");

        string sourceText;
        string? sourceTitle;
        ProjectCorpora? corpora = null;
        Transcript? transcript = null;
        switch (workflow.SourceType)
        {
            case RepurposeSourceTypes.Text:
                sourceText = string.IsNullOrWhiteSpace(workflow.SourceText)
                    ? throw new RepurposeStepException("A text run has no text.")
                    : workflow.SourceText;
                sourceTitle = workflow.SourceTitle;
                break;
            case RepurposeSourceTypes.RagProject:
                if (!ragOwner) throw new RepurposeStepException("The RAG library is not available to this workspace.");
                var projectId = workflow.RagProjectId ?? throw new RepurposeStepException("A project run names no project.");
                if (ingestion)
                {
                    corpora = await ProjectCorpora.LoadAsync(ownProjects, rag, owner, projectId, ct).ConfigureAwait(false);
                    if (workflow.RagPageId is { } pageId) outputs.Page = await PageAsync(projectId, pageId, ct).ConfigureAwait(false);
                }
                else if (workflow.RagPageId is not null && outputs.Page is null)
                {
                    throw new RepurposeStepException("The page this run starts from was not kept with its brief.");
                }

                sourceText = outputs.Page?.Text ?? "";
                sourceTitle = outputs.Page?.Title;
                break;
            case RepurposeSourceTypes.Video:
                // The transcript is read from its step's log once, at ingestion, and kept with the brief for every later phase.
                if (ingestion) outputs.Transcript = await vps.TranscriptAsync(workflow, ct).ConfigureAwait(false);
                transcript = outputs.Transcript ?? throw new RepurposeStepException("The video's transcript was not kept with its brief.");
                sourceText = transcript.Text;
                sourceTitle = workflow.SourceTitle;
                break;
            default:
                throw new RepurposeStepException($"A {workflow.SourceType} run has no source the worker can read.");
        }

        return new RepurposeRunContext(workflow, lockId, ragOwner, sourceText, sourceTitle, corpora, active.Value!, transcript);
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
    internal static IReadOnlyList<NewHeldPost> PostsOf(RepurposeWorkflow workflow, RepurposeOutputs outputs)
    {
        var posts = new List<NewHeldPost>();
        if (outputs.Article is { } article)
        {
            var document = outputs.Cta is { } cta ? ContentDocumentText.AppendClosingLink(article.Document, cta.Label, cta.TargetUrl) : article.Document;
            var title = new[] { article.Lede.Heading, workflow.SourceTitle, article.Sections.FirstOrDefault()?.Heading }
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t) && t.Trim().Length <= 255);
            posts.Add(new NewHeldPost(HeldPostPlatforms.LinkedIn, HeldPostTypes.Article, title, ContentDocumentText.Flatten(document), null, null));
        }

        var post = outputs.Post ?? throw new RepurposeStepException("The run has no LinkedIn post to hold.");
        posts.Add(new NewHeldPost(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, null, post.Text, null, null,
            JsonSerializer.SerializeToElement(post.Hashtags, Web)));

        var carousel = outputs.Carousel ?? throw new RepurposeStepException("The run has no carousel to hold.");
        posts.Add(new NewHeldPost(HeldPostPlatforms.LinkedIn, HeldPostTypes.CarouselPdf, carousel.Title, carousel.Title, null,
            JsonSerializer.SerializeToElement(carousel.Slides, Web)));

        if (workflow.SourceType == RepurposeSourceTypes.Video)
        {
            // One Short for each clip, in the manifest's order, which is the order the media server reported the clips in.
            var shorts = outputs.Shorts ?? throw new RepurposeStepException("The run has no Shorts to hold.");
            if (workflow.DerivedMediaIds.Count != shorts.Cuts.Count)
                throw new RepurposeStepException($"The run has {workflow.DerivedMediaIds.Count} clips for {shorts.Cuts.Count} Shorts.");
            for (var i = 0; i < shorts.Cuts.Count; i++)
                posts.Add(new NewHeldPost(HeldPostPlatforms.YouTube, HeldPostTypes.ShortVideo, shorts.Cuts[i].Title, shorts.Cuts[i].Caption, workflow.DerivedMediaIds[i], null));
            return posts;
        }

        var script = outputs.Script ?? throw new RepurposeStepException("The run has no script to hold.");
        posts.Add(new NewHeldPost(HeldPostPlatforms.YouTube, HeldPostTypes.ShortScript, script.Hook.Length <= 255 ? script.Hook : null, ScriptText(script), null, null));
        return posts;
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

    private async Task<RepurposeWorkflow> AdvanceAsync(
        RepurposeWorkflow workflow, string lockId, string to, JsonElement? brief, JsonElement? editorial, JsonElement? video, JsonElement? qa, CancellationToken ct)
    {
        var advanced = await workflows.AdvanceAsync(workflow.Id, new AdvanceWorkflowCommand(
            lockId, workflow.CurrentStep, to, settings.LeaseSeconds, brief, editorial, video, qa, null), ct).ConfigureAwait(false);
        return advanced.IsSuccess ? advanced.Value! : throw Unwritten($"The {workflow.CurrentStep} phase's outputs", advanced);
    }

    private static RepurposeStepException Unwritten<T>(string what, Result<T> result) =>
        new($"{what} could not be stored: {result.Error}", result.ErrorCode == RepurposingFailureCodes.LockLost);

    /// <summary>
    /// Fails the workflow with the reason. When GeekRepository answers the failure with an error, GeekAPI stops, and the next start's
    /// sweep takes the workflow back once its lease has lapsed.
    /// </summary>
    private async Task<ProcessOutcome> FailAsync(RepurposeWorkflow workflow, string lockId, Exception ex)
    {
        var reason = ex is RepurposeStepException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
        if (ex is not RepurposeStepException) logger.LogError(ex, "Workflow {WorkflowId} failed at {Step} on a fault.", workflow.Id, workflow.CurrentStep);

        using var write = new CancellationTokenSource(FinalWrite);
        var step = workflow.CurrentStep;
        var failed = await workflows.FailAsync(workflow.Id, new FailWorkflowCommand(lockId, step, reason), write.Token).ConfigureAwait(false);
        if (failed.IsSuccess)
        {
            await notifier.WorkflowProgressAsync(workflow.TenantId, workflow.Id, RepurposeWorkflowStatuses.Failed, step, null, write.Token).ConfigureAwait(false);
            return ProcessOutcome.Finished;
        }

        if (failed.ErrorCode == RepurposingFailureCodes.LockLost) return ProcessOutcome.Finished;
        stop.Stop($"Workflow {workflow.Id} failed at {step} ({reason}) and the failure could not be written; GeekAPI's next start takes it back", failed.Error!);
        return ProcessOutcome.Finished;
    }

    private async Task ReleaseAsync(Guid workflowId, string lockId)
    {
        using var write = new CancellationTokenSource(FinalWrite);
        try
        {
            var released = await workflows.ReleaseAsync(workflowId, new ReleaseWorkflowCommand(lockId), write.Token).ConfigureAwait(false);
            if (!released.IsSuccess && released.ErrorCode != RepurposingFailureCodes.LockLost)
                logger.LogError("Workflow {WorkflowId} could not be released at shutdown: {Error}. Its lease lapses and the next start takes it.", workflowId, released.Error);
        }
        catch (OperationCanceledException ex)
        {
            logger.LogError(ex, "Workflow {WorkflowId} could not be released in time at shutdown. Its lease lapses and the next start takes it.", workflowId);
        }
    }

    private Task NotifyAsync(RepurposeWorkflow workflow, CancellationToken ct) =>
        notifier.WorkflowProgressAsync(workflow.TenantId, workflow.Id, workflow.Status, workflow.CurrentStep, null, ct);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}

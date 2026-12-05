using System.Diagnostics;
using System.Text;
using System.Text.Json;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.ContentCreator.MultiAgent.Tools;
using GeekAPI.Services.Social.Graphics;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.SemanticKernel;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

/// <summary>The QA phase's outcome: the judge's first verdict, the QA agent's revisions when there were violations, and the final verdict.</summary>
public sealed record QaOutcome(JudgeReport First, QaInstructionsOutput? Instructions, JudgeReport Final)
{
    public bool Passed => Final.Passed;
}

/// <summary>
/// The directing half of the run (plan, Step 2): for each agent phase, the <c>orchestrator_agent</c> directs the specialists through
/// delegation tools, and every specialist reports back to it. Code bounds every choice it makes. A delegation exists as a tool only
/// when this run may use that specialist in this phase; each specialist runs once a phase, and a writer revises once; a post or a
/// carousel waits for the article it is written from; the phase takes at most <see cref="MaxDelegations"/> delegations and
/// <see cref="MaxOrchestratorRounds"/> rounds; and when the orchestrator says the phase is done, code checks it holds every output the
/// run needs. The pass/fail verdict is <see cref="ChannelQaJudge"/>'s alone. A specialist that fails fails the phase: nothing partial
/// is kept, and no specialist is run again to salvage it.
/// </summary>
public sealed class RepurposeOrchestrator(
    RepurposeAgentRunner runner,
    ChannelQaJudge judge,
    ICarouselFitter fitter,
    IGeekCrawlerRagClient rag,
    IAgentRunStepStore stepLogs)
{
    public const int MaxDelegations = 12;
    public const int MaxOrchestratorRounds = 16;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    // ----- ingestion_agent -----

    /// <summary>The brief: written by the one brief agent the source allows, cited by code from the library's confirmations, and judged before anything is written from it.</summary>
    public async Task IngestAsync(RepurposeRunContext run, RepurposeOutputs outputs, CancellationToken ct)
    {
        const string Step = AgentRunSteps.IngestionAgent;
        var delegations = new Delegations(Step);
        var ledger = new CitationLedger();
        if (run.IsProjectRun)
        {
            if (!run.RagLibrary) throw new RepurposeStepException("The RAG library is not available to this workspace.");
            var corpora = run.Corpora ?? throw new InvalidOperationException("A project run's ingestion is given the project's corpora.");
            var ragTools = new RagLibraryTools(rag, corpora, ledger);
            var pageTools = run.StartsFromPage ? new SourceTools(run.SourceText) : null;
            delegations.Add(RepurposeSpecialists.RagBrief, "Has the brief written from the project's indexed crawls.", async (instructions, token) =>
            {
                var spec = RepurposeSpecialists.RagBriefSpec(ragTools, pageTools, run.RagOwnerWorkspace);
                var message = Message(instructions,
                    ("The workspace's angle for this run", run.Workflow.RagAngle),
                    ("The project", $"{corpora.ProjectName}: its site ({corpora.SiteUrl ?? "no address"}), "
                        + $"{corpora.Of(ProjectCorpora.Partner).Count} partner and {corpora.Of(ProjectCorpora.Competitor).Count} competitor crawls"),
                    ProjectBriefFor(run, spec.AgentName),
                    ("The published page this run starts from", run.StartsFromPage ? $"{run.SourceTitle}\n\n{run.SourceText}" : null));
                var output = await SpecialistAsync(run, Step, spec, 1, message, new { angle = run.Workflow.RagAngle, page = run.SourceTitle }, null, token).ConfigureAwait(false);
                outputs.Brief = Cited(RepurposingSchemas.Parse<BriefDraft>(output, spec.AgentName), ledger, spec.AgentName);
                return BriefSummary(outputs.Brief);
            });
        }
        else
        {
            var sourceTools = new SourceTools(run.SourceText);
            var transcript = run.IsVideoRun ? run.Transcript ?? throw new InvalidOperationException("A video run's ingestion is given its transcript.") : null;
            delegations.Add(RepurposeSpecialists.SourceBrief, "Has the brief written from the workspace's source.", async (instructions, token) =>
            {
                var spec = RepurposeSpecialists.SourceBriefSpec(sourceTools, run.RagOwnerWorkspace, video: transcript is not null);
                var message = Message(instructions, ("The source's title", run.SourceTitle), (transcript is null ? "The source" : "The video's transcript", run.SourceText));
                var output = await SpecialistAsync(run, Step, spec, 1, message, new { title = run.SourceTitle }, null, token).ConfigureAwait(false);
                var brief = Cited(RepurposingSchemas.Parse<BriefDraft>(output, spec.AgentName), ledger, spec.AgentName);
                outputs.Brief = transcript is null ? brief : Timed(brief, transcript);
                return BriefSummary(outputs.Brief);
            });
        }

        await DirectAsync(run, Step, delegations, null,
            "This is the ingestion phase: have the brief written. Call the one delegation you have, once, with instructions for the brief: "
            + "the angle to take (the workspace's own, when they gave one) and what to look for. When it reports back, submit a one-line note.",
            RunFacts(run), ct).ConfigureAwait(false);

        if (outputs.Brief is null) throw new RepurposeStepException("The orchestrator ended the ingestion phase without a brief.");
        var verdict = judge.Judge(InputFor(run, outputs, briefOnly: true));
        await LogVerdictAsync(run, Step, 1, verdict, ct).ConfigureAwait(false);
        if (!verdict.Passed)
            throw new RepurposeStepException("The brief breaks the rules, so nothing was written from it: " + Described(verdict));
    }

    // ----- parallel_generation -----

    /// <summary>
    /// The article (unless the run starts from a published page), then each short kind the run was asked for from it, each writer
    /// handing in its whole count at once: the text posts, the graphics and the carousels from the long-form piece, the scripts from the
    /// brief, and a video run's Shorts from its transcript.
    /// </summary>
    public async Task GenerateAsync(RepurposeRunContext run, RepurposeOutputs outputs, CancellationToken ct)
    {
        const string Step = AgentRunSteps.ParallelGeneration;
        var brief = outputs.Brief ?? throw new RepurposeStepException("The run has no brief to write from.");
        var facts = FactsOf(run, outputs);
        var tools = WriterTools.For(run, brief, fitter, facts, outputs);
        var pieces = run.Pieces;
        var delegations = new Delegations(Step);

        if (run.WritesArticle)
        {
            delegations.Add(RepurposeSpecialists.Article, "Has the long-form article written from the brief.", async (instructions, token) =>
            {
                var spec = RepurposeSpecialists.ArticleSpec(tools.Brief, tools.Ctas, run.RagOwnerWorkspace);
                var output = await SpecialistAsync(run, Step, spec, 1, Message(instructions, ("The brief", Json(brief)), ProjectBriefFor(run, spec.AgentName)),
                    new { brief }, null, token).ConfigureAwait(false);
                outputs.Article = RepurposingSchemas.Parse<ArticleOutput>(output, spec.AgentName);
                return ArticleSummary(outputs.Article);
            });
        }

        string? WaitsForArticle() => run.WritesArticle && outputs.Article is null ? "Have the article written first: this piece is written from it." : null;

        if (pieces.Makes(AgentRunPieceKinds.TextPost))
        {
            delegations.Add(RepurposeSpecialists.TextPost, "Has the text posts written from the long-form piece, each in a version for each place it goes.", async (instructions, token) =>
            {
                var spec = RepurposeSpecialists.TextPostSpec(tools.Brief, tools.Channel, facts, run.RagOwnerWorkspace);
                var output = await SpecialistAsync(run, Step, spec, 1,
                    Message(instructions, ("The brief", Json(brief)), ProjectBriefFor(run, spec.AgentName), ("The long-form piece", LongForm(run, outputs))),
                    new { brief, count = pieces.CountOf(AgentRunPieceKinds.TextPost) }, null, token).ConfigureAwait(false);
                outputs.TextPosts = RepurposingSchemas.Parse<TextPostsOutput>(output, spec.AgentName).Posts ?? [];
                return ToolJson.Of(new { posts = outputs.TextPosts.Count });
            }, WaitsForArticle);
        }

        if (pieces.Makes(AgentRunPieceKinds.Graphic))
        {
            delegations.Add(RepurposeSpecialists.Graphic, "Has the graphics written from the long-form piece: their drawn words, their pictures' prompts, their captions and their ad words.", async (instructions, token) =>
            {
                var spec = RepurposeSpecialists.GraphicSpec(tools.Brief, tools.Channel, facts, run.RagOwnerWorkspace);
                var output = await SpecialistAsync(run, Step, spec, 1,
                    Message(instructions, ("The brief", Json(brief)), ProjectBriefFor(run, spec.AgentName), ("The long-form piece", LongForm(run, outputs))),
                    new { brief, count = pieces.CountOf(AgentRunPieceKinds.Graphic), violators = facts.Violators }, null, token).ConfigureAwait(false);
                outputs.Graphics = WithViolators(RepurposingSchemas.Parse<GraphicsOutput>(output, spec.AgentName).Graphics ?? [], facts.Violators);
                return ToolJson.Of(new { graphics = outputs.Graphics.Select(g => g.Headline) });
            }, WaitsForArticle);
        }

        if (pieces.Makes(AgentRunPieceKinds.Carousel))
        {
            delegations.Add(RepurposeSpecialists.Carousel, "Has the LinkedIn carousels written from the long-form piece.", async (instructions, token) =>
            {
                var spec = RepurposeSpecialists.CarouselSpec(tools.Brief, tools.Channel, pieces.CountOf(AgentRunPieceKinds.Carousel), run.RagOwnerWorkspace);
                var output = await SpecialistAsync(run, Step, spec, 1,
                    Message(instructions, ("The brief", Json(brief)), ProjectBriefFor(run, spec.AgentName), ("The long-form piece", LongForm(run, outputs))),
                    new { brief, count = pieces.CountOf(AgentRunPieceKinds.Carousel) }, null, token).ConfigureAwait(false);
                outputs.Carousels = RepurposingSchemas.Parse<CarouselsOutput>(output, spec.AgentName).Carousels ?? [];
                return ToolJson.Of(new { carousels = outputs.Carousels.Select(c => new { title = c.Title, slides = c.Slides.Count }) });
            }, WaitsForArticle);
        }

        if (pieces.Makes(AgentRunPieceKinds.ShortVideo))
        {
            var transcript = tools.Transcript ?? throw new RepurposeStepException("Shorts are cut from a video's transcript, and this run has none.");
            delegations.Add(RepurposeSpecialists.Shorts, "Has the Shorts chosen from the video's transcript.", async (instructions, token) =>
            {
                var spec = RepurposeSpecialists.ShortsSpec(tools.Brief, transcript, facts, run.RagOwnerWorkspace);
                var output = await SpecialistAsync(run, Step, spec, 1,
                    Message(instructions, ("The brief", Json(brief)), ("The video's transcript, one numbered segment a line", run.Transcript!.Lines)),
                    new { brief }, null, token).ConfigureAwait(false);
                outputs.Shorts = RepurposingSchemas.Parse<ShortsOutput>(output, spec.AgentName);
                return ShortsSummary(outputs.Shorts, run.Transcript);
            });
        }

        if (pieces.Makes(AgentRunPieceKinds.VideoScript))
        {
            delegations.Add(RepurposeSpecialists.Script, "Has the talking-head scripts for Shorts written from the brief.", async (instructions, token) =>
            {
                var spec = RepurposeSpecialists.ScriptSpec(tools.Brief, tools.Channel, pieces.CountOf(AgentRunPieceKinds.VideoScript), run.RagOwnerWorkspace);
                var output = await SpecialistAsync(run, Step, spec, 1, Message(instructions, ("The brief", Json(brief)), ProjectBriefFor(run, spec.AgentName)),
                    new { brief, count = pieces.CountOf(AgentRunPieceKinds.VideoScript) }, null, token).ConfigureAwait(false);
                outputs.Scripts = RepurposingSchemas.Parse<ScriptsOutput>(output, spec.AgentName).Scripts ?? [];
                return ToolJson.Of(new { scripts = outputs.Scripts.Select(s => new { seconds = ChannelQaJudge.SpokenSeconds(s.SpokenText), beats = s.Beats.Count }) });
            });
        }

        await DirectAsync(run, Step, delegations, null,
            "This is the generation phase. Direct every delegation you have, each once, with instructions on what that writer's pieces should "
            + "stress for their places and reader. "
            + (run.WritesArticle
                ? "The article comes first: the text posts, the graphics and the carousels are written from it. The scripts and the Shorts "
                  + "may run beside the article. Calls you make in one turn run side by side. "
                : "The run starts from a published page, which is the long-form piece: no article is written. ")
            + "When every writer has reported back, submit a one-line note.",
            RunFacts(run) + "\n\nThe brief:\n" + Json(brief), ct).ConfigureAwait(false);

        var missing = new List<string>();
        if (run.WritesArticle && outputs.Article is null) missing.Add("the article");
        if (pieces.Makes(AgentRunPieceKinds.TextPost) && outputs.TextPosts is null) missing.Add("the text posts");
        if (pieces.Makes(AgentRunPieceKinds.Graphic) && outputs.Graphics is null) missing.Add("the graphics");
        if (pieces.Makes(AgentRunPieceKinds.Carousel) && outputs.Carousels is null) missing.Add("the carousels");
        if (pieces.Makes(AgentRunPieceKinds.VideoScript) && outputs.Scripts is null) missing.Add("the scripts");
        if (pieces.Makes(AgentRunPieceKinds.ShortVideo) && outputs.Shorts is null) missing.Add("the Shorts");
        if (missing.Count > 0)
            throw new RepurposeStepException($"The orchestrator ended the generation phase without {string.Join(", ", missing)}.");
    }

    /// <summary>The graphics as code keeps them: each takes the violator code chose for its turn, whatever the agent wrote there.</summary>
    internal static IReadOnlyList<GraphicOutput> WithViolators(IReadOnlyList<GraphicOutput> graphics, IReadOnlyList<string> violators) =>
        graphics.Select((graphic, i) => graphic with { Violator = i < violators.Count ? violators[i] : null }).ToList();

    /// <summary>What the run's writers are told beyond the brief, as ingestion found it and kept it with the brief.</summary>
    private static PieceFacts FactsOf(RepurposeRunContext run, RepurposeOutputs outputs)
    {
        if (run.Pieces.Makes(AgentRunPieceKinds.Graphic) && (outputs.Violators is null || outputs.Violators.Count != run.Pieces.CountOf(AgentRunPieceKinds.Graphic)))
            throw new RepurposeStepException("The graphics' violators were not kept with the run's brief.");
        if (run.Pieces.GraphicAdPlaces.Count > 0 && run.Pieces.Makes(AgentRunPieceKinds.Graphic) && outputs.AdsCta is null)
            throw new RepurposeStepException("The ads' CTA was not kept with the run's brief.");
        return new PieceFacts(run.Pieces, outputs.Link, outputs.Violators ?? [], outputs.AdsCta);
    }

    // ----- channel_qa_agent -----

    /// <summary>
    /// The judge, then, when it finds violations, the QA agent's revisions and one revision by each offending writer, then the judge
    /// again. A brief that breaks a rule cannot be revised here (it was judged when it was written), so it goes straight to the verdict.
    /// On a pass, the article's CTA is frozen from the workspace's library as it stands.
    /// </summary>
    public async Task<QaOutcome> QaAsync(RepurposeRunContext run, RepurposeOutputs outputs, CancellationToken ct)
    {
        const string Step = AgentRunSteps.ChannelQaAgent;
        var first = judge.Judge(InputFor(run, outputs, briefOnly: false));
        await LogVerdictAsync(run, Step, 1, first, ct).ConfigureAwait(false);
        if (first.Passed) return Passed(run, outputs, new QaOutcome(first, null, first));
        if (first.Violations.Any(v => !RepurposeSpecialists.Writers.Contains(v.Agent)))
            return new QaOutcome(first, null, first);

        var brief = outputs.Brief ?? throw new RepurposeStepException("The run has no brief.");
        var facts = FactsOf(run, outputs);
        var tools = WriterTools.For(run, brief, fitter, facts, outputs);
        var qa = new QaTools(outputs);
        QaInstructionsOutput? instructions = null;
        var delegations = new Delegations(Step);

        delegations.Add(RepurposeSpecialists.ChannelQa, "Has the QA agent write each offending agent's revision from the violations.", async (orchestratorSays, token) =>
        {
            var spec = RepurposeSpecialists.ChannelQaSpec(qa);
            var output = await SpecialistAsync(run, Step, spec, 1, Message(orchestratorSays, ("The violations", Described(first))), new { violations = first.Violations }, null, token)
                .ConfigureAwait(false);
            var written = RepurposingSchemas.Parse<QaInstructionsOutput>(output, spec.AgentName);
            var offenders = first.AgentsWithViolations;
            var unasked = offenders.Where(a => !written.Revisions.Any(r => r.Agent == a)).ToList();
            if (unasked.Count > 0)
                throw new RepurposeStepException($"{spec.AgentName} wrote no revision for {string.Join(", ", unasked)}.");
            instructions = written with { Revisions = written.Revisions.Where(r => offenders.Contains(r.Agent)).ToList() };
            return ToolJson.Of(new { revisions = instructions.Revisions.Select(r => r.Agent) });
        });

        foreach (var agent in first.AgentsWithViolations)
        {
            var mine = first.Violations.Where(v => v.Agent == agent).ToList();
            delegations.Add(agent, $"Has {agent} revise its piece once, for its violations.", async (orchestratorSays, token) =>
            {
                var revision = instructions!.Revisions.First(r => r.Agent == agent).Instructions;
                var spec = RepurposeSpecialists.WriterSpec(agent, tools.Brief, tools.Ctas, tools.Channel, tools.Transcript, facts, run.RagOwnerWorkspace, RepurposeSpecialists.RevisionRounds);
                var message = Message(orchestratorSays,
                    ("Your piece broke these rules, and code will check it again", Described(new JudgeReport(mine))),
                    ("The revision to make", revision),
                    ("Your piece as it stands", outputs.Read(KindOf(agent))),
                    ("The brief", Json(brief)),
                    ProjectBriefFor(run, agent),
                    ("The long-form piece", agent is RepurposeSpecialists.TextPost or RepurposeSpecialists.Graphic or RepurposeSpecialists.Carousel ? LongForm(run, outputs) : null),
                    ("The video's transcript, one numbered segment a line", agent == RepurposeSpecialists.Shorts ? run.Transcript?.Lines : null));
                var output = await SpecialistAsync(run, Step, spec, 2, message, new { violations = mine }, revision, token).ConfigureAwait(false);
                Revised(agent, output, outputs, facts);
                return ToolJson.Of(new { agent, revised = true });
            }, () => instructions is null ? "Have channel_qa_agent write the revisions first." : null, revision: true);
        }

        await DirectAsync(run, Step, delegations, qa,
            "This is the QA phase. Code checked the pieces and found the violations below. First have channel_qa_agent write the revisions. "
            + "Then have each agent listed revise, once, passing on the QA agent's revision for it. Code checks every piece again after you "
            + "submit; you do not decide whether anything passes. When every revision has reported back, submit a one-line note.",
            RunFacts(run) + "\n\nThe violations:\n" + Described(first), ct).ConfigureAwait(false);

        var final = judge.Judge(InputFor(run, outputs, briefOnly: false));
        await LogVerdictAsync(run, Step, 2, final, ct).ConfigureAwait(false);
        var outcome = new QaOutcome(first, instructions, final);
        return outcome.Passed ? Passed(run, outputs, outcome) : outcome;
    }

    /// <summary>On a pass, the CTA the article chose, as the library holds it now, is frozen onto the run.</summary>
    private static QaOutcome Passed(RepurposeRunContext run, RepurposeOutputs outputs, QaOutcome outcome)
    {
        if (outputs.Article is { CtaId: { } ctaId })
        {
            var cta = run.ActiveCtas.FirstOrDefault(c => c.Id.ToString() == ctaId)
                ?? throw new RepurposeStepException("The article's CTA is not an active one in the library, though the judge passed it.");
            outputs.Cta = new ChosenCta(ctaId, cta.Label, cta.TargetUrl);
        }

        return outcome;
    }

    /// <summary>A writer's revision replaces all it handed in: a list is revised whole, as it was written.</summary>
    private static void Revised(string agent, JsonElement output, RepurposeOutputs outputs, PieceFacts facts)
    {
        switch (agent)
        {
            case RepurposeSpecialists.Article: outputs.Article = RepurposingSchemas.Parse<ArticleOutput>(output, agent); break;
            case RepurposeSpecialists.TextPost: outputs.TextPosts = RepurposingSchemas.Parse<TextPostsOutput>(output, agent).Posts ?? []; break;
            case RepurposeSpecialists.Graphic:
                outputs.Graphics = WithViolators(RepurposingSchemas.Parse<GraphicsOutput>(output, agent).Graphics ?? [], facts.Violators);
                break;
            case RepurposeSpecialists.Carousel: outputs.Carousels = RepurposingSchemas.Parse<CarouselsOutput>(output, agent).Carousels ?? []; break;
            case RepurposeSpecialists.Script: outputs.Scripts = RepurposingSchemas.Parse<ScriptsOutput>(output, agent).Scripts ?? []; break;
            case RepurposeSpecialists.Shorts: outputs.Shorts = RepurposingSchemas.Parse<ShortsOutput>(output, agent); break;
            default: throw new ArgumentOutOfRangeException(nameof(agent), agent, "Not a writer.");
        }
    }

    private static string KindOf(string agent) => agent switch
    {
        RepurposeSpecialists.Article => RepurposeOutputs.ArticleKind,
        RepurposeSpecialists.TextPost => RepurposeOutputs.TextPostsKind,
        RepurposeSpecialists.Graphic => RepurposeOutputs.GraphicsKind,
        RepurposeSpecialists.Carousel => RepurposeOutputs.CarouselsKind,
        RepurposeSpecialists.Script => RepurposeOutputs.ScriptsKind,
        RepurposeSpecialists.Shorts => RepurposeOutputs.ShortsKind,
        _ => throw new ArgumentOutOfRangeException(nameof(agent), agent, "Not a writer."),
    };

    // ----- the parts every phase shares -----

    /// <summary>The orchestrator's run for one phase: its delegations (and the QA read), held to its round cap, ending on its note.</summary>
    private async Task DirectAsync(RepurposeRunContext run, string step, Delegations delegations, QaTools? qa, string phaseInstructions, string facts, CancellationToken ct)
    {
        var plugins = delegations.Plugins.ToList();
        if (qa is not null) plugins.Add(KernelPluginFactory.CreateFromObject(qa, QaTools.PluginName));
        var spec = new AgentSpec(
            RepurposeSpecialists.Orchestrator,
            "You direct the specialist agents of a content run. You write nothing yourself: each piece is written by the specialist you "
            + "delegate it to, who reports back to you. A delegation's instructions are what that specialist should do differently from its "
            + "own brief for this run: say what to stress, never repeat its rules. " + phaseInstructions,
            plugins,
            "A one-line note that the phase is done.",
            RepurposingSchemas.PhaseDone,
            MaxOrchestratorRounds);
        await runner.RunAsync(spec, new AgentRunInput(run.Workflow.Id, run.LockId, step, 1,
            JsonSerializer.SerializeToElement(new { step, delegations = delegations.Names }, Web), facts, null), ct).ConfigureAwait(false);
    }

    private async Task<JsonElement> SpecialistAsync(
        RepurposeRunContext run, string step, AgentSpec spec, short attempt, string message, object payload, string? critique, CancellationToken ct)
    {
        var result = await runner.RunAsync(spec, new AgentRunInput(run.Workflow.Id, run.LockId, step, attempt,
            JsonSerializer.SerializeToElement(payload, Web), message, critique), ct).ConfigureAwait(false);
        return result.Output;
    }

    /// <summary>The judge's verdict as a step log of its own (<c>channel_qa_judge</c>), so the run's timeline shows each one.</summary>
    private async Task LogVerdictAsync(RepurposeRunContext run, string step, short attempt, JudgeReport report, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var started = await stepLogs.StartAsync(run.Workflow.Id, new StartAgentRunStepCommand(
            run.LockId, step, RepurposeSpecialists.Judge, attempt, JsonSerializer.SerializeToElement(new { step }, Web), null, null), ct).ConfigureAwait(false);
        if (!started.IsSuccess)
            throw new RepurposeStepException($"The judge's verdict could not be logged: {started.Error}", started.ErrorCode == StoreFailureCodes.LockLost);
        var finished = await stepLogs.FinishAsync(run.Workflow.Id, started.Value!.Id, new FinishAgentRunStepCommand(
            run.LockId, AgentRunStepStatuses.Succeeded,
            JsonSerializer.SerializeToElement(new { passed = report.Passed, violations = report.Violations }, Web),
            JsonSerializer.SerializeToElement(Array.Empty<object>(), Web), null, null, null, (int)timer.ElapsedMilliseconds, null), ct).ConfigureAwait(false);
        if (!finished.IsSuccess)
            throw new RepurposeStepException($"The judge's verdict could not be logged: {finished.Error}", finished.ErrorCode == StoreFailureCodes.LockLost);
    }

    /// <summary>The brief as code writes it: each cited id replaced by the citation the library confirmed. An id it never confirmed fails the step.</summary>
    internal static ContentBrief Cited(BriefDraft draft, CitationLedger ledger, string agent)
    {
        var ids = draft.CitationIds ?? [];
        var twice = ids.GroupBy(id => id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (twice.Count > 0) throw new RepurposeStepException($"{agent} cited {string.Join(", ", twice)} more than once.");
        var citations = ids.Select(id => ledger.Citation(id)
            ?? throw new RepurposeStepException($"{agent} cited {id}, which the RAG library never confirmed. Nothing was written from the brief.")).ToList();
        return new ContentBrief(draft.Angle, draft.Audience, draft.KeyPoints ?? [], citations, draft.QuotableMoments ?? []);
    }

    private static JudgeInput InputFor(RepurposeRunContext run, RepurposeOutputs outputs, bool briefOnly)
    {
        var brief = outputs.Brief ?? throw new RepurposeStepException("The run has no brief to judge.");
        var input = new JudgeInput(
            run.Workflow.SourceType, run.RagOwnerWorkspace, brief, run.SourceText, run.OperatorsWords,
            brief.Citations.Select(c => c.Id).ToHashSet(StringComparer.Ordinal), run.ActiveCtaIds, null, Transcript: run.Transcript);
        return briefOnly
            ? input
            : input with
            {
                Article = outputs.Article,
                Pieces = run.Pieces,
                TextPosts = outputs.TextPosts,
                Graphics = outputs.Graphics,
                Carousels = outputs.Carousels,
                Scripts = outputs.Scripts,
                Shorts = outputs.Shorts,
                Violators = outputs.Violators,
                GraphicTargets = new GraphicTargets(GraphicTargets.Printed(outputs.Link), GraphicTargets.Printed(outputs.AdsCta?.TargetUrl)),
            };
    }

    private static string LongForm(RepurposeRunContext run, RepurposeOutputs outputs) =>
        run.WritesArticle
            ? ContentDocumentText.Flatten((outputs.Article ?? throw new RepurposeStepException("The article is not written yet.")).Document)
            : run.SourceText;

    private static string RunFacts(RepurposeRunContext run)
    {
        var facts = new StringBuilder($"Source: {run.Workflow.SourceType}.");
        if (run.StartsFromPage) facts.Append(" The run starts from a published page; it is the long-form piece.");
        else if (run.IsVideoRun) facts.Append(" The source is the transcript of the workspace's video; the run's Shorts are cut from the video itself.");
        else if (run.IsProjectRun) facts.Append(" The run writes a new long-form article from the project's indexed crawls.");
        if (!string.IsNullOrWhiteSpace(run.Workflow.RagAngle)) facts.Append($"\nThe workspace's angle: {run.Workflow.RagAngle}");
        if (!string.IsNullOrWhiteSpace(run.SourceTitle)) facts.Append($"\nTitle: {run.SourceTitle}");
        var asked = AgentRunPieceKinds.All.Where(run.Pieces.Makes).Select(kind =>
        {
            var places = run.Pieces.PlacesOf(kind).Select(AgentRunPlaces.NameOf).ToList();
            var count = kind == AgentRunPieceKinds.ShortVideo && run.Pieces.FixedBySource
                ? $"{RepurposingOutputLimits.MinShorts} to {RepurposingOutputLimits.MaxShorts}"
                : run.Pieces.CountOf(kind).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return $"{count} {RunPieces.KindName(kind)} ({(places.Count == 0 ? "copied out, not posted" : string.Join(", ", places))})";
        });
        facts.Append($"\nThe pieces asked for: {string.Join("; ", asked)}.");
        return facts.ToString();
    }

    private static string Described(JudgeReport report) =>
        string.Join("\n", report.Violations.Select(v => $"- {v.Agent}, {v.Rule}: {v.Detail}" + (v.Text is null ? "" : $" Text: \"{v.Text}\"")));

    private static string BriefSummary(ContentBrief brief) =>
        ToolJson.Of(new { angle = brief.Angle, keyPoints = brief.KeyPoints.Count, citations = brief.Citations.Count, quotableMoments = brief.QuotableMoments.Count });

    private static string ShortsSummary(ShortsOutput shorts, Transcript? transcript) =>
        ToolJson.Of(new
        {
            shorts = shorts.Cuts.Select(c => new
            {
                title = c.Title,
                seconds = transcript?.SpanOf(c.FirstSegment, c.LastSegment) is { } span ? Math.Round(span.Seconds, 1) : (double?)null,
            }),
        });

    /// <summary>A video's brief with each quotable moment's times read off the transcript by code; a line not in it keeps no times, and the judge fails it.</summary>
    internal static ContentBrief Timed(ContentBrief brief, Transcript transcript) =>
        brief with
        {
            QuotableMoments = brief.QuotableMoments
                .Select(m => transcript.SpanOf(m.Quote) is { } span ? m with { StartMs = span.StartMs, EndMs = span.EndMs } : m with { StartMs = null, EndMs = null })
                .ToList(),
        };

    private static string ArticleSummary(ArticleOutput article) =>
        ToolJson.Of(new { headings = article.Sections.Select(s => s.Heading), words = ContentDocumentText.CountWords(article.Document), ctaId = article.CtaId });

    private static string Json(object value) => JsonSerializer.Serialize(value, Web);

    /// <summary>How a writer's message names the project's Content Creator brief.</summary>
    internal const string ProjectBriefHeading = "The project's Content Creator brief (the operator's own: write to its reader, its voice and its framing)";

    /// <summary>
    /// A project run's Content Creator brief, attached under its heading and put to the agent's kind of piece as Content Creator puts it
    /// to its own: the article and the run's brief are told the framing whole, the carousel as a deck, the post, the script and the
    /// Shorts as short pieces. Nothing is attached for a run with no project.
    /// </summary>
    private static (string Name, string? Text) ProjectBriefFor(RepurposeRunContext run, string agent) =>
        (ProjectBriefHeading, run.ProjectBriefFor(agent switch
        {
            RepurposeSpecialists.RagBrief or RepurposeSpecialists.SourceBrief => ProjectBrief.Piece.Brief,
            RepurposeSpecialists.Article => ProjectBrief.Piece.Article,
            RepurposeSpecialists.Carousel => ProjectBrief.Piece.Deck,
            RepurposeSpecialists.TextPost or RepurposeSpecialists.Graphic or RepurposeSpecialists.Script or RepurposeSpecialists.Shorts => ProjectBrief.Piece.Short,
            _ => throw new InvalidOperationException($"{agent} writes no piece the project's brief is put to."),
        }));

    /// <summary>A specialist's message: the orchestrator's instructions, then each attached input that is present, under its name.</summary>
    private static string Message(string instructions, params (string Name, string? Text)[] attached)
    {
        var message = new StringBuilder("Instructions from the orchestrator:\n").Append(instructions.Trim());
        foreach (var (name, text) in attached.Where(a => !string.IsNullOrWhiteSpace(a.Text)))
            message.Append("\n\n").Append(name).Append(":\n").Append(text);
        return message.ToString();
    }

    /// <summary>
    /// The tools every writer shares in one phase, built for this run alone; the transcript's only for a video run, and the graphics'
    /// layout only for a run that makes graphics, at the sizes its places take them at with what each prints at its foot.
    /// </summary>
    private sealed record WriterTools(BriefTools Brief, CtaTools Ctas, ChannelTools Channel, TranscriptTools? Transcript)
    {
        public static WriterTools For(RepurposeRunContext run, ContentBrief brief, ICarouselFitter fitter, PieceFacts facts, RepurposeOutputs outputs)
        {
            GraphicDrawing? graphics = null;
            if (run.Pieces.Makes(AgentRunPieceKinds.Graphic))
            {
                var social = run.Pieces.GraphicSocialPlaces.SelectMany(SocialGraphicSize.For).Distinct().ToList();
                var ads = run.Pieces.GraphicAdPlaces.SelectMany(SocialGraphicSize.For).Distinct().ToList();
                var drawn = new List<(IReadOnlyList<SocialGraphicSize>, string?)>();
                if (social.Count > 0) drawn.Add((social, GraphicTargets.Printed(facts.Link)));
                if (ads.Count > 0) drawn.Add((ads, GraphicTargets.Printed(facts.AdsCta?.TargetUrl)));
                graphics = new GraphicDrawing(facts.Violators, drawn);
            }

            return new(
                new BriefTools(brief, RepurposeEvidence.Of(run.SourceText, run.OperatorsWords, brief, brief.Citations.Select(c => c.Id).ToHashSet(StringComparer.Ordinal))),
                new CtaTools(run.ActiveCtas),
                new ChannelTools(fitter, graphics),
                run.Transcript is { } transcript ? new TranscriptTools(transcript) : null);
        }
    }

    /// <summary>
    /// One phase's delegation tools: <c>delegate-to_{agent}</c> for a first run, <c>revise-{agent}</c> for a QA revision. Each runs its
    /// specialist once; one that must wait (a post for its article) is refused until it may run, and a refusal does not use up its run.
    /// Past <see cref="MaxDelegations"/> the phase fails.
    /// </summary>
    private sealed class Delegations(string step)
    {
        public const string DelegatePlugin = "delegate";
        public const string RevisePlugin = "revise";

        private readonly object _gate = new();
        private readonly HashSet<string> _ran = new(StringComparer.Ordinal);
        private readonly List<KernelFunction> _first = [];
        private readonly List<KernelFunction> _revisions = [];
        private int _count;

        public IReadOnlyList<string> Names => _first.Select(f => $"{DelegatePlugin}-{f.Name}").Concat(_revisions.Select(f => $"{RevisePlugin}-{f.Name}")).ToList();

        public IReadOnlyList<KernelPlugin> Plugins =>
            new[]
            {
                _first.Count > 0 ? KernelPluginFactory.CreateFromFunctions(DelegatePlugin, _first) : null,
                _revisions.Count > 0 ? KernelPluginFactory.CreateFromFunctions(RevisePlugin, _revisions) : null,
            }.Where(p => p is not null).Select(p => p!).ToList();

        public void Add(string agent, string description, Func<string, CancellationToken, Task<string>> run, Func<string?>? waitsFor = null, bool revision = false)
        {
            var function = KernelFunctionFactory.CreateFromMethod(
                async (string instructions, CancellationToken cancellationToken) =>
                {
                    if (string.IsNullOrWhiteSpace(instructions)) throw new ToolRefusedException("Give the specialist its instructions.");
                    lock (_gate)
                    {
                        if (++_count > MaxDelegations)
                            throw new RepurposeStepException($"The orchestrator made more than {MaxDelegations} delegations in the {step} phase.");
                        if (waitsFor?.Invoke() is { } wait) throw new ToolRefusedException(wait);
                        if (!_ran.Add(agent))
                            throw new ToolRefusedException(revision ? $"{agent} has already revised once." : $"{agent} has already run in this phase.");
                    }

                    return await run(instructions, cancellationToken).ConfigureAwait(false);
                },
                revision ? agent : $"to_{agent}",
                description,
                [new KernelParameterMetadata("instructions")
                {
                    Description = "What the specialist should stress or change, for this run.",
                    IsRequired = true,
                    Schema = KernelJsonSchema.Parse("""{"type":"string","minLength":1}"""),
                }]);
            (revision ? _revisions : _first).Add(function);
        }
    }
}

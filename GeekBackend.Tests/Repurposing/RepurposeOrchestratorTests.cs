using System.Collections.Concurrent;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Tools;
using GeekAPI.Services.Workflow.Domain.Enums;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The orchestrator directs and code bounds it: only the delegations this run may use exist; each specialist runs once a phase and a
/// writer revises once; a post or a carousel waits for its article; delegations in one turn run side by side; a phase it calls done
/// with an output missing fails; and the judge's verdict, not the QA agent's, decides.
/// </summary>
public class RepurposeOrchestratorTests
{
    private const string Lock = "lock-1";
    internal static readonly Guid WorkspaceId = Guid.Parse("eeeeeeee-0000-0000-0000-00000000000e");
    internal static readonly Guid CtaId = Guid.Parse("cccccccc-0000-0000-0000-00000000000c");
    internal const string SourceText = "Our close took 9 days. We cut it to 4 days by matching invoices daily. Reconcile every day, not every month.";

    internal sealed class Fits(params int[] under) : ICarouselFitter
    {
        public IReadOnlyList<int> SlidesUnderLegibleSize(CarouselOutput carousel) => under;
    }

    // ----- replies -----

    private static Func<ToolTurnRequest, Task<ToolTurnReply>> Turn(params (string Name, string Args)[] calls) => RoutedModel.Turn(calls);

    private static Func<ToolTurnRequest, Task<ToolTurnReply>> Submit(string output) => RoutedModel.Submit(output);

    internal static (string, string) Delegate(string agent) => ($"delegate-to_{agent}", """{"instructions":"Stress the time saved."}""");

    internal static (string, string) Revise(string agent) => ($"revise-{agent}", """{"instructions":"Make the QA agent's change."}""");

    internal const string Done = """{"note":"Done."}""";

    internal const string TextBrief = """{"angle":"Daily reconciliation shortens the close","audience":"Controllers","keyPoints":["The close took 9 days","Daily matching cut it to 4 days","Reconcile every day"],"citationIds":[],"quotableMoments":[{"quote":"Reconcile every day, not every month.","startMs":null,"endMs":null}]}""";

    internal static string Section(string heading, string text) =>
        $$"""{"tag":"h2","heading":"{{heading}}","paragraphs":[{"type":"text","runs":[{"text":"{{text}}"}]}],"children":[]}""";

    internal static readonly string ArticleJson =
        $$"""{"lede":{{Section("Why the close drags", "The close took 9 days.")}},"sections":[{{Section("Match daily", "Daily matching cut it to 4 days.")}},{{Section("What changes", "Reconcile every day.")}},{{Section("Start", "Pick one account.")}}],"ctaId":"{{CtaId}}"}""";

    internal const string PostJson = """{"text":"The close took 9 days. Daily matching cut it to 4 days.","hashtags":["accounting","monthEnd","finance"]}""";
    internal const string BadPostJson = """{"text":"The close took 9 days — now 4 days.","hashtags":["accounting","monthEnd","finance"]}""";
    internal const string CarouselJson = """{"title":"Shorter close","slides":[{"heading":"Step 1","body":"Reconcile every day."},{"heading":"Step 2","body":"Reconcile every day."},{"heading":"Step 3","body":"Reconcile every day."},{"heading":"Step 4","body":"Reconcile every day."},{"heading":"Step 5","body":"Reconcile every day."},{"heading":"Step 6","body":"Reconcile every day."}]}""";
    internal const string ScriptJson = """{"hook":"Your close takes 9 days.","beats":[{"spoken":"Daily matching cut it to 4 days.","bRoll":"Spreadsheet"},{"spoken":"Reconcile every day.","bRoll":"Calendar"}],"close":"Read the whole piece."}""";

    /// <summary>What the text post agent hands in: its posts, each with a LinkedIn version only, as a run fixed by its source asks.</summary>
    internal static string Posts(params string[] linkedIn) => $$"""{"posts":[{{string.Join(",", linkedIn.Select(post => $$"""{"linkedin":{{post}}}"""))}}]}""";

    internal static string Carousels(params string[] carousels) => $$"""{"carousels":[{{string.Join(",", carousels)}}]}""";

    internal static string Scripts(params string[] scripts) => $$"""{"scripts":[{{string.Join(",", scripts)}}]}""";

    // ----- the run -----

    private static AgentRun Workflow(string sourceType = AgentRunSourceTypes.Text, Guid? page = null) => new(
        Guid.NewGuid(), WorkspaceId, AgentRunMethods.Repurpose, sourceType, sourceType == AgentRunSourceTypes.RagProject ? Guid.NewGuid() : null, "Daily reconciliation", page, null,
        sourceType == AgentRunSourceTypes.Text ? SourceText : null, "Closing faster", AgentRunStatuses.InProgress, AgentRunSteps.IngestionAgent,
        null, null, null, null, [], null, null, Lock, DateTimeOffset.UtcNow.AddSeconds(90), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    private static RepurposeRunContext Run(AgentRun? workflow = null, bool owner = false, string? source = null, ProjectCorpora? corpora = null)
    {
        var run = workflow ?? Workflow();
        return new(run, Lock, owner, owner, RunPieces.Of(run), source ?? SourceText, "Closing faster", corpora,
            [new Cta(CtaId, WorkspaceId, "Close review", "Offer a review of the close.", "https://site.test/review", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);
    }

    internal static (RepurposeOrchestrator Orchestrator, RecordedStepLogs Logs) Build(RoutedModel model, RagLibraryToolsTests.FakeRag? rag = null)
    {
        var logs = new RecordedStepLogs();
        var runner = new RepurposeAgentRunner(new RoutedFactory(model), RepurposingAgentSettings.From(_ => "OpenAi"), logs, TimeProvider.System);
        return (new RepurposeOrchestrator(runner, new ChannelQaJudge(new Fits()), new Fits(), rag ?? new RagLibraryToolsTests.FakeRag(), logs), logs);
    }

    internal static RepurposeOutputs Written()
    {
        var outputs = new RepurposeOutputs
        {
            Brief = new ContentBrief("Daily reconciliation shortens the close", "Controllers", ["The close took 9 days", "Daily matching cut it to 4 days", "Reconcile every day"], [],
                [new QuotableMoment("Reconcile every day, not every month.", null, null)]),
        };
        outputs.Article = RepurposingSchemas.Parse<ArticleOutput>(JsonDocument.Parse(ArticleJson).RootElement, "article_agent");
        outputs.TextPosts = [new TextPostOutput(RepurposingSchemas.Parse<LinkedInPostOutput>(JsonDocument.Parse(PostJson).RootElement, "text_post_agent"), null)];
        outputs.Carousels = [RepurposingSchemas.Parse<CarouselOutput>(JsonDocument.Parse(CarouselJson).RootElement, "carousel_agent")];
        outputs.Scripts = [RepurposingSchemas.Parse<ScriptOutput>(JsonDocument.Parse(ScriptJson).RootElement, "script_agent")];
        return outputs;
    }

    // ----- ingestion -----

    [Fact]
    public async Task A_text_run_is_offered_only_the_source_brief_agent_and_its_brief_is_judged_before_anything_is_written()
    {
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator, Turn(Delegate(RepurposeSpecialists.SourceBrief)), Submit(Done))
            .On(RepurposeSpecialists.SourceBrief, Submit(TextBrief));
        var (orchestrator, logs) = Build(model);
        var outputs = new RepurposeOutputs();

        await orchestrator.IngestAsync(Run(), outputs, default);

        var offered = model.Requests.First(r => r.Agent == RepurposeSpecialists.Orchestrator).Request.Tools.Select(t => t.Name).Order();
        Assert.Equal(["delegate-to_source_brief_agent", "result-submit"], offered);
        Assert.Equal("Daily reconciliation shortens the close", outputs.Brief!.Angle);
        Assert.True(Assert.Single(logs.Verdicts).GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task A_brief_that_breaks_a_rule_fails_the_phase()
    {
        var invented = TextBrief.Replace("Reconcile every day, not every month.", "Close the books in one hour.", StringComparison.Ordinal);
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator, Turn(Delegate(RepurposeSpecialists.SourceBrief)), Submit(Done))
            .On(RepurposeSpecialists.SourceBrief, Submit(invented));
        var (orchestrator, logs) = Build(model);

        var failed = await Assert.ThrowsAsync<RepurposeStepException>(() => orchestrator.IngestAsync(Run(), new RepurposeOutputs(), default));

        Assert.Contains("quote_not_in_source", failed.Message, StringComparison.Ordinal);
        Assert.False(Assert.Single(logs.Verdicts).GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task A_project_run_for_another_workspace_is_stopped_before_any_model_is_asked()
    {
        var model = new RoutedModel();
        var (orchestrator, _) = Build(model);

        await Assert.ThrowsAsync<RepurposeStepException>(() =>
            orchestrator.IngestAsync(Run(Workflow(AgentRunSourceTypes.RagProject), owner: false, source: "", corpora: RagLibraryToolsTests.Corpora()), new RepurposeOutputs(), default));

        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task A_project_brief_cites_what_the_library_confirmed_as_code_wrote_it()
    {
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator, Turn(Delegate(RepurposeSpecialists.RagBrief)), Submit(Done))
            .On(RepurposeSpecialists.RagBrief,
                Turn(("rag-search_passages", """{"need":"closing faster","corpus":"site"}""")),
                Turn(("rag-verify_quotes", """{"quotes":[{"pageId":"p-1","quote":"Daily matching cut the close to 4 days."}]}""")),
                Submit("""{"angle":"Daily matching","audience":"Controllers","keyPoints":["Match daily","Close sooner","Reconcile every day"],"citationIds":["c1"],"quotableMoments":[]}"""));
        var (orchestrator, logs) = Build(model);
        var outputs = new RepurposeOutputs();

        await orchestrator.IngestAsync(Run(Workflow(AgentRunSourceTypes.RagProject), owner: true, source: "", corpora: RagLibraryToolsTests.Corpora()), outputs, default);

        var citation = Assert.Single(outputs.Brief!.Citations);
        Assert.Equal(("c1", "p-1", "Daily matching cut the close to 4 days."), (citation.Id, citation.PageId, citation.Quote));
        Assert.True(Assert.Single(logs.Verdicts).GetProperty("passed").GetBoolean());
    }

    // ----- generation -----

    [Fact]
    public async Task The_post_waits_for_its_article_and_the_post_and_carousel_run_side_by_side()
    {
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        Func<ToolTurnRequest, Task<ToolTurnReply>> Together(string output) => async request =>
        {
            if (Interlocked.Increment(ref arrived) == 2) both.SetResult();
            await both.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return await Submit(output)(request);
        };

        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator,
                Turn(Delegate(RepurposeSpecialists.TextPost)),
                Turn(Delegate(RepurposeSpecialists.Article), Delegate(RepurposeSpecialists.Script)),
                Turn(Delegate(RepurposeSpecialists.TextPost), Delegate(RepurposeSpecialists.Carousel)),
                Submit(Done))
            .On(RepurposeSpecialists.Article, Submit(ArticleJson))
            .On(RepurposeSpecialists.Script, Submit(Scripts(ScriptJson)))
            .On(RepurposeSpecialists.TextPost, Together(Posts(PostJson)))
            .On(RepurposeSpecialists.Carousel, Together(Carousels(CarouselJson)));
        var (orchestrator, _) = Build(model);
        var outputs = Written();
        outputs.Article = null; outputs.TextPosts = null; outputs.Carousels = null; outputs.Scripts = null;

        await orchestrator.GenerateAsync(Run(), outputs, default);

        var refused = model.Requests.Where(r => r.Agent == RepurposeSpecialists.Orchestrator).ElementAt(1).Request.Messages.OfType<ToolTurnResultMessage>().Single();
        Assert.True(refused.IsError);
        Assert.Contains("article written first", refused.Content, StringComparison.Ordinal);
        Assert.NotNull(outputs.Article);
        Assert.Equal(CtaId.ToString(), outputs.Article!.CtaId);
        Assert.Equal(6, Assert.Single(outputs.Carousels!).Slides.Count);
        Assert.Contains("The close took 9 days.", model.Requests.First(r => r.Agent == RepurposeSpecialists.TextPost).Request.Messages.OfType<ToolTurnUserMessage>().Single().Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_specialist_runs_once_a_phase_and_a_phase_ended_with_a_piece_missing_fails()
    {
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator,
                Turn(Delegate(RepurposeSpecialists.Script)),
                Turn(Delegate(RepurposeSpecialists.Script)),
                Submit(Done))
            .On(RepurposeSpecialists.Script, Submit(Scripts(ScriptJson)));
        var (orchestrator, _) = Build(model);
        var outputs = Written();
        outputs.Article = null; outputs.TextPosts = null; outputs.Carousels = null; outputs.Scripts = null;

        var failed = await Assert.ThrowsAsync<RepurposeStepException>(() => orchestrator.GenerateAsync(Run(), outputs, default));

        Assert.Contains("the article, the text posts, the carousels", failed.Message, StringComparison.Ordinal);
        var second = model.Requests.Where(r => r.Agent == RepurposeSpecialists.Orchestrator).ElementAt(2).Request.Messages.OfType<ToolTurnResultMessage>().Last();
        Assert.True(second.IsError);
        Assert.Contains("already run", second.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_from_a_published_page_is_offered_no_article_agent()
    {
        var model = new RoutedModel().On(RepurposeSpecialists.Orchestrator, Submit(Done));
        var (orchestrator, _) = Build(model);
        var outputs = Written();
        outputs.Article = null; outputs.TextPosts = null; outputs.Carousels = null; outputs.Scripts = null;

        await Assert.ThrowsAsync<RepurposeStepException>(() =>
            orchestrator.GenerateAsync(Run(Workflow(AgentRunSourceTypes.RagProject, page: Guid.NewGuid()), owner: true), outputs, default));

        var offered = model.Requests.Single().Request.Tools.Select(t => t.Name).ToList();
        Assert.DoesNotContain("delegate-to_article_agent", offered);
        Assert.Contains("delegate-to_text_post_agent", offered);
    }

    [Fact]
    public async Task More_than_twelve_delegations_fail_the_phase()
    {
        var model = new RoutedModel().On(RepurposeSpecialists.Orchestrator, Turn(Enumerable.Repeat(Delegate(RepurposeSpecialists.TextPost), 13).ToArray()));
        var (orchestrator, _) = Build(model);
        var outputs = Written();
        outputs.Article = null;

        var failed = await Assert.ThrowsAsync<RepurposeStepException>(() => orchestrator.GenerateAsync(Run(), outputs, default));

        Assert.Contains("more than 12 delegations", failed.Message, StringComparison.Ordinal);
    }

    // ----- QA -----

    [Fact]
    public async Task Pieces_that_pass_are_judged_once_and_no_model_is_asked_and_the_cta_is_frozen()
    {
        var model = new RoutedModel();
        var (orchestrator, logs) = Build(model);
        var outputs = Written();

        var outcome = await orchestrator.QaAsync(Run(), outputs, default);

        Assert.True(outcome.Passed);
        Assert.Empty(model.Requests);
        Assert.Single(logs.Verdicts);
        Assert.Equal(new ChosenCta(CtaId.ToString(), "Close review", "https://site.test/review"), outputs.Cta);
    }

    [Fact]
    public async Task A_violation_is_revised_once_by_its_writer_after_the_qa_agent_writes_the_revision_and_the_judge_decides_again()
    {
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator,
                Turn(Revise(RepurposeSpecialists.TextPost)),
                Turn(Delegate(RepurposeSpecialists.ChannelQa)),
                Turn(Revise(RepurposeSpecialists.TextPost)),
                Turn(Revise(RepurposeSpecialists.TextPost)),
                Submit(Done))
            .On(RepurposeSpecialists.ChannelQa, Submit("""{"revisions":[{"agent":"text_post_agent","instructions":"Replace the em dash with a full stop."}]}"""))
            .On(RepurposeSpecialists.TextPost, Submit(Posts(PostJson)));
        var (orchestrator, logs) = Build(model);
        var outputs = Written();
        outputs.TextPosts = [new TextPostOutput(RepurposingSchemas.Parse<LinkedInPostOutput>(JsonDocument.Parse(BadPostJson).RootElement, "text_post_agent"), null)];

        var outcome = await orchestrator.QaAsync(Run(), outputs, default);

        Assert.True(outcome.Passed);
        Assert.Equal([false, true], logs.Verdicts.Select(v => v.GetProperty("passed").GetBoolean()));
        var orchestratorTurns = model.Requests.Where(r => r.Agent == RepurposeSpecialists.Orchestrator).Select(r => r.Request).ToList();
        Assert.Contains("channel_qa_agent write the revisions first", orchestratorTurns[1].Messages.OfType<ToolTurnResultMessage>().Last().Content, StringComparison.Ordinal);
        Assert.Contains("already revised once", orchestratorTurns[4].Messages.OfType<ToolTurnResultMessage>().Last().Content, StringComparison.Ordinal);
        var revision = logs.Started.Single(s => s.AgentName == RepurposeSpecialists.TextPost);
        Assert.Equal((short)2, revision.AttemptNumber);
        Assert.Equal("Replace the em dash with a full stop.", revision.QaCritique);
        var revisionTurn = model.Requests.Single(r => r.Agent == RepurposeSpecialists.TextPost).Request;
        Assert.Equal(["brief-check_figures", "brief-citation", "channel-measure_post", "result-submit"], revisionTurn.Tools.Select(t => t.Name).Order());
        Assert.Contains("—", revisionTurn.Messages.OfType<ToolTurnUserMessage>().Single().Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_qa_agent_cannot_pass_what_the_judge_fails()
    {
        var model = new RoutedModel()
            .On(RepurposeSpecialists.Orchestrator, Turn(Delegate(RepurposeSpecialists.ChannelQa)), Turn(Revise(RepurposeSpecialists.TextPost)), Submit(Done))
            .On(RepurposeSpecialists.ChannelQa, Submit("""{"revisions":[{"agent":"text_post_agent","instructions":"It is fine as it is."}]}"""))
            .On(RepurposeSpecialists.TextPost, Submit(Posts(BadPostJson)));
        var (orchestrator, logs) = Build(model);
        var outputs = Written();
        outputs.TextPosts = [new TextPostOutput(RepurposingSchemas.Parse<LinkedInPostOutput>(JsonDocument.Parse(BadPostJson).RootElement, "text_post_agent"), null)];

        var outcome = await orchestrator.QaAsync(Run(), outputs, default);

        Assert.False(outcome.Passed);
        Assert.Equal("em_dash", Assert.Single(outcome.Final.Violations).Rule);
        Assert.Null(outputs.Cta);
        Assert.Equal(2, logs.Verdicts.Count);
    }

    [Fact]
    public async Task Only_the_writers_with_violations_can_be_revised()
    {
        var model = new RoutedModel().On(RepurposeSpecialists.Orchestrator, Submit(Done));
        var (orchestrator, _) = Build(model);
        var outputs = Written();
        outputs.TextPosts = [new TextPostOutput(RepurposingSchemas.Parse<LinkedInPostOutput>(JsonDocument.Parse(BadPostJson).RootElement, "text_post_agent"), null)];

        await orchestrator.QaAsync(Run(), outputs, default);

        var offered = model.Requests.Single().Request.Tools.Select(t => t.Name).Where(n => !n.StartsWith("qa-", StringComparison.Ordinal)).Order();
        Assert.Equal(["delegate-to_channel_qa_agent", "result-submit", "revise-text_post_agent"], offered);
    }
}

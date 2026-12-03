using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.Workflow.Domain.Entities;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.Extensions.Options;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The verdict is code's: each rule fails the output that broke it, under the agent that wrote it, with the text it is about; a run
/// that breaks nothing passes; and no output may carry a link the model wrote.
/// </summary>
public class ChannelQaJudgeTests
{
    private const string Source = "Our close took 9 days. We cut it to 4 days by matching invoices daily. \"Reconcile every day, not every month.\"";

    private sealed class Fits(params int[] under) : ICarouselFitter
    {
        public IReadOnlyList<int> SlidesUnderLegibleSize(CarouselOutput carousel) => under;
    }

    private static Section S(string heading, string text, params Run[] extra) =>
        new("h2", heading, [new TextParagraph([new Run(text), .. extra])], null, []);

    private static ContentBrief Brief(params BriefCitation[] citations) => new(
        "Daily reconciliation shortens the close", "Controllers at small firms",
        ["The close took 9 days", "Daily matching cut it to 4 days", "Reconcile every day"], citations,
        [new QuotableMoment("Reconcile every day, not every month.", null, null)]);

    /// <summary>A brief for a project run with no page: nothing but the library's quotes to stand on, so its points carry no figure.</summary>
    private static ContentBrief LibraryBrief(params BriefCitation[] citations) =>
        new("Daily reconciliation shortens the close", "Controllers at small firms", ["Match invoices daily", "Close sooner", "Reconcile every day"], citations, []);

    private static ArticleOutput Article(string? ctaId = "cta-1", params Section[] sections) =>
        new(S("Why the close drags", "The close took 9 days."),
            sections.Length > 0 ? sections : [S("Match daily", "Daily matching cut it to 4 days."), S("What changes", "Reconcile every day."), S("Start", "Pick one account.")],
            ctaId);

    private static LinkedInPostOutput Post(string text = "The close took 9 days. Daily matching cut it to 4 days.", params string[] tags) =>
        new(text, tags.Length > 0 ? tags : ["accounting", "monthEnd", "finance"]);

    private static CarouselOutput Carousel(int slides = 6) =>
        new("Shorter close", Enumerable.Range(1, slides).Select(i => new CarouselSlide($"Step {i}", "Reconcile every day.")).ToList());

    private static ScriptOutput Script(string hook = "Your close takes 9 days.") =>
        new(hook, [new ScriptBeat("Daily matching cut it to 4 days.", "Spreadsheet close-up"), new ScriptBeat("Reconcile every day.", "Calendar")], "Try it this month.");

    private static JudgeInput Input(
        ArticleOutput? article = null, LinkedInPostOutput? post = null, CarouselOutput? carousel = null, ScriptOutput? script = null,
        string sourceType = AgentRunSourceTypes.Text, bool owner = false, ContentBrief? brief = null, IReadOnlySet<string>? verified = null,
        IReadOnlyCollection<string>? ctas = null, string? sourceText = null) =>
        new(sourceType, owner, brief ?? Brief(), sourceText ?? Source, "Daily reconciliation", verified ?? new HashSet<string>(), ctas ?? ["cta-1"], article, post, carousel, script);

    private static JudgeReport Judge(JudgeInput input, params int[] slidesUnder) => new ChannelQaJudge(new Fits(slidesUnder)).Judge(input);

    private static void AssertOnly(JudgeReport report, string agent, string rule)
    {
        Assert.False(report.Passed);
        var violation = Assert.Single(report.Violations);
        Assert.Equal((agent, rule), (violation.Agent, violation.Rule));
    }

    [Fact]
    public void A_run_that_breaks_nothing_passes()
    {
        var report = Judge(Input(Article(), Post(), Carousel(), Script()));

        Assert.True(report.Passed, string.Join("; ", report.Violations.Select(v => $"{v.Agent}:{v.Rule}:{v.Text}")));
    }

    [Fact]
    public void An_em_dash_fails_the_piece_that_holds_it() =>
        AssertOnly(Judge(Input(post: Post("The close took 9 days — now 4 days."))), ChannelQaJudge.AgentPost, "em_dash");

    [Fact]
    public void Smb_fails_only_the_rag_owners_text()
    {
        var text = Post("Every SMB knows the close took 9 days.");

        Assert.True(Judge(Input(post: text)).Passed);
        AssertOnly(Judge(Input(post: text, owner: true)), ChannelQaJudge.AgentPost, "smb");
    }

    [Theory]
    [InlineData("Call 555-123-4567 to talk.", "phone_number")]
    [InlineData("Write to jeff@example.test today.", "email_address")]
    [InlineData("Visit us at 120 Main Street.", "street_address")]
    [InlineData("Read more at https://www.geekatyourspot.com/close.", "link_by_model")]
    [InlineData("Read more at geekatyourspot.com.", "link_by_model")]
    public void Contact_details_and_links_the_model_wrote_fail_every_workspaces_text(string hook, string rule) =>
        Assert.Contains(Judge(Input(script: Script(hook))).Violations, v => v.Agent == ChannelQaJudge.AgentScript && v.Rule == rule);

    [Fact]
    public void A_link_the_article_set_itself_fails_it()
    {
        var linked = Article(sections: [S("Match daily", "Daily matching cut it to 4 days.", new Run("here", Href: "https://example.test")), S("B", "Reconcile every day."), S("C", "Pick one.")]);

        Assert.Contains(Judge(Input(linked)).Violations, v => v is { Agent: ChannelQaJudge.AgentArticle, Rule: "link_by_model", Text: "https://example.test" });
    }

    [Fact]
    public void The_article_closes_on_an_active_cta_when_the_library_has_one()
    {
        AssertOnly(Judge(Input(Article(ctaId: "cta-9"))), ChannelQaJudge.AgentArticle, "unknown_cta");
        AssertOnly(Judge(Input(Article(ctaId: null))), ChannelQaJudge.AgentArticle, "no_cta");
        Assert.True(Judge(Input(Article(ctaId: null), ctas: [])).Passed);
    }

    [Fact]
    public void An_article_has_at_least_three_sections_none_empty()
    {
        AssertOnly(Judge(Input(Article(sections: [S("A", "Reconcile every day."), S("B", "Pick one.")]))), ChannelQaJudge.AgentArticle, "too_few_sections");
        AssertOnly(Judge(Input(Article(sections: [S("A", "Reconcile every day."), S("B", "Pick one."), S("Empty", "")]))), ChannelQaJudge.AgentArticle, "empty_section");
    }

    [Fact]
    public void A_quotation_must_be_in_the_evidence_as_written()
    {
        var quoted = Article(sections:
        [
            new Section("h2", "In their words", [new QuoteParagraph([new Run("Close the books in one day.")])], null, []),
            S("B", "Reconcile every day."), S("C", "Pick one."),
        ]);

        AssertOnly(Judge(Input(quoted)), ChannelQaJudge.AgentArticle, "quote_not_in_evidence");
    }

    [Fact]
    public void A_figure_in_no_source_fails_the_piece()
    {
        var report = Judge(Input(post: Post("The close took 9 days. Daily matching cut it to 2 days.")));

        Assert.Contains(report.Violations, v => v is { Agent: ChannelQaJudge.AgentPost, Rule: "unsupported_figure" });
    }

    [Fact]
    public void The_post_is_held_to_its_length_and_three_to_five_plain_hashtags()
    {
        AssertOnly(Judge(Input(post: Post(new string('a', 2901)))), ChannelQaJudge.AgentPost, "too_long");
        AssertOnly(Judge(Input(post: Post(tags: ["one", "two"]))), ChannelQaJudge.AgentPost, "hashtag_count");
        AssertOnly(Judge(Input(post: Post(tags: ["one", "#two", "three"]))), ChannelQaJudge.AgentPost, "hashtag_not_a_word");
    }

    [Fact]
    public void A_carousel_is_six_to_twelve_slides_each_legible()
    {
        AssertOnly(Judge(Input(carousel: Carousel(5))), ChannelQaJudge.AgentCarousel, "slide_count");
        var tooFull = Judge(Input(carousel: Carousel(6)), 3);
        AssertOnly(tooFull, ChannelQaJudge.AgentCarousel, "slide_too_full");
        Assert.Equal("Step 3", tooFull.Violations[0].Text);
    }

    [Fact]
    public void A_script_runs_sixty_seconds_or_less_spoken()
    {
        var long_ = new ScriptOutput("Your close takes 9 days.", [new ScriptBeat(string.Join(" ", Enumerable.Repeat("reconcile", 160)), "Desk")], "Try it.");

        AssertOnly(Judge(Input(script: long_)), ChannelQaJudge.AgentScript, "too_long");
        Assert.Equal(64, ChannelQaJudge.SpokenSeconds(string.Join(" ", Enumerable.Repeat("w", 160))));
    }

    [Fact]
    public void A_rag_brief_cites_only_passages_the_library_found()
    {
        var found = new BriefCitation("c1", "run", "page", "https://site.test/a", "Daily matching cut it to 4 days.");
        var missing = new BriefCitation("c2", "run", "page", "https://site.test/a", "Something it never said.");

        var report = Judge(Input(sourceType: AgentRunSourceTypes.RagProject, brief: LibraryBrief(found, missing), verified: new HashSet<string> { "c1" }, sourceText: ""));

        AssertOnly(report, ChannelQaJudge.AgentRagBrief, "unverified_citation");
        AssertOnly(Judge(Input(sourceType: AgentRunSourceTypes.RagProject, brief: LibraryBrief(), sourceText: "")), ChannelQaJudge.AgentRagBrief, "no_citations");
    }

    [Fact]
    public void A_project_run_from_a_published_page_stands_on_the_page()
    {
        var report = Judge(Input(sourceType: AgentRunSourceTypes.RagProject, post: Post()));

        Assert.True(report.Passed, string.Join("; ", report.Violations.Select(v => $"{v.Agent}:{v.Rule}:{v.Text}")));
    }

    [Fact]
    public void A_figure_the_brief_agent_wrote_is_not_evidence_for_the_pieces()
    {
        var brief = Brief() with { KeyPoints = ["The close took 9 days", "70% of firms close late", "Reconcile every day"] };

        var report = Judge(Input(post: Post("70% of firms close late."), brief: brief));

        Assert.Contains(report.Violations, v => v is { Agent: ChannelQaJudge.AgentSourceBrief, Rule: "unsupported_figure", Text: "70%" });
        Assert.Contains(report.Violations, v => v is { Agent: ChannelQaJudge.AgentPost, Rule: "unsupported_figure", Text: "70%" });
    }

    [Fact]
    public void A_figure_in_a_verified_quote_is_evidence()
    {
        var quoted = new BriefCitation("c1", "run", "page", "https://site.test/a", "Teams that match daily close in 3 days.");
        var brief = LibraryBrief(quoted);

        var report = Judge(Input(sourceType: AgentRunSourceTypes.RagProject, brief: brief, verified: new HashSet<string> { "c1" }, sourceText: "",
            post: Post("Teams that match daily close in 3 days.")));

        Assert.True(report.Passed, string.Join("; ", report.Violations.Select(v => $"{v.Agent}:{v.Rule}:{v.Text}")));
    }

    [Fact]
    public void A_text_brief_quotes_only_what_the_source_says()
    {
        var brief = Brief() with { QuotableMoments = [new QuotableMoment("Reconcile every week.", null, null)] };

        AssertOnly(Judge(Input(brief: brief)), ChannelQaJudge.AgentSourceBrief, "quote_not_in_source");
    }

    [Fact]
    public void The_real_fitter_sets_a_short_carousel_legibly_and_flags_an_overfull_slide()
    {
        var fitter = new CarouselDeckFitter(Options.Create(new CompanyProfileOptions()));

        Assert.Empty(fitter.SlidesUnderLegibleSize(Carousel(6)));

        var slides = Carousel(6).Slides.ToList();
        slides[2] = new CarouselSlide("Step 3", string.Join(" ", Enumerable.Repeat("Reconcile every account every single day.", 150)));
        Assert.Contains(3, fitter.SlidesUnderLegibleSize(new CarouselOutput("Shorter close", slides)));
    }
}

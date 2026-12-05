using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.Social.Graphics;
using GeekAPI.Services.Workflow.Domain.Entities;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.Extensions.Options;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The verdict is code's: each rule fails the output that broke it, under the agent that wrote it, with the text it is about; a run
/// that breaks nothing passes; and no output may carry a link the model wrote. A run's counts and ticked places are held too: each kind
/// handed in as many times as asked, a version for exactly the ticked places, tags on LinkedIn alone, no link in an Instagram caption, and
/// a graphic's words as the renderer can draw them.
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

    /// <summary>
    /// A run asked for one of each piece given, a text post and a carousel going to LinkedIn; a run given no piece is asked for none and
    /// only its brief and article are judged.
    /// </summary>
    private static JudgeInput Input(
        ArticleOutput? article = null, LinkedInPostOutput? post = null, CarouselOutput? carousel = null, ScriptOutput? script = null,
        string sourceType = AgentRunSourceTypes.Text, bool owner = false, ContentBrief? brief = null, IReadOnlySet<string>? verified = null,
        IReadOnlyCollection<string>? ctas = null, string? sourceText = null)
    {
        var counts = new Dictionary<string, int>();
        if (post is not null) counts[AgentRunPieceKinds.TextPost] = 1;
        if (carousel is not null) counts[AgentRunPieceKinds.Carousel] = 1;
        if (script is not null) counts[AgentRunPieceKinds.VideoScript] = 1;
        var pieces = counts.Count == 0 ? null : new RunPieces(counts, post is not null || carousel is not null ? [AgentRunPlaces.LinkedIn] : [], null, null);
        return new(sourceType, owner, brief ?? Brief(), sourceText ?? Source, "Daily reconciliation", verified ?? new HashSet<string>(), ctas ?? ["cta-1"], article,
            pieces, post is null ? null : [new TextPostOutput(post, null)], null, carousel is null ? null : [carousel], script is null ? null : [script]);
    }

    // ----- a run with counts and places -----

    private static readonly string[] Violators = [SocialGraphicRenderer.Violators[0], SocialGraphicRenderer.Violators[1]];

    private static RunPieces Pieces(int posts, int graphics, params string[] places) =>
        RunPieces.Check(AgentRunSourceTypes.Text,
            new Dictionary<string, int> { [AgentRunPieceKinds.TextPost] = posts, [AgentRunPieceKinds.Graphic] = graphics }.Where(c => c.Value > 0).ToDictionary(),
            places, null, places.Any(AgentRunPlaces.Ads.Contains) ? Guid.NewGuid() : null).Pieces!;

    private static TextPostOutput TextPost(LinkedInPostOutput? linkedIn = null, string? facebook = "The close took 9 days. Daily matching cut it to 4 days.") =>
        new(linkedIn ?? Post(), facebook is null ? null : new FacebookPostOutput(facebook));

    private static GraphicOutput Graphic(
        int number = 1, string headline = "Close in 4 days", string? instagram = "Daily matching cut it to 4 days. The link is in our bio.",
        string? metaPrimary = "Daily matching cut the close to 4 days.") =>
        new(headline, "4 days", "Reconcile every day.", Violators[number - 1], SocialGraphicRenderer.CarriesWords(Violators[number - 1]) ? "4 days" : null,
            "The robot at a desk sorting invoices into a tray.",
            new GraphicCaptions("Daily matching cut the close to 4 days.", "Daily matching cut the close to 4 days.", instagram),
            new GraphicAdWords(metaPrimary is null ? null : new MetaAdWords(metaPrimary, "Close in 4 days"), new GoogleAdWords("Close in 4 days", "Reconcile daily, close in 4 days", "Daily matching cut the close to 4 days.")));

    private static JudgeInput Run(RunPieces pieces, IReadOnlyList<TextPostOutput>? posts = null, IReadOnlyList<GraphicOutput>? graphics = null) =>
        new(AgentRunSourceTypes.Text, false, Brief(), Source, "Daily reconciliation", new HashSet<string>(), ["cta-1"], null,
            pieces, posts, graphics, Violators: Violators, GraphicTargets: new GraphicTargets("site.test", "site.test"));

    private static readonly string[] Everywhere = [AgentRunPlaces.LinkedIn, AgentRunPlaces.Facebook, AgentRunPlaces.Instagram, AgentRunPlaces.MetaAds, AgentRunPlaces.GoogleAds];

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
        AssertOnly(Judge(Input(post: Post("The close took 9 days — now 4 days."))), ChannelQaJudge.AgentTextPost, "em_dash");

    [Fact]
    public void Smb_fails_only_the_rag_owners_text()
    {
        var text = Post("Every SMB knows the close took 9 days.");

        Assert.True(Judge(Input(post: text)).Passed);
        AssertOnly(Judge(Input(post: text, owner: true)), ChannelQaJudge.AgentTextPost, "smb");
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

        Assert.Contains(report.Violations, v => v is { Agent: ChannelQaJudge.AgentTextPost, Rule: "unsupported_figure" });
    }

    [Fact]
    public void The_post_is_held_to_its_length_and_three_to_five_plain_hashtags()
    {
        AssertOnly(Judge(Input(post: Post(new string('a', 2901)))), ChannelQaJudge.AgentTextPost, "too_long");
        AssertOnly(Judge(Input(post: Post(tags: ["one", "two"]))), ChannelQaJudge.AgentTextPost, "hashtag_count");
        AssertOnly(Judge(Input(post: Post(tags: ["one", "#two", "three"]))), ChannelQaJudge.AgentTextPost, "hashtag_not_a_word");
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
        Assert.Contains(report.Violations, v => v is { Agent: ChannelQaJudge.AgentTextPost, Rule: "unsupported_figure", Text: "70%" });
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
    public void A_run_with_its_counts_and_a_version_for_each_ticked_place_passes()
    {
        var report = Judge(Run(Pieces(2, 2, Everywhere), [TextPost(), TextPost()], [Graphic(1), Graphic(2)]));

        Assert.True(report.Passed, string.Join("; ", report.Violations.Select(v => $"{v.Agent}:{v.Rule}:{v.Detail}")));
    }

    [Fact]
    public void A_kind_handed_in_more_or_fewer_times_than_asked_fails()
    {
        var report = Judge(Run(Pieces(2, 1, AgentRunPlaces.LinkedIn, AgentRunPlaces.Facebook), [TextPost()], [Graphic(1), Graphic(2)]));

        Assert.Contains(report.Violations, v => v is { Agent: ChannelQaJudge.AgentTextPost, Rule: "piece_count" } && v.Detail.Contains("asked for 2 text posts", StringComparison.Ordinal));
        Assert.Contains(report.Violations, v => v is { Agent: ChannelQaJudge.AgentGraphic, Rule: "piece_count" } && v.Detail.Contains("asked for 1 graphics", StringComparison.Ordinal));
    }

    [Fact]
    public void A_version_for_a_place_not_ticked_fails_and_so_does_a_missing_one()
    {
        var unticked = Judge(Run(Pieces(1, 0, AgentRunPlaces.LinkedIn), [TextPost()]));
        var only = Assert.Single(unticked.Violations);
        Assert.Equal((ChannelQaJudge.AgentTextPost, "unticked_place", 1, AgentRunPlaces.Facebook), (only.Agent, only.Rule, only.Piece, only.Place));

        var missing = Judge(Run(Pieces(1, 0, AgentRunPlaces.LinkedIn, AgentRunPlaces.Facebook), [TextPost(facebook: null)]));
        var gap = Assert.Single(missing.Violations);
        Assert.Equal(("missing_version", AgentRunPlaces.Facebook), (gap.Rule, gap.Place));
    }

    [Fact]
    public void A_facebook_version_with_tags_fails()
    {
        var report = Judge(Run(Pieces(1, 0, AgentRunPlaces.LinkedIn, AgentRunPlaces.Facebook), [TextPost(facebook: "Daily matching cut the close to 4 days. #accounting")]));

        var tag = Assert.Single(report.Violations);
        Assert.Equal((ChannelQaJudge.AgentTextPost, "tag_in_words", AgentRunPlaces.Facebook, "#accounting"), (tag.Agent, tag.Rule, tag.Place, tag.Text));
        Assert.Contains("Facebook takes no tags.", tag.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void An_instagram_caption_with_a_link_fails()
    {
        var report = Judge(Run(Pieces(0, 1, AgentRunPlaces.Instagram), graphics:
            [Graphic() with { Captions = new GraphicCaptions(null, null, "Daily matching cut it to 4 days. Read more at geekatyourspot.com/close."), Ads = null }]));

        var link = Assert.Single(report.Violations, v => v.Rule != "link_by_model");
        Assert.Equal((ChannelQaJudge.AgentGraphic, "instagram_link", AgentRunPlaces.Instagram), (link.Agent, link.Rule, link.Place));
    }

    [Fact]
    public void Words_the_renderer_refuses_fail_the_graphic()
    {
        var long_ = string.Join(" ", Enumerable.Repeat("Reconcile every account daily", 9));

        var report = Judge(Run(Pieces(0, 1, AgentRunPlaces.LinkedIn), graphics: [Graphic(headline: long_) with { Captions = new GraphicCaptions("Daily matching cut the close to 4 days.", null, null), Ads = null }]));

        Assert.Contains(report.Violations, v => v is { Agent: ChannelQaJudge.AgentGraphic, Rule: "graphic_words" });
    }

    [Fact]
    public void Ad_words_are_held_to_each_networks_limits()
    {
        var report = Judge(Run(Pieces(0, 1, AgentRunPlaces.MetaAds), graphics:
            [Graphic(metaPrimary: new string('a', 126)) with { Captions = null, Ads = new GraphicAdWords(new MetaAdWords(new string('a', 126), "Close in 4 days"), null) }]));

        var tooLong = Assert.Single(report.Violations);
        Assert.Equal(("too_long", AgentRunPlaces.MetaAds), (tooLong.Rule, tooLong.Place));
    }

    [Fact]
    public void A_graphic_takes_the_violator_code_gave_it()
    {
        var report = Judge(Run(Pieces(0, 1, AgentRunPlaces.LinkedIn), graphics:
            [Graphic() with { Violator = Violators[1], Captions = new GraphicCaptions("Daily matching cut the close to 4 days.", null, null), Ads = null }]));

        Assert.Contains(report.Violations, v => v is { Agent: ChannelQaJudge.AgentGraphic, Rule: "violator" });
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

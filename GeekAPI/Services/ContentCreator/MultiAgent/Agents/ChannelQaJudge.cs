using System.Text.RegularExpressions;
using GeekAPI.Services.Workflow.Domain.Entities;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

/// <summary>One broken rule: the agent whose output broke it, the rule, what is wrong, and the exact text it is about.</summary>
public sealed record JudgeViolation(string Agent, string Rule, string Detail, string? Text);

public sealed record JudgeReport(IReadOnlyList<JudgeViolation> Violations)
{
    public bool Passed => Violations.Count == 0;

    public IReadOnlyList<string> AgentsWithViolations => Violations.Select(v => v.Agent).Distinct(StringComparer.Ordinal).ToList();
}

/// <summary>
/// Everything the judge reads: the run's outputs, the evidence they may draw on, and the run's own facts. <paramref name="SourceText"/>
/// is the workspace's text, the published page a run starts from, or a video's transcript; empty for a project run that writes a new
/// article. <paramref name="OperatorsWords"/> is what the workspace typed for the run (the angle, the title). <paramref name="Transcript"/>
/// is a video run's, which its Shorts are cut from.
/// </summary>
public sealed record JudgeInput(
    string SourceType,
    bool RagOwnerWorkspace,
    ContentBrief Brief,
    string SourceText,
    string? OperatorsWords,
    IReadOnlySet<string> VerifiedCitationIds,
    IReadOnlyCollection<string> ActiveCtaIds,
    ArticleOutput? Article,
    LinkedInPostOutput? Post,
    CarouselOutput? Carousel,
    ScriptOutput? Script,
    ShortsOutput? Shorts = null,
    Transcript? Transcript = null);

/// <summary>Whether each slide of a carousel can be set legibly (28 pt or more) on one page.</summary>
public interface ICarouselFitter
{
    /// <summary>The 1-based numbers of the slides that only fit under the legible size.</summary>
    IReadOnlyList<int> SlidesUnderLegibleSize(CarouselOutput carousel);
}

/// <summary>
/// The pass/fail verdict on a run's outputs, and the only one: code, never a model. A limit, a quote and a figure can be measured, so
/// they are. The text rules are v1's <c>OutboundTextReviewer</c>'s, copied (that reviewer refuses any text kind but v1's): no em
/// dash, street address, phone number or email address for every workspace, and no "SMB" for the RAG owner's. No output may carry a
/// link the model wrote: an article's CTA is attached by code from the workspace's library after the verdict, and a short piece's link
/// to its long-form piece when it is scheduled. A text the judge cannot check in time is a violation, never a pass.
/// </summary>
public sealed partial class ChannelQaJudge(ICarouselFitter fitter)
{
    public const string AgentRagBrief = "rag_brief_agent";
    public const string AgentSourceBrief = "source_brief_agent";
    public const string AgentArticle = "article_agent";
    public const string AgentPost = "linkedin_post_agent";
    public const string AgentCarousel = "carousel_agent";
    public const string AgentScript = "script_agent";
    public const string AgentShorts = "shorts_agent";

    private const int MatchTimeoutMilliseconds = 2000;
    private const char EmDash = '—';

    [GeneratedRegex(@"\bSMBs?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex SmbWord();

    [GeneratedRegex(
        @"\b\d{1,6}\s+(?:[NSEW]\.?\s+|(?:North|South|East|West)\s+)?(?:[A-Za-z0-9'.-]+\s+){1,4}"
        + @"(?:Street|St|Avenue|Ave|Road|Rd|Boulevard|Blvd|Drive|Dr|Lane|Ln|Court|Ct|Way|Place|Pl|Parkway|Pkwy|Highway|Hwy|Circle|Cir|Terrace|Ter|Trail|Trl)\b"
        + @"|\bP\.?\s?O\.?\s+Box\s+\d+\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex StreetAddress();

    [GeneratedRegex(
        @"(?<![\w.])(?:\+?1[\s.-]?)?(?:\(\d{3}\)\s?|\d{3}[\s.-]?)\d{3}[\s.-]?\d{4}(?!\w)|\+\d[\d\s().-]{8,}\d",
        RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex PhoneNumber();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex EmailAddress();

    [GeneratedRegex(
        @"(?<![@\w])(?:https?://|www\.)[^\s<>""')\]]+"
        + @"|(?<![@\w.-])(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+(?:com|net|org|io|co|ai|app|dev|us|info|biz|me|tv|ly|gg|xyz|edu|gov)(?![a-z0-9-])(?:/[^\s<>""')\]]*)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex Link();

    public JudgeReport Judge(JudgeInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var violations = new List<JudgeViolation>();
        var briefAgent = input.SourceType == AgentRunSourceTypes.RagProject ? AgentRagBrief : AgentSourceBrief;
        var evidence = RepurposeEvidence.Of(input.SourceText, input.OperatorsWords, input.Brief, input.VerifiedCitationIds);

        JudgeBrief(input, briefAgent, evidence, violations);
        if (input.Article is { } article) JudgeArticle(input, article, evidence, violations);
        if (input.Post is { } post) JudgePost(input, post, evidence, violations);
        if (input.Carousel is { } carousel) JudgeCarousel(input, carousel, evidence, violations);
        if (input.Script is { } script) JudgeScript(input, script, evidence, violations);
        if (input.Shorts is { } shorts) JudgeShorts(input, shorts, evidence, violations);
        return new JudgeReport(violations);
    }

    private static void JudgeBrief(JudgeInput input, string agent, string evidence, List<JudgeViolation> violations)
    {
        foreach (var group in input.Brief.Citations.GroupBy(c => c.Id, StringComparer.Ordinal).Where(g => g.Count() > 1))
            violations.Add(new(agent, "citation_id_twice", $"Citation id {group.Key} is used twice.", null));
        foreach (var citation in input.Brief.Citations.Where(c => !input.VerifiedCitationIds.Contains(c.Id)))
            violations.Add(new(agent, "unverified_citation", $"Citation {citation.Id} was not found on its page by the RAG library.", citation.Quote));

        // A project run that writes a new article stands on the library alone; one that starts from a page stands on the page.
        if (input.SourceType == AgentRunSourceTypes.RagProject && string.IsNullOrWhiteSpace(input.SourceText) && input.Brief.Citations.Count == 0)
            violations.Add(new(agent, "no_citations", "A brief from the RAG library cites at least one verified passage.", null));
        foreach (var moment in input.Brief.QuotableMoments.Where(m => !RepurposeEvidence.Contains(input.SourceText, m.Quote)))
            violations.Add(new(agent, "quote_not_in_source", "The quote is not in the source as written.", moment.Quote));

        foreach (var figure in RepurposeEvidence.UnsupportedFigures(string.Join(Environment.NewLine, new[] { input.Brief.Angle, input.Brief.Audience }.Concat(input.Brief.KeyPoints)), evidence))
            violations.Add(new(agent, "unsupported_figure", "The figure is in none of the sources the brief was written from.", figure));
    }

    private void JudgeArticle(JudgeInput input, ArticleOutput article, string evidence, List<JudgeViolation> violations)
    {
        const string Agent = AgentArticle;
        if (article.Sections.Count < RepurposingOutputLimits.MinArticleSections)
            violations.Add(new(Agent, "too_few_sections", $"The article has {article.Sections.Count} sections; it needs at least {RepurposingOutputLimits.MinArticleSections}.", null));
        foreach (var empty in article.Sections.Where(s => !HasBody(s)))
            violations.Add(new(Agent, "empty_section", "A section has no text.", empty.Heading));
        foreach (var href in Hrefs(article.Lede).Concat(article.Sections.SelectMany(Hrefs)))
            violations.Add(new(Agent, "link_by_model", "The article set a link itself; only code links the article, to its CTA.", href));

        if (article.CtaId is { } ctaId && !input.ActiveCtaIds.Contains(ctaId))
            violations.Add(new(Agent, "unknown_cta", "The CTA chosen is not an active one in the workspace's library.", ctaId));
        if (article.CtaId is null && input.ActiveCtaIds.Count > 0)
            violations.Add(new(Agent, "no_cta", "Long-form content links to an assessment or a CTA, and the workspace's library has active ones.", null));

        foreach (var quote in QuotesIn(article.Document).Where(q => !RepurposeEvidence.Contains(evidence, q)))
            violations.Add(new(Agent, "quote_not_in_evidence", "A quotation is not in the brief's verified evidence as written.", quote));

        JudgeText(input, Agent, ContentDocumentText.Flatten(article.Document), evidence, violations);
    }

    private static void JudgePost(JudgeInput input, LinkedInPostOutput post, string evidence, List<JudgeViolation> violations)
    {
        const string Agent = AgentPost;
        if (post.Text.Length > RepurposingOutputLimits.MaxPostCharacters)
            violations.Add(new(Agent, "too_long", $"The post is {post.Text.Length} characters; the most is {RepurposingOutputLimits.MaxPostCharacters}.", null));
        if (post.Hashtags.Count is < PostHashtags.MinCount or > PostHashtags.MaxCount)
            violations.Add(new(Agent, "hashtag_count", $"The post has {post.Hashtags.Count} hashtags; it takes {PostHashtags.MinCount} to {PostHashtags.MaxCount}.", null));
        foreach (var twice in post.Hashtags.GroupBy(t => t, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            violations.Add(new(Agent, "hashtag_twice", "A hashtag is given once.", twice.Key));
        foreach (var tag in post.Hashtags.Where(t => !PostHashtags.IsPlain(t)))
            violations.Add(new(Agent, "hashtag_not_a_word", "A hashtag is one plain word of letters and digits, without the #.", tag));
        JudgeText(input, Agent, post.Text, evidence, violations);
    }

    private void JudgeCarousel(JudgeInput input, CarouselOutput carousel, string evidence, List<JudgeViolation> violations)
    {
        const string Agent = AgentCarousel;
        if (carousel.Slides.Count is < RepurposingOutputLimits.MinSlides or > RepurposingOutputLimits.MaxSlides)
            violations.Add(new(Agent, "slide_count", $"The carousel has {carousel.Slides.Count} slides; it takes {RepurposingOutputLimits.MinSlides} to {RepurposingOutputLimits.MaxSlides}.", null));
        foreach (var number in fitter.SlidesUnderLegibleSize(carousel))
            violations.Add(new(Agent, "slide_too_full", $"Slide {number} only fits one page under 28 pt.", number >= 1 && number <= carousel.Slides.Count ? carousel.Slides[number - 1].Heading : null));
        JudgeText(input, Agent, string.Join(Environment.NewLine, new[] { carousel.Title }.Concat(carousel.Slides.SelectMany(s => new[] { s.Heading, s.Body }))), evidence, violations);
    }

    private static void JudgeScript(JudgeInput input, ScriptOutput script, string evidence, List<JudgeViolation> violations)
    {
        const string Agent = AgentScript;
        var seconds = SpokenSeconds(script.SpokenText);
        if (seconds > RepurposingOutputLimits.MaxSpokenSeconds)
            violations.Add(new(Agent, "too_long", $"The script runs about {seconds:0} seconds spoken; the most is {RepurposingOutputLimits.MaxSpokenSeconds}.", null));
        JudgeText(input, Agent, string.Join(Environment.NewLine, new[] { script.SpokenText }.Concat(script.Beats.Select(b => b.BRoll))), evidence, violations);
    }

    /// <summary>
    /// A video run's Shorts: 3 to 5, each whole segments of the transcript in order and 60 seconds or less, each title and caption
    /// within its length, and every word held to the text rules. Their spoken words are the video's own, so there is no quote to check.
    /// </summary>
    private static void JudgeShorts(JudgeInput input, ShortsOutput shorts, string evidence, List<JudgeViolation> violations)
    {
        const string Agent = AgentShorts;
        if (shorts.Cuts.Count is < RepurposingOutputLimits.MinShorts or > RepurposingOutputLimits.MaxShorts)
            violations.Add(new(Agent, "short_count", $"The run has {shorts.Cuts.Count} Shorts; it takes {RepurposingOutputLimits.MinShorts} to {RepurposingOutputLimits.MaxShorts}.", null));

        for (var i = 0; i < shorts.Cuts.Count; i++)
        {
            var cut = shorts.Cuts[i];
            if (input.Transcript?.SpanOf(cut.FirstSegment, cut.LastSegment) is not { } span)
            {
                var segments = input.Transcript?.Segments.Count ?? 0;
                violations.Add(new(Agent, "cut_out_of_range",
                    $"Short {i + 1} names segments {cut.FirstSegment} to {cut.LastSegment}; the transcript has segments 0 to {segments - 1}, and a Short runs from one to a later one.", cut.Title));
            }
            else if (span.Seconds > RepurposingOutputLimits.MaxShortSeconds)
            {
                violations.Add(new(Agent, "too_long", $"Short {i + 1} runs {span.Seconds:0.#} seconds; the most is {RepurposingOutputLimits.MaxShortSeconds}.", cut.Title));
            }

            if (cut.Title.Length > RepurposingOutputLimits.MaxShortTitleCharacters)
                violations.Add(new(Agent, "title_too_long", $"Short {i + 1}'s title is {cut.Title.Length} characters; the most is {RepurposingOutputLimits.MaxShortTitleCharacters}.", cut.Title));
            if (cut.Caption.Length > RepurposingOutputLimits.MaxShortCaptionCharacters)
                violations.Add(new(Agent, "caption_too_long", $"Short {i + 1}'s caption is {cut.Caption.Length} characters; the most is {RepurposingOutputLimits.MaxShortCaptionCharacters}.", null));
        }

        JudgeText(input, Agent, string.Join(Environment.NewLine, shorts.Cuts.SelectMany(c => new[] { c.Title, c.Caption })), evidence, violations);
    }

    /// <summary>The text rules and the figure rule, for one agent's text.</summary>
    private static void JudgeText(JudgeInput input, string agent, string text, string evidence, List<JudgeViolation> violations)
    {
        try
        {
            if (text.Contains(EmDash)) violations.Add(new(agent, "em_dash", "The text uses an em dash.", "—"));
            if (input.RagOwnerWorkspace && SmbWord().Match(text) is { Success: true } smb) violations.Add(new(agent, "smb", "The text says \"SMB\".", smb.Value));
            if (StreetAddress().Match(text) is { Success: true } address) violations.Add(new(agent, "street_address", "The text holds a street address.", address.Value));
            if (PhoneNumber().Match(text) is { Success: true } phone) violations.Add(new(agent, "phone_number", "The text holds a phone number.", phone.Value));
            if (EmailAddress().Match(text) is { Success: true } email) violations.Add(new(agent, "email_address", "The text holds an email address.", email.Value));
            foreach (Match link in Link().Matches(text))
                violations.Add(new(agent, "link_by_model", "The text holds a link the model wrote; links are attached by code.", link.Value));
        }
        catch (RegexMatchTimeoutException)
        {
            violations.Add(new(agent, "not_checked", "The text could not be checked in time, so it is not passed.", null));
        }

        foreach (var figure in RepurposeEvidence.UnsupportedFigures(text, evidence))
            violations.Add(new(agent, "unsupported_figure", "The figure is in none of the sources the brief was written from.", figure));
    }

    /// <summary>Seconds a text takes spoken, at the house's 2.5 words a second.</summary>
    public static double SpokenSeconds(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length / RepurposingOutputLimits.WordsPerSecond;

    /// <summary>Whether a section says anything under its heading: a heading alone is an empty section.</summary>
    private static bool HasBody(Section section) =>
        RunsOf(section).Any(r => !string.IsNullOrWhiteSpace(r.Text))
        || section.Paragraphs.OfType<CodeParagraph>().Any(c => !string.IsNullOrWhiteSpace(c.Code))
        || section.Children.Any(HasBody);

    private static IEnumerable<string> Hrefs(Section section) =>
        RunsOf(section).Where(r => r.Href is not null).Select(r => r.Href!)
            .Concat(section.Href is null ? [] : [section.Href])
            .Concat(section.Children.SelectMany(Hrefs));

    private static IEnumerable<Run> RunsOf(Section section) => section.Paragraphs.SelectMany(p => p switch
    {
        TextParagraph text => text.Runs,
        ListParagraph list => list.Items.SelectMany(i => i),
        QuoteParagraph quote => quote.Runs,
        DefinitionParagraph definitions => definitions.Items.SelectMany(i => i.Term.Concat(i.Definition)),
        CodeParagraph => [],
        _ => throw new InvalidOperationException($"The judge does not read a {p.GetType().Name}; add it here and to the other match sites."),
    });

    private static IEnumerable<string> QuotesIn(ContentDocument document) =>
        new[] { document.Lede }.Concat(document.Sections).SelectMany(QuotesIn);

    private static IEnumerable<string> QuotesIn(Section section) =>
        section.Paragraphs.OfType<QuoteParagraph>().Select(q => string.Concat(q.Runs.Select(r => r.Text)))
            .Concat(section.Children.SelectMany(QuotesIn));

}

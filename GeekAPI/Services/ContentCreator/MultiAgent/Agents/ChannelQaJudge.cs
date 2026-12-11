using System.Text.RegularExpressions;
using GeekAPI.Services.Social.Graphics;
using GeekAPI.Services.Workflow.Domain.Entities;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

/// <summary>
/// One broken rule: the agent whose output broke it, the rule, what is wrong, and the exact text it is about. A short piece's violation
/// names the piece (its number among its kind, from 1) and the place whose version broke it, in <see cref="Detail"/> and apart.
/// </summary>
public sealed record JudgeViolation(string Agent, string Rule, string Detail, string? Text, int? Piece = null, string? Place = null);

public sealed record JudgeReport(IReadOnlyList<JudgeViolation> Violations)
{
    public bool Passed => Violations.Count == 0;

    public IReadOnlyList<string> AgentsWithViolations => Violations.Select(v => v.Agent).Distinct(StringComparer.Ordinal).ToList();
}

/// <summary>
/// Everything the judge reads: the run's outputs, the evidence they may draw on, and the run's own facts. <paramref name="SourceText"/>
/// is the workspace's text, the published page a run starts from, or a video's transcript; empty for a project run that writes a new
/// article. <paramref name="OperatorsWords"/> is what the workspace typed for the run (the angle, the title). <paramref name="Transcript"/>
/// is a video run's, which its Shorts are cut from. <paramref name="Pieces"/> is what the run was asked for, which the short pieces are
/// counted and placed against; null judges the brief alone. <paramref name="GraphicTargets"/> is what each graphic prints at its foot,
/// on its social places and on its ads, so its words are laid out as they will be drawn.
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
    RunPieces? Pieces = null,
    IReadOnlyList<TextPostOutput>? TextPosts = null,
    IReadOnlyList<GraphicOutput>? Graphics = null,
    IReadOnlyList<CarouselOutput>? Carousels = null,
    IReadOnlyList<ScriptOutput>? Scripts = null,
    ShortsOutput? Shorts = null,
    Transcript? Transcript = null,
    IReadOnlyList<string>? Violators = null,
    GraphicTargets? GraphicTargets = null);

/// <summary>What a graphic prints at its foot: the page its social places link to, and the CTA its ads point to; null where there is none.</summary>
public sealed record GraphicTargets(string? Social, string? Ads)
{
    /// <summary>A link as a graphic prints it: its host, without www.</summary>
    public static string? Printed(string? link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var address)
            ? address.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? address.Host[4..] : address.Host
            : null;
}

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
/// is set by code on its draft at planner insertion. A text the judge cannot check in time is a violation, never a pass.
/// <para>
/// Each short kind is held to its count, and each piece to one version for each ticked place that takes it and no other, and each
/// version to its place's limits (plans/screens.md, Stage 2 item 2): LinkedIn's 2,900 characters and its tags, Facebook with no tags,
/// Instagram's 2,200 characters and no link, Meta's recommended 125-character primary text and 40-character headline, and Google's 30,
/// 90 and 90. A graphic's words are laid out by <see cref="SocialGraphicRenderer.Refusal(SocialGraphicContent, IReadOnlyList{SocialGraphicSize})"/>
/// at every size it will be drawn at, so words that cannot be drawn fail here and not at insertion.
/// </para>
/// </summary>
public sealed partial class ChannelQaJudge(ICarouselFitter fitter)
{
    public const string AgentRagBrief = "rag_brief_agent";
    public const string AgentSourceBrief = "source_brief_agent";
    public const string AgentArticle = "article_agent";
    /// <summary>The text posts' writer. Before Stage 2 it was <c>linkedin_post_agent</c>, the name old step logs keep.</summary>
    public const string AgentTextPost = "text_post_agent";
    /// <summary>The Ad specialist: writes each ad's drawn words, its picture's prompt, its captions and its Meta and Google ad words. Batches
    /// written before 7 Dec 2026 logged it as <c>graphic_agent</c>; the stored piece type is still <c>graphic</c>.</summary>
    public const string AgentAd = "ad_agent";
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

    /// <summary>A tag written into the words: a # and a word after it.</summary>
    [GeneratedRegex(@"(?<![\w#&])#[\p{L}\p{N}_]+", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex TagInText();

    public JudgeReport Judge(JudgeInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var violations = new List<JudgeViolation>();
        var briefAgent = input.SourceType == AgentRunSourceTypes.RagProject ? AgentRagBrief : AgentSourceBrief;
        var evidence = RepurposeEvidence.Of(input.SourceText, input.OperatorsWords, input.Brief, input.VerifiedCitationIds);

        JudgeBrief(input, briefAgent, evidence, violations);
        if (input.Article is { } article) JudgeArticle(input, article, evidence, violations);
        if (input.Pieces is { } pieces)
        {
            JudgeCount(pieces, AgentRunPieceKinds.TextPost, AgentTextPost, input.TextPosts?.Count, violations);
            JudgeCount(pieces, AgentRunPieceKinds.Graphic, AgentAd, input.Graphics?.Count, violations);
            JudgeCount(pieces, AgentRunPieceKinds.Carousel, AgentCarousel, input.Carousels?.Count, violations);
            JudgeCount(pieces, AgentRunPieceKinds.VideoScript, AgentScript, input.Scripts?.Count, violations);
            for (var i = 0; i < (input.TextPosts?.Count ?? 0); i++) JudgeTextPost(input, pieces, i + 1, input.TextPosts![i], evidence, violations);
            for (var i = 0; i < (input.Graphics?.Count ?? 0); i++) JudgeGraphic(input, pieces, i + 1, input.Graphics![i], evidence, violations);
            for (var i = 0; i < (input.Carousels?.Count ?? 0); i++) JudgeCarousel(input, i + 1, input.Carousels![i], evidence, violations);
            for (var i = 0; i < (input.Scripts?.Count ?? 0); i++) JudgeScript(input, i + 1, input.Scripts![i], evidence, violations);
            if (pieces.Makes(AgentRunPieceKinds.ShortVideo) || input.Shorts is not null) JudgeShorts(input, pieces, input.Shorts, evidence, violations);
        }

        return new JudgeReport(violations);
    }

    /// <summary>A kind handed in as many times as the run asked for it: none when it was not asked for.</summary>
    private static void JudgeCount(RunPieces pieces, string kind, string agent, int? handedIn, List<JudgeViolation> violations)
    {
        var asked = pieces.CountOf(kind);
        var made = handedIn ?? 0;
        if (made != asked)
            violations.Add(new(agent, "piece_count", $"The run asked for {asked} {RunPieces.KindName(kind)}; {agent} handed in {made}.", null));
    }

    /// <summary>
    /// Whether a piece has a version for exactly the ticked places that take its kind: one missing, or one for a place not ticked, is a
    /// violation naming the piece and the place.
    /// </summary>
    private static void JudgeVersions(
        string agent, string what, int piece, IReadOnlyList<string> wanted, IEnumerable<(string Place, bool Present)> versions, List<JudgeViolation> violations)
    {
        foreach (var (place, present) in versions)
        {
            if (present && !wanted.Contains(place))
                violations.Add(new(agent, "unticked_place", $"{what} {piece} has a {AgentRunPlaces.NameOf(place)} version, and {AgentRunPlaces.NameOf(place)} is not ticked for it.", null, piece, place));
            if (!present && wanted.Contains(place))
                violations.Add(new(agent, "missing_version", $"{what} {piece} has no {AgentRunPlaces.NameOf(place)} version, and {AgentRunPlaces.NameOf(place)} is ticked.", null, piece, place));
        }
    }

    /// <summary>One text post: a version for each ticked place, LinkedIn's held to 2,900 characters and its 3 to 5 tags, Facebook's with none.</summary>
    private static void JudgeTextPost(JudgeInput input, RunPieces pieces, int number, TextPostOutput post, string evidence, List<JudgeViolation> violations)
    {
        const string Agent = AgentTextPost;
        JudgeVersions(Agent, "Text post", number, pieces.PlacesOf(AgentRunPieceKinds.TextPost),
            [(AgentRunPlaces.LinkedIn, post.LinkedIn is not null), (AgentRunPlaces.Facebook, post.Facebook is not null)], violations);

        if (post.LinkedIn is { } linkedIn)
        {
            var where = Where("Text post", number, AgentRunPlaces.LinkedIn);
            var tags = linkedIn.Hashtags ?? [];
            if (linkedIn.Text.Length > RepurposingOutputLimits.MaxPostCharacters)
                violations.Add(new(Agent, "too_long", $"{where}: the post is {linkedIn.Text.Length} characters; the most is {RepurposingOutputLimits.MaxPostCharacters}.", null, number, AgentRunPlaces.LinkedIn));
            if (tags.Count is < PostHashtags.MinCount or > PostHashtags.MaxCount)
                violations.Add(new(Agent, "hashtag_count", $"{where}: the post has {tags.Count} hashtags; it takes {PostHashtags.MinCount} to {PostHashtags.MaxCount}.", null, number, AgentRunPlaces.LinkedIn));
            foreach (var twice in tags.GroupBy(t => t, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                violations.Add(new(Agent, "hashtag_twice", $"{where}: a hashtag is given once.", twice.Key, number, AgentRunPlaces.LinkedIn));
            foreach (var tag in tags.Where(t => !PostHashtags.IsPlain(t)))
                violations.Add(new(Agent, "hashtag_not_a_word", $"{where}: a hashtag is one plain word of letters and digits, without the #.", tag, number, AgentRunPlaces.LinkedIn));
            JudgeWords(input, Agent, linkedIn.Text, evidence, violations, number, AgentRunPlaces.LinkedIn, where);
        }

        if (post.Facebook is { } facebook)
            JudgeWords(input, Agent, facebook.Text, evidence, violations, number, AgentRunPlaces.Facebook, Where("Text post", number, AgentRunPlaces.Facebook));
    }

    /// <summary>
    /// One graphic: its words drawn at every size its places take it at, its violator's words (none on a check mark), a caption for each
    /// ticked social place (LinkedIn's within 2,900 characters, Instagram's within 2,200 and with no link), and ad words within each ticked
    /// ad place's limits.
    /// </summary>
    private static void JudgeGraphic(JudgeInput input, RunPieces pieces, int number, GraphicOutput graphic, string evidence, List<JudgeViolation> violations)
    {
        const string Agent = AgentAd;
        var social = pieces.GraphicSocialPlaces;
        var ads = pieces.GraphicAdPlaces;
        var captions = graphic.Captions;
        var adWords = graphic.Ads;
        JudgeVersions(Agent, "Graphic", number, social,
            [(AgentRunPlaces.LinkedIn, captions?.LinkedIn is not null), (AgentRunPlaces.Facebook, captions?.Facebook is not null), (AgentRunPlaces.Instagram, captions?.Instagram is not null)],
            violations);
        JudgeVersions(Agent, "Graphic", number, ads,
            [(AgentRunPlaces.MetaAds, adWords?.MetaAds is not null), (AgentRunPlaces.GoogleAds, adWords?.GoogleAds is not null)], violations);

        var where = $"Graphic {number}";
        var violator = input.Violators is { } violators && number <= violators.Count ? violators[number - 1] : null;
        if (violator is null || graphic.Violator != violator)
            violations.Add(new(Agent, "violator", $"{where}'s violator is {graphic.Violator ?? "none"}; code gave it {violator ?? "none"}.", null, number));
        else if (SocialGraphicRenderer.CarriesWords(violator) && string.IsNullOrWhiteSpace(graphic.ViolatorWords))
            violations.Add(new(Agent, "violator_words", $"{where}'s violator is a {violator}, which carries a few words; it has none.", null, number));

        // The words as they will be drawn: at the sizes its social places take with the page's address at its foot, and at its ads'
        // sizes with the CTA's. Words the renderer refuses fail here.
        var content = new SocialGraphicContent
        {
            Headline = graphic.Headline,
            OrangeWords = graphic.OrangeWords,
            Line = graphic.Line,
            Shape = graphic.Violator ?? SocialGraphicRenderer.NoShape,
            ShapeWords = graphic.ViolatorWords,
        };
        var targets = input.GraphicTargets ?? new GraphicTargets(null, null);
        var drawn = new[]
        {
            (Sizes: social.SelectMany(SocialGraphicSize.For).Distinct().ToList(), Target: targets.Social),
            (Sizes: ads.SelectMany(SocialGraphicSize.For).Distinct().ToList(), Target: targets.Ads),
        };
        foreach (var (sizes, target) in drawn.Where(d => d.Sizes.Count > 0))
        {
            if (SocialGraphicRenderer.Refusal(content with { Target = target }, sizes) is { } refusal)
            {
                violations.Add(new(Agent, "graphic_words", $"{where}: {refusal}", graphic.Headline, number));
                break;
            }
        }
        JudgeWords(input, Agent, string.Join(Environment.NewLine, new[] { graphic.Headline, graphic.OrangeWords, graphic.Line, graphic.ViolatorWords ?? "" }),
            evidence, violations, number, null, where);

        if (captions?.LinkedIn is { } linkedIn)
        {
            if (linkedIn.Length > RepurposingOutputLimits.MaxPostCharacters)
                violations.Add(new(Agent, "too_long", $"{Where("Graphic", number, AgentRunPlaces.LinkedIn)}: the caption is {linkedIn.Length} characters; the most is {RepurposingOutputLimits.MaxPostCharacters}.", null, number, AgentRunPlaces.LinkedIn));
            JudgeWords(input, Agent, linkedIn, evidence, violations, number, AgentRunPlaces.LinkedIn, Where("Graphic", number, AgentRunPlaces.LinkedIn));
        }
        if (captions?.Facebook is { } facebook)
            JudgeWords(input, Agent, facebook, evidence, violations, number, AgentRunPlaces.Facebook, Where("Graphic", number, AgentRunPlaces.Facebook));
        if (captions?.Instagram is { } instagram)
        {
            var at = Where("Graphic", number, AgentRunPlaces.Instagram);
            if (instagram.Length > RepurposingOutputLimits.MaxInstagramCaptionCharacters)
                violations.Add(new(Agent, "too_long", $"{at}: the caption is {instagram.Length} characters; the most is {RepurposingOutputLimits.MaxInstagramCaptionCharacters}.", null, number, AgentRunPlaces.Instagram));
            if (HasLink(instagram) is { } link)
                violations.Add(new(Agent, "instagram_link", $"{at}: Instagram links no caption, so the caption holds no link; it points to the link in the bio.", link, number, AgentRunPlaces.Instagram));
            JudgeWords(input, Agent, instagram, evidence, violations, number, AgentRunPlaces.Instagram, at);
        }

        if (adWords?.MetaAds is { } meta)
        {
            var at = Where("Graphic", number, AgentRunPlaces.MetaAds);
            Within(Agent, at, "primary text", meta.PrimaryText, RepurposingOutputLimits.MaxMetaPrimaryTextCharacters, number, AgentRunPlaces.MetaAds, violations);
            Within(Agent, at, "headline", meta.Headline, RepurposingOutputLimits.MaxMetaHeadlineCharacters, number, AgentRunPlaces.MetaAds, violations);
            JudgeWords(input, Agent, string.Join(Environment.NewLine, meta.PrimaryText, meta.Headline), evidence, violations, number, AgentRunPlaces.MetaAds, at);
        }
        if (adWords?.GoogleAds is { } google)
        {
            var at = Where("Graphic", number, AgentRunPlaces.GoogleAds);
            Within(Agent, at, "headline", google.Headline, RepurposingOutputLimits.MaxGoogleHeadlineCharacters, number, AgentRunPlaces.GoogleAds, violations);
            Within(Agent, at, "long headline", google.LongHeadline, RepurposingOutputLimits.MaxGoogleLongHeadlineCharacters, number, AgentRunPlaces.GoogleAds, violations);
            Within(Agent, at, "description", google.Description, RepurposingOutputLimits.MaxGoogleDescriptionCharacters, number, AgentRunPlaces.GoogleAds, violations);
            JudgeWords(input, Agent, string.Join(Environment.NewLine, google.Headline, google.LongHeadline, google.Description), evidence, violations, number, AgentRunPlaces.GoogleAds, at);
        }
    }

    private static void Within(string agent, string where, string part, string? text, int limit, int number, string place, List<JudgeViolation> violations)
    {
        if (string.IsNullOrWhiteSpace(text))
            violations.Add(new(agent, "missing_words", $"{where}: the {part} is empty.", null, number, place));
        else if (text.Length > limit)
            violations.Add(new(agent, "too_long", $"{where}: the {part} is {text.Length} characters; the most is {limit}.", text, number, place));
    }

    private static string Where(string what, int number, string place) => $"{what} {number}, {AgentRunPlaces.NameOf(place)}";

    /// <summary>A link in <paramref name="text"/>, or null; a text the regex cannot finish in time is read as holding one.</summary>
    private static string? HasLink(string text)
    {
        try
        {
            return Link().Match(text) is { Success: true } link ? link.Value : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }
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

    private void JudgeCarousel(JudgeInput input, int piece, CarouselOutput carousel, string evidence, List<JudgeViolation> violations)
    {
        const string Agent = AgentCarousel;
        var where = $"Carousel {piece}";
        if (carousel.Slides.Count is < RepurposingOutputLimits.MinSlides or > RepurposingOutputLimits.MaxSlides)
            violations.Add(new(Agent, "slide_count", $"{where} has {carousel.Slides.Count} slides; it takes {RepurposingOutputLimits.MinSlides} to {RepurposingOutputLimits.MaxSlides}.", null, piece));
        foreach (var number in fitter.SlidesUnderLegibleSize(carousel))
            violations.Add(new(Agent, "slide_too_full", $"{where}: slide {number} only fits one page under 28 pt.", number >= 1 && number <= carousel.Slides.Count ? carousel.Slides[number - 1].Heading : null, piece));

        // When carousel_agent emits structured CarouselBlueprint fields (layoutType / altText), enforce deterministic slot caps.
        if (carousel.Slides.Any(s => s.LayoutType is not null || s.AltText is not null))
        {
            var blueprintSlides = carousel.Slides.Select(s => new CarouselBlueprintSlide(
                LayoutType: s.LayoutType ?? string.Empty,
                Headline: s.Heading,
                Body: s.Body,
                Bullets: s.Bullets ?? (s.LayoutType == CarouselLayoutTypes.BulletList
                    ? s.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : null),
                StatValue: s.StatValue,
                StatLabel: s.StatLabel,
                QuoteText: s.LayoutType == CarouselLayoutTypes.Quote ? s.Body : null,
                QuoteAttribution: s.QuoteAttribution,
                CtaLabel: s.CtaLabel,
                AltText: s.AltText ?? string.Empty)).ToList();

            var blueprint = new CarouselBlueprint(carousel.Title, CarouselAspectRatios.FourByFive, blueprintSlides);
            foreach (var v in CarouselBlueprintLimits.Validate(blueprint, PostPlatforms.LinkedIn))
            {
                violations.Add(new(Agent, v.Code.ToLowerInvariant(), $"{where}: {v.Message}", v.SlideIndex is { } idx && idx < carousel.Slides.Count ? carousel.Slides[idx].Heading : null, piece));
            }
        }

        var allText = new List<string> { carousel.Title };
        foreach (var s in carousel.Slides)
        {
            allText.Add(s.Heading);
            allText.Add(s.Body);
            if (!string.IsNullOrWhiteSpace(s.AltText)) allText.Add(s.AltText);
        }

        JudgeWords(input, Agent, string.Join(Environment.NewLine, allText), evidence, violations, piece, null, where);
    }

    private static void JudgeScript(JudgeInput input, int piece, ScriptOutput script, string evidence, List<JudgeViolation> violations)
    {
        const string Agent = AgentScript;
        var where = $"Script {piece}";
        var seconds = SpokenSeconds(script.SpokenText);
        if (seconds > RepurposingOutputLimits.MaxSpokenSeconds)
            violations.Add(new(Agent, "too_long", $"{where} runs about {seconds:0} seconds spoken; the most is {RepurposingOutputLimits.MaxSpokenSeconds}.", null, piece));
        JudgeWords(input, Agent, string.Join(Environment.NewLine, new[] { script.SpokenText }.Concat(script.Beats.Select(b => b.BRoll))), evidence, violations, piece, null, where);
    }

    /// <summary>
    /// A video run's Shorts: as many as the run asked for (3 to 5 for a run from before the count was asked), each whole segments of the
    /// transcript in order and 60 seconds or less, each title and caption within its length, and every word held to the text rules. Their
    /// spoken words are the video's own, so there is no quote to check. One title and caption serve each place a Short goes.
    /// </summary>
    private static void JudgeShorts(JudgeInput input, RunPieces pieces, ShortsOutput? handedIn, string evidence, List<JudgeViolation> violations)
    {
        const string Agent = AgentShorts;
        var shorts = handedIn ?? new ShortsOutput([]);
        var (min, max) = pieces.Makes(AgentRunPieceKinds.ShortVideo) ? pieces.ShortsWanted : (0, 0);
        if (shorts.Cuts.Count < min || shorts.Cuts.Count > max)
        {
            violations.Add(new(Agent, "short_count", min == max
                ? $"The run asked for {min} Shorts; {Agent} handed in {shorts.Cuts.Count}."
                : $"The run has {shorts.Cuts.Count} Shorts; it takes {min} to {max}.", null));
        }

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

        if (shorts.Cuts.Count > 0)
            JudgeText(input, Agent, string.Join(Environment.NewLine, shorts.Cuts.SelectMany(c => new[] { c.Title, c.Caption })), evidence, violations);
    }

    /// <summary>A short piece's words: the text rules and the figure rule, and no tag in the words; each violation names the piece and place.</summary>
    private static void JudgeWords(JudgeInput input, string agent, string text, string evidence, List<JudgeViolation> violations, int piece, string? place, string where)
    {
        var found = new List<JudgeViolation>();
        JudgeText(input, agent, text, evidence, found);
        try
        {
            if (TagInText().Match(text) is { Success: true } tag)
            {
                found.Add(new(agent, "tag_in_words", place == AgentRunPlaces.Facebook
                    ? "Facebook takes no tags."
                    : place == AgentRunPlaces.LinkedIn && agent == AgentTextPost
                        ? "Tags are kept apart from the words, in hashtags."
                        : "Tags are not written into the words.", tag.Value));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            found.Add(new(agent, "not_checked", "The text could not be checked in time, so it is not passed.", null));
        }

        violations.AddRange(found.Select(v => v with { Detail = $"{where}: {v.Detail}", Piece = piece, Place = place }));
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

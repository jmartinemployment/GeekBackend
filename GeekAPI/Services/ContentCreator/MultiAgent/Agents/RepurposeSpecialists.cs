using GeekAPI.Services.ContentCreator.MultiAgent.Tools;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.SemanticKernel;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

/// <summary>
/// The facts of one run that code finds before an agent phase, so no agent reads anything else: the workflow, the lock it runs under,
/// whether its workspace is the RAG owner's (whose writing rules are his alone) and whether it may use the RAG library (the RAG owner's
/// and the demo account's), what the run was asked to make and where it goes, the source (the workspace's text, the published page a
/// project run starts from, or a video's transcript; empty for a project run that writes a new article), the workspace's own words for
/// the run, the project's indexed crawls (ingestion of a project run only), the workspace's active CTA library, a video run's
/// transcript, and a project run's Content Creator brief as it read at ingestion.
/// </summary>
public sealed record RepurposeRunContext(
    AgentRun Workflow,
    string LockId,
    bool RagOwnerWorkspace,
    bool RagLibrary,
    RunPieces Pieces,
    string SourceText,
    string? SourceTitle,
    ProjectCorpora? Corpora,
    IReadOnlyList<Cta> ActiveCtas,
    Transcript? Transcript = null,
    string? ProjectBriefJson = null)
{
    public bool IsProjectRun => Workflow.SourceType == AgentRunSourceTypes.RagProject;

    /// <summary>A run from the workspace's video: its brief is written from the transcript and its video branch cuts Shorts, not a script.</summary>
    public bool IsVideoRun => Workflow.SourceType == AgentRunSourceTypes.Video;

    /// <summary>
    /// A project run from a published page, a Content Creator page or a page of the person's site (Step 2c): the page is the long-form
    /// piece, so no article is written.
    /// </summary>
    public bool StartsFromPage => Workflow.RagPageId is not null || StartsFromSitePage;

    /// <summary>A project run from a page of the person's site: its text is the run's source text, and its short pieces link to it.</summary>
    public bool StartsFromSitePage => IsProjectRun && Workflow.RagPageId is null && Pieces.LinkUrl is not null;

    public bool WritesArticle => !StartsFromPage;

    /// <summary>
    /// What the workspace typed for the run: the angle, the title, and a project run's Content Creator brief. Evidence for a figure, as
    /// the source is, and as Content Creator's own figure check counts the brief.
    /// </summary>
    public string OperatorsWords => string.Join(Environment.NewLine,
        new[] { Workflow.RagAngle, SourceTitle, ProjectBriefJson is null ? null : ProjectBrief.Evidence(ProjectBriefJson) }.Where(w => !string.IsNullOrWhiteSpace(w)));

    /// <summary>A project run's Content Creator brief as a writer of <paramref name="piece"/> is shown it; null for a run with no project.</summary>
    public string? ProjectBriefFor(ProjectBrief.Piece piece) => ProjectBriefJson is null ? null : ProjectBrief.ForWriter(ProjectBriefJson, piece);

    public IReadOnlySet<string> ActiveCtaIds => ActiveCtas.Select(c => c.Id.ToString()).ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// What the writers of a run's short pieces are told beyond the brief, all found by code: how many of each kind and where each goes, the
/// address the pieces link to (null when the project has no published page), each graphic's violator in order, and the CTA the ads
/// point to.
/// </summary>
public sealed record PieceFacts(RunPieces Pieces, string? Link, IReadOnlyList<string> Violators, ChosenCta? AdsCta)
{
    /// <summary>What a writer is told about its pieces' link.</summary>
    public string LinkRule => Link is null
        ? "This run's pieces carry no link: its project has no published page. Do not point to one or say there is one."
        : "Code adds the link to the long-form piece, in each place's own way: never write a link or an address, and never say where it is.";
}

/// <summary>
/// The specialist agents: each one's instructions, its own tools and the shape it hands in. The orchestrator directs them; none hands
/// work to another. The rules every writer is told are the rules <see cref="ChannelQaJudge"/> enforces; telling them is a courtesy to
/// the model, and the judge decides.
/// </summary>
public static class RepurposeSpecialists
{
    public const string Orchestrator = "orchestrator_agent";
    public const string RagBrief = ChannelQaJudge.AgentRagBrief;
    public const string SourceBrief = ChannelQaJudge.AgentSourceBrief;
    public const string Article = ChannelQaJudge.AgentArticle;
    public const string TextPost = ChannelQaJudge.AgentTextPost;
    public const string Ad = ChannelQaJudge.AgentAd;
    public const string Carousel = ChannelQaJudge.AgentCarousel;
    public const string Script = ChannelQaJudge.AgentScript;
    public const string Shorts = ChannelQaJudge.AgentShorts;
    public const string ChannelQa = "channel_qa_agent";
    public const string Judge = "channel_qa_judge";

    /// <summary>Tool rounds when an agent first writes, and when it revises (plan, "Their tools").</summary>
    public const int WritingRounds = 8;
    public const int RevisionRounds = 2;

    /// <summary>The writers whose output the judge can fail and the QA pass can have revised.</summary>
    public static readonly IReadOnlyList<string> Writers = [Article, TextPost, Ad, Carousel, Script, Shorts];

    /// <summary>The rules every piece of text is held to, as each writer is told them.</summary>
    public static string TextRules(bool ragOwnerWorkspace) =>
        "Rules for every word you write:\n"
        + "- Plain text only. No markup of any kind: no #, no *, no angle brackets, no [text](address).\n"
        + "- Never use an em dash. Use a comma, a colon or a full stop.\n"
        + "- No link or web address, no phone number, no email address, no street address. Code adds the one link a piece carries.\n"
        + "- Every figure (a number, a percentage, an amount, a length of time) must be in the run's sources. Check each with check_figures; "
        + "never estimate or round one into existence.\n"
        + "- A quotation is word for word, and only from a verified citation or the source.\n"
        + (ragOwnerWorkspace ? "- Never write \"SMB\" or \"SMBs\". Say small business, or name the reader.\n" : "");

    public static AgentSpec RagBriefSpec(RagLibraryTools rag, SourceTools? page, bool ragOwnerWorkspace) => new(
        RagBrief,
        "You build the brief that every later piece of this run is written from. The run stands on a Content Creator project's indexed "
        + "crawls: the project's own site, the partner tools it declares and its competitors. Search them with search_passages; read a page "
        + "a search returned with read_page when you need its whole text; and send every quote you want to cite to verify_quotes. Only a "
        + "citationId that verify_quotes returned may go in citationIds; anything else fails the run. Quote word for word, as the page says it.\n"
        + (page is null
            ? "The run writes a new long-form article, so the brief must cite at least one verified quote, and quotableMoments is empty.\n"
            : "The run starts from one of the project's published pages, given to you below; it is the long-form piece. Its lines worth "
              + "quoting go in quotableMoments, each checked with check_quote. Cite the library where it adds evidence the page lacks.\n")
        + "angle: the one idea the short pieces carry. audience: who they are for. keyPoints: 3 to 8 points, each one sentence, no figure that "
        + "is not in a verified quote or the page.\n\n" + TextRules(ragOwnerWorkspace),
        Plugins(KernelPluginFactory.CreateFromObject(rag, RagLibraryTools.PluginName), page is null ? null : KernelPluginFactory.CreateFromObject(page, SourceTools.PluginName)),
        "The brief.",
        RepurposingSchemas.Brief,
        WritingRounds);

    public static AgentSpec SourceBriefSpec(SourceTools source, bool ragOwnerWorkspace, bool video = false) => new(
        SourceBrief,
        (video
            ? "You build the brief that every later piece of this run is written from, from the transcript of the workspace's video, which is "
              + "below: what the speaker says, as speech-to-text heard it. "
            : "You build the brief that every later piece of this run is written from, from the source the workspace gave, which is below. ")
        + "angle: the one idea the pieces carry. audience: who they are for. keyPoints: 3 to 8 points, each one sentence, from the source. "
        + (video
            ? "quotableMoments: the speaker's own lines worth quoting, each word for word as the transcript has it and checked with "
              + "check_quote; startMs and endMs are null, because code finds where each line is said in the video. "
            : "quotableMoments: the source's own lines worth quoting, each word for word and checked with check_quote; startMs and endMs are "
              + "null. ")
        + "citationIds is empty: this run has no library.\n\n" + TextRules(ragOwnerWorkspace),
        Plugins(KernelPluginFactory.CreateFromObject(source, SourceTools.PluginName)),
        "The brief.",
        RepurposingSchemas.Brief,
        WritingRounds);

    public static AgentSpec ArticleSpec(BriefTools brief, CtaTools ctas, bool ragOwnerWorkspace, int rounds = WritingRounds) => new(
        Article,
        "You write the long-form article this run's short pieces point to, from the brief below. A lede and 3 to 12 sections, each section a "
        + "heading and its paragraphs, written for the brief's audience and carrying its angle. A quotation goes in a quote paragraph, word for "
        + "word from one of the brief's citations (read one with citation) or quotable moments. The article closes on a call to action from "
        + "the workspace's library: read it with list_ctas and put the id of the one whose purpose fits the reader at the end in ctaId. Write "
        + "nothing of the call to action yourself and no link of any kind; code adds it. ctaId is null only when the library is empty.\n\n"
        + TextRules(ragOwnerWorkspace),
        Plugins(KernelPluginFactory.CreateFromObject(brief, BriefTools.PluginName), KernelPluginFactory.CreateFromObject(ctas, CtaTools.PluginName)),
        "The article.",
        RepurposingSchemas.Article,
        rounds,
        MaxOutputTokens: 12_000);

    public static AgentSpec TextPostSpec(BriefTools brief, ChannelTools channel, PieceFacts facts, bool ragOwnerWorkspace, int rounds = WritingRounds)
    {
        var count = facts.Pieces.CountOf(AgentRunPieceKinds.TextPost);
        var places = facts.Pieces.PlacesOf(AgentRunPieceKinds.TextPost);
        var versions = new List<string>();
        if (places.Contains(AgentRunPlaces.LinkedIn))
        {
            versions.Add($"- linkedin: at most {RepurposingOutputLimits.MaxPostCharacters} characters; measure it with measure_post. "
                + $"{PostHashtags.MinCount} to {PostHashtags.MaxCount} hashtags apart from the text, each one plain word of letters and digits "
                + "without the #, and none in the text itself.");
        }
        if (places.Contains(AgentRunPlaces.Facebook))
            versions.Add("- facebook: plain text for a Facebook Page, warmer and shorter than LinkedIn's, with no hashtag of any kind.");
        return new(
            TextPost,
            $"You write {count} text {(count == 1 ? "post" : "posts")} from the long-form piece below and its brief, in posts, in order. Each "
            + "makes one point from the piece, a different one from every other post, in the author's own voice, and leaves the reader wanting "
            + "the whole piece. Each post has a version for each place below, written for that place; every version is required and no other "
            + "place has one:\n" + string.Join("\n", versions) + "\n" + facts.LinkRule + "\n\n" + TextRules(ragOwnerWorkspace),
            Plugins(KernelPluginFactory.CreateFromObject(brief, BriefTools.PluginName), Only(KernelPluginFactory.CreateFromObject(channel, ChannelTools.PluginName), "measure_post")),
            "The text posts.",
            RepurposingSchemas.TextPosts(facts.Pieces),
            rounds);
    }

    public static AgentSpec AdSpec(BriefTools brief, ChannelTools channel, PieceFacts facts, bool ragOwnerWorkspace, int rounds = WritingRounds)
    {
        var count = facts.Pieces.CountOf(AgentRunPieceKinds.Graphic);
        var social = facts.Pieces.GraphicSocialPlaces;
        var ads = facts.Pieces.GraphicAdPlaces;
        var parts = new List<string>
        {
            "- headline: a few words, drawn large in white; orangeWords: the words that finish it, drawn in orange after it; line: one short "
            + "sentence drawn under the picture.",
            "- violatorWords: two to four words drawn on the graphic's violator, an eye-catching shape beside the picture; null on a check mark, "
            + "which carries none. The violators, in order: "
            + string.Join(", ", facts.Violators.Select((v, i) => $"graphic {i + 1} a {v.Replace('-', ' ')}")) + ".",
            "- picturePrompt: what the picture shows, for an image model. Every picture is made from the Robot, the business's mascot, given to "
            + "the model as a reference picture: say what the Robot is doing, where, with what, and the mood, not what it looks like. No words, "
            + "letters or numbers in the picture.",
        };
        if (social.Count > 0)
        {
            parts.Add("- captions: one for each of " + string.Join(", ", social) + ", posted with the graphic, written for that place, with no "
                + "hashtag. " + (social.Contains(AgentRunPlaces.LinkedIn) ? $"LinkedIn's is at most {RepurposingOutputLimits.MaxPostCharacters} characters. " : "")
                + (social.Contains(AgentRunPlaces.Instagram)
                    ? $"Instagram's is at most {RepurposingOutputLimits.MaxInstagramCaptionCharacters} characters and holds no link or address: Instagram "
                      + (facts.Link is null ? "links no caption, and this run has no page to point to." : "links no caption, so it ends by saying the link is in the bio.")
                    : ""));
        }
        if (ads.Count > 0)
        {
            var cta = facts.AdsCta ?? throw new InvalidOperationException("A run whose graphics go to an ad place has the ads' CTA.");
            parts.Add("- ads: the words of the ad the graphic is on each of " + string.Join(", ", ads) + ". "
                + (ads.Contains(AgentRunPlaces.MetaAds)
                    ? $"meta_ads: primaryText (at most {RepurposingOutputLimits.MaxMetaPrimaryTextCharacters} characters) and headline (at most {RepurposingOutputLimits.MaxMetaHeadlineCharacters}). "
                    : "")
                + (ads.Contains(AgentRunPlaces.GoogleAds)
                    ? $"google_ads: headline (at most {RepurposingOutputLimits.MaxGoogleHeadlineCharacters} characters), longHeadline (at most "
                      + $"{RepurposingOutputLimits.MaxGoogleLongHeadlineCharacters}) and description (at most {RepurposingOutputLimits.MaxGoogleDescriptionCharacters}). "
                    : "")
                + $"Every ad points to the call to action \"{cta.Label}\"" + (string.IsNullOrWhiteSpace(cta.Purpose) ? "" : $" ({cta.Purpose})")
                + "; code attaches its address.");
        }

        return new(
            Ad,
            $"You write {count} {(count == 1 ? "graphic" : "graphics")} from the long-form piece below and its brief, in graphics, in order. A "
            + "graphic is the brand's card: the mark at its head, the headline and its orange words, the Robot's picture beside a violator with "
            + "its words, the line under them, and the address at its foot. Each graphic makes one point from the piece, a different one from "
            + "every other graphic. For each graphic:\n" + string.Join("\n", parts) + "\n"
            + "Lay each graphic's drawn words out with fit_graphic, which draws them at every size the graphic's places take it at; words it "
            + "refuses must be cut until they fit. Measure each caption and ad word with measure_words.\n" + facts.LinkRule + "\n\n"
            + TextRules(ragOwnerWorkspace),
            Plugins(KernelPluginFactory.CreateFromObject(brief, BriefTools.PluginName), Only(KernelPluginFactory.CreateFromObject(channel, ChannelTools.PluginName), "fit_graphic", "measure_words")),
            "The graphics.",
            RepurposingSchemas.Graphics(facts.Pieces),
            rounds);
    }

    public static AgentSpec CarouselSpec(BriefTools brief, ChannelTools channel, int count, bool ragOwnerWorkspace, int rounds = WritingRounds) => new(
        Carousel,
        $"You write {count} structured {(count == 1 ? "carousel" : "carousels")} from the long-form piece below and its brief, in carousels, in "
        + $"order. Each is a title and {RepurposingOutputLimits.MinSlides} to {RepurposingOutputLimits.MaxSlides} slides carrying a distinct point. "
        + $"Every slide MUST set layoutType (one of: {string.Join(", ", CarouselLayoutTypes.All)}), a concise heading (at most {CarouselBlueprintLimits.CoverHeadlineMaxChars} characters), "
        + "a tight body of one to three short sentences, and a non-empty accessible altText (at most 250 characters). "
        + "Use layoutType 'cover' on slide 1, 'cta' on the final slide, and choose 'stat_callout', 'comparison', 'bullet_list', or 'quote' on interior slides. "
        + "Lay each carousel's slides out with fit_slides; a slide it lists as too full must be cut until none is.\n\n" + TextRules(ragOwnerWorkspace),
        Plugins(KernelPluginFactory.CreateFromObject(brief, BriefTools.PluginName), Only(KernelPluginFactory.CreateFromObject(channel, ChannelTools.PluginName), "fit_slides")),
        "The carousels.",
        RepurposingSchemas.Carousels(count),
        rounds);

    public static AgentSpec ScriptSpec(BriefTools brief, ChannelTools channel, int count, bool ragOwnerWorkspace, int rounds = WritingRounds) => new(
        Script,
        $"You write {count} talking-head {(count == 1 ? "script" : "scripts")} for vertical Shorts from the brief below, for the author to "
        + "record, in scripts, in order, each on a different point. hook: what is said in the first five seconds, the reason to keep watching. "
        + "beats: 2 to 8, each what is said and the B-roll shown meanwhile. close: one line that sends the viewer to the long-form piece, in "
        + $"words, with no address. All of each script spoken in {RepurposingOutputLimits.MaxSpokenSeconds} seconds or less; time it with "
        + "script_seconds.\n\n" + TextRules(ragOwnerWorkspace),
        Plugins(KernelPluginFactory.CreateFromObject(brief, BriefTools.PluginName), Only(KernelPluginFactory.CreateFromObject(channel, ChannelTools.PluginName), "script_seconds")),
        "The scripts.",
        RepurposingSchemas.Scripts(count),
        rounds);

    public static AgentSpec ShortsSpec(BriefTools brief, TranscriptTools transcript, PieceFacts facts, bool ragOwnerWorkspace, int rounds = WritingRounds)
    {
        var (min, max) = facts.Pieces.ShortsWanted;
        var places = facts.Pieces.PlacesOf(AgentRunPieceKinds.ShortVideo).Select(AgentRunPlaces.NameOf).ToList();
        return new(
            Shorts,
            $"You choose the Shorts this run cuts from the workspace's video, from the brief and the video's transcript below, whose lines are "
            + $"numbered segments with their times. Choose {(min == max ? $"exactly {min}" : $"{min} to {max}")} moments "
            + "that each stand on their own as a vertical Short for someone who has not seen the video: one complete thought that makes one of "
            + "the brief's points, opening on a line that gives the viewer a reason to stay. Each Short is a run of whole segments, "
            + $"firstSegment to lastSegment, and runs {RepurposingOutputLimits.MaxShortSeconds} seconds or less: time each one with "
            + "cut_seconds. Code cuts the video from those segments; you write no times. Read segments with read_segments and find where a "
            + $"phrase is said with find_in_transcript. title: what the Short is called, at most {RepurposingOutputLimits.MaxShortTitleCharacters} "
            + "characters. caption: one or two sentences shown with it, at most "
            + $"{RepurposingOutputLimits.MaxShortCaptionCharacters} characters, with no link and no hashtag. One title and caption go with the Short "
            + $"to each of {string.Join(", ", places)}.\n\n" + TextRules(ragOwnerWorkspace),
            Plugins(Only(KernelPluginFactory.CreateFromObject(brief, BriefTools.PluginName), "check_figures"), KernelPluginFactory.CreateFromObject(transcript, TranscriptTools.PluginName)),
            "The Shorts.",
            RepurposingSchemas.Shorts(min, max),
            rounds);
    }

    public static AgentSpec ChannelQaSpec(QaTools qa) => new(
        ChannelQa,
        "The run's pieces were checked by code and broke the rules listed below. You do not decide whether anything passes; code does, again, "
        + "after the revisions. For each agent with a violation, write the revision it must make: which words to change and what to, specific "
        + "enough to do in one pass, and nothing it was not failed for. Read an output with read_output when you need the words around a "
        + "violation. One revision per agent, under its agent name.",
        Plugins(KernelPluginFactory.CreateFromObject(qa, QaTools.PluginName)),
        "The revisions, one per agent with a violation.",
        RepurposingSchemas.QaInstructions,
        WritingRounds);

    /// <summary>A writer's spec by name, for a revision: the same instructions and tools, two rounds. The Shorts agent needs the transcript's tools.</summary>
    public static AgentSpec WriterSpec(
        string agent, BriefTools brief, CtaTools ctas, ChannelTools channel, TranscriptTools? transcript, PieceFacts facts, bool ragOwnerWorkspace, int rounds) => agent switch
    {
        Article => ArticleSpec(brief, ctas, ragOwnerWorkspace, rounds),
        TextPost => TextPostSpec(brief, channel, facts, ragOwnerWorkspace, rounds),
        Ad => AdSpec(brief, channel, facts, ragOwnerWorkspace, rounds),
        Carousel => CarouselSpec(brief, channel, facts.Pieces.CountOf(AgentRunPieceKinds.Carousel), ragOwnerWorkspace, rounds),
        Script => ScriptSpec(brief, channel, facts.Pieces.CountOf(AgentRunPieceKinds.VideoScript), ragOwnerWorkspace, rounds),
        Shorts => ShortsSpec(brief, transcript ?? throw new ArgumentNullException(nameof(transcript), "The Shorts agent revises from the transcript."), facts, ragOwnerWorkspace, rounds),
        _ => throw new ArgumentOutOfRangeException(nameof(agent), agent, "Not a writer."),
    };

    private static IReadOnlyList<KernelPlugin> Plugins(params KernelPlugin?[] plugins) => plugins.Where(p => p is not null).Select(p => p!).ToList();

    /// <summary>A plugin cut down to the named functions, so an agent is offered only the measure it needs.</summary>
    private static KernelPlugin Only(KernelPlugin plugin, params string[] functions) =>
        KernelPluginFactory.CreateFromFunctions(plugin.Name, functions.Select(name => plugin[name]));
}

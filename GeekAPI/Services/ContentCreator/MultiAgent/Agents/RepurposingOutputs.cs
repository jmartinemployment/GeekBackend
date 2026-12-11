using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using GeekAPI.Services.Workflow.Providers;
using GeekAPI.Services.Workflow.Domain.Entities;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Models.ContentCreator.MultiAgent;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

// What each agent hands in, as code reads it. The schemas below are what the model is held to; the records are what code keeps.
// None of them carries a link: an article's CTA is chosen by id and its address is attached by code, and a short piece's link (the
// page it points to, or an ad's CTA) is set by code on its draft at planner insertion, kept apart from its words (plans/screens.md,
// Stage 2 item 4).

/// <summary>A quote from a crawled page that the RAG library confirmed is on that page in that run.</summary>
public sealed record BriefCitation(string Id, string RunId, string PageId, string Url, string Quote);

/// <summary>A line from the workspace's own source worth quoting; times are set for a video's transcript only.</summary>
public sealed record QuotableMoment(string Quote, int? StartMs, int? EndMs);

/// <summary>
/// The brief as a brief agent hands it in: its citations by id only. Code writes each citation from the RAG tools' ledger, so a model
/// can neither invent one nor change its words.
/// </summary>
public sealed record BriefDraft(
    string Angle,
    string Audience,
    IReadOnlyList<string> KeyPoints,
    IReadOnlyList<string> CitationIds,
    IReadOnlyList<QuotableMoment> QuotableMoments);

/// <summary>What every later agent writes from: the angle, who it is for, the points, and the evidence. Written by code from a <see cref="BriefDraft"/>.</summary>
public sealed record ContentBrief(
    string Angle,
    string Audience,
    IReadOnlyList<string> KeyPoints,
    IReadOnlyList<BriefCitation> Citations,
    IReadOnlyList<QuotableMoment> QuotableMoments);

/// <summary>The long-form article: a lede and its sections, and the CTA from the workspace's library it closes on.</summary>
public sealed record ArticleOutput(Section Lede, IReadOnlyList<Section> Sections, string? CtaId)
{
    [JsonIgnore]
    public ContentDocument Document => new(Lede, Sections);
}

/// <summary>
/// A CTA as the run froze it: the one an article closes on, as it was when the run passed, or the one the ads point to, as it was at
/// ingestion, so a later edit of the library does not change a finished piece. <see cref="Purpose"/> is kept for the ads' writer.
/// </summary>
public sealed record ChosenCta(string Id, string Label, string TargetUrl, string? Purpose = null);

/// <summary>A text post's LinkedIn version: its words, and its tags kept apart from them.</summary>
public sealed record LinkedInPostOutput(string Text, IReadOnlyList<string> Hashtags);

/// <summary>A text post's Facebook version: plain words, no tags.</summary>
public sealed record FacebookPostOutput(string Text);

/// <summary>One text post: a version for each ticked place that takes it, LinkedIn's and Facebook's. A place not ticked has none.</summary>
public sealed record TextPostOutput(
    [property: JsonPropertyName("linkedin")] LinkedInPostOutput? LinkedIn,
    [property: JsonPropertyName("facebook")] FacebookPostOutput? Facebook);

/// <summary>The text posts a run makes, in order.</summary>
public sealed record TextPostsOutput(IReadOnlyList<TextPostOutput> Posts);

/// <summary>A graphic's caption on each ticked social place. Instagram's points to the link in the bio, since Instagram links no caption.</summary>
public sealed record GraphicCaptions(
    [property: JsonPropertyName("linkedin")] string? LinkedIn,
    [property: JsonPropertyName("facebook")] string? Facebook,
    [property: JsonPropertyName("instagram")] string? Instagram);

/// <summary>A Meta ad's words: the primary text over the picture and the headline under it.</summary>
public sealed record MetaAdWords(string PrimaryText, string Headline);

/// <summary>A Google display ad's words: the headline, the long headline and the description.</summary>
public sealed record GoogleAdWords(string Headline, string LongHeadline, string Description);

/// <summary>A graphic's ad words on each ticked ad place.</summary>
public sealed record GraphicAdWords(
    [property: JsonPropertyName("meta_ads")] MetaAdWords? MetaAds,
    [property: JsonPropertyName("google_ads")] GoogleAdWords? GoogleAds);

/// <summary>
/// One graphic: the words drawn on it (the headline with its orange words, the line under the picture, the violator's words, none on a
/// check mark), the prompt its picture is made from with the Robot, a caption for each ticked social place, and ad words for each ticked
/// ad place. <see cref="Violator"/> is code's: the shape the graphic takes its turn at (<see cref="GeekAPI.Services.Social.Graphics.SocialGraphicRenderer.ViolatorAfter"/>),
/// set when the graphic is handed in; the agent writes its words for it.
/// </summary>
public sealed record GraphicOutput(
    string Headline,
    string OrangeWords,
    string Line,
    string? Violator,
    string? ViolatorWords,
    string PicturePrompt,
    GraphicCaptions? Captions,
    GraphicAdWords? Ads);

/// <summary>The graphics a run makes, in order.</summary>
public sealed record GraphicsOutput(IReadOnlyList<GraphicOutput> Graphics);

public sealed record CarouselSlide(
    string Heading,
    string Body,
    string? LayoutType = null,
    string? AltText = null,
    IReadOnlyList<string>? Bullets = null,
    string? StatValue = null,
    string? StatLabel = null,
    string? QuoteAttribution = null,
    string? CtaLabel = null);

public sealed record CarouselOutput(string Title, IReadOnlyList<CarouselSlide> Slides);

/// <summary>The carousels a run makes, in order, each its own PDF.</summary>
public sealed record CarouselsOutput(IReadOnlyList<CarouselOutput> Carousels);

public sealed record ScriptBeat(string Spoken, string BRoll);

/// <summary>A talking-head script: a hook for the first five seconds, the beats, and the close.</summary>
public sealed record ScriptOutput(string Hook, IReadOnlyList<ScriptBeat> Beats, string Close)
{
    [JsonIgnore]
    public string SpokenText => string.Join(" ", new[] { Hook }.Concat(Beats.Select(b => b.Spoken)).Append(Close));
}

/// <summary>The video scripts a run writes, in order.</summary>
public sealed record ScriptsOutput(IReadOnlyList<ScriptOutput> Scripts);

/// <summary>
/// One Short to cut from the workspace's video: whole transcript segments, <see cref="FirstSegment"/> to <see cref="LastSegment"/>, and what
/// it is called and says. The model names segments only; code reads the times off the transcript and the media server cuts them.
/// </summary>
public sealed record ShortCut(int FirstSegment, int LastSegment, string Title, string Caption);

/// <summary>The Shorts a video run cuts, in order: the <c>ffmpeg_cut_manifest</c>.</summary>
public sealed record ShortsOutput(IReadOnlyList<ShortCut> Cuts);

public sealed record RevisionInstruction(string Agent, string Instructions);

public sealed record QaInstructionsOutput(IReadOnlyList<RevisionInstruction> Revisions);

/// <summary>The orchestrator's last word on a phase. Code still checks the phase holds what it needs.</summary>
public sealed record PhaseDoneOutput(string Note);

/// <summary>The JSON Schemas the agents are held to, and the one way each output is read.</summary>
public static class RepurposingSchemas
{
    private static readonly JsonSerializerOptions Read = new(JsonSerializerDefaults.Web);

    private static JsonObject Str(int? minLength = 1, int? maxLength = null)
    {
        var node = new JsonObject { ["type"] = "string" };
        if (minLength is { } min) node["minLength"] = min;
        if (maxLength is { } max) node["maxLength"] = max;
        return node;
    }

    private static JsonObject Arr(JsonNode items, int? minItems = null, int? maxItems = null)
    {
        var node = new JsonObject { ["type"] = "array", ["items"] = items };
        if (minItems is { } min) node["minItems"] = min;
        if (maxItems is { } max) node["maxItems"] = max;
        return node;
    }

    private static JsonObject Obj(params (string Name, JsonNode Schema)[] properties)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var (name, schema) in properties)
        {
            props[name] = schema;
            required.Add(name);
        }
        return new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = required, ["additionalProperties"] = false };
    }

    private static JsonObject Nullable(JsonObject schema)
    {
        schema["type"] = new JsonArray { schema["type"]!.GetValue<string>(), "null" };
        return schema;
    }

    public static string Brief { get; } = Obj(
        ("angle", Str(maxLength: 300)),
        ("audience", Str(maxLength: 300)),
        ("keyPoints", Arr(Str(maxLength: 400), 3, 8)),
        ("citationIds", Arr(Str(maxLength: 16), 0, 12)),
        ("quotableMoments", Arr(Obj(("quote", Str(maxLength: 600)), ("startMs", Nullable(new JsonObject { ["type"] = "integer" })), ("endMs", Nullable(new JsonObject { ["type"] = "integer" }))), 0, 12))
    ).ToJsonString();

    /// <summary>The article: the house section schema (no links, no ids), a lede and sections of it, and the chosen CTA's id.</summary>
    public static string Article { get; } = BuildArticle();

    private static string BuildArticle()
    {
        var section = JsonNode.Parse(ContentSectionJsonSchema.SectionSchema)!["$defs"]!["section"]!.DeepClone();
        var root = Obj(
            ("lede", new JsonObject { ["$ref"] = "#/$defs/section" }),
            ("sections", Arr(new JsonObject { ["$ref"] = "#/$defs/section" }, 3, 12)),
            ("ctaId", Nullable(Str())));
        root["$defs"] = new JsonObject { ["section"] = section };
        return root.ToJsonString();
    }

    private static JsonObject LinkedInVersion() => Obj(
        ("text", Str(maxLength: RepurposingOutputLimits.MaxPostCharacters)),
        ("hashtags", Arr(new JsonObject { ["type"] = "string", ["pattern"] = "^[A-Za-z][A-Za-z0-9]{1,39}$" }, GeekApplication.Models.Publishing.PostHashtags.MinCount, GeekApplication.Models.Publishing.PostHashtags.MaxCount)));

    private static JsonObject OneCarousel()
    {
        var layoutTypes = new JsonArray();
        foreach (var layout in CarouselLayoutTypes.All) layoutTypes.Add(layout);

        return Obj(
            ("title", Str(maxLength: 120)),
            ("slides", Arr(Obj(
                ("layoutType", new JsonObject { ["type"] = "string", ["enum"] = layoutTypes }),
                ("heading", Str(maxLength: CarouselBlueprintLimits.CoverHeadlineMaxChars)),
                ("body", Str(maxLength: 400)),
                ("altText", Str(minLength: 1, maxLength: CarouselBlueprintLimits.AltTextMaxChars))),
                RepurposingOutputLimits.MinSlides, RepurposingOutputLimits.MaxSlides)));
    }

    private static JsonObject OneScript() => Obj(
        ("hook", Str(maxLength: 200)),
        ("beats", Arr(Obj(("spoken", Str(maxLength: 400)), ("bRoll", Str(maxLength: 200))), 2, 8)),
        ("close", Str(maxLength: 200)));

    /// <summary>
    /// The text posts of one run: exactly its count, each with one version for each ticked place that takes a text post, all required.
    /// The static schemas are the pieces each run's schema is built from (plans/screens.md, Stage 2 item 2).
    /// </summary>
    public static string TextPosts(RunPieces pieces)
    {
        var places = pieces.PlacesOf(AgentRunPieceKinds.TextPost);
        var versions = new List<(string, JsonNode)>();
        if (places.Contains(AgentRunPlaces.LinkedIn)) versions.Add((AgentRunPlaces.LinkedIn, LinkedInVersion()));
        if (places.Contains(AgentRunPlaces.Facebook)) versions.Add((AgentRunPlaces.Facebook, Obj(("text", Str()))));
        var count = pieces.CountOf(AgentRunPieceKinds.TextPost);
        return Obj(("posts", Arr(Obj(versions.ToArray()), count, count))).ToJsonString();
    }

    /// <summary>
    /// The graphics of one run: exactly its count, each with its drawn words, its picture's prompt, a caption for each ticked social place
    /// and ad words for each ticked ad place, all required. The violator's words may be null: a check mark carries none.
    /// </summary>
    public static string Graphics(RunPieces pieces)
    {
        var parts = new List<(string, JsonNode)>
        {
            ("headline", Str(maxLength: 60)),
            ("orangeWords", Str(maxLength: 60)),
            ("line", Str(maxLength: 220)),
            ("violatorWords", Nullable(Str(maxLength: 40))),
            ("picturePrompt", Str(maxLength: 1200)),
        };
        var social = pieces.GraphicSocialPlaces;
        if (social.Count > 0)
            parts.Add(("captions", Obj(social.Select(place => (place, (JsonNode)Str(maxLength: RepurposingOutputLimits.CaptionLimit(place)))).ToArray())));
        var ads = pieces.GraphicAdPlaces;
        if (ads.Count > 0)
        {
            parts.Add(("ads", Obj(ads.Select(place => (place, (JsonNode)(place == AgentRunPlaces.MetaAds
                ? Obj(("primaryText", Str()), ("headline", Str()))
                : Obj(("headline", Str()), ("longHeadline", Str()), ("description", Str()))))).ToArray())));
        }
        var count = pieces.CountOf(AgentRunPieceKinds.Graphic);
        return Obj(("graphics", Arr(Obj(parts.ToArray()), count, count))).ToJsonString();
    }

    public static string Carousels(int count) => Obj(("carousels", Arr(OneCarousel(), count, count))).ToJsonString();

    public static string Scripts(int count) => Obj(("scripts", Arr(OneScript(), count, count))).ToJsonString();

    /// <summary>The Shorts of one run: the number asked, or 3 to 5 for a run written before the count was asked.</summary>
    public static string Shorts(int min, int max) => Obj(
        ("cuts", Arr(Obj(
            ("firstSegment", new JsonObject { ["type"] = "integer", ["minimum"] = 0 }),
            ("lastSegment", new JsonObject { ["type"] = "integer", ["minimum"] = 0 }),
            ("title", Str(maxLength: RepurposingOutputLimits.MaxShortTitleCharacters)),
            ("caption", Str(maxLength: RepurposingOutputLimits.MaxShortCaptionCharacters))), min, max))
    ).ToJsonString();

    public static string QaInstructions { get; } = Obj(
        ("revisions", Arr(Obj(("agent", Str(maxLength: 48)), ("instructions", Str(maxLength: 2000))), 1, 6))
    ).ToJsonString();

    public static string PhaseDone { get; } = Obj(("note", Str(maxLength: 500))).ToJsonString();

    /// <summary>An output as its record, or a <see cref="RepurposeStepException"/> naming why it cannot be read.</summary>
    public static T Parse<T>(JsonElement output, string agent)
    {
        if (typeof(T) == typeof(ArticleOutput)) return (T)(object)ParseArticle(output, agent);
        try
        {
            return output.Deserialize<T>(Read) ?? throw new RepurposeStepException($"{agent} handed in nothing.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            throw new RepurposeStepException($"{agent}'s answer does not have the shape it was asked for: {ex.Message}", inner: ex);
        }
    }

    /// <summary>
    /// The article, each section read by the house parser (<see cref="LlmResponseJsonParser.ParseSection"/>): a link, bold or italic the
    /// model set is dropped, and stray markup in any text fails the reply. The lede and every section are top-level, so each is an h2.
    /// </summary>
    private static ArticleOutput ParseArticle(JsonElement output, string agent)
    {
        try
        {
            if (output.ValueKind != JsonValueKind.Object
                || !output.TryGetProperty("lede", out var lede)
                || !output.TryGetProperty("sections", out var sections) || sections.ValueKind != JsonValueKind.Array)
                throw new RepurposeStepException($"{agent}'s article has no lede or no sections.");
            var ctaId = output.TryGetProperty("ctaId", out var cta) && cta.ValueKind == JsonValueKind.String ? cta.GetString() : null;
            return new ArticleOutput(
                LlmResponseJsonParser.ParseSection(lede.GetRawText(), "h2", $"{agent} lede"),
                sections.EnumerateArray().Select((s, i) => LlmResponseJsonParser.ParseSection(s.GetRawText(), "h2", $"{agent} section {i + 1}")).ToList(),
                string.IsNullOrWhiteSpace(ctaId) ? null : ctaId.Trim());
        }
        catch (ContentGenerationException ex)
        {
            throw new RepurposeStepException($"{agent}'s article cannot be used: {ex.Message}", inner: ex);
        }
    }
}

/// <summary>The measured limits the judge holds every output to (plan, "The pass/fail judge").</summary>
public static class RepurposingOutputLimits
{
    public const int MaxPostCharacters = 2900;
    public const int MinSlides = 6;
    public const int MaxSlides = 12;
    public const int MaxSpokenSeconds = 60;
    public const double WordsPerSecond = 2.5;
    public const int MinArticleSections = 3;

    /// <summary>A video run's Shorts: 3 to 5, each 60 seconds or less, with a YouTube-length title and a short caption.</summary>
    public const int MinShorts = 3;
    public const int MaxShorts = 5;
    public const int MaxShortSeconds = 60;
    public const int MaxShortTitleCharacters = 100;
    public const int MaxShortCaptionCharacters = 500;

    /// <summary>An Instagram caption's limit; Instagram links no caption, so it holds no link either.</summary>
    public const int MaxInstagramCaptionCharacters = 2200;

    /// <summary>Meta's recommended lengths for an ad's primary text and its headline (Meta Ads Guide, image ads in Feed).</summary>
    public const int MaxMetaPrimaryTextCharacters = 125;
    public const int MaxMetaHeadlineCharacters = 40;

    /// <summary>A Google responsive display ad's limits: its headline, long headline and description.</summary>
    public const int MaxGoogleHeadlineCharacters = 30;
    public const int MaxGoogleLongHeadlineCharacters = 90;
    public const int MaxGoogleDescriptionCharacters = 90;

    /// <summary>A graphic's caption limit on a social place: LinkedIn's post limit, Instagram's caption limit, and none set for Facebook.</summary>
    public static int? CaptionLimit(string place) => place switch
    {
        AgentRunPlaces.LinkedIn => MaxPostCharacters,
        AgentRunPlaces.Instagram => MaxInstagramCaptionCharacters,
        _ => null,
    };
}

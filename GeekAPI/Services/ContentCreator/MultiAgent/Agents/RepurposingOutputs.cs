using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using GeekAPI.Services.Workflow.Providers;
using GeekAPI.Services.Workflow.Domain.Entities;
using GeekAPI.Services.Workflow.Services;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

// What each agent hands in, as code reads it. The schemas below are what the model is held to; the records are what code keeps.
// None of them carries a link: an article's CTA is chosen by id and its address is attached by code, and a short piece's link to
// its long-form piece is attached when it is scheduled (plan, "Text rules").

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

/// <summary>The CTA an article closes on, as it was when the run passed: frozen, so a later edit of the library does not change a finished article.</summary>
public sealed record ChosenCta(string Id, string Label, string TargetUrl);

public sealed record LinkedInPostOutput(string Text, IReadOnlyList<string> Hashtags);

public sealed record CarouselSlide(string Heading, string Body);

public sealed record CarouselOutput(string Title, IReadOnlyList<CarouselSlide> Slides);

public sealed record ScriptBeat(string Spoken, string BRoll);

/// <summary>A talking-head script: a hook for the first five seconds, the beats, and the close.</summary>
public sealed record ScriptOutput(string Hook, IReadOnlyList<ScriptBeat> Beats, string Close)
{
    [JsonIgnore]
    public string SpokenText => string.Join(" ", new[] { Hook }.Concat(Beats.Select(b => b.Spoken)).Append(Close));
}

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

    public static string Post { get; } = Obj(
        ("text", Str(maxLength: RepurposingOutputLimits.MaxPostCharacters)),
        ("hashtags", Arr(new JsonObject { ["type"] = "string", ["pattern"] = "^[A-Za-z][A-Za-z0-9]{1,39}$" }, GeekApplication.Models.Publishing.PostHashtags.MinCount, GeekApplication.Models.Publishing.PostHashtags.MaxCount))
    ).ToJsonString();

    public static string Carousel { get; } = Obj(
        ("title", Str(maxLength: 120)),
        ("slides", Arr(Obj(("heading", Str(maxLength: 90)), ("body", Str(maxLength: 400))), RepurposingOutputLimits.MinSlides, RepurposingOutputLimits.MaxSlides))
    ).ToJsonString();

    public static string Script { get; } = Obj(
        ("hook", Str(maxLength: 200)),
        ("beats", Arr(Obj(("spoken", Str(maxLength: 400)), ("bRoll", Str(maxLength: 200))), 2, 8)),
        ("close", Str(maxLength: 200))
    ).ToJsonString();

    public static string Shorts { get; } = Obj(
        ("cuts", Arr(Obj(
            ("firstSegment", new JsonObject { ["type"] = "integer", ["minimum"] = 0 }),
            ("lastSegment", new JsonObject { ["type"] = "integer", ["minimum"] = 0 }),
            ("title", Str(maxLength: RepurposingOutputLimits.MaxShortTitleCharacters)),
            ("caption", Str(maxLength: RepurposingOutputLimits.MaxShortCaptionCharacters))), RepurposingOutputLimits.MinShorts, RepurposingOutputLimits.MaxShorts))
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
}

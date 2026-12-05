using System.Text.Json;
using System.Text.Json.Serialization;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

/// <summary>
/// A run's outputs while a phase runs: what earlier phases stored on the workflow, and what this phase's agents hand in. Delegations
/// run side by side, so every read and write is under one lock. A phase's outputs are written to the workflow once, when it ends;
/// a phase that fails or is interrupted leaves the stored outputs as the previous phase wrote them. Each short kind is a list, as many
/// as the run was asked for; a run stored before the lists (one post, one carousel, one script) reads as one of each.
/// </summary>
public sealed class RepurposeOutputs
{
    public const string BriefKind = "brief";
    public const string ArticleKind = "article";
    public const string TextPostsKind = "text_posts";
    public const string GraphicsKind = "graphics";
    public const string CarouselsKind = "carousels";
    public const string ScriptsKind = "scripts";
    public const string ShortsKind = "shorts";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private ContentBrief? _brief;
    private StartingPage? _page;
    private ArticleOutput? _article;
    private ChosenCta? _cta;
    private IReadOnlyList<TextPostOutput>? _textPosts;
    private IReadOnlyList<GraphicOutput>? _graphics;
    private IReadOnlyList<CarouselOutput>? _carousels;
    private IReadOnlyList<ScriptOutput>? _scripts;
    private Transcript? _transcript;
    private ShortsOutput? _shorts;
    private string? _projectBriefJson;
    private string? _link;
    private IReadOnlyList<string>? _violators;
    private ChosenCta? _adsCta;
    private RunBrand? _brand;

    public ContentBrief? Brief { get { lock (_gate) return _brief; } set { lock (_gate) _brief = value; } }

    /// <summary>The published page a project run starts from, as it read at ingestion: every later phase writes from and judges against this copy.</summary>
    public StartingPage? Page { get { lock (_gate) return _page; } set { lock (_gate) _page = value; } }
    public ArticleOutput? Article { get { lock (_gate) return _article; } set { lock (_gate) _article = value; } }
    public ChosenCta? Cta { get { lock (_gate) return _cta; } set { lock (_gate) _cta = value; } }
    public IReadOnlyList<TextPostOutput>? TextPosts { get { lock (_gate) return _textPosts; } set { lock (_gate) _textPosts = value; } }
    public IReadOnlyList<GraphicOutput>? Graphics { get { lock (_gate) return _graphics; } set { lock (_gate) _graphics = value; } }
    public IReadOnlyList<CarouselOutput>? Carousels { get { lock (_gate) return _carousels; } set { lock (_gate) _carousels = value; } }
    public IReadOnlyList<ScriptOutput>? Scripts { get { lock (_gate) return _scripts; } set { lock (_gate) _scripts = value; } }

    /// <summary>A video run's transcript, as it read at ingestion: every later phase writes from, judges against and cuts by this copy.</summary>
    public Transcript? Transcript { get { lock (_gate) return _transcript; } set { lock (_gate) _transcript = value; } }
    public ShortsOutput? Shorts { get { lock (_gate) return _shorts; } set { lock (_gate) _shorts = value; } }

    /// <summary>A project run's Content Creator brief, as it read at ingestion: every later phase's writers are shown this copy.</summary>
    public string? ProjectBriefJson { get { lock (_gate) return _projectBriefJson; } set { lock (_gate) _projectBriefJson = value; } }

    /// <summary>
    /// The address the run's text posts and social graphics link to, found at ingestion (the page the run starts from, or the one picked
    /// under "Short pieces link to"); null when the run has none, which each of its pieces then says.
    /// </summary>
    public string? Link { get { lock (_gate) return _link; } set { lock (_gate) _link = value; } }

    /// <summary>Each graphic's violator, in order, chosen by code at ingestion from where the workspace's last graphic left off.</summary>
    public IReadOnlyList<string>? Violators { get { lock (_gate) return _violators; } set { lock (_gate) _violators = value; } }

    /// <summary>The CTA the run's ads point to, as the library held it at ingestion: frozen, as the article's is.</summary>
    public ChosenCta? AdsCta { get { lock (_gate) return _adsCta; } set { lock (_gate) _adsCta = value; } }

    /// <summary>Whose mark the run's graphics carry: its project, or Geek @ Your Spot's own for the RAG owner's runs from text or a video.</summary>
    public RunBrand? Brand { get { lock (_gate) return _brand; } set { lock (_gate) _brand = value; } }

    /// <summary>The kinds this run holds, in the order they are made.</summary>
    public IReadOnlyList<string> Kinds
    {
        get
        {
            lock (_gate)
            {
                var kinds = new List<string>();
                if (_brief is not null) kinds.Add(BriefKind);
                if (_article is not null) kinds.Add(ArticleKind);
                if (_textPosts is not null) kinds.Add(TextPostsKind);
                if (_graphics is not null) kinds.Add(GraphicsKind);
                if (_carousels is not null) kinds.Add(CarouselsKind);
                if (_scripts is not null) kinds.Add(ScriptsKind);
                if (_shorts is not null) kinds.Add(ShortsKind);
                return kinds;
            }
        }
    }

    /// <summary>One output as JSON, or null when the run has none of that kind.</summary>
    public string? Read(string kind)
    {
        lock (_gate)
        {
            return kind switch
            {
                BriefKind when _brief is not null => JsonSerializer.Serialize(_brief, Web),
                ArticleKind when _article is not null => JsonSerializer.Serialize(_article, LlmResponseJsonParser.SectionJsonOptions),
                TextPostsKind when _textPosts is not null => JsonSerializer.Serialize(new TextPostsOutput(_textPosts), Web),
                GraphicsKind when _graphics is not null => JsonSerializer.Serialize(new GraphicsOutput(_graphics), Web),
                CarouselsKind when _carousels is not null => JsonSerializer.Serialize(new CarouselsOutput(_carousels), Web),
                ScriptsKind when _scripts is not null => JsonSerializer.Serialize(new ScriptsOutput(_scripts), Web),
                ShortsKind when _shorts is not null => JsonSerializer.Serialize(_shorts, Web),
                _ => null,
            };
        }
    }

    /// <summary>
    /// The brief, the page or the transcript a run starts from, a project run's Content Creator brief, and what code found for the run's
    /// short pieces at ingestion (their link, their violators, the ads' CTA and whose mark they carry), as <c>content_brief</c> stores them.
    /// </summary>
    public JsonElement BriefJson()
    {
        lock (_gate)
        {
            return JsonSerializer.SerializeToElement(
                new StoredBrief(_brief ?? throw new InvalidOperationException("The run has no brief to store."), _page, _transcript, _projectBriefJson,
                    _link, _violators, _adsCta, _brand), Web);
        }
    }

    /// <summary>The article (with its frozen CTA once it has passed), the text posts, the graphics and the carousels, as <c>editorial_outputs</c> stores them.</summary>
    public JsonElement EditorialJson()
    {
        lock (_gate)
        {
            return JsonSerializer.SerializeToElement(new StoredEditorial(_article, _cta, _textPosts, _graphics, _carousels), LlmResponseJsonParser.SectionJsonOptions);
        }
    }

    /// <summary>The scripts, and a video run's Shorts, as <c>video_outputs</c> stores them.</summary>
    public JsonElement VideoJson()
    {
        lock (_gate)
        {
            return JsonSerializer.SerializeToElement(new StoredVideo(_scripts, _shorts), Web);
        }
    }

    /// <summary>
    /// What a workflow has stored, read back for the next phase. A stored output that cannot be read fails the step, never reads as
    /// absent. A run stored before the lists keeps one post (LinkedIn's), one carousel and one script, and reads as one of each.
    /// </summary>
    public static RepurposeOutputs From(AgentRun workflow)
    {
        var outputs = new RepurposeOutputs();
        try
        {
            if (workflow.ContentBrief is { ValueKind: JsonValueKind.Object } brief && brief.Deserialize<StoredBrief>(Web) is { } storedBrief)
            {
                outputs.Brief = storedBrief.Brief;
                outputs.Page = storedBrief.Page;
                outputs.Transcript = storedBrief.Transcript;
                outputs.ProjectBriefJson = storedBrief.ProjectBriefJson;
                outputs.Link = storedBrief.Link;
                outputs.Violators = storedBrief.Violators;
                outputs.AdsCta = storedBrief.AdsCta;
                outputs.Brand = storedBrief.Brand;
            }
            if (workflow.EditorialOutputs is { ValueKind: JsonValueKind.Object } editorial
                && editorial.Deserialize<StoredEditorial>(LlmResponseJsonParser.SectionJsonOptions) is { } stored)
            {
                outputs.Article = stored.Article;
                outputs.Cta = stored.Cta;
                outputs.TextPosts = stored.TextPosts ?? (stored.Post is { } post ? [new TextPostOutput(post, null)] : null);
                outputs.Graphics = stored.Graphics;
                outputs.Carousels = stored.Carousels ?? (stored.Carousel is { } carousel ? [carousel] : null);
            }
            if (workflow.VideoOutputs is { ValueKind: JsonValueKind.Object } video && video.Deserialize<StoredVideo>(Web) is { } storedVideo)
            {
                outputs.Scripts = storedVideo.Scripts ?? (storedVideo.Script is { } script ? [script] : null);
                outputs.Shorts = storedVideo.Shorts;
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new RepurposeStepException($"Workflow {workflow.Id}'s stored outputs cannot be read: {ex.Message}", inner: ex);
        }

        return outputs;
    }

    private sealed record StoredBrief(
        ContentBrief Brief,
        StartingPage? Page,
        Transcript? Transcript = null,
        string? ProjectBriefJson = null,
        string? Link = null,
        IReadOnlyList<string>? Violators = null,
        ChosenCta? AdsCta = null,
        RunBrand? Brand = null);

    /// <summary>The editorial outputs; <see cref="Post"/> and <see cref="Carousel"/> are how a run stored before the lists kept its one of each, read and never written.</summary>
    private sealed record StoredEditorial(
        ArticleOutput? Article,
        ChosenCta? Cta,
        IReadOnlyList<TextPostOutput>? TextPosts,
        IReadOnlyList<GraphicOutput>? Graphics,
        IReadOnlyList<CarouselOutput>? Carousels,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LinkedInPostOutput? Post = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CarouselOutput? Carousel = null);

    /// <summary>The video outputs; <see cref="Script"/> is how a run stored before the lists kept its one script, read and never written.</summary>
    private sealed record StoredVideo(
        IReadOnlyList<ScriptOutput>? Scripts,
        ShortsOutput? Shorts = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ScriptOutput? Script = null);
}

/// <summary>
/// Whose mark a run's graphics carry: a project's (its id, name and site), or, for the RAG owner's runs from text or a video, Geek @ Your
/// Spot's (no project id). A site with a logo here uses it (<c>SocialGraphicRenderer.LogoOf</c>); any other project's mark is made once.
/// </summary>
public sealed record RunBrand(Guid? ProjectId, string Name, string? SiteUrl);

/// <summary>A published page a run starts from: its title and its text, as Content Creator's own Repurpose reads a page.</summary>
public sealed record StartingPage(Guid PageId, string Title, string Text);

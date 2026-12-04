using System.Text.Json;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

/// <summary>
/// A run's outputs while a phase runs: what earlier phases stored on the workflow, and what this phase's agents hand in. Delegations
/// run side by side, so every read and write is under one lock. A phase's outputs are written to the workflow once, when it ends;
/// a phase that fails or is interrupted leaves the stored outputs as the previous phase wrote them.
/// </summary>
public sealed class RepurposeOutputs
{
    public const string BriefKind = "brief";
    public const string ArticleKind = "article";
    public const string PostKind = "post";
    public const string CarouselKind = "carousel";
    public const string ScriptKind = "script";
    public const string ShortsKind = "shorts";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private ContentBrief? _brief;
    private StartingPage? _page;
    private ArticleOutput? _article;
    private ChosenCta? _cta;
    private LinkedInPostOutput? _post;
    private CarouselOutput? _carousel;
    private ScriptOutput? _script;
    private Transcript? _transcript;
    private ShortsOutput? _shorts;
    private string? _projectBriefJson;

    public ContentBrief? Brief { get { lock (_gate) return _brief; } set { lock (_gate) _brief = value; } }

    /// <summary>The published page a project run starts from, as it read at ingestion: every later phase writes from and judges against this copy.</summary>
    public StartingPage? Page { get { lock (_gate) return _page; } set { lock (_gate) _page = value; } }
    public ArticleOutput? Article { get { lock (_gate) return _article; } set { lock (_gate) _article = value; } }
    public ChosenCta? Cta { get { lock (_gate) return _cta; } set { lock (_gate) _cta = value; } }
    public LinkedInPostOutput? Post { get { lock (_gate) return _post; } set { lock (_gate) _post = value; } }
    public CarouselOutput? Carousel { get { lock (_gate) return _carousel; } set { lock (_gate) _carousel = value; } }
    public ScriptOutput? Script { get { lock (_gate) return _script; } set { lock (_gate) _script = value; } }

    /// <summary>A video run's transcript, as it read at ingestion: every later phase writes from, judges against and cuts by this copy.</summary>
    public Transcript? Transcript { get { lock (_gate) return _transcript; } set { lock (_gate) _transcript = value; } }
    public ShortsOutput? Shorts { get { lock (_gate) return _shorts; } set { lock (_gate) _shorts = value; } }

    /// <summary>A project run's Content Creator brief, as it read at ingestion: every later phase's writers are shown this copy.</summary>
    public string? ProjectBriefJson { get { lock (_gate) return _projectBriefJson; } set { lock (_gate) _projectBriefJson = value; } }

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
                if (_post is not null) kinds.Add(PostKind);
                if (_carousel is not null) kinds.Add(CarouselKind);
                if (_script is not null) kinds.Add(ScriptKind);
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
                PostKind when _post is not null => JsonSerializer.Serialize(_post, Web),
                CarouselKind when _carousel is not null => JsonSerializer.Serialize(_carousel, Web),
                ScriptKind when _script is not null => JsonSerializer.Serialize(_script, Web),
                ShortsKind when _shorts is not null => JsonSerializer.Serialize(_shorts, Web),
                _ => null,
            };
        }
    }

    /// <summary>The brief, the page or the transcript a run starts from, and a project run's Content Creator brief, as <c>content_brief</c> stores them.</summary>
    public JsonElement BriefJson()
    {
        lock (_gate)
        {
            return JsonSerializer.SerializeToElement(
                new StoredBrief(_brief ?? throw new InvalidOperationException("The run has no brief to store."), _page, _transcript, _projectBriefJson), Web);
        }
    }

    /// <summary>The article (with its frozen CTA once it has passed), the post and the carousel, as <c>editorial_outputs</c> stores them.</summary>
    public JsonElement EditorialJson()
    {
        lock (_gate)
        {
            return JsonSerializer.SerializeToElement(new StoredEditorial(_article, _cta, _post, _carousel), LlmResponseJsonParser.SectionJsonOptions);
        }
    }

    /// <summary>The script, or a video run's Shorts, as <c>video_outputs</c> stores them.</summary>
    public JsonElement VideoJson()
    {
        lock (_gate)
        {
            return JsonSerializer.SerializeToElement(new StoredVideo(_script, _shorts), Web);
        }
    }

    /// <summary>What a workflow has stored, read back for the next phase. A stored output that cannot be read fails the step, never reads as absent.</summary>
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
            }
            if (workflow.EditorialOutputs is { ValueKind: JsonValueKind.Object } editorial
                && editorial.Deserialize<StoredEditorial>(LlmResponseJsonParser.SectionJsonOptions) is { } stored)
            {
                outputs.Article = stored.Article;
                outputs.Cta = stored.Cta;
                outputs.Post = stored.Post;
                outputs.Carousel = stored.Carousel;
            }
            if (workflow.VideoOutputs is { ValueKind: JsonValueKind.Object } video && video.Deserialize<StoredVideo>(Web) is { } storedVideo)
            {
                outputs.Script = storedVideo.Script;
                outputs.Shorts = storedVideo.Shorts;
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new RepurposeStepException($"Workflow {workflow.Id}'s stored outputs cannot be read: {ex.Message}", inner: ex);
        }

        return outputs;
    }

    private sealed record StoredBrief(ContentBrief Brief, StartingPage? Page, Transcript? Transcript = null, string? ProjectBriefJson = null);

    private sealed record StoredEditorial(ArticleOutput? Article, ChosenCta? Cta, LinkedInPostOutput? Post, CarouselOutput? Carousel);

    private sealed record StoredVideo(ScriptOutput? Script, ShortsOutput? Shorts = null);
}

/// <summary>A published page a run starts from: its title and its text, as Content Creator's own Repurpose reads a page.</summary>
public sealed record StartingPage(Guid PageId, string Title, string Text);

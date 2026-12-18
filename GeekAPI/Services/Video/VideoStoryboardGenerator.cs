using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.ContentCreator.Generation;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Tools;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Social.Content;
using GeekAPI.Services.Workflow.Domain.Entities;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.Extensions.Logging;

namespace GeekAPI.Services.Video;

/// <summary>
/// Thread-safe, UTC-day rate limiter for demo workspace storyboard generation.
/// Keyed by <c>(workspaceId, utcDate)</c> using <see cref="TimeProvider"/> so daily resets are deterministic.
/// </summary>
public sealed class VideoDemoRateLimiter(TimeProvider? clock = null, int dailyLimit = VideoDemoRateLimiter.DefaultDailyDemoCap)
{
    public const int DefaultDailyDemoCap = 5;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly int _dailyLimit = Math.Max(1, dailyLimit);
    private readonly Lock _gate = new();
    private readonly Dictionary<(Guid WorkspaceId, DateOnly Day), int> _counts = new();

    public int DailyLimit => _dailyLimit;

    public int Remaining(Guid workspaceId)
    {
        var today = CurrentDay();
        lock (_gate)
        {
            var used = _counts.GetValueOrDefault((workspaceId, today));
            return Math.Max(0, _dailyLimit - used);
        }
    }

    public bool IsExceeded(Guid workspaceId)
    {
        var today = CurrentDay();
        lock (_gate)
        {
            return _counts.TryGetValue((workspaceId, today), out var count) && count >= _dailyLimit;
        }
    }

    public bool TryAcquire(Guid workspaceId)
    {
        var today = CurrentDay();
        lock (_gate)
        {
            PruneStaleDays(today);
            var key = (workspaceId, today);
            var current = _counts.GetValueOrDefault(key);
            if (current >= _dailyLimit)
                return false;

            _counts[key] = current + 1;
            return true;
        }
    }

    private DateOnly CurrentDay() => DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);

    private void PruneStaleDays(DateOnly today)
    {
        if (_counts.Count < 64) return;
        foreach (var stale in _counts.Keys.Where(k => k.Day < today).ToList())
            _counts.Remove(stale);
    }
}

/// <summary>
/// Generates grounded 16:9 Long-Form storyboards from crawled <c>/tools/</c> site pages,
/// <see cref="ProjectCorpora.LoadAsync"/> RAG corpora, operator scripts, verified news articles,
/// and uploaded video chapters/transcripts, evaluates <see cref="VideoGuardrailValidator"/> immediately,
/// persists via <see cref="IVideoRepositoryClient"/>, and publishes <c>StoryboardUpdated</c> over SignalR.
/// Fails closed whenever grounded source material cannot be loaded.
/// </summary>
public sealed partial class VideoStoryboardGenerator(
    IVideoRepositoryClient repo,
    VideoGuardrailValidator validator,
    IBrandBrainStore? brandStore = null,
    IGccOwnProjectRepository? ownProjects = null,
    IGeekCrawlerRagClient? rag = null,
    IGccCrawlPageReader? crawlPages = null,
    ISiteCrawls? siteCrawls = null,
    IGccSchemaConstrainedGenerator? schemaGenerator = null,
    IContentProviderFactory? providers = null,
    IWorkspaceStore? workspaces = null,
    RepurposingRagAccess? ragAccess = null,
    VideoLiveEvents? liveEvents = null,
    VideoDemoRateLimiter? rateLimiter = null,
    IGeekCrawlerRunReader? crawlRuns = null,
    SitePages? sitePages = null,
    TimeProvider? clock = null,
    ILogger<VideoStoryboardGenerator>? logger = null,
    IHttpClientFactory? httpClients = null)
{
    public const string SchemaName = "video_storyboard_v1";
    public const int MaxScriptCharacters = 25_000;
    public const int MaxChapters = 100;
    public const int MaxDeterministicSegments = 100;
    public const string DefaultNewsTopic = "ai-news";
    public const int DefaultNewsDays = 7;
    public const int MinNewsDays = 1;
    public const int MaxNewsDays = 30;
    public const int DefaultUploadedVideoDurationMs = 60_000;
    public const string SourceSegmentLayerKind = "source_segment";
    private const int MaxCandidateRuns = 12;
    private const int FallbackBlockBatch = 100;
    private const int MaxFallbackBlockBatches = 2;
    private const int MaxUrlSeeds = 32;
    private const int MaxSourceCharacters = 18_000;
    private const int MaxPassageCharacters = 1_500;
    private const int MaxSupportingPassages = 12;
    private const double WordsPerSecond = 2.4;

    private static readonly string[] UrlSeedSchemes =
    [
        Uri.UriSchemeHttps,
        Uri.UriSchemeHttp,
    ];

    private static readonly string[] CanonicalBrandSlots =
    [
        "logo_light",
        "mascot_front",
        "mascot_left",
        "mascot_right",
        "outro_card",
    ];

    private static readonly string[] MascotSlots =
    [
        "mascot_front",
        "mascot_left",
        "mascot_right",
    ];

    private static readonly JsonSerializerOptions SchemaJsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private readonly VideoDemoRateLimiter _rateLimiter = rateLimiter ?? new VideoDemoRateLimiter(clock ?? TimeProvider.System);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    [GeneratedRegex(@"<\s*/?\s*(?:p|div|span|h[1-6]|ul|ol|li|strong|em|b|i|br|a|script|style|html|body|code|pre)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex HtmlTagPattern();

    [GeneratedRegex(@"(?:^\s{0,3}#{1,6}\s+\S|\*\*[^*\r\n]+\*\*|\[[^\]\r\n]+\]\((?:https?://|mailto:|/)[^\s)]+\))", RegexOptions.Multiline | RegexOptions.CultureInvariant, 250)]
    private static partial Regex MarkdownPattern();

    [GeneratedRegex(@"\n\s*\n+", RegexOptions.CultureInvariant, 250)]
    private static partial Regex ParagraphBreakPattern();

    [GeneratedRegex(@"(?<=[.!?])\s+", RegexOptions.CultureInvariant, 250)]
    private static partial Regex SentenceBoundaryPattern();

    [GeneratedRegex(@"(?<=[A-Za-z0-9])[\u2010\u2011\uFE63\uFF0D](?=[A-Za-z0-9])", RegexOptions.CultureInvariant, 250)]
    private static partial Regex CompoundUnicodeHyphenPattern();

    [GeneratedRegex(@"(?<=\d)\s*[\u2012\u2013]\s*(?=\d)", RegexOptions.CultureInvariant, 250)]
    private static partial Regex NumericRangeDashPattern();

    [GeneratedRegex(@"(?<=^|[.!?:;,]\s*)(?:[\u2010-\u2015\u2E3A\u2E3B\uFE58\uFE63\uFF0D\u2212]+|--+|\s+-\s+)\s*", RegexOptions.CultureInvariant, 250)]
    private static partial Regex LeadingOrPostPunctuationDashPattern();

    [GeneratedRegex(@"\s*(?:[\u2010-\u2015\u2E3A\u2E3B\uFE58\uFE63\uFF0D\u2212]+|--+|\s+-\s+)\s*(?=$|[.!?:;,])", RegexOptions.CultureInvariant, 250)]
    private static partial Regex TrailingOrPrePunctuationDashPattern();

    [GeneratedRegex(@"\s*(?:[\u2010-\u2015\u2E3A\u2E3B\uFE58\uFE63\uFF0D\u2212]+|--+|\s+-\s+)\s*", RegexOptions.CultureInvariant, 250)]
    private static partial Regex InlineBannedDashPattern();

    [GeneratedRegex(@"\bSMBs\b", RegexOptions.CultureInvariant, 250)]
    private static partial Regex SmbsWordPattern();

    [GeneratedRegex(@"\bSMB\b", RegexOptions.CultureInvariant, 250)]
    private static partial Regex SmbWordPattern();

    [GeneratedRegex(@"[ \t]{2,}", RegexOptions.CultureInvariant, 250)]
    private static partial Regex MultiSpacePattern();

    public Task<Result<VideoStoryboardDto>> GenerateAsync(
        Guid workspaceId,
        Guid projectId,
        bool isDemo,
        CancellationToken ct = default) =>
        GenerateAsync(workspaceId, projectId, isDemo, viewer: null, command: null, ct);

    public Task<Result<VideoStoryboardDto>> GenerateAsync(
        Guid workspaceId,
        Guid projectId,
        bool isDemo,
        GccViewer? viewer,
        CancellationToken ct = default) =>
        GenerateAsync(workspaceId, projectId, isDemo, viewer, command: null, ct);

    public async Task<Result<VideoStoryboardDto>> GenerateAsync(
        Guid workspaceId,
        Guid projectId,
        bool isDemo,
        GccViewer? viewer,
        GenerateStoryboardCommand? command,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Fail("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Fail("A project id is required.", VideoFailureCodes.InvalidRequest);

        if (isDemo && _rateLimiter.IsExceeded(workspaceId))
            return RateLimitExceeded();

        var projectResult = await repo.GetProjectAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!projectResult.IsSuccess)
            return Fail(projectResult.Error ?? "Video project not found.", projectResult.ErrorCode ?? VideoFailureCodes.NotFound);

        var project = projectResult.Value!;
        if (!VideoSourceTypes.IsKnown(project.SourceType))
        {
            return Fail(
                $"Unsupported video project sourceType '{project.SourceType}'.",
                VideoFailureCodes.InvalidRequest);
        }

        var brandResult = await LoadTenantBrandAsync(workspaceId, ct).ConfigureAwait(false);
        if (!brandResult.IsSuccess)
            return Fail(brandResult.Error!, brandResult.ErrorCode!);
        var tenantBrand = brandResult.Value!;

        var brainResult = await LoadBrandBrainAsync(workspaceId, ct).ConfigureAwait(false);
        if (!brainResult.IsSuccess)
            return Fail(brainResult.Error!, brainResult.ErrorCode!);
        var (brandProfile, policyRules) = brainResult.Value;

        return project.SourceType switch
        {
            VideoSourceTypes.SitePage or VideoSourceTypes.RagProject =>
                await GenerateFromSiteOrRagAsync(workspaceId, project, tenantBrand, brandProfile, policyRules, isDemo, viewer, ct).ConfigureAwait(false),
            VideoSourceTypes.Script =>
                await GenerateFromScriptAsync(workspaceId, project, tenantBrand, brandProfile, policyRules, isDemo, command, ct).ConfigureAwait(false),
            VideoSourceTypes.NewsArticle =>
                await GenerateFromNewsArticleAsync(workspaceId, project, tenantBrand, brandProfile, policyRules, isDemo, command, ct).ConfigureAwait(false),
            VideoSourceTypes.UploadedVideo =>
                await GenerateFromUploadedVideoAsync(workspaceId, project, tenantBrand, brandProfile, isDemo, command, ct).ConfigureAwait(false),
            _ => Fail($"Unsupported video project sourceType '{project.SourceType}'.", VideoFailureCodes.InvalidRequest),
        };
    }

    internal static async Task<Result<IReadOnlyList<VerifiedNewsArticleDto>>> FetchVerifiedNewsArticlesAsync(
        IHttpClientFactory clients,
        string topic,
        int days,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        var effectiveTopic = string.IsNullOrWhiteSpace(topic) ? DefaultNewsTopic : topic.Trim();
        var clampedDays = Math.Clamp(days, MinNewsDays, MaxNewsDays);
        var since = nowUtc.UtcDateTime.Date - TimeSpan.FromDays(clampedDays);
        var sinceText = since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var http = clients.CreateClient("GeekRepository");
        List<RepoVerifiedNewsArticle>? rawArticles;
        try
        {
            using var response = await http.GetAsync(
                $"repo/news/verified?topic={Uri.EscapeDataString(effectiveTopic)}&since={Uri.EscapeDataString(sinceText)}",
                ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Result<IReadOnlyList<VerifiedNewsArticleDto>>.Failure(
                    $"Verified news articles could not be read ({(int)response.StatusCode}).",
                    VideoFailureCodes.StoreUnavailable);
            }

            rawArticles = await response.Content.ReadFromJsonAsync<List<RepoVerifiedNewsArticle>>(SchemaJsonOpts, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return Result<IReadOnlyList<VerifiedNewsArticleDto>>.Failure(
                $"Verified news articles could not be read ({ex.GetType().Name}).",
                VideoFailureCodes.StoreUnavailable);
        }

        var articles = (rawArticles ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a?.Metadata?.Headline))
            .Select(a => new VerifiedNewsArticleDto(
                ResolvedUrl: a.ResolvedUrl?.Trim() ?? string.Empty,
                Headline: a.Metadata!.Headline!.Trim(),
                PublisherName: TrimOrNull(a.Metadata.PublisherName),
                DatePublished: ParseNewsPublishedAt(a.Metadata.DatePublished)))
            .OrderByDescending(a => a.DatePublished ?? DateTimeOffset.MinValue)
            .ToList();

        return Result<IReadOnlyList<VerifiedNewsArticleDto>>.Success(articles);
    }

    private async Task<Result<VideoStoryboardDto>> GenerateFromSiteOrRagAsync(
        Guid workspaceId,
        VideoProjectDto project,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        IReadOnlyList<BrandPolicyRule> policyRules,
        bool isDemo,
        GccViewer? viewer,
        CancellationToken ct)
    {
        var viewerResult = await ResolveViewerAsync(workspaceId, project, viewer, ct).ConfigureAwait(false);
        if (!viewerResult.IsSuccess)
            return Fail(viewerResult.Error!, viewerResult.ErrorCode!);
        var resolvedViewer = viewerResult.Value!;

        var sourceResult = await LoadGroundedSourceAsync(project, resolvedViewer, ct).ConfigureAwait(false);
        if (!sourceResult.IsSuccess)
            return Fail(sourceResult.Error!, sourceResult.ErrorCode!);
        var groundedSource = sourceResult.Value!;

        if (schemaGenerator is null || providers is null)
            return Fail("Storyboard LLM generation is not configured on GeekAPI.", VideoFailureCodes.NotConfigured);

        IContentGenerationProvider provider;
        try
        {
            provider = providers.GetDefault();
        }
        catch (InvalidOperationException ex)
        {
            return Fail(ex.Message, VideoFailureCodes.NotConfigured);
        }

        if (isDemo && !_rateLimiter.TryAcquire(workspaceId))
            return RateLimitExceeded();

        if (IsLesson(project))
            return await GenerateLessonAsync(workspaceId, project, tenantBrand, brandProfile, policyRules, groundedSource, scriptText: null, ct).ConfigureAwait(false);

        GeneratedStoryboardOutput generated;
        try
        {
            var completion = await schemaGenerator.CompleteAsync<GeneratedStoryboardOutput>(
                new GccSchemaConstrainedRequest(
                    SystemPrompt: BuildSystemPrompt(tenantBrand, brandProfile, policyRules),
                    UserPrompt: BuildUserPrompt(project, tenantBrand, brandProfile, policyRules, groundedSource),
                    JsonSchema: GccAdHocJsonSchema.For<GeneratedStoryboardOutput>(SchemaJsonOpts),
                    SchemaName: SchemaName,
                    Temperature: 0.4,
                    MaxOutputTokens: 4096,
                    TaskClass: LlmTaskClass.Writing),
                provider,
                SchemaJsonOpts,
                ct).ConfigureAwait(false);
            generated = completion.Value;
        }
        catch (ContentGenerationException ex)
        {
            logger?.LogWarning(ex, "Storyboard generation LLM call failed for project {ProjectId}.", project.Id);
            var code = ex.Message.Contains("not configured", StringComparison.OrdinalIgnoreCase)
                ? VideoFailureCodes.NotConfigured
                : VideoFailureCodes.StoreUnavailable;
            return Fail($"Storyboard generation failed: {ex.Message}", code);
        }

        return await PersistGeneratedOutputAsync(workspaceId, project, tenantBrand, brandProfile, generated, ct).ConfigureAwait(false);
    }

    private async Task<Result<VideoStoryboardDto>> GenerateFromScriptAsync(
        Guid workspaceId,
        VideoProjectDto project,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        IReadOnlyList<BrandPolicyRule> policyRules,
        bool isDemo,
        GenerateStoryboardCommand? command,
        CancellationToken ct)
    {
        var scriptText = TrimOrNull(command?.ScriptText);
        if (scriptText is null)
            return Fail("scriptText is required to generate a storyboard for a script project.", VideoFailureCodes.InvalidRequest);
        if (scriptText.Length > MaxScriptCharacters)
        {
            return Fail(
                $"scriptText cannot exceed {MaxScriptCharacters} characters.",
                VideoFailureCodes.InvalidRequest);
        }

        if (isDemo && !_rateLimiter.TryAcquire(workspaceId))
            return RateLimitExceeded();

        if (IsLesson(project))
            return await GenerateLessonAsync(workspaceId, project, tenantBrand, brandProfile, policyRules, source: null, scriptText, ct).ConfigureAwait(false);

        if (TryResolveLlmProvider(out var provider))
        {
            try
            {
                var completion = await schemaGenerator!.CompleteAsync<GeneratedStoryboardOutput>(
                    new GccSchemaConstrainedRequest(
                        SystemPrompt: BuildScriptSystemPrompt(tenantBrand, brandProfile, policyRules),
                        UserPrompt: BuildScriptUserPrompt(project, tenantBrand, brandProfile, policyRules, scriptText),
                        JsonSchema: GccAdHocJsonSchema.For<GeneratedStoryboardOutput>(SchemaJsonOpts),
                        SchemaName: SchemaName,
                        Temperature: 0.3,
                        MaxOutputTokens: 4096,
                        TaskClass: LlmTaskClass.Writing),
                    provider!,
                    SchemaJsonOpts,
                    ct).ConfigureAwait(false);

                return await PersistGeneratedOutputAsync(workspaceId, project, tenantBrand, brandProfile, completion.Value, ct).ConfigureAwait(false);
            }
            catch (ContentGenerationException ex)
            {
                logger?.LogWarning(ex, "Script storyboard LLM call failed for project {ProjectId}.", project.Id);
                var code = ex.Message.Contains("not configured", StringComparison.OrdinalIgnoreCase)
                    ? VideoFailureCodes.NotConfigured
                    : VideoFailureCodes.StoreUnavailable;
                return Fail($"Storyboard generation failed: {ex.Message}", code);
            }
        }

        var segments = ParseScriptSegments(scriptText);
        if (segments.Count == 0)
            return Fail("scriptText must contain usable spoken text.", VideoFailureCodes.InvalidRequest);

        var scenes = BuildDeterministicScriptScenes(segments, tenantBrand, brandProfile);
        var title = ClampText(CleanText(project.SourceTitle, segments[0].Heading ?? "Script Video"), 300);
        var description = BuildScriptDescription(project, segments);
        var tags = BuildSimpleTags(title, segments.Select(s => s.Heading).Where(h => !string.IsNullOrWhiteSpace(h))!);

        return await PersistDeterministicStoryboardAsync(
            workspaceId, project, tenantBrand, title, description, tags, scenes, ct).ConfigureAwait(false);
    }

    private async Task<Result<VideoStoryboardDto>> GenerateFromNewsArticleAsync(
        Guid workspaceId,
        VideoProjectDto project,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        IReadOnlyList<BrandPolicyRule> policyRules,
        bool isDemo,
        GenerateStoryboardCommand? command,
        CancellationToken ct)
    {
        var articleResult = await ResolveVerifiedNewsArticleAsync(project, command, ct).ConfigureAwait(false);
        if (!articleResult.IsSuccess)
            return Fail(articleResult.Error!, articleResult.ErrorCode!);
        var article = articleResult.Value!;

        if (isDemo && !_rateLimiter.TryAcquire(workspaceId))
            return RateLimitExceeded();

        var newsProject = project with { ContentAngle = VideoContentAngles.News };

        if (TryResolveLlmProvider(out var provider))
        {
            try
            {
                var completion = await schemaGenerator!.CompleteAsync<GeneratedStoryboardOutput>(
                    new GccSchemaConstrainedRequest(
                        SystemPrompt: BuildNewsSystemPrompt(tenantBrand, brandProfile, policyRules),
                        UserPrompt: BuildNewsUserPrompt(newsProject, tenantBrand, brandProfile, policyRules, article),
                        JsonSchema: GccAdHocJsonSchema.For<GeneratedStoryboardOutput>(SchemaJsonOpts),
                        SchemaName: SchemaName,
                        Temperature: 0.3,
                        MaxOutputTokens: 4096,
                        TaskClass: LlmTaskClass.Writing),
                    provider!,
                    SchemaJsonOpts,
                    ct).ConfigureAwait(false);

                return await PersistGeneratedOutputAsync(workspaceId, newsProject, tenantBrand, brandProfile, completion.Value, ct).ConfigureAwait(false);
            }
            catch (ContentGenerationException ex)
            {
                logger?.LogWarning(ex, "News storyboard LLM call failed for project {ProjectId}.", project.Id);
                var code = ex.Message.Contains("not configured", StringComparison.OrdinalIgnoreCase)
                    ? VideoFailureCodes.NotConfigured
                    : VideoFailureCodes.StoreUnavailable;
                return Fail($"Storyboard generation failed: {ex.Message}", code);
            }
        }

        var (title, description, tags, scenes) = BuildDeterministicNewsStoryboard(newsProject, tenantBrand, brandProfile, article);
        return await PersistDeterministicStoryboardAsync(
            workspaceId, newsProject, tenantBrand, title, description, tags, scenes, ct).ConfigureAwait(false);
    }

    private async Task<Result<VideoStoryboardDto>> GenerateFromUploadedVideoAsync(
        Guid workspaceId,
        VideoProjectDto project,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        bool isDemo,
        GenerateStoryboardCommand? command,
        CancellationToken ct)
    {
        if (project.LongFormMediaId is not { } longFormMediaId || longFormMediaId == Guid.Empty)
        {
            return Fail(
                "An uploaded long-form video mediaId is required before generating a storyboard for an uploaded_video project.",
                VideoFailureCodes.Conflict);
        }

        var hasChapters = command?.Chapters is { Count: > 0 };
        var transcriptText = TrimOrNull(command?.TranscriptText);
        if (!hasChapters && transcriptText is null)
        {
            return Fail(
                "Either chapters or transcriptText is required to generate a storyboard for an uploaded_video project.",
                VideoFailureCodes.InvalidRequest);
        }

        List<UploadedChapterSegment> chapterSegments;
        if (hasChapters)
        {
            var rawChapters = command!.Chapters!;
            if (rawChapters.Count > MaxChapters)
            {
                return Fail(
                    $"chapters cannot exceed {MaxChapters} items.",
                    VideoFailureCodes.InvalidRequest);
            }

            chapterSegments = new List<UploadedChapterSegment>(rawChapters.Count);
            for (var i = 0; i < rawChapters.Count; i++)
            {
                var chapter = rawChapters[i];
                if (chapter is null)
                    return Fail($"chapters[{i}] cannot be null.", VideoFailureCodes.InvalidRequest);
                if (chapter.StartMs < 0 || chapter.StartMs >= chapter.EndMs)
                {
                    return Fail(
                        $"Chapter {i + 1} must have 0 <= startMs < endMs (received startMs={chapter.StartMs}, endMs={chapter.EndMs}).",
                        VideoFailureCodes.InvalidRequest);
                }

                var chapterTitle = CleanText(chapter.Title, $"Chapter {i + 1}");
                var chapterText = CleanText(chapter.Text, chapterTitle);
                chapterSegments.Add(new UploadedChapterSegment(chapter.StartMs, chapter.EndMs, chapterTitle, chapterText));
            }
        }
        else
        {
            if (transcriptText!.Length > MaxScriptCharacters)
            {
                return Fail(
                    $"transcriptText cannot exceed {MaxScriptCharacters} characters.",
                    VideoFailureCodes.InvalidRequest);
            }

            var parsed = ParseScriptSegments(transcriptText);
            if (parsed.Count == 0)
                return Fail("transcriptText must contain usable spoken text.", VideoFailureCodes.InvalidRequest);

            var totalDurationMs = project.DurationMs is > 0 ? project.DurationMs.Value : DefaultUploadedVideoDurationMs;
            var maxSegments = Math.Max(1, totalDurationMs / 1_000);
            if (parsed.Count > maxSegments)
            {
                var mergedTail = string.Join(" ", parsed.Skip(maxSegments - 1).Select(s => s.Body));
                var lastKept = parsed[maxSegments - 1];
                parsed = [.. parsed.Take(maxSegments - 1), new ScriptSegment(lastKept.Heading, mergedTail)];
            }

            chapterSegments = new List<UploadedChapterSegment>(parsed.Count);
            for (var i = 0; i < parsed.Count; i++)
            {
                var startMs = (int)((long)totalDurationMs * i / parsed.Count);
                var endMs = i == parsed.Count - 1
                    ? totalDurationMs
                    : (int)((long)totalDurationMs * (i + 1) / parsed.Count);
                if (endMs <= startMs)
                    endMs = startMs + 1;

                var chapterTitle = CleanText(parsed[i].Heading, $"Chapter {i + 1}");
                chapterSegments.Add(new UploadedChapterSegment(startMs, endMs, chapterTitle, parsed[i].Body));
            }
        }

        if (isDemo && !_rateLimiter.TryAcquire(workspaceId))
            return RateLimitExceeded();

        var scenes = BuildUploadedVideoScenes(chapterSegments, longFormMediaId, tenantBrand, brandProfile);
        var title = ClampText(CleanText(project.SourceTitle, chapterSegments[0].Title), 300);
        var description = BuildUploadedVideoDescription(project, chapterSegments);
        var tags = BuildSimpleTags(title, chapterSegments.Select(c => c.Title));

        return await PersistDeterministicStoryboardAsync(
            workspaceId, project, tenantBrand, title, description, tags, scenes, ct).ConfigureAwait(false);
    }

    private async Task<Result<VideoStoryboardDto>> PersistGeneratedOutputAsync(
        Guid workspaceId,
        VideoProjectDto project,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        GeneratedStoryboardOutput generated,
        CancellationToken ct)
    {
        var expectedVersionResult = await ReadExpectedStoryboardVersionAsync(workspaceId, project.Id, ct).ConfigureAwait(false);
        if (!expectedVersionResult.IsSuccess)
            return Fail(expectedVersionResult.Error!, expectedVersionResult.ErrorCode!);

        var built = BuildCandidate(workspaceId, project, tenantBrand, brandProfile, generated, expectedVersionResult.Value);
        if (!built.IsSuccess)
            return Fail(built.Error!, built.ErrorCode!);
        var (candidate, upsertCommand) = built.Value;

        return await ValidatePersistAndPublishAsync(workspaceId, project.Id, candidate, upsertCommand, ct).ConfigureAwait(false);
    }

    private async Task<Result<VideoStoryboardDto>> PersistDeterministicStoryboardAsync(
        Guid workspaceId,
        VideoProjectDto project,
        TenantBrandDto tenantBrand,
        string title,
        string description,
        IReadOnlyList<string> tags,
        IReadOnlyList<VideoSceneDto> scenes,
        CancellationToken ct)
    {
        var expectedVersionResult = await ReadExpectedStoryboardVersionAsync(workspaceId, project.Id, ct).ConfigureAwait(false);
        if (!expectedVersionResult.IsSuccess)
            return Fail(expectedVersionResult.Error!, expectedVersionResult.ErrorCode!);
        var expectedVersion = expectedVersionResult.Value;

        var voiceId = string.IsNullOrWhiteSpace(tenantBrand.DefaultVoiceId)
            ? VideoBrandRules.DefaultVoiceId
            : tenantBrand.DefaultVoiceId.Trim();
        var canvasColor = string.IsNullOrWhiteSpace(tenantBrand.ThemeTokens?.CanvasColor)
            ? VideoBrandRules.DefaultCanvasColor
            : tenantBrand.ThemeTokens.CanvasColor.Trim();
        var fps = tenantBrand.DefaultFps > 0 ? tenantBrand.DefaultFps : VideoBrandRules.DefaultFps;

        var projectStatus = string.Equals(project.Status, VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal)
            ? VideoProjectStatuses.DemoPreviewOnly
            : project.Status is VideoProjectStatuses.Draft
                or VideoProjectStatuses.Scripting
                or VideoProjectStatuses.Failed
                ? VideoProjectStatuses.StoryboardReady
                : null;

        var candidate = new VideoStoryboardDto(
            Id: Guid.Empty,
            WorkspaceId: workspaceId,
            VideoProjectId: project.Id,
            Title: title,
            Description: description,
            Tags: tags,
            VoiceId: voiceId,
            CanvasColor: canvasColor,
            AspectRatio: VideoAspectRatios.Landscape16x9,
            Fps: fps,
            Scenes: scenes,
            GuardrailReport: GuardrailReportDto.Empty,
            Version: expectedVersion,
            UpdatedAt: _clock.GetUtcNow());

        var upsertCommand = new UpsertVideoStoryboardCommand(
            ExpectedVersion: expectedVersion,
            Title: title,
            Description: description,
            Tags: tags,
            VoiceId: voiceId,
            CanvasColor: canvasColor,
            AspectRatio: VideoAspectRatios.Landscape16x9,
            Fps: fps,
            Scenes: scenes,
            GuardrailReport: null,
            ProjectStatus: projectStatus);

        return await ValidatePersistAndPublishAsync(workspaceId, project.Id, candidate, upsertCommand, ct).ConfigureAwait(false);
    }

    private async Task<Result<int>> ReadExpectedStoryboardVersionAsync(Guid workspaceId, Guid projectId, CancellationToken ct)
    {
        var existingResult = await repo.GetStoryboardAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!existingResult.IsSuccess && existingResult.ErrorCode != VideoFailureCodes.NotFound)
        {
            return Result<int>.Failure(
                existingResult.Error ?? "Existing storyboard version could not be read.",
                existingResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        return Result<int>.Success(existingResult.IsSuccess ? existingResult.Value!.Version : 0);
    }

    private async Task<Result<VideoStoryboardDto>> ValidatePersistAndPublishAsync(
        Guid workspaceId,
        Guid projectId,
        VideoStoryboardDto candidate,
        UpsertVideoStoryboardCommand upsertCommand,
        CancellationToken ct)
    {
        var guardrailResult = await validator.ValidateForWorkspaceAsync(workspaceId, candidate, ct).ConfigureAwait(false);
        if (!guardrailResult.IsSuccess)
            return Fail(guardrailResult.Error ?? "Storyboard guardrail validation failed.", guardrailResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);

        var saved = await repo.UpsertStoryboardAsync(
            workspaceId,
            projectId,
            upsertCommand with { GuardrailReport = guardrailResult.Value },
            ct).ConfigureAwait(false);
        if (!saved.IsSuccess)
            return Fail(saved.Error ?? "Generated storyboard could not be saved.", saved.ErrorCode ?? VideoFailureCodes.StoreUnavailable);

        if (liveEvents is not null)
        {
            await liveEvents.PublishWorkspaceEventAsync(
                workspaceId,
                "StoryboardUpdated",
                projectId: projectId,
                ct: ct).ConfigureAwait(false);
        }

        return Result<VideoStoryboardDto>.Success(saved.Value!);
    }

    private bool TryResolveLlmProvider(out IContentGenerationProvider? provider)
    {
        provider = null;
        if (schemaGenerator is null || providers is null)
            return false;

        try
        {
            provider = providers.GetDefault();
            return provider is not null;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private async Task<Result<VerifiedNewsArticleDto>> ResolveVerifiedNewsArticleAsync(
        VideoProjectDto project,
        GenerateStoryboardCommand? command,
        CancellationToken ct)
    {
        var desiredUrl = TrimOrNull(command?.NewsUrl) ?? TrimOrNull(project.SourceUrl);
        if (desiredUrl is not null)
        {
            var uriCheck = TryParseSourceUri(desiredUrl);
            if (!uriCheck.IsSuccess)
                return Result<VerifiedNewsArticleDto>.Failure(uriCheck.Error!, uriCheck.ErrorCode!);
        }

        var desiredHeadline = TrimOrNull(command?.NewsHeadline);
        var desiredPublisher = TrimOrNull(command?.NewsPublisher);
        var hasExplicitVerified = desiredHeadline is not null && (desiredUrl is not null || desiredPublisher is not null);

        if (httpClients is not null)
        {
            var fetched = await FetchVerifiedNewsArticlesAsync(
                httpClients,
                DefaultNewsTopic,
                MaxNewsDays,
                _clock.GetUtcNow(),
                ct).ConfigureAwait(false);

            if (fetched.IsSuccess)
            {
                var articles = fetched.Value!;
                VerifiedNewsArticleDto? matched = null;

                if (desiredUrl is not null)
                {
                    var wantedKey = CanonicalUrlKey(desiredUrl);
                    matched = articles.FirstOrDefault(a =>
                        !string.IsNullOrWhiteSpace(a.ResolvedUrl)
                        && CanonicalUrlKey(a.ResolvedUrl) == wantedKey);
                }

                if (matched is null && desiredHeadline is not null)
                {
                    matched = articles.FirstOrDefault(a =>
                        string.Equals(a.Headline, desiredHeadline, StringComparison.OrdinalIgnoreCase));
                }

                if (matched is null && desiredUrl is null && desiredHeadline is null && !string.IsNullOrWhiteSpace(project.SourceTitle))
                {
                    var projectTitle = project.SourceTitle.Trim();
                    matched = articles.FirstOrDefault(a =>
                        string.Equals(a.Headline, projectTitle, StringComparison.OrdinalIgnoreCase));
                }

                if (matched is not null)
                    return Result<VerifiedNewsArticleDto>.Success(matched);

                if (hasExplicitVerified)
                {
                    return Result<VerifiedNewsArticleDto>.Success(new VerifiedNewsArticleDto(
                        ResolvedUrl: desiredUrl ?? string.Empty,
                        Headline: desiredHeadline!,
                        PublisherName: desiredPublisher,
                        DatePublished: command?.NewsPublishedAt));
                }

                if (desiredUrl is not null || desiredHeadline is not null)
                {
                    return Result<VerifiedNewsArticleDto>.Failure(
                        "No verified news article matching the requested source was found. No storyboard was generated.",
                        VideoFailureCodes.NotFound);
                }

                return Result<VerifiedNewsArticleDto>.Failure(
                    "A verified news headline and source URL or publisher are required to generate a news_article storyboard.",
                    VideoFailureCodes.InvalidRequest);
            }

            if (hasExplicitVerified)
            {
                return Result<VerifiedNewsArticleDto>.Success(new VerifiedNewsArticleDto(
                    ResolvedUrl: desiredUrl ?? string.Empty,
                    Headline: desiredHeadline!,
                    PublisherName: desiredPublisher,
                    DatePublished: command?.NewsPublishedAt));
            }

            return Result<VerifiedNewsArticleDto>.Failure(
                fetched.Error ?? "Verified news articles could not be read.",
                fetched.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        if (hasExplicitVerified)
        {
            return Result<VerifiedNewsArticleDto>.Success(new VerifiedNewsArticleDto(
                ResolvedUrl: desiredUrl ?? string.Empty,
                Headline: desiredHeadline!,
                PublisherName: desiredPublisher,
                DatePublished: command?.NewsPublishedAt));
        }

        return Result<VerifiedNewsArticleDto>.Failure(
            "A verified news headline and source URL or publisher are required to generate a news_article storyboard.",
            VideoFailureCodes.InvalidRequest);
    }

    private Result<VideoStoryboardDto> RateLimitExceeded() =>
        Fail(
            $"Daily storyboard generation limit ({_rateLimiter.DailyLimit}) reached for this demo workspace. Try again tomorrow.",
            VideoFailureCodes.RateLimited);

    private async Task<Result<TenantBrandDto>> LoadTenantBrandAsync(Guid workspaceId, CancellationToken ct)
    {
        var brandRes = await repo.GetBrandAsync(workspaceId, ct).ConfigureAwait(false);
        if (brandRes.IsSuccess)
            return brandRes;

        if (brandRes.ErrorCode == VideoFailureCodes.NotFound)
        {
            return Result<TenantBrandDto>.Success(new TenantBrandDto(
                WorkspaceId: workspaceId,
                Slug: "default",
                CustomDomain: null,
                AppName: string.Empty,
                LogoMediaId: null,
                FaviconMediaId: null,
                WatermarkMediaId: null,
                ThemeTokens: new ThemeTokensDto(),
                DefaultVoiceId: VideoBrandRules.DefaultVoiceId,
                DefaultFps: VideoBrandRules.DefaultFps,
                DefaultResolution: VideoBrandRules.DefaultResolution,
                BrandAssets: new Dictionary<string, string>(),
                UpdatedAt: _clock.GetUtcNow()));
        }

        return Result<TenantBrandDto>.Failure(
            brandRes.Error ?? "Tenant brand could not be loaded.",
            brandRes.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
    }

    private async Task<Result<(BrandProfile? Profile, IReadOnlyList<BrandPolicyRule> Rules)>> LoadBrandBrainAsync(
        Guid workspaceId,
        CancellationToken ct)
    {
        if (brandStore is null)
            return Result<(BrandProfile?, IReadOnlyList<BrandPolicyRule>)>.Success((null, []));

        var profileRes = await brandStore.GetBaseProfileAsync(workspaceId, ct).ConfigureAwait(false);
        if (!profileRes.IsSuccess && profileRes.ErrorCode != StoreFailureCodes.NotFound)
        {
            return Result<(BrandProfile?, IReadOnlyList<BrandPolicyRule>)>.Failure(
                $"Brand Brain could not be read: {profileRes.Error}",
                profileRes.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        var profile = profileRes.IsSuccess ? profileRes.Value : null;
        var rulesRes = await brandStore.ListPolicyRulesAsync(workspaceId, profile?.Id, activeOnly: true, ct).ConfigureAwait(false);
        if (!rulesRes.IsSuccess)
        {
            return Result<(BrandProfile?, IReadOnlyList<BrandPolicyRule>)>.Failure(
                $"Brand policy rules could not be read: {rulesRes.Error}",
                rulesRes.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        return Result<(BrandProfile?, IReadOnlyList<BrandPolicyRule>)>.Success((profile, rulesRes.Value ?? []));
    }

    private async Task<Result<GccViewer>> ResolveViewerAsync(
        Guid workspaceId,
        VideoProjectDto project,
        GccViewer? callerViewer,
        CancellationToken ct)
    {
        if (callerViewer is not null)
            return Result<GccViewer>.Success(callerViewer);

        if (workspaces is not null)
        {
            var wsRes = await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false);
            if (!wsRes.IsSuccess)
            {
                return Result<GccViewer>.Failure(
                    wsRes.Error ?? "Workspace could not be loaded.",
                    wsRes.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
            }

            var ws = wsRes.Value!;
            var ownerId = ws.OwnerUserId != Guid.Empty ? ws.OwnerUserId : workspaceId;
            var isOperator = ws.OperatorSince is not null || (ragAccess?.Allows(ownerId) ?? false);
            return Result<GccViewer>.Success(RepurposingRagAccess.ViewerOf(ownerId, isOperator));
        }

        var fallbackUser = project.CreatedByUserId is { } created && created != Guid.Empty ? created : workspaceId;
        var hasRole = ragAccess?.Allows(fallbackUser) ?? false;
        return Result<GccViewer>.Success(RepurposingRagAccess.ViewerOf(fallbackUser, hasRole));
    }

    private async Task<Result<GroundedSource>> LoadGroundedSourceAsync(
        VideoProjectDto project,
        GccViewer viewer,
        CancellationToken ct)
    {
        try
        {
            if (project.RagProjectId is { } ragProjectId && ragProjectId != Guid.Empty)
                return await LoadFromRagProjectAsync(project, ragProjectId, viewer, ct).ConfigureAwait(false);

            if (project.SourceType != VideoSourceTypes.SitePage)
            {
                return Result<GroundedSource>.Failure(
                    "A ragProjectId is required to ground a rag_project storyboard.",
                    VideoFailureCodes.InvalidRequest);
            }

            return await LoadStandaloneSitePageAsync(project, viewer, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Grounded source lookup failed for video project {ProjectId}.", project.Id);
            return Result<GroundedSource>.Failure(
                $"Grounded source could not be loaded just now ({ex.GetType().Name}). Nothing was generated.",
                VideoFailureCodes.StoreUnavailable);
        }
    }

    private async Task<Result<GroundedSource>> LoadFromRagProjectAsync(
        VideoProjectDto project,
        Guid ragProjectId,
        GccViewer viewer,
        CancellationToken ct)
    {
        if (ownProjects is null || rag is null || !rag.IsEnabled)
        {
            return Result<GroundedSource>.Failure(
                "The RAG library is not configured, so grounded source material could not be loaded.",
                VideoFailureCodes.NotConfigured);
        }

        ProjectCorpora corpora;
        try
        {
            corpora = await ProjectCorpora.LoadAsync(ownProjects, rag, viewer, ragProjectId, ct).ConfigureAwait(false);
        }
        catch (RepurposeStepException ex)
        {
            return Result<GroundedSource>.Failure(ex.Message, MapCorporaFailureCode(ex.Message));
        }

        var siteRuns = await ResolveSiteRunsAsync(corpora, viewer, ct).ConfigureAwait(false);
        if (siteRuns.Count == 0)
        {
            return Result<GroundedSource>.Failure(
                $"Project '{corpora.ProjectName}' has no site crawl run to ground the storyboard on.",
                VideoFailureCodes.InvalidRequest);
        }

        LoadedPage? page = null;
        var expectsSpecificPage = project.SourceType == VideoSourceTypes.SitePage
            || !string.IsNullOrWhiteSpace(project.SourcePageId)
            || !string.IsNullOrWhiteSpace(project.SourceUrl);

        if (expectsSpecificPage)
        {
            if (string.IsNullOrWhiteSpace(project.SourcePageId) && string.IsNullOrWhiteSpace(project.SourceUrl))
            {
                return Result<GroundedSource>.Failure(
                    "A sourceUrl or sourcePageId is required to ground a site_page storyboard.",
                    VideoFailureCodes.InvalidRequest);
            }

            var pageResult = await LoadPageAcrossRunsAsync(
                ragProjectId, siteRuns, viewer, project.SourcePageId, project.SourceUrl, ct).ConfigureAwait(false);
            if (!pageResult.IsSuccess)
                return Result<GroundedSource>.Failure(pageResult.Error!, pageResult.ErrorCode!);
            page = pageResult.Value!;
        }

        var passagesResult = await LoadSupportingPassagesAsync(corpora, project, page, ct).ConfigureAwait(false);
        if (!passagesResult.IsSuccess)
            return Result<GroundedSource>.Failure(passagesResult.Error!, passagesResult.ErrorCode!);

        var passages = passagesResult.Value!;
        var briefSummary = ExtractBriefSummary(corpora.BriefJson);
        var hasPageText = page is not null && !string.IsNullOrWhiteSpace(page.Text);
        if (!hasPageText && passages.Count == 0)
        {
            return Result<GroundedSource>.Failure(
                $"No usable grounded text was found in project '{corpora.ProjectName}' or its RAG corpus. No storyboard was generated.",
                VideoFailureCodes.NotFound);
        }

        return Result<GroundedSource>.Success(new GroundedSource(
            Title: page?.Title ?? project.SourceTitle,
            Url: page?.Url ?? project.SourceUrl,
            ProjectName: corpora.ProjectName,
            BriefSummary: briefSummary,
            PageText: page?.Text ?? string.Empty,
            SupportingPassages: passages));
    }

    private async Task<Result<GroundedSource>> LoadStandaloneSitePageAsync(
        VideoProjectDto project,
        GccViewer viewer,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(project.SourcePageId) && string.IsNullOrWhiteSpace(project.SourceUrl))
        {
            return Result<GroundedSource>.Failure(
                "A sourceUrl or sourcePageId is required to ground a site_page storyboard.",
                VideoFailureCodes.InvalidRequest);
        }

        var uriResult = TryParseSourceUri(project.SourceUrl);
        if (!uriResult.IsSuccess)
            return Result<GroundedSource>.Failure(uriResult.Error!, uriResult.ErrorCode!);
        var wantedUri = uriResult.Value;

        if (crawlRuns is null)
        {
            return Result<GroundedSource>.Failure(
                "Crawled site runs cannot be queried without crawler storage or a ragProjectId.",
                VideoFailureCodes.NotConfigured);
        }

        var targetHost = wantedUri is null ? null : NormalizeHost(wantedUri.Host);
        var ownerId = viewer.UserId.ToString("D");
        var runs = await crawlRuns.ListRunsForUserAsync(
            ownerId, CrawlTypes.ProjectSite, limit: 50, ct).ConfigureAwait(false);
        var ownedRuns = runs
            .Where(r => string.Equals(r.OwnerUserId, ownerId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.CrawlType, CrawlTypes.ProjectSite, StringComparison.Ordinal)
                && string.Equals(r.Status, GeekCrawlerRunStatuses.Complete, StringComparison.Ordinal)
                && r.ContentReadyAt is not null
                && (targetHost is null || SiteCrawls.HostsOf(r.SeedUrlsJson).Contains(targetHost)))
            .OrderByDescending(r => r.CreatedAtUtc)
            .Select(r => r.Id)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .Take(MaxCandidateRuns)
            .ToList();

        if (ownedRuns.Count == 0)
        {
            return Result<GroundedSource>.Failure(
                "No finished crawl of your site matching that host was found, so the source page could not be verified.",
                VideoFailureCodes.NotFound);
        }

        var pageResult = await LoadPageAcrossRunsAsync(
            ragProjectId: null, ownedRuns, viewer, project.SourcePageId, project.SourceUrl, ct).ConfigureAwait(false);
        if (!pageResult.IsSuccess)
            return Result<GroundedSource>.Failure(pageResult.Error!, pageResult.ErrorCode!);

        var page = pageResult.Value!;
        return Result<GroundedSource>.Success(new GroundedSource(
            Title: page.Title,
            Url: page.Url,
            ProjectName: null,
            BriefSummary: null,
            PageText: page.Text,
            SupportingPassages: []));
    }

    private async Task<List<Guid>> ResolveSiteRunsAsync(ProjectCorpora corpora, GccViewer viewer, CancellationToken ct)
    {
        var runs = corpora.Of(ProjectCorpora.Site).Select(r => r.RunId).Where(id => id != Guid.Empty).Distinct().ToList();
        if (runs.Count == 0 || siteCrawls is null)
            return runs.Take(MaxCandidateRuns).ToList();

        var discovered = await siteCrawls.NewestFirstAsync(runs[0], viewer.UserId, ct).ConfigureAwait(false);
        var ordered = new List<Guid>(MaxCandidateRuns);
        var seen = new HashSet<Guid>();
        foreach (var runId in discovered.Select(c => c.RunId).Concat(runs))
        {
            if (runId != Guid.Empty && seen.Add(runId))
            {
                ordered.Add(runId);
                if (ordered.Count >= MaxCandidateRuns)
                    break;
            }
        }

        return ordered;
    }

    private async Task<Result<LoadedPage>> LoadPageAcrossRunsAsync(
        Guid? ragProjectId,
        IReadOnlyList<Guid> siteRuns,
        GccViewer viewer,
        string? sourcePageId,
        string? sourceUrl,
        CancellationToken ct)
    {
        var uriResult = TryParseSourceUri(sourceUrl);
        if (!uriResult.IsSuccess)
            return Result<LoadedPage>.Failure(uriResult.Error!, uriResult.ErrorCode!);
        var wantedUri = uriResult.Value;

        var boundedRuns = siteRuns
            .Where(id => id != Guid.Empty)
            .Distinct()
            .Take(MaxCandidateRuns)
            .ToList();
        if (boundedRuns.Count == 0)
        {
            return Result<LoadedPage>.Failure(
                "No finished crawl runs were available to load the grounded source page.",
                VideoFailureCodes.NotFound);
        }

        if (!string.IsNullOrWhiteSpace(sourcePageId) && rag is { IsEnabled: true })
        {
            var trimmedId = sourcePageId.Trim();
            foreach (var runId in boundedRuns)
            {
                var ragPage = await rag.GetPageTextAsync(trimmedId, ct, runId.ToString("D")).ConfigureAwait(false);
                if (ragPage is null || string.IsNullOrWhiteSpace(ragPage.Text))
                    continue;
                if (!string.IsNullOrWhiteSpace(ragPage.RunId) && Guid.TryParse(ragPage.RunId, out var parsedRun) && parsedRun != runId)
                    continue;

                var address = string.IsNullOrWhiteSpace(ragPage.FinalUrl) ? ragPage.Url : ragPage.FinalUrl;
                if (wantedUri is not null && !UrlsMatch(address, wantedUri))
                    continue;

                var title = string.IsNullOrWhiteSpace(ragPage.Title) ? SitePages.TitleOf(wantedUri?.AbsolutePath ?? "") : ragPage.Title.Trim();
                return Result<LoadedPage>.Success(new LoadedPage(title, address, ragPage.Text));
            }
        }

        if (wantedUri is not null && crawlPages is not null)
        {
            var seeds = BuildUrlSeeds(wantedUri);
            var wantedKey = CanonicalUrlKey(wantedUri.GetLeftPart(UriPartial.Path));

            foreach (var runId in boundedRuns)
            {
                var bySeeds = await crawlPages.ListPagesBySeedsAsync(runId, seeds, ct).ConfigureAwait(false);
                foreach (var hit in bySeeds.Where(p => IsUsablePage(p, wantedKey)))
                {
                    if (await TryMaterializeCrawledPageAsync(runId, hit, wantedUri, ct).ConfigureAwait(false) is { } loaded)
                        return Result<LoadedPage>.Success(loaded);
                }
            }

            // Bounded single-run fallback (max 200 blocks) catches URL query/encoding differences without scanning 5,000 pages per run.
            var newestRun = boundedRuns[0];
            var fallbackHit = await FindCrawledPageByBoundedBlockScanAsync(newestRun, wantedKey, ct).ConfigureAwait(false);
            if (fallbackHit is not null && await TryMaterializeCrawledPageAsync(newestRun, fallbackHit, wantedUri, ct).ConfigureAwait(false) is { } fallbackLoaded)
                return Result<LoadedPage>.Success(fallbackLoaded);
        }
        else if (ragProjectId is { } pid && sitePages is not null && wantedUri is not null)
        {
            var readAddress = await sitePages.ReadAddressAsync(
                viewer, pid, wantedUri.GetLeftPart(UriPartial.Path), maxCrawls: MaxCandidateRuns, ct, alsoRun: boundedRuns[0]).ConfigureAwait(false);
            if (readAddress.IsSuccess)
            {
                var found = readAddress.Value.Page;
                return Result<LoadedPage>.Success(new LoadedPage(found.Title, found.Url, found.Text));
            }

            if (readAddress.ErrorCode == SocialFailureCodes.StoreUnavailable)
                return Result<LoadedPage>.Failure(readAddress.Error!, VideoFailureCodes.StoreUnavailable);
        }

        var descriptor = sourceUrl ?? sourcePageId ?? "requested page";
        return Result<LoadedPage>.Failure(
            $"Grounded source page '{descriptor}' could not be loaded or holds no usable text. No storyboard was generated.",
            VideoFailureCodes.NotFound);
    }

    private async Task<LoadedPage?> TryMaterializeCrawledPageAsync(
        Guid runId,
        GeekCrawlerPageDto crawled,
        Uri wantedUri,
        CancellationToken ct)
    {
        var address = string.IsNullOrWhiteSpace(crawled.FinalUrl) ? crawled.Url : crawled.FinalUrl;
        if (rag is { IsEnabled: true })
        {
            var ragPage = await rag.GetPageTextAsync(crawled.Id.ToString("D"), ct, runId.ToString("D")).ConfigureAwait(false);
            if (ragPage is not null && !string.IsNullOrWhiteSpace(ragPage.Text))
            {
                var title = string.IsNullOrWhiteSpace(ragPage.Title) ? crawled.Title ?? SitePages.TitleOf(wantedUri.AbsolutePath) : ragPage.Title.Trim();
                return new LoadedPage(title, address, ragPage.Text);
            }
        }

        var blockText = ExtractPageTextFromBlocks(crawled, address);
        if (!string.IsNullOrWhiteSpace(blockText))
        {
            var title = string.IsNullOrWhiteSpace(crawled.Title)
                ? GccPublishedAddresses.FirstHeading(crawled.Blocks) ?? SitePages.TitleOf(wantedUri.AbsolutePath)
                : crawled.Title.Trim();
            return new LoadedPage(title, address, blockText);
        }

        return null;
    }

    private async Task<GeekCrawlerPageDto?> FindCrawledPageByBoundedBlockScanAsync(
        Guid runId,
        string wantedKey,
        CancellationToken ct)
    {
        for (var batchIndex = 0; batchIndex < MaxFallbackBlockBatches; batchIndex++)
        {
            var offset = batchIndex * FallbackBlockBatch;
            var batch = await crawlPages!.ListPageBlocksAsync(runId, FallbackBlockBatch, offset, ct).ConfigureAwait(false);
            var hit = batch.FirstOrDefault(p => IsUsablePage(p, wantedKey));
            if (hit is not null)
                return hit;
            if (batch.Count < FallbackBlockBatch)
                break;
        }

        return null;
    }

    private async Task<Result<IReadOnlyList<GroundedPassage>>> LoadSupportingPassagesAsync(
        ProjectCorpora corpora,
        VideoProjectDto project,
        LoadedPage? primaryPage,
        CancellationToken ct)
    {
        if (rag is null || !rag.IsEnabled)
            return Result<IReadOnlyList<GroundedPassage>>.Success([]);

        var runsToQuery = new List<CorpusRun>();
        if (primaryPage is null)
            runsToQuery.AddRange(corpora.Of(ProjectCorpora.Site));

        var partnerRuns = corpora.Of(ProjectCorpora.Partner);
        if (partnerRuns.Count > 0)
        {
            var matchedPartners = partnerRuns.Where(r => MatchesTopicOrUrl(r.Name, project)).ToList();
            runsToQuery.AddRange(matchedPartners.Count > 0 ? matchedPartners : partnerRuns.Take(2));
        }

        if (runsToQuery.Count == 0)
            return Result<IReadOnlyList<GroundedPassage>>.Success([]);

        var need = BuildRagNeed(project, primaryPage);
        var passages = new List<GroundedPassage>();
        var seenText = new HashSet<string>(StringComparer.Ordinal);

        foreach (var run in runsToQuery)
        {
            var answer = await rag.QueryAsync(
                new GeekCrawlerRagQuery(need, run.RunId, run.CrawlType, TopK: 6), ct).ConfigureAwait(false);
            if (answer is null)
            {
                return Result<IReadOnlyList<GroundedPassage>>.Failure(
                    "The RAG library is not configured, so supporting passages could not be retrieved.",
                    VideoFailureCodes.NotConfigured);
            }

            if (answer.Failed)
            {
                return Result<IReadOnlyList<GroundedPassage>>.Failure(
                    $"The RAG library failed while querying '{run.Name}': {answer.Error ?? "no reason given"}.",
                    VideoFailureCodes.StoreUnavailable);
            }

            foreach (var page in answer.Pages)
            {
                foreach (var p in page.Paragraphs)
                {
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    var trimmed = p.Trim();
                    if (seenText.Add(trimmed))
                    {
                        passages.Add(new GroundedPassage(
                            page.Url,
                            page.Title ?? string.Empty,
                            Truncate(trimmed, MaxPassageCharacters)));
                        if (passages.Count >= MaxSupportingPassages)
                            return Result<IReadOnlyList<GroundedPassage>>.Success(passages);
                    }
                }
            }
        }

        return Result<IReadOnlyList<GroundedPassage>>.Success(passages);
    }

    private Result<(VideoStoryboardDto Candidate, UpsertVideoStoryboardCommand Command)> BuildCandidate(
        Guid workspaceId,
        VideoProjectDto project,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        GeneratedStoryboardOutput generated,
        int expectedVersion)
    {
        if (generated.Scenes is null || generated.Scenes.Count == 0)
        {
            return Result<(VideoStoryboardDto, UpsertVideoStoryboardCommand)>.Failure(
                "Model returned an empty storyboard without scenes.",
                VideoFailureCodes.StoreUnavailable);
        }

        var rawScenes = generated.Scenes
            .Where(s => s is not null && !string.IsNullOrWhiteSpace(s.NarrationText))
            .ToList();
        if (rawScenes.Count == 0)
        {
            return Result<(VideoStoryboardDto, UpsertVideoStoryboardCommand)>.Failure(
                "Model returned scenes without usable narration text.",
                VideoFailureCodes.StoreUnavailable);
        }

        var title = SanitizeGeneratedCopy(CleanText(generated.Title, project.SourceTitle));
        if (string.IsNullOrWhiteSpace(title))
            title = SanitizeGeneratedCopy(project.SourceTitle);
        if (title.Length > 300)
            title = title[..300].Trim();

        var description = SanitizeGeneratedCopy(CleanText(generated.Description, string.Empty));
        if (string.IsNullOrWhiteSpace(description))
        {
            return Result<(VideoStoryboardDto, UpsertVideoStoryboardCommand)>.Failure(
                "Model returned an empty YouTube description.",
                VideoFailureCodes.StoreUnavailable);
        }

        var tags = (generated.Tags ?? [])
            .Select(t => SanitizeGeneratedCopy(CleanTag(t)))
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(15)
            .ToList();

        if (ContainsMarkup(title) || ContainsMarkup(description)
            || tags.Any(ContainsMarkup)
            || rawScenes.Any(s => ContainsMarkup(s.NarrationText)
                || ContainsMarkup(s.ChapterTitle)
                || ContainsMarkup(s.TitleOverlay)
                || ContainsMarkup(s.ShortHookHint)
                || (s.CalloutPoints?.Any(ContainsMarkup) ?? false)))
        {
            return Result<(VideoStoryboardDto, UpsertVideoStoryboardCommand)>.Failure(
                "Generated storyboard contained HTML or Markdown markup instead of structured plain text.",
                VideoFailureCodes.StoreUnavailable);
        }

        var voiceId = string.IsNullOrWhiteSpace(tenantBrand.DefaultVoiceId)
            ? VideoBrandRules.DefaultVoiceId
            : tenantBrand.DefaultVoiceId.Trim();
        var canvasColor = string.IsNullOrWhiteSpace(tenantBrand.ThemeTokens?.CanvasColor)
            ? VideoBrandRules.DefaultCanvasColor
            : tenantBrand.ThemeTokens.CanvasColor.Trim();
        var fps = tenantBrand.DefaultFps > 0 ? tenantBrand.DefaultFps : VideoBrandRules.DefaultFps;

        var scenes = BuildScenes(rawScenes, tenantBrand, brandProfile);
        var projectStatus = string.Equals(project.Status, VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal)
            ? VideoProjectStatuses.DemoPreviewOnly
            : project.Status is VideoProjectStatuses.Draft
                or VideoProjectStatuses.Scripting
                or VideoProjectStatuses.Failed
                ? VideoProjectStatuses.StoryboardReady
                : null;

        var candidate = new VideoStoryboardDto(
            Id: Guid.Empty,
            WorkspaceId: workspaceId,
            VideoProjectId: project.Id,
            Title: title,
            Description: description,
            Tags: tags,
            VoiceId: voiceId,
            CanvasColor: canvasColor,
            AspectRatio: VideoAspectRatios.Landscape16x9,
            Fps: fps,
            Scenes: scenes,
            GuardrailReport: GuardrailReportDto.Empty,
            Version: expectedVersion,
            UpdatedAt: _clock.GetUtcNow());

        var command = new UpsertVideoStoryboardCommand(
            ExpectedVersion: expectedVersion,
            Title: title,
            Description: description,
            Tags: tags,
            VoiceId: voiceId,
            CanvasColor: canvasColor,
            AspectRatio: VideoAspectRatios.Landscape16x9,
            Fps: fps,
            Scenes: scenes,
            GuardrailReport: null,
            ProjectStatus: projectStatus);

        return Result<(VideoStoryboardDto, UpsertVideoStoryboardCommand)>.Success((candidate, command));
    }

    private static List<VideoSceneDto> BuildScenes(
        IReadOnlyList<GeneratedStoryboardScene> rawScenes,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile)
    {
        var scenes = new List<VideoSceneDto>(rawScenes.Count);
        var mascotCounter = 0;

        for (var i = 0; i < rawScenes.Count; i++)
        {
            var raw = rawScenes[i];
            var preset = NormalizePreset(raw.VisualPreset, i, rawScenes.Count);
            var slot = ResolveAssetSlot(raw.AssetSlot, preset, ref mascotCounter);

            var layers = new List<VideoSceneLayerDto>
            {
                BuildBrandAssetLayer(slot, tenantBrand),
            };

            if (preset == VideoVisualPresets.CtaOutro && !string.Equals(slot, "logo_light", StringComparison.Ordinal))
                layers.Add(BuildBrandAssetLayer("logo_light", tenantBrand));

            foreach (var point in (raw.CalloutPoints ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Take(4))
            {
                var cleanPoint = SanitizeGeneratedCopy(point);
                if (cleanPoint.Length > 0)
                    layers.Add(new VideoSceneLayerDto(Kind: "callout", Text: cleanPoint));
            }

            if (preset == VideoVisualPresets.CtaOutro
                && !string.IsNullOrWhiteSpace(brandProfile?.PrimaryCtaUrl)
                && layers.All(l => !string.Equals(l.Kind, "callout", StringComparison.Ordinal)))
            {
                layers.Add(new VideoSceneLayerDto(Kind: "callout", Text: brandProfile.PrimaryCtaUrl.Trim()));
            }

            var chapterTitle = SanitizeGeneratedCopy(CleanText(raw.ChapterTitle, $"Scene {i + 1}"));
            if (string.IsNullOrWhiteSpace(chapterTitle))
                chapterTitle = $"Scene {i + 1}";
            var narration = SanitizeGeneratedCopy(raw.NarrationText);
            var titleOverlayRaw = string.IsNullOrWhiteSpace(raw.TitleOverlay) ? null : SanitizeGeneratedCopy(raw.TitleOverlay);
            var titleOverlay = string.IsNullOrWhiteSpace(titleOverlayRaw) ? null : titleOverlayRaw;
            var shortHookRaw = raw.ShortCandidate
                ? (string.IsNullOrWhiteSpace(raw.ShortHookHint) ? titleOverlay ?? chapterTitle : SanitizeGeneratedCopy(raw.ShortHookHint))
                : null;
            var shortHookHint = string.IsNullOrWhiteSpace(shortHookRaw) ? null : shortHookRaw;

            scenes.Add(new VideoSceneDto(
                SceneId: $"scene-{i + 1}",
                ChapterTitle: chapterTitle,
                NarrationText: narration,
                VisualPreset: preset,
                Layers: layers,
                TitleOverlay: titleOverlay,
                GeneratedVisualMediaId: null,
                ShortCandidate: raw.ShortCandidate,
                ShortHookHint: shortHookHint,
                EstimatedDurationMs: EstimateDurationMs(narration)));
        }

        if (!scenes.Any(s => s.ShortCandidate))
        {
            var candidateIndex = scenes.FindIndex(s =>
                s.VisualPreset is not VideoVisualPresets.LogoIntro and not VideoVisualPresets.CtaOutro);
            if (candidateIndex < 0) candidateIndex = 0;
            var picked = scenes[candidateIndex];
            scenes[candidateIndex] = picked with
            {
                ShortCandidate = true,
                ShortHookHint = string.IsNullOrWhiteSpace(picked.ShortHookHint)
                    ? picked.TitleOverlay ?? picked.ChapterTitle
                    : picked.ShortHookHint,
            };
        }

        return scenes;
    }

    private static VideoSceneLayerDto BuildBrandAssetLayer(string slot, TenantBrandDto tenantBrand)
    {
        if (tenantBrand.BrandAssets is not null && tenantBrand.BrandAssets.TryGetValue(slot, out var assetRef)
            && !string.IsNullOrWhiteSpace(assetRef))
        {
            var trimmed = assetRef.Trim();
            if (Guid.TryParse(trimmed, out var mediaId))
                return new VideoSceneLayerDto(Kind: "brand_asset", AssetSlot: slot, MediaId: mediaId);

            return new VideoSceneLayerDto(
                Kind: "brand_asset",
                AssetSlot: slot,
                Props: JsonSerializer.SerializeToElement(new { assetRef = trimmed }, SchemaJsonOpts));
        }

        if (string.Equals(slot, "logo_light", StringComparison.Ordinal) && tenantBrand.LogoMediaId is { } logoId)
            return new VideoSceneLayerDto(Kind: "brand_asset", AssetSlot: slot, MediaId: logoId);

        return new VideoSceneLayerDto(Kind: "brand_asset", AssetSlot: slot);
    }

    private static string NormalizePreset(string? rawPreset, int index, int count)
    {
        var candidate = (rawPreset ?? string.Empty).Trim().ToLowerInvariant();
        if (VideoVisualPresets.IsGeneratable(candidate))
            return candidate;

        if (index == 0) return VideoVisualPresets.LogoIntro;
        if (index == count - 1) return VideoVisualPresets.CtaOutro;
        return index % 2 == 1 ? VideoVisualPresets.MascotExplainer : VideoVisualPresets.FeatureCallout;
    }

    private static string ResolveAssetSlot(string? rawSlot, string preset, ref int mascotCounter)
    {
        var normalized = (rawSlot ?? string.Empty).Trim().ToLowerInvariant();
        if (CanonicalBrandSlots.Contains(normalized, StringComparer.Ordinal))
            return normalized;

        return preset switch
        {
            VideoVisualPresets.LogoIntro => "logo_light",
            VideoVisualPresets.CtaOutro => "outro_card",
            _ => MascotSlots[mascotCounter++ % MascotSlots.Length],
        };
    }

    private static int EstimateDurationMs(string narrationText)
    {
        var words = narrationText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        var seconds = Math.Max(3.0, Math.Round(words / WordsPerSecond, 1, MidpointRounding.AwayFromZero));
        return (int)(seconds * 1000);
    }

    private static string BuildSystemPrompt(
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        IReadOnlyList<BrandPolicyRule> policyRules)
    {
        var brandName = !string.IsNullOrWhiteSpace(brandProfile?.CanonicalBrandName)
            ? brandProfile.CanonicalBrandName.Trim()
            : (!string.IsNullOrWhiteSpace(tenantBrand.AppName) ? tenantBrand.AppName.Trim() : "the brand");

        var sb = new StringBuilder();
        sb.AppendLine($"You design grounded 16:9 YouTube Long-Form video storyboards for {brandName}.");
        sb.AppendLine("Return structured JSON matching the provided schema. Never return Markdown syntax (#, **, *, backticks, [label](url)) or HTML tags (<...>) inside any text field.");
        sb.AppendLine();
        sb.AppendLine("Scene rules:");
        sb.AppendLine("- Produce 5 to 10 ordered scenes: open with logo_intro, cover grounded explainer/feature/comparison beats, and close with cta_outro.");
        sb.AppendLine($"- visualPreset MUST be one of: {string.Join(", ", VideoVisualPresets.Generatable)}.");
        sb.AppendLine($"- assetSlot MUST be one of: {string.Join(", ", CanonicalBrandSlots)}.");
        sb.AppendLine("- Use logo_light on logo_intro, cycle mascot_front, mascot_left, mascot_right across explainer/feature/comparison scenes, and use outro_card on cta_outro.");
        sb.AppendLine("- Mark at least one contiguous group of 1 to 3 self-contained body scenes with shortCandidate = true and a punchy plain-text shortHookHint.");
        sb.AppendLine();
        sb.AppendLine("Grounding and copy guardrail rules:");
        sb.AppendLine("- Ground EVERY feature, integration, metric, price, and capability strictly in <source_page>, <project_brief>, and <rag_evidence>. Never invent facts, numbers, or customer stories.");
        sb.AppendLine("- Write natural spoken full sentences in narrationText and description.");
        sb.AppendLine("- NEVER use em dashes, en dashes, or hyphens as dashes. Use commas, colons, or periods.");
        sb.AppendLine("- Always say \"small businesses\"; never write \"SMB\" or \"SMBs\".");
        if (!string.IsNullOrWhiteSpace(brandProfile?.CanonicalBrandName))
            sb.AppendLine($"- Always spell the brand name exactly as \"{brandProfile.CanonicalBrandName.Trim()}\".");
        foreach (var rule in policyRules.Where(r => r.IsActive && (r.PlatformScope is null || string.Equals(r.PlatformScope, PostPlatforms.YouTube, StringComparison.OrdinalIgnoreCase))))
        {
            var hint = string.IsNullOrWhiteSpace(rule.ReplacementOrHint) ? rule.Pattern : rule.ReplacementOrHint;
            sb.AppendLine($"- Brand policy ({rule.RuleType}, {rule.Severity}): {hint}");
        }

        return sb.ToString();
    }

    private static string BuildUserPrompt(
        VideoProjectDto project,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        IReadOnlyList<BrandPolicyRule> policyRules,
        GroundedSource source)
    {
        var canvas = string.IsNullOrWhiteSpace(tenantBrand.ThemeTokens?.CanvasColor)
            ? VideoBrandRules.DefaultCanvasColor
            : tenantBrand.ThemeTokens.CanvasColor.Trim();
        var voice = string.IsNullOrWhiteSpace(tenantBrand.DefaultVoiceId)
            ? VideoBrandRules.DefaultVoiceId
            : tenantBrand.DefaultVoiceId.Trim();

        var sb = new StringBuilder();
        sb.AppendLine($"Project title: {project.SourceTitle}");
        sb.AppendLine($"Content angle: {project.ContentAngle} ({AngleGuidance(project.ContentAngle)})");
        if (!string.IsNullOrWhiteSpace(source.Url))
            sb.AppendLine($"Source URL: {source.Url}");
        if (!string.IsNullOrWhiteSpace(source.ProjectName))
            sb.AppendLine($"RAG project: {source.ProjectName}");

        sb.AppendLine();
        sb.AppendLine("<brand_kit>");
        if (!string.IsNullOrWhiteSpace(brandProfile?.CanonicalBrandName ?? tenantBrand.AppName))
            sb.AppendLine($"Brand name: {brandProfile?.CanonicalBrandName ?? tenantBrand.AppName}");
        if (!string.IsNullOrWhiteSpace(brandProfile?.CanonicalDomain))
            sb.AppendLine($"Brand domain: {brandProfile.CanonicalDomain}");
        if (!string.IsNullOrWhiteSpace(brandProfile?.PrimaryCtaText))
            sb.AppendLine($"Primary CTA: {brandProfile.PrimaryCtaText}");
        if (!string.IsNullOrWhiteSpace(brandProfile?.PrimaryCtaUrl))
            sb.AppendLine($"Primary CTA URL: {brandProfile.PrimaryCtaUrl}");
        sb.AppendLine($"Canvas color: {canvas}");
        sb.AppendLine($"Default narration voice: {voice}");
        sb.AppendLine($"Available asset slots: {string.Join(", ", CanonicalBrandSlots)}");
        if (policyRules.Count > 0)
            sb.AppendLine($"Active brand policy rule count: {policyRules.Count}");
        sb.AppendLine("</brand_kit>");

        if (!string.IsNullOrWhiteSpace(source.BriefSummary))
        {
            sb.AppendLine();
            sb.AppendLine("<project_brief>");
            sb.AppendLine(source.BriefSummary);
            sb.AppendLine("</project_brief>");
        }

        if (!string.IsNullOrWhiteSpace(source.PageText))
        {
            sb.AppendLine();
            sb.AppendLine("<source_page>");
            sb.AppendLine($"Title: {source.Title}");
            if (!string.IsNullOrWhiteSpace(source.Url))
                sb.AppendLine($"URL: {source.Url}");
            sb.AppendLine(Truncate(source.PageText, MaxSourceCharacters));
            sb.AppendLine("</source_page>");
        }

        if (source.SupportingPassages.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("<rag_evidence>");
            foreach (var passage in source.SupportingPassages)
            {
                sb.AppendLine($"[{passage.Url}] {passage.Title}: {passage.Text}");
            }
            sb.AppendLine("</rag_evidence>");
        }

        return sb.ToString();
    }

    private static string AngleGuidance(string contentAngle) => contentAngle switch
    {
        VideoContentAngles.Educational => "teach the concept step by step in plain language, with concrete examples, before mentioning any tool",
        VideoContentAngles.Problem => "focus on the operational bottleneck and cost of manual work before the solution",
        VideoContentAngles.Prize => "focus on measurable business outcomes, saved hours, and smoother execution",
        VideoContentAngles.SoftwareTutorial => "teach someone who has never used the software to do the task themselves, one action at a time",
        VideoContentAngles.News => "focus on what changed and practical steps small businesses can take immediately",
        _ => "provide a structured walkthrough of what the tool does, who it fits, and how to deploy it",
    };

    private static string BuildRagNeed(VideoProjectDto project, LoadedPage? page)
    {
        var subject = string.IsNullOrWhiteSpace(page?.Title) ? project.SourceTitle : page.Title;
        return project.ContentAngle switch
        {
            VideoContentAngles.Educational => $"core concepts, step by step explanations, and practical examples for understanding {subject}",
            VideoContentAngles.Problem => $"problems and manual workflow bottlenecks solved by {subject}",
            VideoContentAngles.Prize => $"key features, benefits, and practical outcomes of {subject}",
            VideoContentAngles.SoftwareTutorial => $"how to install, sign in to, set up, and use {subject}, step by step, with the names of screens, buttons, and settings",
            VideoContentAngles.News => $"capabilities and business applications of {subject}",
            _ => $"how {subject} works, core capabilities, integrations, and use cases",
        };
    }

    private static bool MatchesTopicOrUrl(string runName, VideoProjectDto project)
    {
        var haystack = $"{project.SourceTitle} {project.SourceUrl}".ToLowerInvariant();
        foreach (var part in runName.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var host = Uri.TryCreate(part, UriKind.Absolute, out var uri) ? uri.Host : part;
            var label = host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
            var stem = label.Split('.')[0];
            if (stem.Length >= 3 && haystack.Contains(stem.ToLowerInvariant(), StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string? ExtractBriefSummary(string? briefJson)
    {
        if (string.IsNullOrWhiteSpace(briefJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(briefJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var sb = new StringBuilder();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                    sb.AppendLine(CultureInfo.InvariantCulture, $"{prop.Name}: {prop.Value.GetString()!.Trim()}");
                else if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    var items = prop.Value.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                        .Select(x => x.GetString()!.Trim())
                        .Take(6)
                        .ToList();
                    if (items.Count > 0)
                        sb.AppendLine(CultureInfo.InvariantCulture, $"{prop.Name}: {string.Join("; ", items)}");
                }
            }

            var text = sb.ToString().Trim();
            return text.Length == 0 ? null : Truncate(text, 2500);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ExtractPageTextFromBlocks(GeekCrawlerPageDto page, string address)
    {
        var sb = new StringBuilder();
        if (page.Blocks is { ValueKind: JsonValueKind.Array } array)
        {
            var section = new List<JsonElement>();

            void FlushSection()
            {
                if (section.Count == 0) return;
                var element = JsonSerializer.SerializeToElement(section, SchemaJsonOpts);
                foreach (var paragraph in GccCorpusBlockMapper.MapBlocks(element, address))
                {
                    var line = FlattenParagraph(paragraph);
                    if (!string.IsNullOrWhiteSpace(line))
                        sb.AppendLine(line);
                }
                section.Clear();
            }

            foreach (var block in array.EnumerateArray())
            {
                if (GccCorpusBlockMapper.ReadHeading(block) is { } heading)
                {
                    FlushSection();
                    sb.AppendLine(heading.Text);
                }
                else
                {
                    section.Add(block);
                }
            }

            FlushSection();
        }

        if (sb.Length == 0 && !string.IsNullOrWhiteSpace(page.Excerpt))
            sb.AppendLine(page.Excerpt.Trim());

        return sb.ToString().Trim();
    }

    private static string FlattenParagraph(Paragraph paragraph) => paragraph switch
    {
        TextParagraph t => string.Concat(t.Runs.Select(r => r.Text)).Trim(),
        QuoteParagraph q => string.Concat(q.Runs.Select(r => r.Text)).Trim(),
        ListParagraph l => string.Join(" ", l.Items.Select(runs => string.Concat(runs.Select(r => r.Text)).Trim())).Trim(),
        DefinitionParagraph d => string.Join(" ", d.Items.Select(item =>
            $"{string.Concat(item.Term.Select(r => r.Text)).Trim()}: {string.Concat(item.Definition.Select(r => r.Text)).Trim()}")).Trim(),
        CodeParagraph c => c.Code.Trim(),
        _ => string.Empty,
    };

    private static bool IsUsablePage(GeekCrawlerPageDto page, string wantedKey)
    {
        if (page.StatusCode != 200 || page.FailureReason is not null)
            return false;
        var address = string.IsNullOrWhiteSpace(page.FinalUrl) ? page.Url : page.FinalUrl;
        return Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && CanonicalUrlKey(uri.GetLeftPart(UriPartial.Path)) == wantedKey;
    }

    private static bool UrlsMatch(string? address, Uri wantedUri)
    {
        if (string.IsNullOrWhiteSpace(address) || !Uri.TryCreate(address, UriKind.Absolute, out var actual))
            return false;
        return CanonicalUrlKey(actual.GetLeftPart(UriPartial.Path))
            == CanonicalUrlKey(wantedUri.GetLeftPart(UriPartial.Path));
    }

    private static Result<Uri?> TryParseSourceUri(string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl))
            return Result<Uri?>.Success(null);

        if (!Uri.TryCreate(sourceUrl.Trim(), UriKind.Absolute, out var wantedUri)
            || (wantedUri.Scheme != Uri.UriSchemeHttp && wantedUri.Scheme != Uri.UriSchemeHttps))
        {
            return Result<Uri?>.Failure(
                "sourceUrl must be an absolute http or https URL.",
                VideoFailureCodes.InvalidRequest);
        }

        return Result<Uri?>.Success(wantedUri);
    }

    private static string NormalizeHost(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;

    private static IReadOnlyList<string> BuildUrlSeeds(Uri wantedUri)
    {
        var trimmedPath = wantedUri.AbsolutePath.TrimEnd('/');
        var port = wantedUri.IsDefaultPort ? -1 : wantedUri.Port;

        var hosts = new List<string> { wantedUri.Host };
        if (wantedUri.HostNameType == UriHostNameType.Dns)
        {
            var bareHost = NormalizeHost(wantedUri.Host);
            hosts.Add(bareHost);
            hosts.Add("www." + bareHost);
        }

        var seeds = new List<string> { wantedUri.AbsoluteUri };
        var rootOrPath = trimmedPath.Length == 0 ? "/" : trimmedPath;

        foreach (var scheme in UrlSeedSchemes)
        {
            foreach (var host in hosts.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var builder = new UriBuilder(scheme, host, port, rootOrPath);
                var normalized = builder.Uri.GetLeftPart(UriPartial.Path);
                var withoutSlash = normalized.TrimEnd('/');
                if (withoutSlash.Length > 0)
                    seeds.Add(withoutSlash);
                seeds.Add(withoutSlash + "/");
            }
        }

        if (!string.IsNullOrEmpty(wantedUri.Query))
        {
            var baseNoSlash = wantedUri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            seeds.Add(baseNoSlash + wantedUri.Query);
            seeds.Add(baseNoSlash + "/" + wantedUri.Query);
        }

        return seeds
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxUrlSeeds)
            .ToList();
    }

    private static string CanonicalUrlKey(string address)
    {
        var key = address.Trim().ToLowerInvariant();
        var schemeAt = key.IndexOf("://", StringComparison.Ordinal);
        if (schemeAt >= 0) key = key[(schemeAt + 3)..];
        if (key.StartsWith("www.", StringComparison.Ordinal)) key = key[4..];
        return key.TrimEnd('/');
    }

    private static string MapCorporaFailureCode(string message)
    {
        if (message.Contains("no longer one of yours", StringComparison.OrdinalIgnoreCase))
            return VideoFailureCodes.NotFound;
        if (message.Contains("could not be reached", StringComparison.OrdinalIgnoreCase))
            return VideoFailureCodes.StoreUnavailable;
        return VideoFailureCodes.InvalidRequest;
    }

    private static string CleanText(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    /// <summary>
    /// Deterministically normalizes LLM-generated and news-derived copy so banned Unicode dashes
    /// (em/en/non-breaking hyphens), hyphen-as-dash punctuation, and SMB abbreviations are cleaned
    /// into natural prose before <see cref="VideoGuardrailValidator"/> runs.
    /// </summary>
    internal static string SanitizeGeneratedCopy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        var text = value.Trim();

        // Preserve compound words that used Unicode hyphen variants (e.g., W-2, 1099-NEC, real-time).
        text = CompoundUnicodeHyphenPattern().Replace(text, "-");

        // Convert numeric en-dash / figure-dash ranges (e.g., 5–10 hours, 2025–2026) into spoken ranges.
        text = NumericRangeDashPattern().Replace(text, " to ");

        // Remove dashes adjacent to sentence boundaries or existing punctuation so we never produce ". ," or ", ,".
        text = LeadingOrPostPunctuationDashPattern().Replace(text, string.Empty);
        text = TrailingOrPrePunctuationDashPattern().Replace(text, string.Empty);

        // Replace remaining inline banned dashes and spaced/double hyphens with a clean comma separator.
        text = InlineBannedDashPattern().Replace(text, ", ");

        // Expand SMB / SMBs to "small business" / "small businesses", preserving sentence-initial capitalization.
        text = SmbsWordPattern().Replace(text, match =>
            IsSentenceStart(text, match.Index) ? "Small businesses" : "small businesses");
        text = SmbWordPattern().Replace(text, match =>
            IsSentenceStart(text, match.Index) ? "Small business" : "small business");

        text = MultiSpacePattern().Replace(text, " ");
        return text.Trim();
    }

    private static bool IsSentenceStart(string text, int index)
    {
        for (var i = index - 1; i >= 0; i--)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch)) continue;
            return ch is '.' or '!' or '?' or ':';
        }
        return true;
    }

    private static string CleanTag(string? tag) =>
        string.IsNullOrWhiteSpace(tag) ? string.Empty : tag.Trim().TrimStart('#');

    private static bool ContainsMarkup(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("```", StringComparison.Ordinal)
            || HtmlTagPattern().IsMatch(text)
            || MarkdownPattern().IsMatch(text);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static string ClampText(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength].TrimEnd();

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTimeOffset? ParseNewsPublishedAt(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    private static string BuildScriptSystemPrompt(
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        IReadOnlyList<BrandPolicyRule> policyRules)
    {
        var sb = new StringBuilder(BuildSystemPrompt(tenantBrand, brandProfile, policyRules));
        sb.AppendLine("- Base EVERY scene strictly on <operator_script>. Preserve the operator's core message and facts without inventing new claims.");
        return sb.ToString();
    }

    private static string BuildScriptUserPrompt(
        VideoProjectDto project,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        IReadOnlyList<BrandPolicyRule> policyRules,
        string scriptText)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Project title: {project.SourceTitle}");
        sb.AppendLine($"Content angle: {project.ContentAngle} ({AngleGuidance(project.ContentAngle)})");
        AppendBrandKitXml(sb, tenantBrand, brandProfile, policyRules);
        sb.AppendLine();
        sb.AppendLine("<operator_script>");
        sb.AppendLine(Truncate(scriptText, MaxScriptCharacters));
        sb.AppendLine("</operator_script>");
        return sb.ToString();
    }

    private static string BuildNewsSystemPrompt(
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        IReadOnlyList<BrandPolicyRule> policyRules)
    {
        var sb = new StringBuilder(BuildSystemPrompt(tenantBrand, brandProfile, policyRules));
        sb.AppendLine("- Ground EVERY factual statement strictly in <verified_news_article> (headline, publisher, published date, URL). Never fabricate quotes, figures, product details, or unverified background facts.");
        sb.AppendLine("- Frame the practical takeaway for small businesses without claiming facts outside the verified headline.");
        return sb.ToString();
    }

    private static string BuildNewsUserPrompt(
        VideoProjectDto project,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        IReadOnlyList<BrandPolicyRule> policyRules,
        VerifiedNewsArticleDto article)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Project title: {project.SourceTitle}");
        sb.AppendLine($"Content angle: {VideoContentAngles.News} ({AngleGuidance(VideoContentAngles.News)})");
        AppendBrandKitXml(sb, tenantBrand, brandProfile, policyRules);
        sb.AppendLine();
        sb.AppendLine("<verified_news_article>");
        sb.AppendLine($"Headline: {article.Headline}");
        if (!string.IsNullOrWhiteSpace(article.PublisherName))
            sb.AppendLine($"Publisher: {article.PublisherName}");
        if (article.DatePublished is { } published)
            sb.AppendLine($"DatePublished: {published.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        if (!string.IsNullOrWhiteSpace(article.ResolvedUrl))
            sb.AppendLine($"SourceUrl: {article.ResolvedUrl}");
        sb.AppendLine("</verified_news_article>");
        return sb.ToString();
    }

    private static void AppendBrandKitXml(
        StringBuilder sb,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        IReadOnlyList<BrandPolicyRule> policyRules)
    {
        var canvas = string.IsNullOrWhiteSpace(tenantBrand.ThemeTokens?.CanvasColor)
            ? VideoBrandRules.DefaultCanvasColor
            : tenantBrand.ThemeTokens.CanvasColor.Trim();
        var voice = string.IsNullOrWhiteSpace(tenantBrand.DefaultVoiceId)
            ? VideoBrandRules.DefaultVoiceId
            : tenantBrand.DefaultVoiceId.Trim();

        sb.AppendLine();
        sb.AppendLine("<brand_kit>");
        if (!string.IsNullOrWhiteSpace(brandProfile?.CanonicalBrandName ?? tenantBrand.AppName))
            sb.AppendLine($"Brand name: {brandProfile?.CanonicalBrandName ?? tenantBrand.AppName}");
        if (!string.IsNullOrWhiteSpace(brandProfile?.CanonicalDomain))
            sb.AppendLine($"Brand domain: {brandProfile.CanonicalDomain}");
        if (!string.IsNullOrWhiteSpace(brandProfile?.PrimaryCtaText))
            sb.AppendLine($"Primary CTA: {brandProfile.PrimaryCtaText}");
        if (!string.IsNullOrWhiteSpace(brandProfile?.PrimaryCtaUrl))
            sb.AppendLine($"Primary CTA URL: {brandProfile.PrimaryCtaUrl}");
        sb.AppendLine($"Canvas color: {canvas}");
        sb.AppendLine($"Default narration voice: {voice}");
        sb.AppendLine($"Available asset slots: {string.Join(", ", CanonicalBrandSlots)}");
        if (policyRules.Count > 0)
            sb.AppendLine($"Active brand policy rule count: {policyRules.Count}");
        sb.AppendLine("</brand_kit>");
    }

    private static List<ScriptSegment> ParseScriptSegments(string rawText)
    {
        var normalized = rawText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var rawBlocks = ParagraphBreakPattern().Split(normalized)
            .Select(b => b.Trim())
            .Where(b => b.Length > 0)
            .ToList();

        var segments = new List<ScriptSegment>();
        string? pendingHeading = null;

        foreach (var block in rawBlocks)
        {
            var lines = block.Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .ToList();
            if (lines.Count == 0) continue;

            if (lines.Count == 1 && TryExtractHeading(lines[0], out var standaloneHeading))
            {
                if (pendingHeading is not null)
                    segments.Add(new ScriptSegment(pendingHeading, pendingHeading));
                pendingHeading = standaloneHeading;
                continue;
            }

            string? heading = pendingHeading;
            pendingHeading = null;
            var bodyStart = 0;

            if (lines.Count > 1 && TryExtractHeading(lines[0], out var inlineHeading))
            {
                heading ??= inlineHeading;
                bodyStart = 1;
            }

            var body = string.Join(" ", lines.Skip(bodyStart)).Trim();
            if (body.Length == 0 && heading is not null)
                body = heading;

            if (body.Length > 0)
                segments.Add(new ScriptSegment(heading, body));
        }

        if (pendingHeading is not null)
            segments.Add(new ScriptSegment(pendingHeading, pendingHeading));

        if (segments.Count == 1)
        {
            var only = segments[0];
            var sentences = SplitSentences(only.Body);
            if (sentences.Count >= 3)
            {
                var chunkCount = sentences.Count >= 6 ? 4 : 3;
                var split = new List<ScriptSegment>(chunkCount);
                for (var i = 0; i < chunkCount; i++)
                {
                    var start = i * sentences.Count / chunkCount;
                    var end = (i + 1) * sentences.Count / chunkCount;
                    var text = string.Join(" ", sentences.Skip(start).Take(Math.Max(1, end - start))).Trim();
                    var title = i == 0 ? only.Heading : null;
                    split.Add(new ScriptSegment(title, text));
                }
                return split;
            }
        }

        if (segments.Count > MaxDeterministicSegments)
        {
            var mergedTail = string.Join(" ", segments.Skip(MaxDeterministicSegments - 1).Select(s => s.Body));
            var lastKept = segments[MaxDeterministicSegments - 1];
            segments = [.. segments.Take(MaxDeterministicSegments - 1), new ScriptSegment(lastKept.Heading, mergedTail)];
        }

        return segments;
    }

    private static bool TryExtractHeading(string line, out string heading)
    {
        heading = string.Empty;
        var trimmed = line.Trim();
        if (trimmed.Length == 0) return false;

        if (trimmed.StartsWith('#'))
        {
            var stripped = trimmed.TrimStart('#').Trim().TrimEnd(':').Trim();
            if (stripped.Length > 0)
            {
                heading = stripped;
                return true;
            }
        }

        if (trimmed.Length <= 80 && trimmed.EndsWith(':') && !trimmed.Contains(". ", StringComparison.Ordinal))
        {
            var stripped = trimmed.TrimEnd(':').Trim();
            if (stripped.Length > 0)
            {
                heading = stripped;
                return true;
            }
        }

        return false;
    }

    private static List<string> SplitSentences(string text)
    {
        return SentenceBoundaryPattern().Split(text.Trim())
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();
    }

    private static List<VideoSceneDto> BuildDeterministicScriptScenes(
        IReadOnlyList<ScriptSegment> segments,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile)
    {
        var scenes = new List<VideoSceneDto>(segments.Count);
        var mascotCounter = 0;
        var midPresets = new[]
        {
            VideoVisualPresets.MascotExplainer,
            VideoVisualPresets.FeatureCallout,
            VideoVisualPresets.ComparisonCard,
        };

        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var preset = i == 0
                ? VideoVisualPresets.LogoIntro
                : (i == segments.Count - 1 && segments.Count > 1
                    ? VideoVisualPresets.CtaOutro
                    : midPresets[(i - 1) % midPresets.Length]);

            var slot = ResolveAssetSlot(null, preset, ref mascotCounter);
            var layers = new List<VideoSceneLayerDto> { BuildBrandAssetLayer(slot, tenantBrand) };
            if (preset == VideoVisualPresets.CtaOutro && !string.Equals(slot, "logo_light", StringComparison.Ordinal))
                layers.Add(BuildBrandAssetLayer("logo_light", tenantBrand));
            if (preset == VideoVisualPresets.CtaOutro && !string.IsNullOrWhiteSpace(brandProfile?.PrimaryCtaUrl))
                layers.Add(new VideoSceneLayerDto(Kind: "callout", Text: brandProfile.PrimaryCtaUrl.Trim()));

            var defaultTitle = i == 0
                ? "Introduction"
                : (preset == VideoVisualPresets.CtaOutro ? "Next Steps" : $"Key Point {i}");
            var chapterTitle = ClampText(CleanText(segment.Heading, defaultTitle), 140);
            var isShortCandidate = segments.Count >= 3
                ? i > 0 && i < segments.Count - 1
                : i == 0;
            var hookHint = isShortCandidate
                ? ClampText(FirstSentenceOr(segment.Body, chapterTitle), 120)
                : null;

            scenes.Add(new VideoSceneDto(
                SceneId: $"scene-{i + 1}",
                ChapterTitle: chapterTitle,
                NarrationText: segment.Body,
                VisualPreset: preset,
                Layers: layers,
                TitleOverlay: chapterTitle,
                GeneratedVisualMediaId: null,
                ShortCandidate: isShortCandidate,
                ShortHookHint: hookHint,
                EstimatedDurationMs: EstimateDurationMs(segment.Body)));
        }

        return scenes;
    }

    private static (string Title, string Description, IReadOnlyList<string> Tags, List<VideoSceneDto> Scenes) BuildDeterministicNewsStoryboard(
        VideoProjectDto project,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        VerifiedNewsArticleDto article)
    {
        var brandName = !string.IsNullOrWhiteSpace(brandProfile?.CanonicalBrandName)
            ? brandProfile.CanonicalBrandName.Trim()
            : (!string.IsNullOrWhiteSpace(tenantBrand.AppName) ? tenantBrand.AppName.Trim() : "our team");
        var publisherText = string.IsNullOrWhiteSpace(article.PublisherName)
            ? "a verified news publisher"
            : article.PublisherName.Trim();
        var dateText = article.DatePublished is { } pub
            ? $" on {pub.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture)}"
            : string.Empty;
        var ctaText = !string.IsNullOrWhiteSpace(brandProfile?.PrimaryCtaText)
            ? brandProfile.PrimaryCtaText.Trim()
            : $"Follow {brandName} for practical updates built for small businesses.";

        var rawScenes = new List<GeneratedStoryboardScene>
        {
            new(
                ChapterTitle: "Verified Headline",
                NarrationText: $"Here is a verified news update reported by {publisherText}{dateText}: {article.Headline}.",
                VisualPreset: VideoVisualPresets.LogoIntro,
                TitleOverlay: ClampText(article.Headline, 120),
                AssetSlot: "logo_light",
                CalloutPoints: string.IsNullOrWhiteSpace(article.PublisherName) ? [] : [$"Source: {article.PublisherName}"],
                ShortCandidate: false,
                ShortHookHint: string.Empty),
            new(
                ChapterTitle: "What Was Reported",
                NarrationText: $"The verified headline states: {article.Headline}. We stick strictly to the published headline from {publisherText} without adding unverified claims.",
                VisualPreset: VideoVisualPresets.MascotExplainer,
                TitleOverlay: "Verified Source Facts",
                AssetSlot: "mascot_front",
                CalloutPoints: BuildNewsCallouts(article),
                ShortCandidate: true,
                ShortHookHint: ClampText(article.Headline, 120)),
            new(
                ChapterTitle: "Takeaway for Small Businesses",
                NarrationText: "Small businesses should review the original source article and check whether this update affects their current tools, workflows, or team plans.",
                VisualPreset: VideoVisualPresets.FeatureCallout,
                TitleOverlay: "Practical Next Steps",
                AssetSlot: "mascot_left",
                CalloutPoints: ["Read the original verified report", "Review impact on daily workflows"],
                ShortCandidate: true,
                ShortHookHint: "What small businesses should review today."),
            new(
                ChapterTitle: "Stay Updated",
                NarrationText: ctaText,
                VisualPreset: VideoVisualPresets.CtaOutro,
                TitleOverlay: "Learn More",
                AssetSlot: "outro_card",
                CalloutPoints: string.IsNullOrWhiteSpace(brandProfile?.PrimaryCtaUrl) ? [] : [brandProfile.PrimaryCtaUrl.Trim()],
                ShortCandidate: false,
                ShortHookHint: string.Empty),
        };

        var scenes = BuildScenes(rawScenes, tenantBrand, brandProfile);
        var cleanHeadline = SanitizeGeneratedCopy(article.Headline);
        var title = ClampText(SanitizeGeneratedCopy(CleanText(project.SourceTitle, cleanHeadline)), 300);
        var descriptionParts = new List<string>
        {
            $"Verified news briefing for small businesses covering: {cleanHeadline}.",
            $"Reported by {SanitizeGeneratedCopy(publisherText)}{dateText}.",
        };
        if (!string.IsNullOrWhiteSpace(article.ResolvedUrl))
            descriptionParts.Add($"Verified source: {article.ResolvedUrl}");
        var description = string.Join(" ", descriptionParts);
        var tags = BuildSimpleTags(cleanHeadline, [SanitizeGeneratedCopy(article.PublisherName), "news", "small businesses"]);
        return (title, description, tags, scenes);
    }

    private static List<string> BuildNewsCallouts(VerifiedNewsArticleDto article)
    {
        var points = new List<string>();
        if (!string.IsNullOrWhiteSpace(article.PublisherName))
            points.Add($"Publisher: {article.PublisherName}");
        if (article.DatePublished is { } pub)
            points.Add($"Published: {pub.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        return points;
    }

    private static List<VideoSceneDto> BuildUploadedVideoScenes(
        IReadOnlyList<UploadedChapterSegment> chapters,
        Guid longFormMediaId,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile)
    {
        var scenes = new List<VideoSceneDto>(chapters.Count);
        var mascotCounter = 0;
        var midPresets = new[]
        {
            VideoVisualPresets.MascotExplainer,
            VideoVisualPresets.FeatureCallout,
            VideoVisualPresets.ComparisonCard,
        };

        for (var i = 0; i < chapters.Count; i++)
        {
            var chapter = chapters[i];
            var preset = i == 0
                ? VideoVisualPresets.LogoIntro
                : (i == chapters.Count - 1 && chapters.Count > 1
                    ? VideoVisualPresets.CtaOutro
                    : midPresets[(i - 1) % midPresets.Length]);

            var slot = ResolveAssetSlot(null, preset, ref mascotCounter);
            var layers = new List<VideoSceneLayerDto>
            {
                BuildBrandAssetLayer(slot, tenantBrand),
                new(
                    Kind: SourceSegmentLayerKind,
                    MediaId: longFormMediaId,
                    Props: JsonSerializer.SerializeToElement(
                        new { startMs = chapter.StartMs, endMs = chapter.EndMs },
                        SchemaJsonOpts)),
            };

            if (preset == VideoVisualPresets.CtaOutro && !string.IsNullOrWhiteSpace(brandProfile?.PrimaryCtaUrl))
                layers.Add(new VideoSceneLayerDto(Kind: "callout", Text: brandProfile.PrimaryCtaUrl.Trim()));

            var isShortCandidate = chapters.Count >= 3
                ? i > 0 && i < chapters.Count - 1
                : i == 0;
            var hookHint = isShortCandidate
                ? ClampText(chapter.Title, 120)
                : null;

            scenes.Add(new VideoSceneDto(
                SceneId: $"scene-{i + 1}",
                ChapterTitle: ClampText(chapter.Title, 140),
                NarrationText: chapter.Text,
                VisualPreset: preset,
                Layers: layers,
                TitleOverlay: ClampText(chapter.Title, 140),
                GeneratedVisualMediaId: null,
                ShortCandidate: isShortCandidate,
                ShortHookHint: hookHint,
                EstimatedDurationMs: chapter.EndMs - chapter.StartMs));
        }

        return scenes;
    }

    private static string BuildScriptDescription(VideoProjectDto project, IReadOnlyList<ScriptSegment> segments)
    {
        var lead = FirstSentenceOr(segments[0].Body, project.SourceTitle);
        return ClampText(lead, 600);
    }

    private static string BuildUploadedVideoDescription(VideoProjectDto project, IReadOnlyList<UploadedChapterSegment> chapters)
    {
        var summary = string.Join(", ", chapters.Take(4).Select(c => c.Title));
        return ClampText($"{CleanText(project.SourceTitle, "Uploaded video")}: {summary}.", 600);
    }

    private static string FirstSentenceOr(string text, string fallback)
    {
        var sentences = SplitSentences(text);
        return sentences.Count > 0 ? sentences[0] : fallback;
    }

    private static IReadOnlyList<string> BuildSimpleTags(string title, IEnumerable<string> extras)
    {
        return new[] { title }
            .Concat(extras)
            .Select(CleanTag)
            .Where(t => t.Length is >= 2 and <= 60)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();
    }

    private static Result<VideoStoryboardDto> Fail(string message, string code) =>
        Result<VideoStoryboardDto>.Failure(message, code);

    private sealed record RepoVerifiedNewsArticle(string? ResolvedUrl, RepoVerifiedNewsMetadata? Metadata);

    private sealed record RepoVerifiedNewsMetadata(string? Headline, string? DatePublished, string? PublisherName);

    private sealed record ScriptSegment(string? Heading, string Body);

    private sealed record UploadedChapterSegment(int StartMs, int EndMs, string Title, string Text);

    private sealed record LoadedPage(string Title, string Url, string Text);

    private sealed record GroundedPassage(string Url, string Title, string Text);

    private sealed record GroundedSource(
        string Title,
        string? Url,
        string? ProjectName,
        string? BriefSummary,
        string PageText,
        IReadOnlyList<GroundedPassage> SupportingPassages);

    internal sealed record GeneratedStoryboardOutput(
        string Title,
        string Description,
        List<string> Tags,
        List<GeneratedStoryboardScene> Scenes);

    internal sealed record GeneratedStoryboardScene(
        string ChapterTitle,
        string NarrationText,
        string VisualPreset,
        string TitleOverlay,
        string AssetSlot,
        List<string> CalloutPoints,
        bool ShortCandidate,
        string ShortHookHint);
}

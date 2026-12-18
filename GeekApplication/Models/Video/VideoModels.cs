using System.Text.Json;

namespace GeekApplication.Models.Video;

// ----- Brand & Public White-Label Theme DTOs -----

public sealed record ThemeTokensDto(
    string? CanvasColor = VideoBrandRules.DefaultCanvasColor,
    string? AccentColor = VideoBrandRules.DefaultAccentColor,
    string? AccentHoverColor = null,
    string? HeadingFont = null,
    string? BodyFont = null,
    string? FooterText = null,
    string? SlideBackgroundColor = null,
    string? PresenterMode = null);

public sealed record TenantBrandDto(
    Guid WorkspaceId,
    string Slug,
    string? CustomDomain,
    string AppName,
    Guid? LogoMediaId,
    Guid? FaviconMediaId,
    Guid? WatermarkMediaId,
    ThemeTokensDto ThemeTokens,
    string DefaultVoiceId,
    int DefaultFps,
    string DefaultResolution,
    IReadOnlyDictionary<string, string> BrandAssets,
    DateTimeOffset UpdatedAt);

public sealed record PublicTenantThemeDto(
    Guid WorkspaceId,
    string Slug,
    string AppName,
    Guid? LogoMediaId,
    Guid? FaviconMediaId,
    ThemeTokensDto ThemeTokens);

public sealed record UpsertTenantBrandCommand(
    string Slug,
    string AppName,
    string? CustomDomain = null,
    Guid? LogoMediaId = null,
    Guid? FaviconMediaId = null,
    Guid? WatermarkMediaId = null,
    ThemeTokensDto? ThemeTokens = null,
    string? DefaultVoiceId = null,
    int? DefaultFps = null,
    string? DefaultResolution = null,
    IReadOnlyDictionary<string, string>? BrandAssets = null);

// ----- Video Projects -----

public sealed record VideoProjectDto(
    Guid Id,
    Guid WorkspaceId,
    string SourceType,
    Guid? RagProjectId,
    string? SourcePageId,
    string? SourceUrl,
    string SourceTitle,
    string ContentAngle,
    string Status,
    int Version,
    Guid? LongFormMediaId,
    Guid? ThumbnailMediaId,
    int? DurationMs,
    string? LocalProjectPath,
    Guid? YouTubeDraftId,
    Guid? YouTubePostId,
    string? YouTubeUrl,
    Guid? CreatedByUserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreateVideoProjectCommand(
    string SourceType,
    string SourceTitle,
    string ContentAngle = VideoContentAngles.ToolOverview,
    Guid? RagProjectId = null,
    string? SourcePageId = null,
    string? SourceUrl = null,
    Guid? CreatedByUserId = null,
    Guid? LongFormMediaId = null,
    int? DurationMs = null,
    string? Status = null,
    Guid? ThumbnailMediaId = null);

public sealed record VideoDemoStatusDto(
    bool IsDemo,
    int DailyStoryboardLimit,
    int RemainingStoryboardsToday,
    Guid? SampleProjectId,
    Guid? SampleLongFormMediaId,
    Guid? SampleShortMediaId,
    Guid? SampleThumbnailMediaId);

public sealed record UpdateVideoProjectCommand(
    int ExpectedVersion,
    string? SourceTitle = null,
    string? SourceUrl = null,
    string? ContentAngle = null,
    string? Status = null,
    Guid? LongFormMediaId = null,
    Guid? ThumbnailMediaId = null,
    int? DurationMs = null,
    string? LocalProjectPath = null,
    Guid? YouTubeDraftId = null,
    Guid? YouTubePostId = null,
    string? YouTubeUrl = null);

public sealed record SetVideoProjectYouTubeCommand(
    Guid? YouTubeDraftId = null,
    Guid? YouTubePostId = null,
    string? YouTubeUrl = null);

// ----- Storyboards & Guardrails -----

public sealed record GuardrailIssueDto(
    string Field,
    string Severity,
    string Code,
    string Message,
    Guid? RuleId = null,
    string? Suggestion = null);

public sealed record GuardrailReportDto(
    bool Passed,
    int ErrorCount,
    int WarningCount,
    IReadOnlyList<GuardrailIssueDto> Issues)
{
    public static GuardrailReportDto Empty { get; } = new(true, 0, 0, []);
}

public sealed record VideoSceneLayerDto(
    string Kind,
    string? AssetSlot = null,
    Guid? MediaId = null,
    string? Text = null,
    JsonElement? Props = null);

public sealed record VideoSceneDto(
    string SceneId,
    string ChapterTitle,
    string NarrationText,
    string VisualPreset,
    IReadOnlyList<VideoSceneLayerDto>? Layers = null,
    string? TitleOverlay = null,
    Guid? GeneratedVisualMediaId = null,
    bool ShortCandidate = false,
    string? ShortHookHint = null,
    int? EstimatedDurationMs = null);

public sealed record VideoStoryboardDto(
    Guid Id,
    Guid WorkspaceId,
    Guid VideoProjectId,
    string Title,
    string Description,
    IReadOnlyList<string> Tags,
    string VoiceId,
    string CanvasColor,
    string AspectRatio,
    int Fps,
    IReadOnlyList<VideoSceneDto> Scenes,
    GuardrailReportDto GuardrailReport,
    int Version,
    DateTimeOffset UpdatedAt);

public sealed record UpsertVideoStoryboardCommand(
    int ExpectedVersion,
    string Title,
    string Description,
    IReadOnlyList<string>? Tags = null,
    string? VoiceId = null,
    string? CanvasColor = null,
    string? AspectRatio = null,
    int? Fps = null,
    IReadOnlyList<VideoSceneDto>? Scenes = null,
    GuardrailReportDto? GuardrailReport = null,
    string? ProjectStatus = null);

public sealed record TranscriptChapterInput(
    int StartMs,
    int EndMs,
    string? Title = null,
    string? Text = null);

public sealed record GenerateStoryboardCommand(
    string? ScriptText = null,
    string? NewsHeadline = null,
    string? NewsPublisher = null,
    string? NewsUrl = null,
    DateTimeOffset? NewsPublishedAt = null,
    string? TranscriptText = null,
    IReadOnlyList<TranscriptChapterInput>? Chapters = null);

public sealed record VerifiedNewsArticleDto(
    string ResolvedUrl,
    string Headline,
    string? PublisherName,
    DateTimeOffset? DatePublished);

public sealed record VerifiedNewsArticlesResponse(
    string Topic,
    int Days,
    IReadOnlyList<VerifiedNewsArticleDto> Articles);

// ----- Shorts -----

public sealed record VideoShortDto(
    Guid Id,
    Guid WorkspaceId,
    Guid VideoProjectId,
    string Title,
    string HookText,
    string SourceMode,
    IReadOnlyList<string> SceneIds,
    int? StartMs,
    int? EndMs,
    string CropMode,
    string CaptionStyle,
    string? CtaText,
    string? LocalProjectPath,
    Guid? OutputMediaId,
    Guid? ThumbnailMediaId,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreateVideoShortCommand(
    string Title,
    string HookText = "",
    string SourceMode = VideoShortSourceModes.NativeScenes,
    IReadOnlyList<string>? SceneIds = null,
    int? StartMs = null,
    int? EndMs = null,
    string CropMode = VideoShortCropModes.NativeVertical,
    string CaptionStyle = "word_highlight",
    string? CtaText = null,
    Guid? OutputMediaId = null,
    int? DurationMs = null,
    string? Status = null);

public sealed record UpdateVideoShortCommand(
    string? Title = null,
    string? HookText = null,
    IReadOnlyList<string>? SceneIds = null,
    int? StartMs = null,
    int? EndMs = null,
    string? CropMode = null,
    string? CaptionStyle = null,
    string? CtaText = null,
    string? Status = null,
    DateTimeOffset? ExpectedUpdatedAt = null,
    Guid? OutputMediaId = null);

public sealed record PlanShortsCommand(
    IReadOnlyList<IReadOnlyList<string>>? SceneGroups = null,
    string CaptionStyle = "word_highlight",
    string? CtaText = null,
    bool ReplaceExistingPlanned = false,
    string? CropMode = null);

public sealed record PlannedShortsResult(
    Guid ProjectId,
    string AspectRatio,
    int ScenePadMs,
    IReadOnlyList<VideoShortDto> Shorts);

public sealed record CreateYouTubeDraftCommand(
    string? Privacy,
    bool? MadeForKids,
    bool? AlteredContent,
    string? Title = null,
    string? Description = null,
    IReadOnlyList<string>? Tags = null,
    Guid? ThumbnailMediaId = null);

public sealed record CreateVideoShortDraftsCommand(
    IReadOnlyList<string>? Platforms = null,
    string? CtaText = null,
    IReadOnlyDictionary<string, string>? Captions = null);

// ----- Render Spec & Render Jobs -----

public sealed record RenderSpecDto(
    Guid JobId,
    Guid WorkspaceId,
    Guid VideoProjectId,
    Guid? VideoShortId,
    string JobType,
    string VoiceId = VideoBrandRules.DefaultVoiceId,
    string CanvasColor = VideoBrandRules.DefaultCanvasColor,
    string AspectRatio = VideoAspectRatios.Landscape16x9,
    int Fps = VideoBrandRules.DefaultFps,
    string Resolution = VideoBrandRules.DefaultResolution,
    int ScenePadMs = VideoBrandRules.DefaultScenePadMs,
    IReadOnlyList<VideoSceneDto>? Scenes = null,
    IReadOnlyDictionary<string, string>? BrandAssets = null,
    string? CaptionStyle = null,
    string? CtaText = null,
    string? HookText = null,
    string? LocalProjectPath = null,
    Guid? SourceMediaId = null,
    int? StartMs = null,
    int? EndMs = null,
    string? CropMode = null,
    string? AppName = null,
    Guid? LogoMediaId = null,
    Guid? WatermarkMediaId = null,
    string? AccentColor = null,
    string? SlideBackgroundColor = null,
    string? SourceUrl = null,
    string? FooterText = null,
    string? PresenterMode = null);

public sealed record RenderJobDto(
    Guid Id,
    Guid WorkspaceId,
    Guid VideoProjectId,
    Guid? VideoShortId,
    string JobType,
    RenderSpecDto RenderSpec,
    string Status,
    int ProgressPct,
    string? WorkerId,
    DateTimeOffset? LeaseExpiresAt,
    string? LocalProjectPath,
    Guid? OutputMediaId,
    Guid? ThumbnailMediaId,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt);

public sealed record EnqueueRenderJobCommand(
    Guid VideoProjectId,
    string JobType,
    RenderSpecDto RenderSpec,
    Guid? VideoShortId = null,
    Guid? JobId = null,
    string? LocalProjectPath = null);

public sealed record ClaimNextRenderJobCommand(string WorkerId, int LeaseSeconds = VideoBrandRules.DefaultLeaseSeconds);

public sealed record ClaimRenderJobCommand(string WorkerId, int LeaseSeconds = VideoBrandRules.DefaultLeaseSeconds);

public sealed record ClaimNextRenderJobResponse(RenderJobDto? Job);

public sealed record ExtendRenderJobLeaseCommand(
    string WorkerId,
    int ExtendSeconds = VideoBrandRules.DefaultLeaseSeconds,
    string? Status = null,
    int? ProgressPct = null);

public sealed record CompleteRenderJobCommand(
    string WorkerId,
    Guid? OutputMediaId,
    Guid? ThumbnailMediaId = null,
    int? DurationMs = null,
    string? LocalProjectPath = null);

public sealed record FailRenderJobCommand(string WorkerId, string ErrorMessage);

// ----- Per-Tenant Render Quotas & Billing Outbox -----

public sealed record TenantRenderQuotaDto(
    Guid WorkspaceId,
    int MaxConcurrentJobs,
    int DailyRenderLimit,
    int MonthlyRenderLimit,
    DateTimeOffset UpdatedAt);

public sealed record UpsertTenantRenderQuotaCommand(
    int MaxConcurrentJobs,
    int DailyRenderLimit,
    int MonthlyRenderLimit);

public sealed record TenantRenderUsageDto(
    Guid WorkspaceId,
    int ActiveJobs,
    int RendersToday,
    int RendersThisMonth,
    int MaxConcurrentJobs,
    int DailyRenderLimit,
    int MonthlyRenderLimit,
    DateTimeOffset? QuotaUpdatedAt);

public static class VideoQuotaRules
{
    public const int DefaultMaxConcurrentJobs = 2;
    public const int DefaultDailyRenderLimit = 20;
    public const int DefaultMonthlyRenderLimit = 200;

    public const int MinMaxConcurrentJobs = 1;
    public const int MaxMaxConcurrentJobs = 50;
    public const int MinDailyRenderLimit = 1;
    public const int MaxDailyRenderLimit = 5000;
    public const int MinMonthlyRenderLimit = 1;
    public const int MaxMonthlyRenderLimit = 100000;

    public static string? Validate(UpsertTenantRenderQuotaCommand? command)
    {
        if (command is null)
            return "A render quota payload is required.";
        if (command.MaxConcurrentJobs is < MinMaxConcurrentJobs or > MaxMaxConcurrentJobs)
            return $"maxConcurrentJobs must be between {MinMaxConcurrentJobs} and {MaxMaxConcurrentJobs}.";
        if (command.DailyRenderLimit is < MinDailyRenderLimit or > MaxDailyRenderLimit)
            return $"dailyRenderLimit must be between {MinDailyRenderLimit} and {MaxDailyRenderLimit}.";
        if (command.MonthlyRenderLimit is < MinMonthlyRenderLimit or > MaxMonthlyRenderLimit)
            return $"monthlyRenderLimit must be between {MinMonthlyRenderLimit} and {MaxMonthlyRenderLimit}.";
        return null;
    }

    public static string? CheckQuotaExceeded(TenantRenderUsageDto usage)
    {
        if (usage.ActiveJobs >= usage.MaxConcurrentJobs)
            return $"Concurrent render limit reached ({usage.ActiveJobs} of {usage.MaxConcurrentJobs} active jobs). Wait for a current render to finish or cancel an active job before starting another.";
        if (usage.RendersToday >= usage.DailyRenderLimit)
            return $"Daily render limit reached ({usage.RendersToday} of {usage.DailyRenderLimit} renders used today). Try again after UTC midnight or ask your workspace owner to adjust the daily quota.";
        if (usage.RendersThisMonth >= usage.MonthlyRenderLimit)
            return $"Monthly render limit reached ({usage.RendersThisMonth} of {usage.MonthlyRenderLimit} renders used this month). Ask your workspace owner to adjust the monthly quota.";
        return null;
    }
}

public static class BillingOutboxStatuses
{
    public const string Pending = "pending";
    public const string Delivered = "delivered";
    public const string DeadLetter = "dead_letter";

    public static readonly IReadOnlyList<string> All = [Pending, Delivered, DeadLetter];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);
}

public sealed record VideoBillingOutboxEventDto(
    Guid Id,
    Guid WorkspaceId,
    Guid RenderJobId,
    string EventType,
    string Subject,
    string PayloadJson,
    string Status,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    DateTimeOffset? DeliveredAt,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record EnqueueBillingOutboxEventCommand(
    Guid WorkspaceId,
    Guid RenderJobId,
    string EventType,
    string Subject,
    string PayloadJson,
    Guid? EventId = null);

public sealed record ClaimPendingBillingOutboxCommand(
    int Limit = 20,
    int LeaseSeconds = 60);

public sealed record MarkBillingOutboxFailedCommand(
    string Error,
    DateTimeOffset NextAttemptAt,
    bool DeadLetter = false);

public sealed record BillingOutboxNextAttemptDto(DateTimeOffset? NextAttemptAt);

// ----- Visual & Thumbnail Generation -----

public sealed record GenerateSceneVisualCommand(
    string? Prompt = null,
    string? OverlayTitle = null,
    string? OverlaySubtitle = null,
    string? Provider = null,
    bool UseMascotReference = true,
    Guid? ReferenceMediaId = null);

public sealed record GeneratedSceneVisualDto(
    Guid ProjectId,
    string SceneId,
    Guid MediaId,
    string ContentType,
    string Provider,
    int StoryboardVersion,
    DateTimeOffset UpdatedAt);

public sealed record GenerateThumbnailCommand(
    string? Prompt = null,
    string? OverlayTitle = null,
    string? OverlaySubtitle = null,
    string? Provider = null,
    bool UseMascotReference = true,
    Guid? ReferenceMediaId = null);

public sealed record GeneratedThumbnailDto(
    Guid ProjectId,
    Guid ThumbnailMediaId,
    string ContentType,
    string Provider,
    int ProjectVersion,
    DateTimeOffset UpdatedAt);

// ----- Vocabularies, Failure Codes & Brand Rules -----

public static class VideoFailureCodes
{
    public const string NotFound = "not_found";
    public const string InvalidRequest = "invalid_request";
    public const string Conflict = "conflict";
    public const string LockLost = "lock_lost";
    public const string StoreUnavailable = "store_unavailable";
    public const string Forbidden = "forbidden";
    public const string NotConfigured = "not_configured";
    public const string RateLimited = "rate_limited";
    public const string DemoPreviewOnly = "demo_preview_only";
}

public static class VideoSourceTypes
{
    public const string SitePage = "site_page";
    public const string RagProject = "rag_project";
    public const string Script = "script";
    public const string UploadedVideo = "uploaded_video";
    public const string NewsArticle = "news_article";

    public static readonly IReadOnlyList<string> All = [SitePage, RagProject, Script, UploadedVideo, NewsArticle];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);
}

public static class VideoContentAngles
{
    public const string ToolOverview = "tool_overview";
    public const string Educational = "educational";
    public const string Problem = "problem";
    public const string Prize = "prize";
    public const string News = "news";

    /// <summary>A step-by-step lesson made of screenshots and teaching cards.</summary>
    public const string SoftwareTutorial = "software_tutorial";

    public static readonly IReadOnlyList<string> All = [ToolOverview, Educational, Problem, Prize, News, SoftwareTutorial];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);
}

public static class VideoProjectStatuses
{
    public const string Draft = "draft";
    public const string Scripting = "scripting";
    public const string StoryboardReady = "storyboard_ready";
    public const string Queued = "queued";
    public const string Rendering = "rendering";
    public const string Rendered = "rendered";
    public const string Failed = "failed";
    public const string DemoPreviewOnly = "demo_preview_only";

    public static readonly IReadOnlyList<string> All =
        [Draft, Scripting, StoryboardReady, Queued, Rendering, Rendered, Failed, DemoPreviewOnly];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);
}

public static class VideoAspectRatios
{
    public const string Landscape16x9 = "16:9";
    public const string Vertical9x16 = "9:16";
    public const string Square1x1 = "1:1";
    public const string Portrait4x5 = "4:5";

    public static readonly IReadOnlyList<string> All = [Landscape16x9, Vertical9x16, Square1x1, Portrait4x5];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);
}

public static class VideoVisualPresets
{
    public const string LogoIntro = "logo_intro";
    public const string MascotExplainer = "mascot_explainer";
    public const string FeatureCallout = "feature_callout";
    public const string ComparisonCard = "comparison_card";
    public const string CtaOutro = "cta_outro";

    /// <summary>
    /// A full-frame screen recording. The scene's <c>screen_clip</c> layer holds the uploaded recording's media id
    /// and its trim, zooms, and highlights. Only a person can supply the recording, so the AI storyboard writer
    /// never picks this preset.
    /// </summary>
    public const string ScreenClip = "screen_clip";

    public static readonly IReadOnlyList<string> All =
        [LogoIntro, MascotExplainer, FeatureCallout, ComparisonCard, CtaOutro, ScreenClip];

    /// <summary>Presets the AI storyboard writer may choose: every preset that needs no recorded media.</summary>
    public static readonly IReadOnlyList<string> Generatable =
        [LogoIntro, MascotExplainer, FeatureCallout, ComparisonCard, CtaOutro];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);

    public static bool IsGeneratable(string? value) => value is not null && Generatable.Contains(value);
}

public static class VideoShortSourceModes
{
    public const string NativeScenes = "native_scenes";
    public const string VideoCrop = "video_crop";

    public static readonly IReadOnlyList<string> All = [NativeScenes, VideoCrop];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);
}

public static class VideoShortCropModes
{
    public const string NativeVertical = "native_vertical";
    public const string CenterReframe = "center_reframe";
    public const string BrandedSplit = "branded_split";

    public static readonly IReadOnlyList<string> All = [NativeVertical, CenterReframe, BrandedSplit];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);
}

public static class VideoShortStatuses
{
    public const string Planned = "planned";
    public const string Queued = "queued";
    public const string Rendering = "rendering";
    public const string Rendered = "rendered";
    public const string SourceChanged = "source_changed";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Planned, Queued, Rendering, Rendered, SourceChanged, Failed];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);
}

public static class RenderJobTypes
{
    public const string LongForm = "long_form";
    public const string ShortRepurpose = "short_repurpose";
    public const string ReExport = "re_export";
    public const string PreviewFrame = "preview_frame";

    public static readonly IReadOnlyList<string> All = [LongForm, ShortRepurpose, ReExport, PreviewFrame];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);
}

public static class RenderJobStatuses
{
    public const string Queued = "queued";
    public const string Claimed = "claimed";
    public const string GeneratingSpeech = "generating_speech";
    public const string Assembling = "assembling";
    public const string Exporting = "exporting";
    public const string Uploading = "uploading";
    public const string Ready = "ready";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static readonly IReadOnlyList<string> All =
        [Queued, Claimed, GeneratingSpeech, Assembling, Exporting, Uploading, Ready, Failed, Cancelled];

    public static readonly IReadOnlyList<string> Active =
        [Claimed, GeneratingSpeech, Assembling, Exporting, Uploading];

    public static readonly IReadOnlyList<string> Terminal = [Ready, Failed, Cancelled];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);

    public static bool IsActive(string? value) => value is not null && Active.Contains(value);

    public static bool IsTerminal(string? value) => value is not null && Terminal.Contains(value);
}

public static class VideoBrandRules
{
    public const string PlatformHostSuffix = "geek-video.geekatyourspot.com";
    public const string DefaultVoiceId = "am_mark";
    public const string DefaultCanvasColor = "#0b162a";
    public const string DefaultAccentColor = "#c83803";
    public const int DefaultFps = 24;
    public const string DefaultResolution = "1920x1080";
    public const int DefaultScenePadMs = 300;
    public const int DefaultLeaseSeconds = 180;

    public static string PlatformHost(string slug) => $"{slug}.{PlatformHostSuffix}";

    public static string? CanonicalHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        var h = host.Trim().ToLowerInvariant();
        var colon = h.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0) h = h[..colon];
        h = h.TrimEnd('.');
        return h.Length is > 0 and <= 253 && h.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '.')
            ? h
            : null;
    }

    public static bool IsValidSlug(string? slug) =>
        !string.IsNullOrEmpty(slug)
        && slug.Length is >= 2 and <= 42
        && slug.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')
        && slug[0] != '-'
        && slug[^1] != '-';

    /// <summary>Validates storyboard scenes and layers for null elements, returning an error message or null when valid.</summary>
    public static string? StoryboardScenesProblem(IReadOnlyList<VideoSceneDto>? scenes)
    {
        if (scenes is null) return null;
        for (var i = 0; i < scenes.Count; i++)
        {
            var scene = scenes[i];
            if (scene is null)
                return $"Storyboard scenes[{i}] cannot be null.";
            if (scene.Layers is not null && scene.Layers.Any(l => l is null))
                return $"Storyboard scenes[{i}].layers cannot contain null elements.";
        }

        return null;
    }
}

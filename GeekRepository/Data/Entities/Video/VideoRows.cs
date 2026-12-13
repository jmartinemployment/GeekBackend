using GeekApplication.Models.Video;
using GeekRepository.Infrastructure.Video;

namespace GeekRepository.Data.Entities.Video;

public sealed class TenantBrandRow : IVideoTenantRow
{
    public Guid WorkspaceId { get; set; }
    public string Slug { get; set; } = "";
    public string? CustomDomain { get; set; }
    public string AppName { get; set; } = "";
    public Guid? LogoMediaId { get; set; }
    public Guid? FaviconMediaId { get; set; }
    public Guid? WatermarkMediaId { get; set; }
    public string ThemeTokensJson { get; set; } = "{}";
    public string DefaultVoiceId { get; set; } = VideoBrandRules.DefaultVoiceId;
    public int DefaultFps { get; set; } = VideoBrandRules.DefaultFps;
    public string DefaultResolution { get; set; } = VideoBrandRules.DefaultResolution;
    public string BrandAssetsJson { get; set; } = "{}";
    public DateTime UpdatedAt { get; set; }
}

public sealed class VideoProjectRow : IVideoTenantRow
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public string SourceType { get; set; } = VideoSourceTypes.SitePage;
    public Guid? RagProjectId { get; set; }
    public string? SourcePageId { get; set; }
    public string? SourceUrl { get; set; }
    public string SourceTitle { get; set; } = "";
    public string ContentAngle { get; set; } = VideoContentAngles.ToolOverview;
    public string Status { get; set; } = VideoProjectStatuses.Draft;
    public int Version { get; set; } = 1;
    public Guid? LongFormMediaId { get; set; }
    public Guid? ThumbnailMediaId { get; set; }
    public int? DurationMs { get; set; }
    public string? LocalProjectPath { get; set; }
    public Guid? YoutubeDraftId { get; set; }
    public Guid? YoutubePostId { get; set; }
    public string? YoutubeUrl { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class VideoStoryboardRow : IVideoTenantRow
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid VideoProjectId { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string TagsJson { get; set; } = "[]";
    public string VoiceId { get; set; } = VideoBrandRules.DefaultVoiceId;
    public string CanvasColor { get; set; } = VideoBrandRules.DefaultCanvasColor;
    public string AspectRatio { get; set; } = VideoAspectRatios.Landscape16x9;
    public int Fps { get; set; } = VideoBrandRules.DefaultFps;
    public string ScenesJson { get; set; } = "[]";
    public string GuardrailReportJson { get; set; } = "{}";
    public int Version { get; set; } = 1;
    public DateTime UpdatedAt { get; set; }
}

public sealed class VideoShortRow : IVideoTenantRow
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid VideoProjectId { get; set; }
    public string Title { get; set; } = "";
    public string HookText { get; set; } = "";
    public string SourceMode { get; set; } = VideoShortSourceModes.NativeScenes;
    public string SceneIdsJson { get; set; } = "[]";
    public int? StartMs { get; set; }
    public int? EndMs { get; set; }
    public string CropMode { get; set; } = VideoShortCropModes.NativeVertical;
    public string CaptionStyle { get; set; } = "word_highlight";
    public string? CtaText { get; set; }
    public string? LocalProjectPath { get; set; }
    public Guid? OutputMediaId { get; set; }
    public Guid? ThumbnailMediaId { get; set; }
    public string Status { get; set; } = VideoShortStatuses.Planned;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class RenderJobRow : IVideoTenantRow
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid VideoProjectId { get; set; }
    public Guid? VideoShortId { get; set; }
    public string JobType { get; set; } = RenderJobTypes.LongForm;
    public string RenderSpecJson { get; set; } = "{}";
    public string Status { get; set; } = RenderJobStatuses.Queued;
    public int ProgressPct { get; set; }
    public string? WorkerId { get; set; }
    public DateTime? LeaseExpiresAt { get; set; }
    public string? LocalProjectPath { get; set; }
    public Guid? OutputMediaId { get; set; }
    public Guid? ThumbnailMediaId { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}

public sealed class TenantRenderQuotaRow : IVideoTenantRow
{
    public Guid WorkspaceId { get; set; }
    public int MaxConcurrentJobs { get; set; } = VideoQuotaRules.DefaultMaxConcurrentJobs;
    public int DailyRenderLimit { get; set; } = VideoQuotaRules.DefaultDailyRenderLimit;
    public int MonthlyRenderLimit { get; set; } = VideoQuotaRules.DefaultMonthlyRenderLimit;
    public DateTime UpdatedAt { get; set; }
}

public sealed class BillingOutboxEventRow : IVideoTenantRow
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid RenderJobId { get; set; }
    public string EventType { get; set; } = "";
    public string Subject { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
    public string Status { get; set; } = BillingOutboxStatuses.Pending;
    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

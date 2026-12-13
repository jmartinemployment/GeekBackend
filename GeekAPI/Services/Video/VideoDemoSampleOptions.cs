using Microsoft.Extensions.Configuration;

namespace GeekAPI.Services.Video;

/// <summary>
/// Optional pre-rendered watermarked sample media configuration and daily storyboard cap for preview-only
/// demo workspaces (<c>workspace.demo = true</c>). Reads <c>GeekVideo:DemoSamples:*</c> configuration keys
/// with <c>GEEK_VIDEO_DEMO_*</c> environment-variable fallbacks.
/// </summary>
public sealed record VideoDemoSampleOptions(
    Guid? SampleWorkspaceId = null,
    Guid? LongFormMediaId = null,
    Guid? ShortMediaId = null,
    Guid? ThumbnailMediaId = null,
    int DailyStoryboardLimit = VideoDemoRateLimiter.DefaultDailyDemoCap)
{
    public const string ConfigSection = "GeekVideo:DemoSamples";
    public const string SampleWorkspaceIdEnv = "GEEK_VIDEO_DEMO_SAMPLE_WORKSPACE_ID";
    public const string LongFormMediaIdEnv = "GEEK_VIDEO_DEMO_LONG_FORM_MEDIA_ID";
    public const string ShortMediaIdEnv = "GEEK_VIDEO_DEMO_SHORT_MEDIA_ID";
    public const string ThumbnailMediaIdEnv = "GEEK_VIDEO_DEMO_THUMBNAIL_MEDIA_ID";
    public const string DailyStoryboardLimitEnv = "GEEK_VIDEO_DEMO_DAILY_STORYBOARD_LIMIT";

    public const int MinDailyStoryboardLimit = 1;
    public const int MaxDailyStoryboardLimit = 50;

    public static VideoDemoSampleOptions Empty { get; } = new();

    public static VideoDemoSampleOptions FromConfiguration(
        IConfiguration? configuration,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        var readEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;

        var sampleWorkspaceId = ParseOptionalNonEmptyGuid(
            configuration?[$"{ConfigSection}:SampleWorkspaceId"] ?? readEnv(SampleWorkspaceIdEnv));
        var longFormMediaId = ParseOptionalNonEmptyGuid(
            configuration?[$"{ConfigSection}:LongFormMediaId"] ?? readEnv(LongFormMediaIdEnv));
        var shortMediaId = ParseOptionalNonEmptyGuid(
            configuration?[$"{ConfigSection}:ShortMediaId"] ?? readEnv(ShortMediaIdEnv));
        var thumbnailMediaId = ParseOptionalNonEmptyGuid(
            configuration?[$"{ConfigSection}:ThumbnailMediaId"] ?? readEnv(ThumbnailMediaIdEnv));
        var dailyLimit = ParseDailyLimit(
            configuration?[$"{ConfigSection}:DailyStoryboardLimit"] ?? readEnv(DailyStoryboardLimitEnv));

        return new VideoDemoSampleOptions(
            SampleWorkspaceId: sampleWorkspaceId,
            LongFormMediaId: longFormMediaId,
            ShortMediaId: shortMediaId,
            ThumbnailMediaId: thumbnailMediaId,
            DailyStoryboardLimit: dailyLimit);
    }

    public bool IsSampleMedia(Guid mediaId) =>
        mediaId != Guid.Empty
        && (mediaId == LongFormMediaId
            || mediaId == ShortMediaId
            || mediaId == ThumbnailMediaId);

    public Guid ResolveSigningWorkspaceId(Guid demoWorkspaceId, Guid mediaId) =>
        IsSampleMedia(mediaId) && SampleWorkspaceId is { } sampleWorkspaceId && sampleWorkspaceId != Guid.Empty
            ? sampleWorkspaceId
            : demoWorkspaceId;

    private static Guid? ParseOptionalNonEmptyGuid(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return Guid.TryParse(raw.Trim(), out var parsed) && parsed != Guid.Empty
            ? parsed
            : null;
    }

    private static int ParseDailyLimit(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return VideoDemoRateLimiter.DefaultDailyDemoCap;
        return int.TryParse(raw.Trim(), out var parsed)
            ? Math.Clamp(parsed, MinDailyStoryboardLimit, MaxDailyStoryboardLimit)
            : VideoDemoRateLimiter.DefaultDailyDemoCap;
    }
}

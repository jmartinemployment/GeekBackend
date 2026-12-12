namespace GeekApplication.Interfaces.Publishing;

/// <summary>
/// Optional post-publish hook invoked after a YouTube video publishes successfully so dependent workflows
/// (such as backfilling <c>geek_video.video_projects.youtube_url</c> and unlocking <c>awaiting_youtube_url</c>
/// Short drafts) can react without coupling publishing senders to video orchestration services.
/// </summary>
public interface IYouTubePublishHook
{
    Task OnYouTubeVideoPublishedAsync(
        Guid workspaceId,
        Guid postId,
        Guid? draftId,
        string platformPostId,
        string watchUrl,
        CancellationToken ct = default);
}

/// <summary>
/// Optional resolver for a YouTube video's custom thumbnail media id on the VPS media server.
/// </summary>
public interface IYouTubeThumbnailProvider
{
    Task<Guid?> GetThumbnailMediaIdAsync(
        Guid workspaceId,
        Guid postId,
        Guid? draftId,
        CancellationToken ct = default);
}

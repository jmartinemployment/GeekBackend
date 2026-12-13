using GeekApplication.Models.Video;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Video;

/// <summary>
/// Contract between GeekAPI and GeekRepository's /repo/video/* data plane.
/// Workspace-scoped methods pass X-Video-Workspace; public host resolution and worker
/// job lifecycle calls execute through narrow SECURITY DEFINER SQL functions.
/// </summary>
public interface IVideoRepositoryClient
{
    // ----- Brand & Public Theme -----

    Task<Result<TenantBrandDto>> GetBrandAsync(Guid workspaceId, CancellationToken ct = default);

    Task<Result<TenantBrandDto>> UpsertBrandAsync(Guid workspaceId, UpsertTenantBrandCommand command, CancellationToken ct = default);

    Task<Result<PublicTenantThemeDto>> ResolveBrandByHostAsync(string host, CancellationToken ct = default);

    // ----- Projects -----

    Task<Result<IReadOnlyList<VideoProjectDto>>> ListProjectsAsync(Guid workspaceId, string? status = null, CancellationToken ct = default);

    Task<Result<VideoProjectDto>> GetProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default);

    Task<Result<VideoProjectDto>> CreateProjectAsync(Guid workspaceId, CreateVideoProjectCommand command, CancellationToken ct = default);

    Task<Result<VideoProjectDto>> UpdateProjectAsync(Guid workspaceId, Guid projectId, UpdateVideoProjectCommand command, CancellationToken ct = default);

    Task<Result<VideoProjectDto>> SetProjectYouTubeAsync(Guid workspaceId, Guid projectId, SetVideoProjectYouTubeCommand command, CancellationToken ct = default);

    Task<Result<bool>> DeleteProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default);

    // ----- Storyboards -----

    Task<Result<VideoStoryboardDto>> GetStoryboardAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default);

    Task<Result<VideoStoryboardDto>> UpsertStoryboardAsync(Guid workspaceId, Guid projectId, UpsertVideoStoryboardCommand command, CancellationToken ct = default);

    // ----- Shorts -----

    Task<Result<IReadOnlyList<VideoShortDto>>> ListShortsAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default);

    Task<Result<VideoShortDto>> GetShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default);

    Task<Result<VideoShortDto>> CreateShortAsync(Guid workspaceId, Guid projectId, CreateVideoShortCommand command, CancellationToken ct = default);

    Task<Result<VideoShortDto>> UpdateShortAsync(Guid workspaceId, Guid projectId, Guid shortId, UpdateVideoShortCommand command, CancellationToken ct = default);

    Task<Result<bool>> DeleteShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default);

    // ----- Render Jobs (Workspace-scoped) -----

    Task<Result<RenderJobDto>> EnqueueRenderJobAsync(Guid workspaceId, EnqueueRenderJobCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<RenderJobDto>>> ListRenderJobsAsync(Guid workspaceId, Guid? projectId = null, CancellationToken ct = default);

    Task<Result<RenderJobDto>> GetRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default);

    Task<Result<RenderJobDto>> CancelRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default);

    // ----- Render Worker Protocol (Cross-workspace SECURITY DEFINER) -----

    Task<Result<RenderJobDto?>> ClaimNextRenderJobAsync(ClaimNextRenderJobCommand command, CancellationToken ct = default);

    Task<Result<RenderJobDto>> ClaimRenderJobAsync(Guid jobId, ClaimRenderJobCommand command, CancellationToken ct = default);

    Task<Result<RenderJobDto>> GetWorkerRenderJobAsync(Guid jobId, CancellationToken ct = default);

    Task<Result<RenderJobDto>> ExtendRenderJobLeaseAsync(Guid jobId, ExtendRenderJobLeaseCommand command, CancellationToken ct = default);

    Task<Result<RenderJobDto>> CompleteRenderJobAsync(Guid jobId, CompleteRenderJobCommand command, CancellationToken ct = default);

    Task<Result<RenderJobDto>> FailRenderJobAsync(Guid jobId, FailRenderJobCommand command, CancellationToken ct = default);

    // ----- Per-Tenant Render Quotas -----

    Task<Result<TenantRenderUsageDto>> GetRenderQuotaUsageAsync(Guid workspaceId, CancellationToken ct = default) =>
        Task.FromResult(Result<TenantRenderUsageDto>.Failure(
            "Render quotas are not configured on this repository.",
            VideoFailureCodes.NotConfigured));

    Task<Result<TenantRenderQuotaDto>> UpsertRenderQuotaAsync(
        Guid workspaceId,
        UpsertTenantRenderQuotaCommand command,
        CancellationToken ct = default) =>
        Task.FromResult(Result<TenantRenderQuotaDto>.Failure(
            "Render quotas are not configured on this repository.",
            VideoFailureCodes.NotConfigured));

    // ----- Billing Outbox Events (Cross-workspace SECURITY DEFINER) -----

    Task<Result<VideoBillingOutboxEventDto>> EnqueueBillingOutboxEventAsync(
        EnqueueBillingOutboxEventCommand command,
        CancellationToken ct = default) =>
        Task.FromResult(Result<VideoBillingOutboxEventDto>.Failure(
            "Billing outbox is not configured on this repository.",
            VideoFailureCodes.NotConfigured));

    Task<Result<IReadOnlyList<VideoBillingOutboxEventDto>>> ClaimPendingBillingOutboxEventsAsync(
        ClaimPendingBillingOutboxCommand command,
        CancellationToken ct = default) =>
        Task.FromResult(Result<IReadOnlyList<VideoBillingOutboxEventDto>>.Failure(
            "Billing outbox is not configured on this repository.",
            VideoFailureCodes.NotConfigured));

    Task<Result<VideoBillingOutboxEventDto>> MarkBillingOutboxDeliveredAsync(
        Guid eventId,
        CancellationToken ct = default) =>
        Task.FromResult(Result<VideoBillingOutboxEventDto>.Failure(
            "Billing outbox is not configured on this repository.",
            VideoFailureCodes.NotConfigured));

    Task<Result<VideoBillingOutboxEventDto>> MarkBillingOutboxFailedAsync(
        Guid eventId,
        MarkBillingOutboxFailedCommand command,
        CancellationToken ct = default) =>
        Task.FromResult(Result<VideoBillingOutboxEventDto>.Failure(
            "Billing outbox is not configured on this repository.",
            VideoFailureCodes.NotConfigured));

    Task<Result<DateTimeOffset?>> GetNextBillingOutboxAttemptAtAsync(CancellationToken ct = default) =>
        Task.FromResult(Result<DateTimeOffset?>.Success(null));
}

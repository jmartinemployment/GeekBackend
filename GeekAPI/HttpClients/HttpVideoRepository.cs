using System.Net;
using GeekApplication.Interfaces.Video;
using GeekApplication.Models.Video;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>
/// Typed HTTP client over <c>repo/video/*</c> on GeekRepository. Workspace-scoped calls attach
/// <c>X-Video-Workspace</c>; public host resolution and cross-workspace worker endpoints omit it.
/// </summary>
public sealed class HttpVideoRepository(HttpClient http, ILogger<HttpVideoRepository> logger)
    : HttpStoreClient(http, logger), IVideoRepositoryClient
{
    public const string VideoWorkspaceHeader = "X-Video-Workspace";

    protected override string HeaderName => VideoWorkspaceHeader;

    protected override bool IsNamedRefusal(HttpStatusCode statusCode, string code) =>
        statusCode == HttpStatusCode.TooManyRequests
        && string.Equals(code, VideoFailureCodes.RateLimited, StringComparison.Ordinal);

    // ----- Brand & Public Theme -----

    public Task<Result<TenantBrandDto>> GetBrandAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<TenantBrandDto>(workspaceId, HttpMethod.Get, "repo/video/brand", null, ct);

    public Task<Result<TenantBrandDto>> UpsertBrandAsync(
        Guid workspaceId, UpsertTenantBrandCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<TenantBrandDto>(workspaceId, HttpMethod.Put, "repo/video/brand", command, ct);
    }

    public Task<Result<PublicTenantThemeDto>> ResolveBrandByHostAsync(string host, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host))
            return Task.FromResult(Result<PublicTenantThemeDto>.Failure("A valid host query parameter is required.", VideoFailureCodes.InvalidRequest));

        return SendAsync<PublicTenantThemeDto>(
            null,
            HttpMethod.Get,
            $"repo/video/public/brand-by-host?host={Uri.EscapeDataString(host.Trim())}",
            null,
            ct);
    }

    // ----- Projects -----

    public async Task<Result<IReadOnlyList<VideoProjectDto>>> ListProjectsAsync(
        Guid workspaceId, string? status = null, CancellationToken ct = default)
    {
        var path = string.IsNullOrWhiteSpace(status)
            ? "repo/video/projects"
            : $"repo/video/projects?status={Uri.EscapeDataString(status.Trim())}";
        return AsReadOnly(await SendAsync<List<VideoProjectDto>>(workspaceId, HttpMethod.Get, path, null, ct).ConfigureAwait(false));
    }

    public Task<Result<VideoProjectDto>> GetProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
        SendAsync<VideoProjectDto>(workspaceId, HttpMethod.Get, $"repo/video/projects/{projectId:D}", null, ct);

    public Task<Result<VideoProjectDto>> CreateProjectAsync(
        Guid workspaceId, CreateVideoProjectCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<VideoProjectDto>(workspaceId, HttpMethod.Post, "repo/video/projects", command, ct);
    }

    public Task<Result<VideoProjectDto>> UpdateProjectAsync(
        Guid workspaceId, Guid projectId, UpdateVideoProjectCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<VideoProjectDto>(workspaceId, HttpMethod.Patch, $"repo/video/projects/{projectId:D}", command, ct);
    }

    public Task<Result<VideoProjectDto>> SetProjectYouTubeAsync(
        Guid workspaceId, Guid projectId, SetVideoProjectYouTubeCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<VideoProjectDto>(workspaceId, HttpMethod.Post, $"repo/video/projects/{projectId:D}/youtube", command, ct);
    }

    public Task<Result<bool>> DeleteProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
        SendAsync<bool>(workspaceId, HttpMethod.Delete, $"repo/video/projects/{projectId:D}", null, ct);

    // ----- Storyboards -----

    public Task<Result<VideoStoryboardDto>> GetStoryboardAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
        SendAsync<VideoStoryboardDto>(workspaceId, HttpMethod.Get, $"repo/video/projects/{projectId:D}/storyboard", null, ct);

    public Task<Result<VideoStoryboardDto>> UpsertStoryboardAsync(
        Guid workspaceId, Guid projectId, UpsertVideoStoryboardCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<VideoStoryboardDto>(workspaceId, HttpMethod.Put, $"repo/video/projects/{projectId:D}/storyboard", command, ct);
    }

    // ----- Shorts -----

    public async Task<Result<IReadOnlyList<VideoShortDto>>> ListShortsAsync(
        Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<VideoShortDto>>(
            workspaceId, HttpMethod.Get, $"repo/video/projects/{projectId:D}/shorts", null, ct).ConfigureAwait(false));

    public Task<Result<VideoShortDto>> GetShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) =>
        SendAsync<VideoShortDto>(workspaceId, HttpMethod.Get, $"repo/video/projects/{projectId:D}/shorts/{shortId:D}", null, ct);

    public Task<Result<VideoShortDto>> CreateShortAsync(
        Guid workspaceId, Guid projectId, CreateVideoShortCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<VideoShortDto>(workspaceId, HttpMethod.Post, $"repo/video/projects/{projectId:D}/shorts", command, ct);
    }

    public Task<Result<VideoShortDto>> UpdateShortAsync(
        Guid workspaceId, Guid projectId, Guid shortId, UpdateVideoShortCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<VideoShortDto>(workspaceId, HttpMethod.Patch, $"repo/video/projects/{projectId:D}/shorts/{shortId:D}", command, ct);
    }

    public Task<Result<bool>> DeleteShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) =>
        SendAsync<bool>(workspaceId, HttpMethod.Delete, $"repo/video/projects/{projectId:D}/shorts/{shortId:D}", null, ct);

    // ----- Render Jobs (Workspace-scoped) -----

    public Task<Result<RenderJobDto>> EnqueueRenderJobAsync(
        Guid workspaceId, EnqueueRenderJobCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<RenderJobDto>(workspaceId, HttpMethod.Post, "repo/video/jobs", command, ct);
    }

    public async Task<Result<IReadOnlyList<RenderJobDto>>> ListRenderJobsAsync(
        Guid workspaceId, Guid? projectId = null, CancellationToken ct = default)
    {
        var path = projectId is { } pid && pid != Guid.Empty
            ? $"repo/video/jobs?projectId={pid:D}"
            : "repo/video/jobs";
        return AsReadOnly(await SendAsync<List<RenderJobDto>>(workspaceId, HttpMethod.Get, path, null, ct).ConfigureAwait(false));
    }

    public Task<Result<RenderJobDto>> GetRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) =>
        SendAsync<RenderJobDto>(workspaceId, HttpMethod.Get, $"repo/video/jobs/{jobId:D}", null, ct);

    public Task<Result<RenderJobDto>> CancelRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) =>
        SendAsync<RenderJobDto>(workspaceId, HttpMethod.Post, $"repo/video/jobs/{jobId:D}/cancel", null, ct);

    // ----- Render Worker Protocol (Cross-workspace SECURITY DEFINER) -----

    public async Task<Result<RenderJobDto?>> ClaimNextRenderJobAsync(
        ClaimNextRenderJobCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var result = await SendAsync<ClaimNextRenderJobResponse>(
            null, HttpMethod.Post, "repo/video/worker/claim-next", command, ct).ConfigureAwait(false);
        return result.IsSuccess
            ? Result<RenderJobDto?>.Success(result.Value!.Job)
            : Result<RenderJobDto?>.Failure(result.Error ?? "Could not claim next render job.", result.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
    }

    public Task<Result<RenderJobDto>> ClaimRenderJobAsync(
        Guid jobId, ClaimRenderJobCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<RenderJobDto>(null, HttpMethod.Post, $"repo/video/worker/jobs/{jobId:D}/claim", command, ct);
    }

    public Task<Result<RenderJobDto>> GetWorkerRenderJobAsync(Guid jobId, CancellationToken ct = default) =>
        SendAsync<RenderJobDto>(null, HttpMethod.Get, $"repo/video/worker/jobs/{jobId:D}", null, ct);

    public Task<Result<RenderJobDto>> ExtendRenderJobLeaseAsync(
        Guid jobId, ExtendRenderJobLeaseCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<RenderJobDto>(null, HttpMethod.Post, $"repo/video/worker/jobs/{jobId:D}/heartbeat", command, ct);
    }

    public Task<Result<RenderJobDto>> CompleteRenderJobAsync(
        Guid jobId, CompleteRenderJobCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<RenderJobDto>(null, HttpMethod.Post, $"repo/video/worker/jobs/{jobId:D}/complete", command, ct);
    }

    public Task<Result<RenderJobDto>> FailRenderJobAsync(
        Guid jobId, FailRenderJobCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<RenderJobDto>(null, HttpMethod.Post, $"repo/video/worker/jobs/{jobId:D}/fail", command, ct);
    }

    // ----- Per-Tenant Render Quotas -----

    public Task<Result<TenantRenderUsageDto>> GetRenderQuotaUsageAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<TenantRenderUsageDto>(workspaceId, HttpMethod.Get, "repo/video/quota", null, ct);

    public Task<Result<TenantRenderQuotaDto>> UpsertRenderQuotaAsync(
        Guid workspaceId, UpsertTenantRenderQuotaCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<TenantRenderQuotaDto>(workspaceId, HttpMethod.Put, "repo/video/quota", command, ct);
    }

    // ----- Billing Outbox Events (Cross-workspace SECURITY DEFINER) -----

    public Task<Result<VideoBillingOutboxEventDto>> EnqueueBillingOutboxEventAsync(
        EnqueueBillingOutboxEventCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<VideoBillingOutboxEventDto>(null, HttpMethod.Post, "repo/video/billing-outbox/enqueue", command, ct);
    }

    public async Task<Result<IReadOnlyList<VideoBillingOutboxEventDto>>> ClaimPendingBillingOutboxEventsAsync(
        ClaimPendingBillingOutboxCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return AsReadOnly(await SendAsync<List<VideoBillingOutboxEventDto>>(
            null, HttpMethod.Post, "repo/video/billing-outbox/claim", command, ct).ConfigureAwait(false));
    }

    public Task<Result<VideoBillingOutboxEventDto>> MarkBillingOutboxDeliveredAsync(
        Guid eventId, CancellationToken ct = default) =>
        SendAsync<VideoBillingOutboxEventDto>(null, HttpMethod.Post, $"repo/video/billing-outbox/{eventId:D}/delivered", null, ct);

    public Task<Result<VideoBillingOutboxEventDto>> MarkBillingOutboxFailedAsync(
        Guid eventId, MarkBillingOutboxFailedCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendAsync<VideoBillingOutboxEventDto>(null, HttpMethod.Post, $"repo/video/billing-outbox/{eventId:D}/failed", command, ct);
    }

    public async Task<Result<DateTimeOffset?>> GetNextBillingOutboxAttemptAtAsync(CancellationToken ct = default)
    {
        var result = await SendAsync<BillingOutboxNextAttemptDto>(
            null, HttpMethod.Get, "repo/video/billing-outbox/next-attempt", null, ct).ConfigureAwait(false);
        return result.IsSuccess
            ? Result<DateTimeOffset?>.Success(result.Value!.NextAttemptAt)
            : Result<DateTimeOffset?>.Failure(
                result.Error ?? "Could not inspect next billing outbox attempt.",
                result.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
    }
}

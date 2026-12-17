using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>
/// repo/content-creator/* over the GeekRepository client: Content Creator's multi-agent runs, their steps and drafts, the CTA library
/// and each project's mark. The worker's calls carry no workspace (it serves every workspace); every other call names its workspace.
/// </summary>
public sealed class HttpAgentRunStores(HttpClient http, ILogger<HttpAgentRunStores> logger)
    : HttpStoreClient(http, logger), IAgentRunStore, IAgentRunStepStore, IAgentRunDraftStore, IDailyDraftStore, IDailyPostPlanStore, ICtaStore,
        IProjectMarkStore, IPostMetricsStore, IDraftPublishStore
{
    // ----- Runs -----

    Task<Result<AgentRun>> IAgentRunStore.CreateAsync(Guid workspaceId, CreateAgentRunCommand command, CancellationToken ct) =>
        SendAsync<AgentRun>(workspaceId, HttpMethod.Post, "repo/content-creator/agent-runs", command, ct);

    Task<Result<AgentRun>> IAgentRunStore.GetAsync(Guid workspaceId, Guid runId, CancellationToken ct) =>
        SendAsync<AgentRun>(workspaceId, HttpMethod.Get, $"repo/content-creator/agent-runs/{runId}", null, ct);

    async Task<Result<IReadOnlyList<AgentRun>>> IAgentRunStore.ListAsync(Guid workspaceId, int limit, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<AgentRun>>(workspaceId, HttpMethod.Get, $"repo/content-creator/agent-runs?limit={Num(limit)}", null, ct).ConfigureAwait(false));

    public async Task<Result<IReadOnlyList<RecoverableAgentRun>>> ListRecoverableAsync(CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<RecoverableAgentRun>>(null, HttpMethod.Get, "repo/content-creator/worker/recoverable", null, ct).ConfigureAwait(false));

    public Task<Result<AgentRunClaim>> ClaimAsync(Guid runId, ClaimAgentRunCommand command, CancellationToken ct = default) =>
        SendAsync<AgentRunClaim>(null, HttpMethod.Post, $"repo/content-creator/worker/runs/{runId}/claim", command, ct);

    public Task<Result<AgentRun>> AdvanceAsync(Guid runId, AdvanceAgentRunCommand command, CancellationToken ct = default) =>
        SendAsync<AgentRun>(null, HttpMethod.Post, $"repo/content-creator/worker/runs/{runId}/advance", command, ct);

    public Task<Result<AgentRun>> WaitForVpsAsync(Guid runId, WaitForVpsCommand command, CancellationToken ct = default) =>
        SendAsync<AgentRun>(null, HttpMethod.Post, $"repo/content-creator/worker/runs/{runId}/wait-for-vps", command, ct);

    public Task<Result<AgentRun>> ReleaseAsync(Guid runId, ReleaseAgentRunCommand command, CancellationToken ct = default) =>
        SendAsync<AgentRun>(null, HttpMethod.Post, $"repo/content-creator/worker/runs/{runId}/release", command, ct);

    public Task<Result<AgentRun>> FailAsync(Guid runId, FailAgentRunCommand command, CancellationToken ct = default) =>
        SendAsync<AgentRun>(null, HttpMethod.Post, $"repo/content-creator/worker/runs/{runId}/fail", command, ct);

    public Task<Result<AgentRun>> ResumeAfterVpsAsync(Guid workspaceId, Guid runId, ResumeAfterVpsCommand command, CancellationToken ct = default) =>
        SendAsync<AgentRun>(workspaceId, HttpMethod.Post, $"repo/content-creator/agent-runs/{runId}/vps-completed", command, ct);

    public Task<Result<AgentRun>> FailAfterVpsAsync(Guid workspaceId, Guid runId, FailAfterVpsCommand command, CancellationToken ct = default) =>
        SendAsync<AgentRun>(workspaceId, HttpMethod.Post, $"repo/content-creator/agent-runs/{runId}/vps-failed", command, ct);

    public async Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<VpsWait>>(null, HttpMethod.Get, "repo/content-creator/worker/vps-waits", null, ct).ConfigureAwait(false));

    public Task<Result<AgentRun>> ExpireVpsWaitAsync(Guid runId, ExpireVpsWaitCommand command, CancellationToken ct = default) =>
        SendAsync<AgentRun>(null, HttpMethod.Post, $"repo/content-creator/worker/runs/{runId}/expire-vps-wait", command, ct);

    public async Task<Result<IReadOnlyList<AgentRunDraft>>> CompleteWithDraftsAsync(Guid runId, CompleteAgentRunCommand command, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<AgentRunDraft>>(null, HttpMethod.Post, $"repo/content-creator/worker/runs/{runId}/complete", command, ct).ConfigureAwait(false));

    // ----- Steps -----

    public Task<Result<AgentRunStep>> StartAsync(Guid runId, StartAgentRunStepCommand command, CancellationToken ct = default) =>
        SendAsync<AgentRunStep>(null, HttpMethod.Post, $"repo/content-creator/worker/runs/{runId}/steps", command, ct);

    public Task<Result<AgentRunStep>> FinishAsync(Guid runId, Guid stepId, FinishAgentRunStepCommand command, CancellationToken ct = default) =>
        SendAsync<AgentRunStep>(null, HttpMethod.Post, $"repo/content-creator/worker/runs/{runId}/steps/{stepId}/finish", command, ct);

    async Task<Result<IReadOnlyList<AgentRunStep>>> IAgentRunStepStore.ListAsync(Guid workspaceId, Guid runId, long? afterSeq, int limit, CancellationToken ct)
    {
        var query = afterSeq is { } after ? $"?after={Num(after)}&limit={Num(limit)}" : $"?limit={Num(limit)}";
        return AsReadOnly(await SendAsync<List<AgentRunStep>>(workspaceId, HttpMethod.Get, $"repo/content-creator/agent-runs/{runId}/steps{query}", null, ct).ConfigureAwait(false));
    }

    // ----- Drafts -----

    async Task<Result<IReadOnlyList<AgentRunDraft>>> IAgentRunDraftStore.ListAsync(Guid workspaceId, int limit, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<AgentRunDraft>>(workspaceId, HttpMethod.Get, $"repo/content-creator/drafts?limit={Num(limit)}", null, ct).ConfigureAwait(false));

    Task<Result<AgentRunDraft>> IAgentRunDraftStore.GetAsync(Guid workspaceId, Guid draftId, CancellationToken ct) =>
        SendAsync<AgentRunDraft>(workspaceId, HttpMethod.Get, $"repo/content-creator/drafts/{draftId}", null, ct);

    Task<Result<AgentRunDraft>> IAgentRunDraftStore.UpdateAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct) =>
        SendAsync<AgentRunDraft>(workspaceId, HttpMethod.Patch, $"repo/content-creator/drafts/{draftId}", command, ct);

    Task<Result<EditedDraft>> IAgentRunDraftStore.UpdateWithAuditAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct) =>
        SendAsync<EditedDraft>(workspaceId, HttpMethod.Patch, $"repo/content-creator/drafts/{draftId}/audited", command, ct);

    Task<Result<AgentRunDraft>> IAgentRunDraftStore.DeleteAsync(Guid workspaceId, Guid draftId, CancellationToken ct) =>
        SendAsync<AgentRunDraft>(workspaceId, HttpMethod.Delete, $"repo/content-creator/drafts/{draftId}", null, ct);

    Task<Result<AgentRunDraft>> IAgentRunDraftStore.CreateStandaloneAsync(Guid workspaceId, CreateStandaloneDraftCommand command, CancellationToken ct) =>
        SendAsync<AgentRunDraft>(workspaceId, HttpMethod.Post, "repo/content-creator/drafts/standalone", command, ct);

    async Task<Result<IReadOnlyList<AgentRunDraft>>> IAgentRunDraftStore.ListByVideoProjectAsync(Guid workspaceId, Guid videoProjectId, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<AgentRunDraft>>(workspaceId, HttpMethod.Get, $"repo/content-creator/drafts/by-video-project/{videoProjectId}", null, ct).ConfigureAwait(false));

    Task<Result<AgentRunDraft>> IAgentRunDraftStore.ResolveVideoYouTubeUrlAsync(Guid workspaceId, Guid draftId, ResolveDraftYouTubeUrlCommand command, CancellationToken ct) =>
        SendAsync<AgentRunDraft>(workspaceId, HttpMethod.Post, $"repo/content-creator/drafts/{draftId}/resolve-youtube-url", command, ct);

    // ----- Daily posts -----

    async Task<Result<IReadOnlyList<AgentRunDraft>>> IDailyDraftStore.SaveDailyAsync(Guid workspaceId, SaveDailyDraftsCommand command, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<AgentRunDraft>>(workspaceId, HttpMethod.Post, "repo/content-creator/drafts", command, ct).ConfigureAwait(false));

    Task<Result<AgentRunDraft>> IDailyDraftStore.ApproveAsync(Guid workspaceId, Guid draftId, CancellationToken ct) =>
        SendAsync<AgentRunDraft>(workspaceId, HttpMethod.Post, $"repo/content-creator/drafts/{draftId}/approve", null, ct);

    Task<Result<AgentRunDraft>> IDailyDraftStore.UpdateCaptionAsync(Guid workspaceId, Guid draftId, DailyCaptionCommand command, CancellationToken ct) =>
        SendAsync<AgentRunDraft>(workspaceId, HttpMethod.Post, $"repo/content-creator/drafts/{draftId}/daily-caption", command, ct);

    Task<Result<RescheduledDraft>> IDailyDraftStore.RescheduleAsync(Guid workspaceId, Guid draftId, RescheduleDraftCommand command, CancellationToken ct) =>
        SendAsync<RescheduledDraft>(workspaceId, HttpMethod.Post, $"repo/content-creator/drafts/{draftId}/reschedule", command, ct);

    Task<Result<EditedDraft>> IDailyDraftStore.EditAsync(Guid workspaceId, Guid draftId, EditDraftCommand command, CancellationToken ct) =>
        SendAsync<EditedDraft>(workspaceId, HttpMethod.Post, $"repo/content-creator/drafts/{draftId}/edit", command, ct);

    async Task<Result<IReadOnlyList<DailyPostPlan>>> IDailyPostPlanStore.ListAsync(Guid workspaceId, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<DailyPostPlan>>(workspaceId, HttpMethod.Get, "repo/content-creator/daily-post-plans", null, ct).ConfigureAwait(false));

    Task<Result<DailyPostPlan>> IDailyPostPlanStore.SaveAsync(Guid workspaceId, SaveDailyPostPlanCommand command, CancellationToken ct) =>
        SendAsync<DailyPostPlan>(workspaceId, HttpMethod.Put, "repo/content-creator/daily-post-plans", command, ct);

    async Task<Result<IReadOnlyList<AgentRunDraft>>> IDailyDraftStore.SaveCampaignAsync(Guid workspaceId, SaveCampaignDraftsCommand command, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<AgentRunDraft>>(workspaceId, HttpMethod.Post, "repo/content-creator/drafts/campaign", command, ct).ConfigureAwait(false));

    async Task<Result<IReadOnlyList<AgentRunDraft>>> IDailyDraftStore.ApproveRangeAsync(Guid workspaceId, ApproveDraftsCommand command, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<AgentRunDraft>>(workspaceId, HttpMethod.Post, "repo/content-creator/drafts/approve-range", command, ct).ConfigureAwait(false));

    // ----- The publishing of approved daily and campaign drafts (migration 0133) -----

    async Task<Result<IReadOnlyList<AgentRunDraft>>> IDraftPublishStore.ListUnsettledAsync(CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<AgentRunDraft>>(null, HttpMethod.Get, "repo/content-creator/draft-publish-worker/unsettled", null, ct).ConfigureAwait(false));

    Task<Result<AgentRunDraft>> IDraftPublishStore.ClaimPublishAsync(Guid draftId, CancellationToken ct) =>
        SendAsync<AgentRunDraft>(null, HttpMethod.Post, $"repo/content-creator/draft-publish-worker/drafts/{draftId}/claim", null, ct);

    Task<Result<AgentRunDraft>> IDraftPublishStore.SettlePostGoneAsync(Guid draftId, CancellationToken ct) =>
        SendAsync<AgentRunDraft>(null, HttpMethod.Post, $"repo/content-creator/draft-publish-worker/drafts/{draftId}/post-gone", null, ct);

    Task<Result<AgentRunDraft>> IDraftPublishStore.FinishPublishAsync(Guid draftId, FinishDraftPublishCommand command, CancellationToken ct) =>
        SendAsync<AgentRunDraft>(null, HttpMethod.Post, $"repo/content-creator/draft-publish-worker/drafts/{draftId}/finish", command, ct);

    // ----- Published posts' engagement (migration 0132) -----

    Task<Result<PostMetrics>> IPostMetricsStore.SaveAsync(Guid workspaceId, SavePostMetricsCommand command, CancellationToken ct) =>
        SendAsync<PostMetrics>(workspaceId, HttpMethod.Put, "repo/publishing/post-metrics", command, ct);

    async Task<Result<IReadOnlyList<PostMetrics>>> IPostMetricsStore.ListAsync(Guid workspaceId, string? campaign, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<PostMetrics>>(workspaceId, HttpMethod.Get,
            $"repo/publishing/post-metrics{(string.IsNullOrWhiteSpace(campaign) ? "" : $"?campaign={Uri.EscapeDataString(campaign.Trim())}")}", null, ct).ConfigureAwait(false));

    Task<Result<DailyPostRotation>> IDailyPostPlanStore.GetRotationAsync(Guid workspaceId, Guid planId, CancellationToken ct) =>
        SendAsync<DailyPostRotation>(workspaceId, HttpMethod.Get, $"repo/content-creator/daily-post-plans/{planId}/rotation", null, ct);

    Task<Result<DailyPostRotation>> IDailyPostPlanStore.SaveRotationAsync(Guid workspaceId, Guid planId, SaveDailyPostRotationCommand command, CancellationToken ct) =>
        SendAsync<DailyPostRotation>(workspaceId, HttpMethod.Put, $"repo/content-creator/daily-post-plans/{planId}/rotation", command, ct);

    async Task<Result<IReadOnlyList<DailyPostPlan>>> IDailyPostPlanStore.ListEnabledAsync(CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<DailyPostPlan>>(null, HttpMethod.Get, "repo/content-creator/daily-post-worker/plans", null, ct).ConfigureAwait(false));

    Task<Result<DailyPostPlan>> IDailyPostPlanStore.StartDayAsync(Guid planId, StartDailyPostDayCommand command, CancellationToken ct) =>
        SendAsync<DailyPostPlan>(null, HttpMethod.Post, $"repo/content-creator/daily-post-worker/plans/{planId}/start", command, ct);

    Task<Result<DailyPostPlan>> IDailyPostPlanStore.FinishDayAsync(Guid planId, FinishDailyPostDayCommand command, CancellationToken ct) =>
        SendAsync<DailyPostPlan>(null, HttpMethod.Post, $"repo/content-creator/daily-post-worker/plans/{planId}/finish", command, ct);

    Task<Result<int>> IDailyPostPlanStore.FailInterruptedAsync(string reason, CancellationToken ct) =>
        SendAsync<int>(null, HttpMethod.Post, "repo/content-creator/daily-post-worker/interrupted", new { reason }, ct);

    // ----- CTA library -----

    async Task<Result<IReadOnlyList<Cta>>> ICtaStore.ListAsync(Guid workspaceId, bool activeOnly, int limit, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<Cta>>(workspaceId, HttpMethod.Get,
            $"repo/content-creator/ctas?activeOnly={(activeOnly ? "true" : "false")}&limit={Num(limit)}", null, ct).ConfigureAwait(false));

    Task<Result<Cta>> ICtaStore.GetAsync(Guid workspaceId, Guid ctaId, CancellationToken ct) =>
        SendAsync<Cta>(workspaceId, HttpMethod.Get, $"repo/content-creator/ctas/{ctaId}", null, ct);

    Task<Result<Cta>> ICtaStore.CreateAsync(Guid workspaceId, SaveCtaCommand command, CancellationToken ct) =>
        SendAsync<Cta>(workspaceId, HttpMethod.Post, "repo/content-creator/ctas", command, ct);

    Task<Result<Cta>> ICtaStore.UpdateAsync(Guid workspaceId, Guid ctaId, SaveCtaCommand command, CancellationToken ct) =>
        SendAsync<Cta>(workspaceId, HttpMethod.Put, $"repo/content-creator/ctas/{ctaId}", command, ct);

    Task<Result<bool>> ICtaStore.DeleteAsync(Guid workspaceId, Guid ctaId, CancellationToken ct) =>
        SendAsync<bool>(workspaceId, HttpMethod.Delete, $"repo/content-creator/ctas/{ctaId}", null, ct);

    // ----- Project marks -----

    Task<Result<ProjectMark>> IProjectMarkStore.GetAsync(Guid workspaceId, Guid projectId, CancellationToken ct) =>
        SendAsync<ProjectMark>(workspaceId, HttpMethod.Get, $"repo/content-creator/project-marks/{projectId}", null, ct);

    Task<Result<ProjectMark>> IProjectMarkStore.SaveAsync(Guid workspaceId, Guid projectId, SaveProjectMarkCommand command, CancellationToken ct) =>
        SendAsync<ProjectMark>(workspaceId, HttpMethod.Put, $"repo/content-creator/project-marks/{projectId}", command, ct);
}

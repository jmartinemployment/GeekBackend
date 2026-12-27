using GeekApplication.Models.Aeo;

namespace GeekApplication.Interfaces.Aeo;

/// <summary>
/// Persistence contract for the isolated <c>geek_aeo</c> schema.
/// Implemented by <c>GeekRepository</c> against PostgreSQL and called by <c>GeekAPI</c> over internal HTTP.
/// </summary>
public interface IAeoRepository
{
    // Sites (scoped by ownerUserId)
    Task<IReadOnlyList<AeoSite>> ListSitesAsync(string ownerUserId, CancellationToken ct = default);
    Task<IReadOnlyList<AeoSite>> ListWeeklyScheduledSitesAsync(CancellationToken ct = default);
    Task<AeoSite?> GetSiteAsync(Guid siteId, string ownerUserId, CancellationToken ct = default);
    Task<AeoSite> CreateSiteAsync(AeoSite site, CancellationToken ct = default);
    Task<AeoSite?> UpdateSiteAsync(AeoSite site, CancellationToken ct = default);
    Task<bool> DeleteSiteAsync(Guid siteId, string ownerUserId, CancellationToken ct = default);

    // Prompts
    Task<IReadOnlyList<AeoPrompt>> ListPromptsAsync(Guid siteId, bool activeOnly = false, CancellationToken ct = default);
    Task<AeoPrompt?> GetPromptAsync(Guid promptId, CancellationToken ct = default);
    Task<AeoPrompt> CreatePromptAsync(AeoPrompt prompt, CancellationToken ct = default);
    Task<IReadOnlyList<AeoPrompt>> UpsertPromptsAsync(Guid siteId, IReadOnlyList<AeoPrompt> prompts, CancellationToken ct = default);
    Task<AeoPrompt?> UpdatePromptAsync(AeoPrompt prompt, CancellationToken ct = default);
    Task<bool> DeletePromptAsync(Guid promptId, Guid siteId, CancellationToken ct = default);

    // Sweep runs
    Task<AeoSweepRun> CreateSweepRunAsync(AeoSweepRun run, CancellationToken ct = default);
    Task<AeoSweepRun?> GetSweepRunAsync(Guid runId, CancellationToken ct = default);
    Task<IReadOnlyList<AeoSweepRun>> ListSweepRunsAsync(Guid siteId, int limit = 20, CancellationToken ct = default);
    Task UpdateSweepRunAsync(AeoSweepRun run, CancellationToken ct = default);
    Task<int> FailStaleRunningSweepsAsync(string errorMessage, CancellationToken ct = default);

    // Sweep results & condition-matched score summaries
    Task<AeoSweepResult> InsertSweepResultAsync(AeoSweepResult result, CancellationToken ct = default);
    Task<IReadOnlyList<AeoSweepResult>> ListSweepResultsByRunAsync(Guid runId, CancellationToken ct = default);
    Task<IReadOnlyList<AeoSweepResult>> ListSweepResultsBySiteAsync(Guid siteId, string? conditionsHash = null, int limit = 500, CancellationToken ct = default);
    Task<IReadOnlyList<AeoScoreSummary>> GetScoreSummariesAsync(Guid siteId, string? conditionsHash = null, CancellationToken ct = default);

    // Audit snapshots
    Task<AeoAuditSnapshot> InsertAuditSnapshotAsync(AeoAuditSnapshot snapshot, CancellationToken ct = default);
    Task<AeoAuditSnapshot?> GetLatestAuditSnapshotAsync(Guid siteId, CancellationToken ct = default);
    Task<IReadOnlyList<AeoAuditSnapshot>> ListAuditSnapshotsAsync(Guid siteId, int limit = 20, CancellationToken ct = default);

    // Gap actions
    Task<IReadOnlyList<AeoGapAction>> ListGapActionsAsync(Guid siteId, string? status = null, CancellationToken ct = default);
    Task<AeoGapAction> UpsertGapActionAsync(AeoGapAction action, CancellationToken ct = default);
    Task<bool> UpdateGapActionStatusAsync(Guid actionId, Guid siteId, string status, CancellationToken ct = default);

    // Site change tags
    Task<IReadOnlyList<AeoChangeTag>> ListChangeTagsAsync(Guid siteId, int limit = 50, CancellationToken ct = default);
    Task<AeoChangeTag> CreateChangeTagAsync(AeoChangeTag tag, CancellationToken ct = default);
    Task<bool> DeleteChangeTagAsync(Guid tagId, Guid siteId, CancellationToken ct = default);
}

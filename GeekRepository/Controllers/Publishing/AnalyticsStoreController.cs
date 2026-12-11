using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Publishing;

/// <summary>
/// Internal store endpoints (<c>repo/publishing/analytics/*</c>) for single-shot metric sync checkpoints,
/// normalized post metric snapshots, and deterministic workspace analytics rollups.
/// </summary>
[ApiController]
[Route("repo/publishing/analytics")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class AnalyticsStoreController(IAnalyticsStore analytics) : ControllerBase
{
    [HttpPost("schedules/enqueue")]
    public async Task<IActionResult> Enqueue([FromBody] EnqueueMetricCheckpointsCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null
            ? Missing(this, "A metric checkpoint enqueue command")
            : ToAction(this, await analytics.EnqueueCheckpointsAsync(workspaceId, command, ct));
    }

    [HttpGet("schedules/pending")]
    public async Task<IActionResult> Pending(CancellationToken ct) =>
        ToAction(this, await analytics.ListPendingSchedulesAsync(ct));

    [HttpPost("schedules/fail-stale")]
    public async Task<IActionResult> FailStale([FromBody] FailStaleMetricSyncsCommand? command, CancellationToken ct) =>
        command is null
            ? Missing(this, "A stale metric sync command")
            : ToAction(this, await analytics.FailStaleSchedulesAsync(command, ct));

    [HttpPost("schedules/{scheduleId:guid}/claim")]
    public async Task<IActionResult> Claim(Guid scheduleId, [FromBody] ClaimMetricSyncCommand? command, CancellationToken ct) =>
        command is null
            ? Missing(this, "A metric sync claim command")
            : ToAction(this, await analytics.ClaimScheduleAsync(scheduleId, command, ct));

    [HttpPost("schedules/{scheduleId:guid}/complete")]
    public async Task<IActionResult> Complete(Guid scheduleId, [FromBody] CompleteMetricSyncCommand? command, CancellationToken ct) =>
        command is null
            ? Missing(this, "A metric sync completion command")
            : ToAction(this, await analytics.CompleteScheduleAsync(scheduleId, command, ct));

    [HttpPost("snapshots")]
    public async Task<IActionResult> RecordSnapshot([FromBody] RecordPostMetricSnapshotCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null
            ? Missing(this, "A post metric snapshot command")
            : ToAction(this, await analytics.RecordSnapshotAsync(workspaceId, command, ct));
    }

    [HttpGet("overview")]
    public async Task<IActionResult> Overview([FromQuery] int? days, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await analytics.GetOverviewAsync(workspaceId, days, ct));
    }

    [HttpGet("formats")]
    public async Task<IActionResult> Formats([FromQuery] int? days, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await analytics.GetFormatsAsync(workspaceId, days, ct));
    }

    [HttpGet("lineage")]
    public async Task<IActionResult> Lineage([FromQuery] int? days, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await analytics.GetLineageAsync(workspaceId, days, ct));
    }
}

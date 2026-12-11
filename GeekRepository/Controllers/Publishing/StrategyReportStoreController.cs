using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Publishing;

/// <summary>Internal GeekRepository endpoints for <see cref="IStrategyReportStore"/>.</summary>
[ApiController]
[Route("repo/publishing/strategy")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class StrategyReportStoreController(IStrategyReportStore store) : ControllerBase
{
    [HttpGet("{workspaceId:guid}/performance")]
    public async Task<IActionResult> ListPerformance(Guid workspaceId, [FromQuery] int? days, CancellationToken ct) =>
        ToAction(this, await store.ListPublishedPerformanceAsync(workspaceId, days, ct));

    [HttpPost("{workspaceId:guid}/reports")]
    public async Task<IActionResult> Save(Guid workspaceId, [FromBody] SaveStrategyReportCommand command, CancellationToken ct) =>
        ToAction(this, await store.SaveAsync(workspaceId, command, ct));

    [HttpGet("{workspaceId:guid}/reports/latest")]
    public async Task<IActionResult> GetLatest(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await store.GetLatestAsync(workspaceId, ct));

    [HttpGet("{workspaceId:guid}/reports")]
    public async Task<IActionResult> List(Guid workspaceId, [FromQuery] int? limit, CancellationToken ct) =>
        ToAction(this, await store.ListAsync(workspaceId, limit ?? 10, ct));
}

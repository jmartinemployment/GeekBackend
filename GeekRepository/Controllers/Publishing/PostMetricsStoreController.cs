using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Publishing;

/// <summary>repo/publishing/post-metrics: one workspace's published posts' newest engagement, recorded and read.</summary>
[ApiController]
[Route("repo/publishing/post-metrics")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class PostMetricsStoreController(IPostMetricsStore metrics) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? campaign, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await metrics.ListAsync(workspaceId, campaign, ct));
    }

    [HttpPut]
    public async Task<IActionResult> Save([FromBody] SavePostMetricsCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A post's engagement") : ToAction(this, await metrics.SaveAsync(workspaceId, command, ct));
    }
}

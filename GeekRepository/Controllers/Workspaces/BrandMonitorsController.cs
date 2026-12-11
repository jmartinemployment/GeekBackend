using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Workspaces;

[ApiController]
[Route("repo/workspaces/{workspaceId:guid}/brand/monitors")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class BrandMonitorsController(IBrandMonitorStore store) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await store.ListAsync(workspaceId, ct));

    [HttpGet("{monitorId:guid}")]
    public async Task<IActionResult> Get(Guid workspaceId, Guid monitorId, CancellationToken ct) =>
        ToAction(this, await store.GetAsync(workspaceId, monitorId, ct));

    [HttpPost]
    public async Task<IActionResult> Create(Guid workspaceId, [FromBody] CreateBrandMonitorCommand? command, CancellationToken ct) =>
        ToAction(this, await store.CreateAsync(workspaceId, command!, ct));

    [HttpDelete("{monitorId:guid}")]
    public async Task<IActionResult> Delete(Guid workspaceId, Guid monitorId, CancellationToken ct) =>
        ToAction(this, await store.DeleteAsync(workspaceId, monitorId, ct));

    [HttpPost("{monitorId:guid}/crawled")]
    public async Task<IActionResult> MarkCrawled(Guid workspaceId, Guid monitorId, [FromBody] MarkBrandMonitorCrawledCommand? command, CancellationToken ct) =>
        ToAction(this, await store.MarkCrawledAsync(workspaceId, monitorId, command!, ct));
}

[ApiController]
[Route("repo/brand-monitors")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class BrandMonitorLookupController(IBrandMonitorStore store) : ControllerBase
{
    [HttpGet("by-seed")]
    public async Task<IActionResult> FindActiveBySeed(
        [FromQuery] string seedUrl,
        [FromQuery] string kind = BrandMonitorKinds.BrandSite,
        CancellationToken ct = default) =>
        ToAction(this, await store.FindActiveBySeedUrlAsync(seedUrl, kind, ct));
}

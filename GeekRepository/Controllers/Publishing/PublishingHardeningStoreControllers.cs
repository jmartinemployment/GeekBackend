using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Publishing;

/// <summary>repo/publishing/data-protection-keys: persistent ASP.NET Core Data Protection key ring for GeekAPI.</summary>
[ApiController]
[Route("repo/publishing/data-protection-keys")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class DataProtectionKeysStoreController(IDataProtectionKeyStore keys) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) =>
        ToAction(this, await keys.ListAsync(ct));

    [HttpPost]
    public async Task<IActionResult> Store([FromBody] StoreDataProtectionKeyCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A key element") : ToAction(this, await keys.StoreAsync(command, ct));
}

/// <summary>repo/publishing/step-failures: operator-visible step failures for Publishing.</summary>
[ApiController]
[Route("repo/publishing/step-failures")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class PublishingStepFailuresStoreController(IPublishingStepFailureStore failures) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] Guid? workspaceId = null, [FromQuery] int limit = StoreLimits.DefaultListLimit, CancellationToken ct = default) =>
        ToAction(this, await failures.ListAsync(workspaceId, limit, ct));

    [HttpPost]
    public async Task<IActionResult> Record([FromBody] RecordPublishingStepFailureCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A step failure") : ToAction(this, await failures.RecordAsync(command, ct));
}

/// <summary>repo/publishing/maintenance: retention purge invoked on GeekAPI's Scheduler.</summary>
[ApiController]
[Route("repo/publishing/maintenance")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class PublishingMaintenanceStoreController(IPublishingMaintenanceStore maintenance) : ControllerBase
{
    [HttpPost("purge")]
    public async Task<IActionResult> Purge([FromBody] PublishingPurgeCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A purge request") : ToAction(this, await maintenance.PurgeExpiredAsync(command, ct));
}

/// <summary>repo/publishing/youtube-quota: shared daily YouTube API quota ledger.</summary>
[ApiController]
[Route("repo/publishing/youtube-quota")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class YouTubeQuotaStoreController(IYouTubeQuotaStore quota) : ControllerBase
{
    [HttpPost("reserve")]
    public async Task<IActionResult> Reserve([FromBody] ReserveYouTubeQuotaCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A quota reservation") : ToAction(this, await quota.ReserveAsync(command, ct));

    [HttpGet("{quotaDay}/{workspaceId:guid}")]
    public async Task<IActionResult> GetUsage(string quotaDay, Guid workspaceId, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(quotaDay, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day))
            return BadRequest(new { error = "quotaDay must be formatted yyyy-MM-dd." });
        return ToAction(this, await quota.GetUsageAsync(day, workspaceId, ct));
    }
}

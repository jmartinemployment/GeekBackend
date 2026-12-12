using GeekAPI.Services.Catering;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// A server's push to the live stream (Sprint 4.8): GeekRepository's scheduled steps (an installment falling due) cannot reach the
/// SignalR hub themselves, so they ask here, with their own X-API-Key. A signed-in person cannot call it.
/// </summary>
[ApiController]
[Route("api/catering/live")]
[AllowAnonymous]
public sealed class CateringLiveController(CateringLiveEvents live) : ControllerBase
{
    private static readonly HashSet<string> Channels = [CateringLiveEvents.Today, CateringLiveEvents.Kitchen, CateringLiveEvents.Drive];

    public sealed record LivePush(Guid BusinessId, string Name, IReadOnlyList<string>? Channels);

    [HttpPost]
    public async Task<IActionResult> Push([FromBody] LivePush? push)
    {
        if (HttpContext.Items[GeekAPI.Auth.CrmAuthConstants.VerifiedApiKeyItem] is not true) return Unauthorized();
        if (push is null || push.BusinessId == Guid.Empty || string.IsNullOrWhiteSpace(push.Name) || push.Name.Length > 60)
            return BadRequest("A business and an event name are required.");
        var channels = (push.Channels ?? [CateringLiveEvents.Today]).Where(Channels.Contains).Distinct().ToArray();
        if (channels.Length == 0) return BadRequest("Name a live channel: today, kitchen or drive.");
        await live.PublishAsync(push.BusinessId, push.Name, null, channels);
        return NoContent();
    }
}

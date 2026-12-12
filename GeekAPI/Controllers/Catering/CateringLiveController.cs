using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>Mints the single-use hub ticket for the active business (P1.4). Next.js calls it with the sealed session's token.</summary>
[ApiController]
[Route("api/catering/live")]
[Authorize(Policy = CateringAuthConstants.AnyStaffPolicy)]
public sealed class CateringLiveController(CateringLiveTickets tickets, CateringBusinessContext active) : ControllerBase
{
    public sealed record LiveTicket(string Ticket, string HubPath, int ExpiresInSeconds);

    [HttpPost("ticket")]
    public IActionResult Ticket()
    {
        var userId = User.FindFirstValue("sub");
        if (string.IsNullOrEmpty(userId) || active.BusinessId is not { } business) return Forbid();
        var scopes = CateringMemberships.From(User).TryGetValue(business, out var held) ? held : new HashSet<string>();
        return Ok(new LiveTicket(tickets.Mint(userId, business, scopes), Hubs.CateringHub.Path, (int)CateringLiveTickets.Lifetime.TotalSeconds));
    }
}

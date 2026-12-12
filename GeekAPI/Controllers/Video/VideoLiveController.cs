using GeekAPI.Auth;
using GeekAPI.Controllers.Video.Hubs;
using GeekAPI.Services.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Video;

/// <summary>Mints single-use <see cref="VideoHub"/> connection tickets for the signed-in caller's workspace.</summary>
[ApiController]
[Route("api/geek-video/live")]
[Authorize(Policy = VideoAuthConstants.ManagePolicy)]
public sealed class VideoLiveController(
    VideoLiveTickets tickets,
    IWorkspaceStore workspaces,
    IWorkspaceMemberStore? members = null) : ControllerBase
{
    public sealed record LiveTicket(string Ticket, string HubPath, int ExpiresInSeconds);

    [HttpPost("ticket")]
    public async Task<IActionResult> Ticket(CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        var raw = tickets.Mint(userId.ToString("D"), workspace!.Id);
        return Ok(new LiveTicket(raw, VideoHub.Path, (int)VideoLiveTickets.Lifetime.TotalSeconds));
    }
}

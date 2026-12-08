using GeekAPI.Auth;
using GeekAPI.Controllers.Social;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Workspaces;

/// <summary>
/// The operator's workspace logos behind the internal key (ApiKeyMiddleware's <c>/api/{x}/internal/*</c> convention, as
/// <c>GccInternalController</c>), never a browser session: read them, and choose a file already on the media server as the white or
/// black logo by the same rule Media Library settings chooses one (<see cref="WorkspaceLogoChoice"/>). For operations run outside the
/// app when choosing in Media Library settings cannot be done (Jeff, 8 Dec 2026: the daily posts' white logo).
/// </summary>
[ApiController]
[Route("api/workspace/internal")]
[StoreFailureIsSaid]
public sealed partial class WorkspaceInternalController(
    IOperatorWorkspaces operators,
    IWorkspaceLogoStore logos,
    DrawnMedia files,
    ILogger<WorkspaceInternalController> logger) : ControllerBase
{
    [HttpGet("logos")]
    public async Task<IActionResult> Logos(CancellationToken ct)
    {
        var workspace = await operators.GetOperatorAsync(ct);
        if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        return Answer(this, await logos.ListLogosAsync(workspace.Value!.Id, ct));
    }

    /// <summary>Chooses a stored file of the operator's workspace as its <paramref name="colour"/> logo; refused as Media Library settings refuses.</summary>
    [HttpPut("logos/{colour}")]
    public async Task<IActionResult> ChooseLogo(string colour, [FromBody] ChooseWorkspaceLogoCommand? request, CancellationToken ct)
    {
        var workspace = await operators.GetOperatorAsync(ct);
        if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        var chosen = await WorkspaceLogoChoice.ChooseAsync(workspace.Value!.Id, colour, request, logos, files, ct);
        if (chosen.IsSuccess) LogChosen(HttpContext.Items[ApiCallerKeys.CallerItem] as string ?? "unknown", colour, chosen.Value!.MediaId, chosen.Value.FileName);
        return Answer(this, chosen);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Internal caller {Caller} chose the operator's {Colour} logo: {MediaId} ({FileName}).")]
    private partial void LogChosen(string caller, string colour, Guid mediaId, string fileName);
}

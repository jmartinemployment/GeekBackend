using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>
/// Choosing a stored file as a workspace's white or black logo, one rule for every route that does it (Media Library settings, and the
/// internal route an operator script uses for the operator's workspace): the request must name a colour and a stored file of a logo's
/// kind; the file is read from the media server and must be what it is said to be (<see cref="WorkspaceLogoLimits.FileProblem"/>: an SVG
/// with no script, embedded page, entities or outside references, or a PNG, JPEG, WebP or AVIF, at most 5 MB); only then is the choice
/// kept. Nothing is kept when any step refuses.
/// </summary>
public static class WorkspaceLogoChoice
{
    public static async Task<Result<WorkspaceLogo>> ChooseAsync(
        Guid workspaceId, string colour, ChooseWorkspaceLogoCommand? request, IWorkspaceLogoStore logos, DrawnMedia files, CancellationToken ct)
    {
        if (WorkspaceLogoLimits.Problem(colour, request) is { } problem) return Result<WorkspaceLogo>.Failure(problem, StoreFailureCodes.InvalidRequest);

        var file = await files.ReadAsync(workspaceId, request!.MediaId, MediaFileKinds.Image, ct).ConfigureAwait(false);
        if (!file.IsSuccess)
            return Result<WorkspaceLogo>.Failure($"The logo's file could not be read from the media server: {file.Error}", file.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
        if (WorkspaceLogoLimits.FileProblem(request.ContentType, file.Value!) is { } wrong) return Result<WorkspaceLogo>.Failure(wrong, StoreFailureCodes.InvalidRequest);

        return await logos.ChooseLogoAsync(workspaceId, colour, request, ct).ConfigureAwait(false);
    }
}

using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Video;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Video;

/// <summary>
/// Workspace-scoped video project CRUD and storyboard saving with optimistic concurrency (<c>409</c>)
/// and immediate server-side <see cref="VideoGuardrailValidator"/> evaluation on every save.
/// </summary>
[ApiController]
[Route("api/geek-video/projects")]
[Authorize(Policy = VideoAuthConstants.ManagePolicy)]
public sealed class VideoProjectsController(
    IVideoRepositoryClient repo,
    IWorkspaceStore workspaces,
    IBrandBrainStore? brand = null,
    IWorkspaceMemberStore? members = null,
    VideoLiveEvents? liveEvents = null,
    VideoStoryboardGenerator? storyboardGenerator = null,
    VideoRenderJobService? renderJobService = null) : ControllerBase
{
    private const int MaxRenderRequestBytes = 16_384;

    public sealed record RenderProjectRequest(int? ScenePadMs = null);
    [HttpGet]
    public async Task<IActionResult> ListProjects([FromQuery] string? status, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        var normalizedStatus = string.IsNullOrWhiteSpace(status) ? null : status.Trim();
        if (normalizedStatus is not null && !VideoProjectStatuses.IsKnown(normalizedStatus))
            return Failure(this, "Unknown project status.", VideoFailureCodes.InvalidRequest);

        return Answer(this, await repo.ListProjectsAsync(workspace!.Id, normalizedStatus, ct));
    }

    [HttpPost]
    public async Task<IActionResult> CreateProject([FromBody] CreateVideoProjectCommand? command, CancellationToken ct)
    {
        if (command is null)
            return Failure(this, "A video project payload is required.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        var created = await repo.CreateProjectAsync(
            workspace!.Id,
            command with { CreatedByUserId = userId },
            ct);
        if (!created.IsSuccess)
            return Failure(this, created.Error, created.ErrorCode);

        if (liveEvents is not null)
        {
            await liveEvents.PublishWorkspaceEventAsync(
                workspace.Id,
                "ProjectUpdated",
                projectId: created.Value!.Id,
                status: created.Value.Status,
                ct: ct);
        }

        return Created($"/api/geek-video/projects/{created.Value!.Id:D}", created.Value);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetProject(Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty)
            return Failure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await repo.GetProjectAsync(workspace!.Id, id, ct));
    }

    [HttpPatch("{id:guid}")]
    public async Task<IActionResult> UpdateProject(Guid id, [FromBody] UpdateVideoProjectCommand? command, CancellationToken ct)
    {
        if (id == Guid.Empty)
            return Failure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        if (command is null)
            return Failure(this, "An update payload is required.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;

        var updated = await repo.UpdateProjectAsync(workspace!.Id, id, command, ct);
        if (!updated.IsSuccess)
            return Failure(this, updated.Error, updated.ErrorCode);

        if (liveEvents is not null)
        {
            await liveEvents.PublishWorkspaceEventAsync(
                workspace.Id,
                "ProjectUpdated",
                projectId: updated.Value!.Id,
                status: updated.Value.Status,
                ct: ct);
        }

        return Ok(updated.Value);
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> DeleteProject(Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty)
            return Failure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.DeleteDrafts, ct);
        if (refusal is not null) return refusal;

        var deleted = await repo.DeleteProjectAsync(workspace!.Id, id, ct);
        if (!deleted.IsSuccess)
            return Failure(this, deleted.Error, deleted.ErrorCode);

        if (liveEvents is not null)
            await liveEvents.PublishWorkspaceEventAsync(workspace.Id, "ProjectRemoved", projectId: id, ct: ct);

        return Ok(deleted.Value);
    }

    [HttpGet("{id:guid}/storyboard")]
    public async Task<IActionResult> GetStoryboard(Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty)
            return Failure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await repo.GetStoryboardAsync(workspace!.Id, id, ct));
    }

    [HttpPatch("{id:guid}/storyboard")]
    public async Task<IActionResult> UpsertStoryboard(
        Guid id,
        [FromBody] UpsertVideoStoryboardCommand? command,
        CancellationToken ct)
    {
        if (id == Guid.Empty)
            return Failure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        if (command is null)
            return Failure(this, "A storyboard payload is required.", VideoFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(command.Title))
            return Failure(this, "Storyboard title must be 1 to 300 characters.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;

        var candidate = new VideoStoryboardDto(
            Id: Guid.Empty,
            WorkspaceId: workspace!.Id,
            VideoProjectId: id,
            Title: command.Title.Trim(),
            Description: command.Description ?? "",
            Tags: command.Tags ?? [],
            VoiceId: string.IsNullOrWhiteSpace(command.VoiceId) ? VideoBrandRules.DefaultVoiceId : command.VoiceId.Trim(),
            CanvasColor: string.IsNullOrWhiteSpace(command.CanvasColor) ? VideoBrandRules.DefaultCanvasColor : command.CanvasColor.Trim(),
            AspectRatio: string.IsNullOrWhiteSpace(command.AspectRatio) ? VideoAspectRatios.Landscape16x9 : command.AspectRatio.Trim(),
            Fps: command.Fps ?? VideoBrandRules.DefaultFps,
            Scenes: command.Scenes ?? [],
            GuardrailReport: GuardrailReportDto.Empty,
            Version: command.ExpectedVersion,
            UpdatedAt: DateTimeOffset.UtcNow);

        var validator = new VideoGuardrailValidator(brand);
        var guardrailResult = await validator.ValidateForWorkspaceAsync(workspace.Id, candidate, ct);
        if (!guardrailResult.IsSuccess)
            return Failure(this, guardrailResult.Error, guardrailResult.ErrorCode);

        var saved = await repo.UpsertStoryboardAsync(
            workspace.Id,
            id,
            command with { GuardrailReport = guardrailResult.Value },
            ct);
        if (!saved.IsSuccess)
            return Failure(this, saved.Error, saved.ErrorCode);

        if (liveEvents is not null)
        {
            await liveEvents.PublishWorkspaceEventAsync(
                workspace.Id,
                "StoryboardUpdated",
                projectId: id,
                ct: ct);
        }

        return Ok(saved.Value);
    }

    [HttpPost("{id:guid}/storyboard/generate")]
    public async Task<IActionResult> GenerateStoryboard(Guid id, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty)
            return VideoFailure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        if (storyboardGenerator is null)
            return VideoFailure(this, "Storyboard generator is not configured.", VideoFailureCodes.NotConfigured);

        var isDemo = workspace!.Demo || DemoSignIn.Of(User) == true;
        var ragOwnerId = workspace.OwnerUserId != Guid.Empty ? workspace.OwnerUserId : userId;
        var isOperator = workspace.OperatorSince is not null || RepurposingRagAccess.HoldsOperatorRole(User);
        var viewer = RepurposingRagAccess.ViewerOf(ragOwnerId, isOperator);

        var generated = await storyboardGenerator.GenerateAsync(workspace.Id, id, isDemo, viewer, ct);
        return generated.IsSuccess
            ? Ok(generated.Value)
            : VideoFailure(this, generated.Error, generated.ErrorCode);
    }

    [HttpPost("{id:guid}/render")]
    public async Task<IActionResult> Render(Guid id, [FromQuery] int? scenePadMs = null, CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty)
            return VideoFailure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        if (renderJobService is null)
            return VideoFailure(this, "Render job service is not configured.", VideoFailureCodes.NotConfigured);

        var (body, bodyError) = await ReadOptionalRenderRequestAsync(ct);
        if (bodyError is not null) return bodyError;

        var isDemo = workspace!.Demo || DemoSignIn.Of(User) == true;
        var effectiveScenePadMs = body?.ScenePadMs ?? scenePadMs;
        var queued = await renderJobService.EnqueueLongFormRenderAsync(workspace.Id, id, isDemo, effectiveScenePadMs, ct);
        return queued.IsSuccess
            ? Created($"/api/geek-video/jobs/{queued.Value!.Id:D}", queued.Value)
            : VideoFailure(this, queued.Error, queued.ErrorCode);
    }

    [HttpPost("{id:guid}/re-export")]
    public async Task<IActionResult> ReExport(Guid id, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty)
            return VideoFailure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        if (renderJobService is null)
            return VideoFailure(this, "Render job service is not configured.", VideoFailureCodes.NotConfigured);

        var isDemo = workspace!.Demo || DemoSignIn.Of(User) == true;
        var queued = await renderJobService.EnqueueReExportAsync(workspace.Id, id, isDemo, ct);
        return queued.IsSuccess
            ? Created($"/api/geek-video/jobs/{queued.Value!.Id:D}", queued.Value)
            : VideoFailure(this, queued.Error, queued.ErrorCode);
    }

    [HttpGet("{id:guid}/jobs")]
    public async Task<IActionResult> ListJobs(Guid id, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty)
            return VideoFailure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        if (renderJobService is null)
            return VideoFailure(this, "Render job service is not configured.", VideoFailureCodes.NotConfigured);

        var listed = await renderJobService.ListProjectJobsAsync(workspace!.Id, id, ct);
        return listed.IsSuccess
            ? Ok(listed.Value)
            : VideoFailure(this, listed.Error, listed.ErrorCode);
    }

    [HttpPost("/api/geek-video/jobs/{jobId:guid}/cancel")]
    public async Task<IActionResult> CancelJob(Guid jobId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (jobId == Guid.Empty)
            return VideoFailure(this, "A job id is required.", VideoFailureCodes.InvalidRequest);
        if (renderJobService is null)
            return VideoFailure(this, "Render job service is not configured.", VideoFailureCodes.NotConfigured);

        var cancelled = await renderJobService.CancelJobAsync(workspace!.Id, jobId, ct);
        return cancelled.IsSuccess
            ? Ok(cancelled.Value)
            : VideoFailure(this, cancelled.Error, cancelled.ErrorCode);
    }

    private async Task<(RenderProjectRequest? Body, IActionResult? Refusal)> ReadOptionalRenderRequestAsync(CancellationToken ct)
    {
        if (HttpContext?.Request is not { } request)
            return (null, null);

        if (request.ContentLength is > MaxRenderRequestBytes)
            return (null, VideoFailure(this, "Render request body is too large.", VideoFailureCodes.InvalidRequest));

        if (request.Body is null || !request.Body.CanRead || (request.ContentLength is null or 0 && string.IsNullOrWhiteSpace(request.ContentType)))
            return (null, null);

        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var buffer = new char[MaxRenderRequestBytes + 1];
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct);
            if (read == 0) break;
            totalRead += read;
        }

        if (totalRead > MaxRenderRequestBytes)
            return (null, VideoFailure(this, "Render request body is too large.", VideoFailureCodes.InvalidRequest));
        if (totalRead == 0)
            return (null, null);

        var raw = new string(buffer, 0, totalRead);
        if (string.IsNullOrWhiteSpace(raw))
            return (null, null);

        try
        {
            var parsed = JsonSerializer.Deserialize<RenderProjectRequest>(raw, GeekApiJsonOptions.ForBinding());
            return (parsed, null);
        }
        catch (JsonException)
        {
            return (null, VideoFailure(this, "Render request JSON payload is malformed.", VideoFailureCodes.InvalidRequest));
        }
    }

    private static ObjectResult VideoFailure(ControllerBase controller, string? error, string? code) =>
        controller.StatusCode(StatusFor(code), new
        {
            error = string.IsNullOrWhiteSpace(error) ? "The request failed without saying why." : error,
            code,
        });

    private static int StatusFor(string? code) => code switch
    {
        VideoFailureCodes.RateLimited => StatusCodes.Status429TooManyRequests,
        VideoFailureCodes.DemoPreviewOnly => StatusCodes.Status403Forbidden,
        _ => StoreAnswers.StatusFor(code),
    };
}

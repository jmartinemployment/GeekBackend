using System.Text;
using GeekAPI.Auth;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Listening;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Publishing;

/// <summary>Starts a repurposing pipeline text run grounded on an approved content idea.</summary>
public interface IIdeaRunPromoter
{
    Task<Result<AgentRun>> StartFromIdeaAsync(Workspace workspace, ContentIdea idea, CancellationToken ct);
}

public sealed class RepurposeIdeaRunPromoter(RepurposeWorkflowStarter starter) : IIdeaRunPromoter
{
    public Task<Result<AgentRun>> StartFromIdeaAsync(Workspace workspace, ContentIdea idea, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine(idea.Topic);
        sb.AppendLine();
        sb.AppendLine(idea.RecommendedAngle);
        if (idea.EvidenceUrls.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Verified source references:");
            foreach (var url in idea.EvidenceUrls)
                sb.AppendLine(url);
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [AgentRunPieceKinds.TextPost] = 1,
        };
        if (idea.SuggestedFormats.Any(f => f is "carousel_pdf" or "carousel_images"))
            counts[AgentRunPieceKinds.Carousel] = 1;

        var request = new StartRepurposeRequest(
            SourceType: AgentRunSourceTypes.Text,
            RagProjectId: null,
            RagAngle: null,
            RagPageId: null,
            SourceMediaId: null,
            SourceText: sb.ToString().Trim(),
            SourceTitle: idea.Topic,
            Counts: counts,
            Places: [AgentRunPlaces.LinkedIn, AgentRunPlaces.Facebook]);

        return starter.StartAsync(workspace.Id, workspace.OwnerUserId, workspace.Demo, request, ct);
    }
}

/// <summary>
/// Workspace-scoped Trend & Social Listening Idea Queue API (<c>api/publishing/ideas</c>).
/// </summary>
[ApiController]
[Route("api/publishing/ideas")]
[Authorize(Policy = PublishingAuthConstants.ManagePolicy)]
public sealed class PublishingIdeasController(
    IWorkspaceStore workspaces,
    IListeningIdeasStore ideasStore,
    TrendAnalystAgent analyst,
    IIdeaRunPromoter promoter,
    IPublishingNotifier notifier,
    IWorkspaceMemberStore? members = null) : ControllerBase
{
    public sealed record UpdateIdeaStatusRequest(string? Status);

    public sealed record PromoteIdeaAnswer(ContentIdea Idea, Guid RunId);

    [HttpGet]
    public async Task<IActionResult> ListIdeas(
        [FromQuery] string? status = ContentIdeaStatuses.New,
        [FromQuery] int limit = 100,
        CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        var filterStatus = string.Equals(status, "all", StringComparison.OrdinalIgnoreCase) ? null : status;
        return Answer(this, await ideasStore.ListIdeasAsync(workspace!.Id, filterStatus, limit, ct));
    }

    [HttpGet("digests")]
    public async Task<IActionResult> ListDigests([FromQuery] int limit = 10, CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await ideasStore.ListDigestsAsync(workspace!.Id, limit, ct));
    }

    [HttpPost("generate")]
    public async Task<IActionResult> GenerateNow(CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await analyst.GenerateDigestAsync(workspace!.Id, ListeningTriggerKinds.Manual, ct));
    }

    /// <summary>
    /// One-click "Send to Repurposing Pipeline": atomically starts a text <c>agent_runs</c> job grounded on the
    /// idea's topic, recommended angle, and verified evidence URLs, and marks the idea <c>queued_for_run</c>.
    /// Restricted to owner, admin, and editor (<see cref="WorkspacePermission.EditDrafts"/>).
    /// </summary>
    [HttpPost("{ideaId:guid}/promote")]
    public async Task<IActionResult> PromoteIdea(Guid ideaId, CancellationToken ct)
    {
        if (ideaId == Guid.Empty)
            return Failure(this, "An idea id is required.", StoreFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;

        var loaded = await ideasStore.GetIdeaAsync(workspace!.Id, ideaId, ct);
        if (!loaded.IsSuccess) return Failure(this, loaded.Error, loaded.ErrorCode);

        var idea = loaded.Value!;
        if (!string.Equals(idea.Status, ContentIdeaStatuses.New, StringComparison.Ordinal))
        {
            return Failure(
                this,
                $"Idea is currently '{idea.Status}' and can only be promoted from 'new'.",
                StoreFailureCodes.Conflict);
        }

        var started = await promoter.StartFromIdeaAsync(workspace, idea, ct);
        if (!started.IsSuccess) return Failure(this, started.Error, started.ErrorCode);

        var runId = started.Value!.Id;
        var promoted = await ideasStore.MarkIdeaPromotedAsync(workspace.Id, ideaId, new PromoteContentIdeaCommand(runId), ct);
        if (!promoted.IsSuccess) return Failure(this, promoted.Error, promoted.ErrorCode);

        await notifier.IdeasUpdatedAsync(workspace.Id, idea.DigestId, 1, ct);
        return Ok(new PromoteIdeaAnswer(promoted.Value!, runId));
    }

    [HttpPut("{ideaId:guid}/status")]
    public async Task<IActionResult> UpdateStatus(Guid ideaId, [FromBody] UpdateIdeaStatusRequest? request, CancellationToken ct)
    {
        if (ideaId == Guid.Empty)
            return Failure(this, "An idea id is required.", StoreFailureCodes.InvalidRequest);

        var (workspace, member, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        // Owner, admin, editor, or reviewer may dismiss/archive/reopen ideas; client_guest is refused.
        if (member is not null && string.Equals(member.Role, WorkspaceRoles.ClientGuest, StringComparison.Ordinal))
            return Failure(this, "Client guests cannot change idea queue status.", StoreFailureCodes.Forbidden);

        if (request is null || string.IsNullOrWhiteSpace(request.Status))
            return Failure(this, "A status is required.", StoreFailureCodes.InvalidRequest);

        var updated = await ideasStore.UpdateIdeaStatusAsync(workspace!.Id, ideaId, new UpdateContentIdeaStatusCommand(request.Status), ct);
        if (!updated.IsSuccess) return Failure(this, updated.Error, updated.ErrorCode);

        await notifier.IdeasUpdatedAsync(workspace.Id, updated.Value!.DigestId, 1, ct);
        return Ok(updated.Value);
    }
}

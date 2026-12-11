using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Publishing;

/// <summary>Internal store endpoints (<c>repo/publishing/inbox/triage/*</c>) for inbox triage and grounded reply drafts.</summary>
[ApiController]
[Route("repo/publishing/inbox/triage")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class InboxTriageStoreController(IInboxTriageStore triage) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Save([FromBody] SaveInboxTriageCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null
            ? Missing(this, "An inbox triage command")
            : ToAction(this, await triage.SaveAsync(workspaceId, command, ct));
    }

    [HttpGet("threads/{threadId:guid}")]
    public async Task<IActionResult> GetLatest(Guid threadId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await triage.GetLatestForThreadAsync(workspaceId, threadId, ct));
    }
}

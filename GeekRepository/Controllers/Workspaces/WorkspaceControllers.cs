using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Workspaces;

/// <summary>
/// repo/workspaces: the person's workspace, which Content Creator's runs and Publishing's posts both belong to. GeekAPI finds the
/// signed-in person's workspace by their sub, and makes one only on an explicit sign-up, never by reading.
/// </summary>
[ApiController]
[Route("repo/workspaces")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class WorkspacesController(
    IWorkspaceStore workspaces, IOperatorWorkspaces operators, IWorkspaceLogoStore logos, IAccountRuleStore rules) : ControllerBase
{
    /// <summary>The operator's workspace (GeekOAuth's operator role), the most recently marked; 404 when there is none.</summary>
    [HttpGet("operator")]
    public async Task<IActionResult> GetOperator(CancellationToken ct) =>
        ToAction(this, await operators.GetOperatorAsync(ct));

    /// <summary>Marks or clears the workspace as an operator's; 404 when there is no such workspace.</summary>
    [HttpPut("{workspaceId:guid}/operator")]
    public async Task<IActionResult> SetOperator(Guid workspaceId, [FromBody] SetOperatorCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "Whether the workspace is an operator's") : ToAction(this, await operators.SetOperatorAsync(workspaceId, command.Operator, ct));

    /// <summary>The rule for every kind of account, as it holds for the workspace: its own, else the published default.</summary>
    [HttpGet("{workspaceId:guid}/account-rules")]
    public async Task<IActionResult> AccountRules(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await rules.ListRulesAsync(workspaceId, ct));

    /// <summary>Keeps the workspace's own rule for one kind of account; 400 for a rule that cannot be.</summary>
    [HttpPut("{workspaceId:guid}/account-rules/{accountKind}")]
    public async Task<IActionResult> SetAccountRule(
        Guid workspaceId, string accountKind, [FromBody] GeekApplication.Models.Publishing.SetAccountRuleCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A rule") : ToAction(this, await rules.SetRuleAsync(workspaceId, accountKind, command, ct));

    /// <summary>The workspace's logos, white first.</summary>
    [HttpGet("{workspaceId:guid}/logos")]
    public async Task<IActionResult> Logos(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await logos.ListLogosAsync(workspaceId, ct));

    /// <summary>Keeps a stored file as the colour's logo, in place of the last; 400 for a colour or file a logo cannot be.</summary>
    [HttpPut("{workspaceId:guid}/logos/{colour}")]
    public async Task<IActionResult> ChooseLogo(Guid workspaceId, string colour, [FromBody] ChooseWorkspaceLogoCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "Which stored file is the logo") : ToAction(this, await logos.ChooseLogoAsync(workspaceId, colour, command, ct));

    /// <summary>404 when the person has no workspace yet.</summary>
    [HttpGet("by-owner/{ownerUserId:guid}")]
    public async Task<IActionResult> GetByOwner(Guid ownerUserId, CancellationToken ct) =>
        ToAction(this, await workspaces.GetByOwnerAsync(ownerUserId, ct));

    [HttpGet("{workspaceId:guid}")]
    public async Task<IActionResult> Get(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await workspaces.GetAsync(workspaceId, ct));

    /// <summary>409 when the person already has a workspace.</summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateWorkspaceCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A workspace") : ToAction(this, await workspaces.CreateAsync(command, ct));

    /// <summary>Records the workspace as the demo account's; 404 when there is no such workspace.</summary>
    [HttpPost("{workspaceId:guid}/demo")]
    public async Task<IActionResult> MarkDemo(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await workspaces.MarkDemoAsync(workspaceId, ct));

    /// <summary>
    /// Records that the demo's copy of the RAG owner's data is finished; a time already recorded stays. 409 for a workspace that is not
    /// the demo account's, 404 when there is no such workspace.
    /// </summary>
    [HttpPost("{workspaceId:guid}/demo-filled")]
    public async Task<IActionResult> MarkDemoFilled(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await workspaces.MarkDemoFilledAsync(workspaceId, ct));

    /// <summary>Records workspace owner/admin AI triage and reply drafting consent.</summary>
    [HttpPost("{workspaceId:guid}/ai-consent")]
    public async Task<IActionResult> AcceptAiConsent(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await workspaces.AcceptAiConsentAsync(workspaceId, ct));
}

/// <summary>
/// repo/media: whether a file on the media server is still needed, asked before its clean-up deletes it, and what still needs each staged
/// file, for the Media Server page.
/// </summary>
[ApiController]
[Route("repo/media")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class MediaReferencesController(IMediaReferenceStore media) : ControllerBase
{
    [HttpGet("{mediaId:guid}/referenced")]
    public async Task<IActionResult> Referenced(Guid mediaId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await media.IsMediaReferencedAsync(workspaceId, mediaId, ct));
    }

    [HttpGet("staged-uses")]
    public async Task<IActionResult> StagedUses(CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await media.ListStagedUsesAsync(workspaceId, ct));
    }
}

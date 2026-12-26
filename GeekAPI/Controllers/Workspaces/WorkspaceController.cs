using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Results;
using GeekAPI.Auth;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Workspaces;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Workspaces;

/// <summary>
/// api/workspace: the signed-in person's workspace, which Content Creator's runs and Publishing's posts both belong to, and where its
/// Media Library is (<c>library</c>). Content Creator's scope or Geek-Social-v2's. A workspace is made only by the explicit sign-up,
/// never on the way past a read. Whether it is the demo account's (<see cref="DemoSignIn"/>) is recorded on it from the sign-in: at the
/// sign-up, or, for a workspace made before GeekAPI recorded it, the first time the demo reads it. Nothing unmarks it. The first read of
/// the demo's workspace also makes its own copy of the RAG owner's data (<see cref="IDemoData"/>), once.
/// </summary>
[ApiController]
[Route("api/workspace")]
[Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
public sealed class WorkspaceController(
    IWorkspaceStore workspaces, IOperatorWorkspaces operators, IMediaLibraryStore libraries, IDemoData demoData, IWorkspaceMemberStore? members = null)
    : ControllerBase
{
    public sealed record CreateWorkspaceRequest(string? Name);

    /// <summary>The library's location as the app chose it: the folder's path, and the identity of the drive it is on.</summary>
    public sealed record MediaLibraryRequest(string? Location, string? VolumeId);

    /// <param name="LogosFolder">The folder inside the library the logos are kept in, as the person chose it; null until chosen.</param>
    public sealed record MediaLibraryView(string Location, string VolumeId, DateTimeOffset SetAt, string? LogosFolder = null);

    /// <summary>The folder inside the library the person chose for their logos: a "/"-separated path, such as Images/Logos.</summary>
    public sealed record LogosFolderRequest(string? Folder);

    /// <summary>
    /// The person's workspace (with whether it is the demo account's) and whether it may start project runs; 404 not_found before the
    /// sign-up, 403 for a token that carries no email. The demo's workspace, the first time it is read without its copy of the RAG owner's
    /// data, is answered once the copy is made; a copy that cannot be finished is answered with its reason and code instead (never
    /// not_found), nothing is recorded, and the next read tries again.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId) return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);
        if (DemoSignIn.Of(User) is not { } demo) return Failure(this, DemoSignIn.NoEmail, StoreFailureCodes.Forbidden);
        if (!TryRequestedWorkspaceId(this, out var requestedWorkspaceId, out var headerRefusal)) return headerRefusal!;

        Result<Workspace> workspace;
        string role = WorkspaceRoles.Owner;
        if (members is not null)
        {
            var membership = requestedWorkspaceId is { } explicitId
                ? await members.GetMembershipForUserInWorkspaceAsync(userId, explicitId, ct)
                : await members.GetMembershipForUserAsync(userId, ct);
            if (!membership.IsSuccess)
            {
                if (membership.ErrorCode == StoreFailureCodes.NotFound && requestedWorkspaceId is not null)
                    return Failure(this, "You do not have access to the requested workspace.", StoreFailureCodes.Forbidden);
                return Failure(this, membership.Error, membership.ErrorCode);
            }
            role = membership.Value!.Member.Role;
            if (!WorkspaceRbac.Allows(role, WorkspacePermission.ViewWorkspace))
                return Failure(this, WorkspaceRbac.RefusalFor(role, WorkspacePermission.ViewWorkspace), StoreFailureCodes.Forbidden);
            workspace = Result<Workspace>.Success(membership.Value.Workspace);
        }
        else
        {
            workspace = await workspaces.GetByOwnerAsync(userId, ct);
            if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
            if (requestedWorkspaceId is { } targetId && workspace.Value!.Id != targetId)
                return Failure(this, "You do not have access to the requested workspace.", StoreFailureCodes.Forbidden);
        }

        if (demo && !workspace.Value!.Demo)
        {
            workspace = await workspaces.MarkDemoAsync(workspace.Value.Id, ct);
            if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        }
        if (workspace.Value!.OwnerUserId == userId)
        {
            workspace = await MarkOperatorAsync(workspace.Value!, ct);
            if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        }
        if (workspace.Value!.Demo && workspace.Value.DemoFilledAt is null)
        {
            workspace = await demoData.FillAsync(workspace.Value, ct);
            if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        }

        return Ok(Answer(workspace.Value!, role));
    }

    /// <summary>Lists every workspace the signed-in user belongs to, with their role in each.</summary>
    [HttpGet("all")]
    public async Task<IActionResult> ListAll(CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId) return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);

        if (members is not null)
        {
            var listed = await members.ListMembershipsForUserAsync(userId, ct);
            if (!listed.IsSuccess) return Failure(this, listed.Error, listed.ErrorCode);
            var views = listed.Value!
                .Where(m => WorkspaceRbac.Allows(m.Member.Role, WorkspacePermission.ViewWorkspace))
                .Select(m => Answer(m.Workspace, m.Member.Role))
                .ToList();
            return Ok(views);
        }

        var owned = await workspaces.GetByOwnerAsync(userId, ct);
        if (!owned.IsSuccess)
            return owned.ErrorCode == StoreFailureCodes.NotFound ? Ok(Array.Empty<object>()) : Failure(this, owned.Error, owned.ErrorCode);
        return Ok(new[] { Answer(owned.Value!, WorkspaceRoles.Owner) });
    }

    public sealed record AgencyWorkspaceSummary(
        Workspace Workspace,
        string Role,
        int ConnectedAccountsCount,
        int NeedsReconnectCount,
        int ScheduledPostsCount,
        int FailedPostsCount,
        int PendingReviewDraftsCount);

    /// <summary>Multi-client agency roll-up: live account health, scheduled/failed posts, and pending approvals per workspace.</summary>
    [HttpGet("agency-summary")]
    public async Task<IActionResult> AgencySummary(
        [FromServices] GeekApplication.Interfaces.Publishing.ISocialAccountStore accounts,
        [FromServices] GeekApplication.Interfaces.Publishing.IPostStore posts,
        [FromServices] GeekApplication.Interfaces.ContentCreator.MultiAgent.IAgentRunDraftStore drafts,
        CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId) return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);

        IReadOnlyList<WorkspaceMembership> memberships;
        if (members is not null)
        {
            var listed = await members.ListMembershipsForUserAsync(userId, ct);
            if (!listed.IsSuccess) return Failure(this, listed.Error, listed.ErrorCode);
            memberships = listed.Value!
                .Where(m => WorkspaceRbac.Allows(m.Member.Role, WorkspacePermission.ViewWorkspace))
                .Take(50)
                .ToList();
        }
        else
        {
            var owned = await workspaces.GetByOwnerAsync(userId, ct);
            if (!owned.IsSuccess)
                return owned.ErrorCode == StoreFailureCodes.NotFound ? Ok(Array.Empty<AgencyWorkspaceSummary>()) : Failure(this, owned.Error, owned.ErrorCode);
            memberships = [new WorkspaceMembership(owned.Value!, new WorkspaceMember(Guid.Empty, owned.Value!.Id, userId, WorkspaceRoles.Owner, userId, owned.Value.CreatedAt))];
        }

        var summaries = new List<AgencyWorkspaceSummary>(memberships.Count);
        foreach (var item in memberships)
        {
            var wid = item.Workspace.Id;
            var accountsTask = accounts.ListAsync(wid, ct);
            var postsTask = posts.ListAsync(wid, null, 200, ct);
            var draftsTask = drafts.ListAsync(wid, 200, ct);
            await Task.WhenAll(accountsTask, postsTask, draftsTask);

            var accList = accountsTask.Result.IsSuccess ? accountsTask.Result.Value! : [];
            var postList = postsTask.Result.IsSuccess ? postsTask.Result.Value! : [];
            var draftList = draftsTask.Result.IsSuccess ? draftsTask.Result.Value! : [];

            var connected = accList.Count(a => string.Equals(a.Status, "connected", StringComparison.OrdinalIgnoreCase));
            var needsReconnect = accList.Count(a => string.Equals(a.Status, "needs_reconnect", StringComparison.OrdinalIgnoreCase));
            var scheduled = postList.Count(p => string.Equals(p.Status, GeekApplication.Models.Publishing.PostStatuses.Scheduled, StringComparison.OrdinalIgnoreCase));
            var failed = postList.Count(p => string.Equals(p.Status, GeekApplication.Models.Publishing.PostStatuses.Failed, StringComparison.OrdinalIgnoreCase));
            var pendingReview = draftList.Count(d =>
                string.Equals(d.ReviewState, DraftReviewStates.Waiting, StringComparison.OrdinalIgnoreCase)
                || string.Equals(d.ReviewState, DraftReviewStates.InReview, StringComparison.OrdinalIgnoreCase)
                || string.Equals(d.ReviewState, DraftReviewStates.ChangesRequested, StringComparison.OrdinalIgnoreCase));

            summaries.Add(new AgencyWorkspaceSummary(
                item.Workspace,
                item.Member.Role,
                connected,
                needsReconnect,
                scheduled,
                failed,
                pendingReview));
        }

        return Ok(summaries);
    }

    /// <summary>Creates an additional isolated client workspace for an agency user and seeds their owner membership.</summary>
    [HttpPost("client")]
    public async Task<IActionResult> CreateClient(
        [FromBody] CreateWorkspaceRequest? request,
        [FromServices] IAgencyPortalStore? portals = null,
        CancellationToken ct = default)
    {
        if (OwnerId(User) is not { } userId) return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);
        if (DemoSignIn.Of(User) is not { } demo) return Failure(this, DemoSignIn.NoEmail, StoreFailureCodes.Forbidden);
        if (demo) return Failure(this, "Demo accounts cannot create additional client workspaces.", StoreFailureCodes.Forbidden);
        if (members is null) return Failure(this, "Multi-workspace management is unavailable.", StoreFailureCodes.InvalidRequest);

        var name = request?.Name?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name))
            return Failure(this, "A client workspace name is required.", StoreFailureCodes.InvalidRequest);

        var existing = await members.ListMembershipsForUserAsync(userId, ct);
        if (!existing.IsSuccess) return Failure(this, existing.Error, existing.ErrorCode);
        var canCreate = existing.Value!.Count == 0
            || existing.Value!.Any(m => m.Member.Role is WorkspaceRoles.Owner or WorkspaceRoles.Admin);
        if (!canCreate)
            return Failure(this, "Only workspace owners and admins can create additional client workspaces.", StoreFailureCodes.Forbidden);

        if (portals is not null)
        {
            var portalResult = await portals.GetPortalByOwnerAsync(userId, ct);
            if (portalResult.IsSuccess && portalResult.Value is { } portal)
            {
                var tier = AgencyPlanCatalog.For(portal.PlanCode);
                var ownedCount = existing.Value!.Count(m => m.Workspace.OwnerUserId == userId);
                if (ownedCount >= tier.MaxWorkspaces)
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        error = $"Your {tier.DisplayName} plan includes up to {tier.MaxWorkspaces} client workspace(s). Upgrade your plan to add more clients.",
                        code = AgencyPortalController.PlanLimitReachedCode,
                    });
                }
            }
        }

        var created = await members.CreateAdditionalWorkspaceAsync(
            new CreateClientWorkspaceCommand(userId, name, false, ActorDisplayName(User, userId), ActorEmail(User)),
            ct);
        if (!created.IsSuccess) return Failure(this, created.Error, created.ErrorCode);

        var workspace = await MarkOperatorAsync(created.Value!.Workspace, ct);
        if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        return Ok(Answer(workspace.Value!, created.Value.Member.Role));
    }

    /// <summary>Where the workspace's Media Library is; 404 not_found when no location is set.</summary>
    [HttpGet("library")]
    public async Task<IActionResult> Library(CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        var library = await libraries.GetAsync(workspace!.Id, ct);
        return library.IsSuccess ? Ok(ViewOf(library.Value!)) : Failure(this, library.Error, library.ErrorCode);
    }

    /// <summary>
    /// Sets where the workspace's Media Library is, replacing any location it had: the folder's path (1 to
    /// <see cref="MediaLibraryLimits.MaxLocationCharacters"/> characters) and the drive's identity (1 to
    /// <see cref="MediaLibraryLimits.MaxVolumeIdCharacters"/>). 400 for either missing or out of bounds.
    /// </summary>
    [HttpPut("library")]
    public async Task<IActionResult> SetLibrary([FromBody] MediaLibraryRequest? request, CancellationToken ct)
    {
        if (request is null) return Failure(this, "The library's location and the drive's identity are required.", StoreFailureCodes.InvalidRequest);
        if ((MediaLibraryLimits.LocationProblem(request.Location) ?? MediaLibraryLimits.VolumeIdProblem(request.VolumeId)) is { } problem)
            return Failure(this, problem, StoreFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        var library = await libraries.SetAsync(workspace!.Id, new SetMediaLibraryCommand(request.Location, request.VolumeId), ct);
        return library.IsSuccess ? Ok(ViewOf(library.Value!)) : Failure(this, library.Error, library.ErrorCode);
    }

    /// <summary>
    /// Sets the folder inside the Media Library the workspace's logos are kept in (Jeff, 8 Dec 2026: "Change how the logo folder is
    /// chosen"): the logo chooser lists it, and each account's logo files are written into it. 400 for a folder
    /// <see cref="MediaLibraryLimits.FolderProblem"/> refuses; 404 before the library's own folder is chosen.
    /// </summary>
    [HttpPut("library/logos-folder")]
    public async Task<IActionResult> SetLogosFolder([FromBody] LogosFolderRequest? request, CancellationToken ct)
    {
        if (MediaLibraryLimits.FolderProblem(request?.Folder) is { } problem) return Failure(this, problem, StoreFailureCodes.InvalidRequest);
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        var library = await libraries.SetLogosFolderAsync(workspace!.Id, new SetLogosFolderCommand(request!.Folder), ct);
        return library.IsSuccess ? Ok(ViewOf(library.Value!)) : Failure(this, library.Error, library.ErrorCode);
    }

    /// <summary>
    /// What is posted to each kind of account must be (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2a, Phase E): the Ad's size,
    /// format and logo, and the logo's own size and format; the workspace's own rule where it edited one, else the published default.
    /// </summary>
    [HttpGet("account-rules")]
    public async Task<IActionResult> AccountRules([FromServices] IAccountRuleStore rules, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        var listed = await rules.ListRulesAsync(workspace!.Id, ct);
        return listed.IsSuccess ? Ok(listed.Value) : Failure(this, listed.Error, listed.ErrorCode);
    }

    /// <summary>Keeps the workspace's own rule for one kind of account, edited on the Accounts page; 400 for one that cannot be.</summary>
    [HttpPut("account-rules/{accountKind}")]
    public async Task<IActionResult> SetAccountRule(
        string accountKind, [FromBody] GeekApplication.Models.Publishing.SetAccountRuleCommand? request, [FromServices] IAccountRuleStore rules, CancellationToken ct)
    {
        if (GeekApplication.Models.Publishing.AccountRuleLimits.Problem(accountKind, request) is { } problem)
            return Failure(this, problem, StoreFailureCodes.InvalidRequest);
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageAccounts, ct);
        if (refusal is not null) return refusal;
        var kept = await rules.SetRuleAsync(workspace!.Id, accountKind, request!, ct);
        return kept.IsSuccess ? Ok(kept.Value) : Failure(this, kept.Error, kept.ErrorCode);
    }

    /// <summary>The workspace's logos, white first: which stored file each colour is, its name and type. None chosen is an empty list.</summary>
    [HttpGet("logos")]
    public async Task<IActionResult> Logos([FromServices] IWorkspaceLogoStore logos, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        var listed = await logos.ListLogosAsync(workspace!.Id, ct);
        return listed.IsSuccess ? Ok(listed.Value) : Failure(this, listed.Error, listed.ErrorCode);
    }

    /// <summary>
    /// Chooses a file the person sent from their Media Library's Logos folder as the white or black logo (Geek-Social-v2
    /// plans/workflow-ready-to-test.md Step 2a, Phase D). The file is read from the media server and must be what it is said to be: an
    /// SVG with no script, embedded page, entities or outside references, or a PNG, JPEG, WebP or AVIF; at most 5 MB. 400 otherwise;
    /// 404 when the media server has no such file of the workspace's.
    /// </summary>
    [HttpPut("logos/{colour}")]
    public async Task<IActionResult> ChooseLogo(
        string colour, [FromBody] ChooseWorkspaceLogoCommand? request, [FromServices] IWorkspaceLogoStore logos, [FromServices] DrawnMedia files, CancellationToken ct)
    {
        if (WorkspaceLogoLimits.Problem(colour, request) is { } problem) return Failure(this, problem, StoreFailureCodes.InvalidRequest);
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;

        var chosen = await WorkspaceLogoChoice.ChooseAsync(workspace!.Id, colour, request, logos, files, ct);
        return chosen.IsSuccess ? Ok(chosen.Value) : Failure(this, chosen.Error, chosen.ErrorCode);
    }

    /// <summary>The chosen logo's file itself, for Media Library settings to show; 404 when that colour has none.</summary>
    [HttpGet("logos/{colour}/file")]
    public async Task<IActionResult> LogoFile(string colour, [FromServices] IWorkspaceLogoStore logos, [FromServices] DrawnMedia files, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        var listed = await logos.ListLogosAsync(workspace!.Id, ct);
        if (!listed.IsSuccess) return Failure(this, listed.Error, listed.ErrorCode);
        if (listed.Value!.FirstOrDefault(logo => logo.Colour == colour) is not { } logo)
            return Failure(this, $"No {colour} logo is chosen.", StoreFailureCodes.NotFound);
        var file = await files.ReadAsync(workspace.Id, logo.MediaId, MediaFileKinds.Image, ct);
        return file.IsSuccess ? File(file.Value!, logo.ContentType) : Failure(this, file.Error, file.ErrorCode);
    }

    private static MediaLibraryView ViewOf(MediaLibrary library) => new(library.Location, library.VolumeId, library.SetAt, library.LogosFolder);

    /// <summary>Why an operator signed in under another account is not given a second, empty workspace.</summary>
    internal const string OperatorWorkspaceElsewhere =
        "The operator's workspace already exists under another GeekOAuth sign-in, and its connected accounts, runs and drafts are kept "
        + "there, so a second, empty one is not made. Sign out and sign in with the account that made it.";

    /// <summary>
    /// The sign-up: makes the person's one workspace, recorded as the demo account's when the sign-in is. 409 conflict when they already
    /// have one, and when they hold GeekOAuth's operator role while the operator's workspace already belongs to another sign-in (8 Dec
    /// 2026: a sign-in under a new user id would otherwise be given an empty workspace, and the Accounts page would show nothing
    /// connected). 403 for a token that carries no email.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateWorkspaceRequest? request, CancellationToken ct)
    {
        if (OwnerId(User) is not { } owner) return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);
        if (DemoSignIn.Of(User) is not { } demo) return Failure(this, DemoSignIn.NoEmail, StoreFailureCodes.Forbidden);
        if (!demo && RepurposingRagAccess.HoldsOperatorRole(User))
        {
            var existing = await operators.GetOperatorAsync(ct);
            if (existing.IsSuccess && existing.Value!.OwnerUserId != owner)
                return Failure(this, OperatorWorkspaceElsewhere, StoreFailureCodes.Conflict);
            if (!existing.IsSuccess && existing.ErrorCode != StoreFailureCodes.NotFound)
                return Failure(this, existing.Error, existing.ErrorCode);
        }

        var created = await workspaces.CreateAsync(new CreateWorkspaceCommand(owner, request?.Name ?? "", demo), ct);
        if (created.IsSuccess) created = await MarkOperatorAsync(created.Value!, ct);
        return created.IsSuccess ? Ok(Answer(created.Value!, WorkspaceRoles.Owner)) : Failure(this, created.Error, created.ErrorCode);
    }

    /// <summary>
    /// Records explicit workspace AI consent (<c>ai_consent_accepted_at</c>) so inbox triage and grounded reply drafting
    /// may run for platform-cleared channels. Restricted to workspace owners and admins (<see cref="WorkspacePermission.ManageBrandBrain"/>).
    /// </summary>
    [HttpPost("ai-consent")]
    public async Task<IActionResult> AcceptAiConsent(CancellationToken ct)
    {
        var (workspace, member, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;
        var accepted = await workspaces.AcceptAiConsentAsync(workspace!.Id, ct);
        return accepted.IsSuccess ? Ok(Answer(accepted.Value!, member!.Role)) : Failure(this, accepted.Error, accepted.ErrorCode);
    }

    /// <summary>
    /// The workspace, the member's role, and whether it may start project runs: an operator's may (GeekOAuth's operator role, read from this token), and so
    /// may the demo account's.
    /// </summary>
    private object Answer(Workspace workspace, string role = WorkspaceRoles.Owner) =>
        new { workspace, role, ragAccess = RepurposingRagAccess.HoldsOperatorRole(User) || workspace.Demo };

    /// <summary>
    /// Records on the workspace whether its person holds GeekOAuth's operator role, as this token says, when the record differs: the
    /// run worker and the demo copy have no token and read it from there. Written only when it changes.
    /// </summary>
    private async Task<Result<Workspace>> MarkOperatorAsync(Workspace workspace, CancellationToken ct)
    {
        var isOperator = RepurposingRagAccess.HoldsOperatorRole(User);
        return isOperator == (workspace.OperatorSince is not null) ? Result<Workspace>.Success(workspace) : await operators.SetOperatorAsync(workspace.Id, isOperator, ct);
    }
}

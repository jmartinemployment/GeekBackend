using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Workspaces;

/// <summary>
/// geek_workspaces.workspaces. Every method answers a Result: a request that cannot be right is refused (invalid_request) before the
/// database is touched, a missing row is not_found, and a database fault that is not one of those is raised, not hidden.
/// </summary>
public interface IWorkspaceStore
{
    Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default);

    Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default);

    /// <summary>Conflict when the owner already has a workspace.</summary>
    Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default);

    /// <summary>
    /// Records the workspace as the demo account's, for one made before GeekAPI recorded it at sign-up; one already recorded stays as it
    /// is. Nothing ever unmarks a workspace.
    /// </summary>
    Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default);

    /// <summary>
    /// Records that the demo's own copy of the RAG owner's data is finished (<c>demo_filled_at</c>), once: a time already recorded
    /// stays, and nothing clears it. A conflict for a workspace that is not the demo account's; not_found when there is no such
    /// workspace.
    /// </summary>
    Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default);

    /// <summary>Records workspace owner/admin acceptance of AI triage and grounded reply drafting consent (<c>ai_consent_accepted_at</c>).</summary>
    Task<Result<Workspace>> AcceptAiConsentAsync(Guid workspaceId, CancellationToken ct = default) =>
        throw new NotSupportedException();
}

/// <summary>
/// geek_publishing.account_rules: what is posted to each kind of account must be. The published defaults, with the workspace's own
/// rule in place of a kind's default once it edits one.
/// </summary>
public interface IAccountRuleStore
{
    /// <summary>The rule for every kind of account, as it holds for this workspace.</summary>
    Task<Result<IReadOnlyList<GeekApplication.Models.Publishing.AccountRule>>> ListRulesAsync(Guid workspaceId, CancellationToken ct = default);

    /// <summary>Keeps the workspace's own rule for one kind; invalid_request for one <c>AccountRuleLimits</c> refuses.</summary>
    Task<Result<GeekApplication.Models.Publishing.AccountRule>> SetRuleAsync(
        Guid workspaceId, string accountKind, GeekApplication.Models.Publishing.SetAccountRuleCommand command, CancellationToken ct = default);
}

/// <summary>
/// geek_workspaces.workspace_logos: which stored file is the workspace's white logo and which its black. Choosing replaces the colour's
/// last one; the file itself stays on the media server and in the person's Media Library.
/// </summary>
public interface IWorkspaceLogoStore
{
    /// <summary>The workspace's logos, white first; none chosen is an empty list.</summary>
    Task<Result<IReadOnlyList<WorkspaceLogo>>> ListLogosAsync(Guid workspaceId, CancellationToken ct = default);

    /// <summary>Keeps the stored file as the colour's logo; invalid_request for one <see cref="WorkspaceLogoLimits"/> refuses.</summary>
    Task<Result<WorkspaceLogo>> ChooseLogoAsync(Guid workspaceId, string colour, ChooseWorkspaceLogoCommand command, CancellationToken ct = default);
}

/// <summary>
/// Which workspaces are an operator's: their owner holds GeekOAuth's operator role, who sees Jeff's Content Creator projects. GeekAPI
/// sets the mark from the token on every read of the person's workspace; the run worker and the demo copy, which have no token, read it.
/// </summary>
public interface IOperatorWorkspaces
{
    /// <summary>
    /// Marks the workspace (operator_since, kept when already set) or clears the mark. not_found when there is no such workspace.
    /// </summary>
    Task<Result<Workspace>> SetOperatorAsync(Guid workspaceId, bool isOperator, CancellationToken ct = default);

    /// <summary>
    /// The operator's workspace, other than the demo account's; the most recently marked when several. not_found when nobody holding
    /// the role has signed in since the role replaced the setting.
    /// </summary>
    Task<Result<Workspace>> GetOperatorAsync(CancellationToken ct = default);
}

/// <summary>
/// Whether a workspace's media file is still needed, and whether it has been used at all, across Content Creator's runs and drafts and
/// Publishing's posts.
/// </summary>
public interface IMediaReferenceStore
{
    /// <summary>
    /// Referenced when a run that has not finished names it as its source or among its cuts, a draft holds it and none of that draft's
    /// posts has been published, or a post that has not been published holds it. Used when any run names it as its source or among its
    /// cuts, or any draft or post holds it, whatever their state. Both are answered by one query.
    /// </summary>
    Task<Result<MediaReference>> IsMediaReferencedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default);

    /// <summary>
    /// Every file still on the media server (recorded, and not deleted from staging), newest first, each with its library name and the
    /// runs, drafts and posts that still need it, read by the same query and decided by the same rule as
    /// <see cref="IsMediaReferencedAsync"/> (<see cref="StagedMediaUse.From"/>).
    /// </summary>
    Task<Result<IReadOnlyList<StagedMediaUse>>> ListStagedUsesAsync(Guid workspaceId, CancellationToken ct = default);
}

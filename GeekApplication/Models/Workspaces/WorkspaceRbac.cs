namespace GeekApplication.Models.Workspaces;

/// <summary>Roles a member can hold inside a workspace (migration 0138).</summary>
public static class WorkspaceRoles
{
    public const string Owner = "owner";
    public const string Admin = "admin";
    public const string Editor = "editor";
    public const string Reviewer = "reviewer";
    public const string ClientGuest = "client_guest";

    public static readonly IReadOnlyList<string> All = [Owner, Admin, Editor, Reviewer, ClientGuest];
}

/// <summary>Capabilities checked against a member's workspace role.</summary>
public enum WorkspacePermission
{
    ViewWorkspace,
    ManageWorkspace,
    ManageMembers,
    ManageAccounts,
    ViewBrandBrain,
    ProposeBrandFacts,
    ApproveBrandFacts,
    ManageBrandBrain,
    ViewRunsAndDrafts,
    StartRuns,
    EditDrafts,
    DeleteDrafts,
    SubmitForReview,
    CommentOnDrafts,
    ApproveOrRequestChanges,
    ScheduleApprovedDrafts,
    ReleasePosts,
    CreateReviewLinks,
}

/// <summary>
/// Deterministic RBAC permission matrix for workspace roles:
/// - owner: full access across workspace, members, accounts, Brand Brain, runs/drafts, approvals, scheduling/release.
/// - admin: manage members, accounts, Brand Brain, runs/drafts, approvals, scheduling/release.
/// - editor: propose Brand Brain facts, start runs, edit drafts, submit for review, schedule approved drafts.
/// - reviewer: approve Brand Brain facts, comment, approve/request changes on drafts, schedule/release approved drafts.
/// - client_guest: comment and approve/request changes on scoped drafts only; never schedule/publish or view workspace settings.
/// </summary>
public static class WorkspaceRbac
{
    public static bool Allows(string? role, WorkspacePermission permission) => role switch
    {
        WorkspaceRoles.Owner => true,
        WorkspaceRoles.Admin => permission != WorkspacePermission.ManageWorkspace,
        WorkspaceRoles.Editor => permission is
            WorkspacePermission.ViewWorkspace
            or WorkspacePermission.ViewBrandBrain
            or WorkspacePermission.ProposeBrandFacts
            or WorkspacePermission.ViewRunsAndDrafts
            or WorkspacePermission.StartRuns
            or WorkspacePermission.EditDrafts
            or WorkspacePermission.DeleteDrafts
            or WorkspacePermission.SubmitForReview
            or WorkspacePermission.CommentOnDrafts
            or WorkspacePermission.ScheduleApprovedDrafts
            or WorkspacePermission.CreateReviewLinks,
        WorkspaceRoles.Reviewer => permission is
            WorkspacePermission.ViewWorkspace
            or WorkspacePermission.ViewBrandBrain
            or WorkspacePermission.ApproveBrandFacts
            or WorkspacePermission.ViewRunsAndDrafts
            or WorkspacePermission.CommentOnDrafts
            or WorkspacePermission.ApproveOrRequestChanges
            or WorkspacePermission.ScheduleApprovedDrafts
            or WorkspacePermission.ReleasePosts
            or WorkspacePermission.CreateReviewLinks,
        WorkspaceRoles.ClientGuest => permission is
            WorkspacePermission.CommentOnDrafts
            or WorkspacePermission.ApproveOrRequestChanges,
        _ => false,
    };

    public static string RefusalFor(string? role, WorkspacePermission permission)
    {
        var label = string.IsNullOrWhiteSpace(role) ? "unknown" : role;
        return permission switch
        {
            WorkspacePermission.ManageMembers => $"Your workspace role ({label}) cannot manage team members.",
            WorkspacePermission.ManageAccounts => $"Your workspace role ({label}) cannot manage connected social accounts.",
            WorkspacePermission.ManageBrandBrain => $"Your workspace role ({label}) cannot edit Brand Brain profile or policy rules.",
            WorkspacePermission.ApproveBrandFacts => $"Your workspace role ({label}) cannot approve or deprecate Brand Brain facts.",
            WorkspacePermission.ProposeBrandFacts => $"Your workspace role ({label}) cannot propose Brand Brain facts.",
            WorkspacePermission.ViewBrandBrain => $"Your workspace role ({label}) cannot view Brand Brain settings.",
            WorkspacePermission.StartRuns => $"Your workspace role ({label}) cannot start content runs.",
            WorkspacePermission.EditDrafts => $"Your workspace role ({label}) cannot edit drafts.",
            WorkspacePermission.DeleteDrafts => $"Your workspace role ({label}) cannot delete drafts.",
            WorkspacePermission.SubmitForReview => $"Your workspace role ({label}) cannot submit drafts for review.",
            WorkspacePermission.CommentOnDrafts => $"Your workspace role ({label}) cannot comment on drafts.",
            WorkspacePermission.ApproveOrRequestChanges => $"Your workspace role ({label}) cannot approve or request changes on drafts.",
            WorkspacePermission.ScheduleApprovedDrafts => $"Your workspace role ({label}) cannot schedule posts.",
            WorkspacePermission.ReleasePosts => $"Your workspace role ({label}) cannot release posts immediately.",
            WorkspacePermission.CreateReviewLinks => $"Your workspace role ({label}) cannot create client review links.",
            WorkspacePermission.ViewWorkspace or WorkspacePermission.ViewRunsAndDrafts =>
                $"Your workspace role ({label}) cannot view workspace settings or full workspace lists.",
            WorkspacePermission.ManageWorkspace => $"Your workspace role ({label}) cannot change workspace ownership settings.",
            _ => $"Your workspace role ({label}) is not allowed to perform this action.",
        };
    }
}

/// <summary>One member of a workspace (geek_workspaces.workspace_members).</summary>
public sealed record WorkspaceMember(
    Guid Id,
    Guid WorkspaceId,
    Guid UserId,
    string Role,
    Guid? InvitedByUserId,
    DateTimeOffset CreatedAt,
    string? DisplayName = null,
    string? Email = null);

/// <summary>Resolved workspace and membership row for a signed-in user.</summary>
public sealed record WorkspaceMembership(Workspace Workspace, WorkspaceMember Member);

/// <summary>Adds a member to a workspace or updates an existing member's role.</summary>
public sealed record UpsertWorkspaceMemberCommand(
    Guid UserId,
    string Role,
    Guid InvitedByUserId,
    string? DisplayName = null,
    string? Email = null);

/// <summary>Creates an additional client workspace for an agency owner and seeds owner membership.</summary>
public sealed record CreateClientWorkspaceCommand(
    Guid OwnerUserId,
    string Name,
    bool Demo = false,
    string? OwnerDisplayName = null,
    string? OwnerEmail = null);

/// <summary>One email invitation to join a workspace (geek_workspaces.workspace_invites).</summary>
public sealed record WorkspaceInvite(
    Guid Id,
    Guid WorkspaceId,
    string Email,
    string Role,
    Guid InvitedByUserId,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? AcceptedAt,
    Guid? AcceptedByUserId,
    DateTimeOffset? RevokedAt,
    DateTimeOffset CreatedAt,
    string? WorkspaceName = null);

/// <summary>Creates a hashed single-use email invitation for a workspace.</summary>
public sealed record CreateWorkspaceInviteCommand(
    string Email,
    string Role,
    string TokenHash,
    Guid InvitedByUserId,
    DateTimeOffset ExpiresAt);

/// <summary>Accepts an active email invitation for the signed-in user.</summary>
public sealed record AcceptWorkspaceInviteCommand(
    Guid UserId,
    string? DisplayName = null,
    string? Email = null);

/// <summary>Deterministic validation for workspace membership commands.</summary>
public static class WorkspaceMemberLimits
{
    public static string? Problem(UpsertWorkspaceMemberCommand? command)
    {
        if (command is null) return "A workspace member is required.";
        if (command.UserId == Guid.Empty) return "A valid member userId is required.";
        if (command.InvitedByUserId == Guid.Empty) return "A valid inviting user id is required.";
        if (string.IsNullOrWhiteSpace(command.Role) || !WorkspaceRoles.All.Contains(command.Role))
            return $"Role must be one of: {string.Join(", ", WorkspaceRoles.All)}.";
        if (command.DisplayName is not null && command.DisplayName.Trim().Length > 160)
            return "Display name is at most 160 characters.";
        if (command.Email is not null && command.Email.Trim().Length > 256)
            return "Email is at most 256 characters.";
        return null;
    }
}

/// <summary>Deterministic validation for workspace email invitations.</summary>
public static class WorkspaceInviteLimits
{
    public const int MaxEmailCharacters = 256;
    public const int DefaultExpiryDays = 7;

    public static string? EmailProblem(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return "An email address is required.";
        var trimmed = email.Trim();
        if (trimmed.Length > MaxEmailCharacters) return $"Email is at most {MaxEmailCharacters} characters.";
        var at = trimmed.IndexOf('@');
        if (at <= 0 || at != trimmed.LastIndexOf('@') || at >= trimmed.Length - 3)
            return "Enter a valid email address.";
        var domain = trimmed[(at + 1)..];
        if (!domain.Contains('.') || domain.StartsWith('.') || domain.EndsWith('.') || trimmed.Any(char.IsWhiteSpace))
            return "Enter a valid email address.";
        return null;
    }

    public static string? Problem(CreateWorkspaceInviteCommand? command)
    {
        if (command is null) return "An invitation is required.";
        if (EmailProblem(command.Email) is { } emailProblem) return emailProblem;
        if (string.IsNullOrWhiteSpace(command.Role) || !WorkspaceRoles.All.Contains(command.Role))
            return $"Role must be one of: {string.Join(", ", WorkspaceRoles.All)}.";
        if (string.IsNullOrWhiteSpace(command.TokenHash) || command.TokenHash.Trim().Length < 16)
            return "A valid invitation token hash is required.";
        if (command.InvitedByUserId == Guid.Empty) return "A valid inviting user id is required.";
        if (command.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(-1))
            return "Invitation expiry must be in the future.";
        return null;
    }
}

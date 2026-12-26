using System.Net;
using System.Security.Cryptography;
using System.Text;
using GeekAPI.Auth;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Voice;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Voice;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Workspaces;

/// <summary>
/// api/workspace/invites: email-based team invitations with 7-day single-use hashed tokens.
/// Owners and admins create and revoke invites; invitees preview anonymously and accept while signed in.
/// </summary>
[ApiController]
[Route("api/workspace/invites")]
public sealed class WorkspaceInvitesController(
    IWorkspaceStore workspaces,
    IWorkspaceMemberStore members,
    IWorkspaceInviteStore invites,
    ILogger<WorkspaceInvitesController> logger,
    IEmailSender? emailSender = null,
    IConfiguration? configuration = null) : ControllerBase
{
    public sealed record CreateInviteRequest(string? Email, string? Role, string? AppOrigin = null);

    public sealed record CreatedInviteResponse(WorkspaceInvite Invite, string Token, string InvitePath, bool EmailSent);

    public sealed record InvitePreviewResponse(
        string WorkspaceName,
        string Role,
        string Email,
        DateTimeOffset ExpiresAt,
        bool Valid,
        string Status);

    [HttpGet]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await invites.ListInvitesAsync(workspace!.Id, ct));
    }

    [HttpPost]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> Create([FromBody] CreateInviteRequest? request, CancellationToken ct)
    {
        var (workspace, actor, actorUserId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageMembers, ct);
        if (refusal is not null) return refusal;

        if (request is null)
            return Failure(this, "An email address and role are required.", StoreFailureCodes.InvalidRequest);
        if (WorkspaceInviteLimits.EmailProblem(request.Email) is { } emailProblem)
            return Failure(this, emailProblem, StoreFailureCodes.InvalidRequest);

        var role = request.Role?.Trim() ?? "";
        if (!WorkspaceRoles.All.Contains(role))
            return Failure(this, $"Role must be one of: {string.Join(", ", WorkspaceRoles.All)}.", StoreFailureCodes.InvalidRequest);
        if (role == WorkspaceRoles.Owner && actor!.Role != WorkspaceRoles.Owner)
            return Failure(this, "Only a workspace owner can invite another owner.", StoreFailureCodes.Forbidden);

        var rawToken = GenerateOpaqueToken();
        var tokenHash = HashToken(rawToken);
        var expiresAt = DateTimeOffset.UtcNow.AddDays(WorkspaceInviteLimits.DefaultExpiryDays);

        var created = await invites.CreateInviteAsync(
            workspace!.Id,
            new CreateWorkspaceInviteCommand(request.Email!.Trim().ToLowerInvariant(), role, tokenHash, actorUserId, expiresAt),
            ct);
        if (!created.IsSuccess) return Failure(this, created.Error, created.ErrorCode);

        var invitePath = $"/invite/{rawToken}";
        var emailSent = await TrySendInviteEmailAsync(workspace.Name, created.Value!, invitePath, request.AppOrigin, ct);

        return Ok(new CreatedInviteResponse(created.Value!, rawToken, invitePath, emailSent));
    }

    [HttpDelete("{inviteId:guid}")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> Revoke(Guid inviteId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageMembers, ct);
        if (refusal is not null) return refusal;
        if (inviteId == Guid.Empty) return Failure(this, "A valid inviteId is required.", StoreFailureCodes.InvalidRequest);

        return Answer(this, await invites.RevokeInviteAsync(workspace!.Id, inviteId, ct));
    }

    [HttpGet("preview/{token}")]
    [AllowAnonymous]
    public async Task<IActionResult> Preview(string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200)
            return Failure(this, "That invitation link is not valid.", StoreFailureCodes.InvalidRequest);

        var found = await invites.GetByTokenHashAsync(HashToken(token.Trim()), ct);
        if (!found.IsSuccess) return Failure(this, found.Error, found.ErrorCode);

        var invite = found.Value!;
        var status = invite.RevokedAt is not null
            ? "revoked"
            : invite.AcceptedAt is not null
                ? "accepted"
                : invite.ExpiresAt <= DateTimeOffset.UtcNow
                    ? "expired"
                    : "pending";

        return Ok(new InvitePreviewResponse(
            string.IsNullOrWhiteSpace(invite.WorkspaceName) ? "Workspace" : invite.WorkspaceName!,
            invite.Role,
            invite.Email,
            invite.ExpiresAt,
            status == "pending",
            status));
    }

    [HttpPost("{token}/accept")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> Accept(string token, CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId)
            return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200)
            return Failure(this, "That invitation link is not valid.", StoreFailureCodes.InvalidRequest);

        var accepted = await invites.AcceptInviteAsync(
            HashToken(token.Trim()),
            new AcceptWorkspaceInviteCommand(userId, ActorDisplayName(User, userId), ActorEmail(User)),
            ct);
        if (!accepted.IsSuccess) return Failure(this, accepted.Error, accepted.ErrorCode);

        var membership = accepted.Value!;
        return Ok(new
        {
            workspace = membership.Workspace,
            role = membership.Member.Role,
            ragAccess = RepurposingRagAccess.HoldsOperatorRole(User) || membership.Workspace.Demo,
            member = membership.Member,
        });
    }

    private async Task<bool> TrySendInviteEmailAsync(
        string workspaceName, WorkspaceInvite invite, string invitePath, string? appOrigin, CancellationToken ct)
    {
        if (emailSender is null) return false;

        var baseUrl = ResolveBaseUrl(appOrigin);
        var inviteUrl = baseUrl is not null ? $"{baseUrl.TrimEnd('/')}{invitePath}" : invitePath;
        var inviter = ActorDisplayName(User, invite.InvitedByUserId);
        var safeWorkspace = WebUtility.HtmlEncode(workspaceName);
        var safeInviter = WebUtility.HtmlEncode(inviter);
        var safeRole = WebUtility.HtmlEncode(invite.Role);
        var safeUrl = WebUtility.HtmlEncode(inviteUrl);

        var subject = $"You're invited to join {workspaceName}";
        var textBody = $"""
            {inviter} invited you to join the "{workspaceName}" workspace as {invite.Role}.

            Accept your invitation:
            {inviteUrl}

            This link expires on {invite.ExpiresAt:MMM d, yyyy 'at' HH:mm 'UTC'}.
            """;
        var htmlBody = $"""
            <p><strong>{safeInviter}</strong> invited you to join <strong>{safeWorkspace}</strong> as <strong>{safeRole}</strong>.</p>
            <p><a href="{safeUrl}" style="display:inline-block;padding:10px 18px;background:#0b162a;color:#ffffff;text-decoration:none;border-radius:6px;font-weight:600;">Accept invitation</a></p>
            <p style="font-size:13px;color:#555;">Or paste this link into your browser:<br />{safeUrl}</p>
            <p style="font-size:12px;color:#777;">This invitation expires on {invite.ExpiresAt:MMM d, yyyy 'at' HH:mm 'UTC'}.</p>
            """;

        try
        {
            var sent = await emailSender.SendAsync(new EmailMessage(invite.Email, subject, textBody, htmlBody, "workspace_invite"), ct);
            if (!sent.IsSuccess)
            {
                logger.LogInformation("Workspace invite {InviteId} email skipped or failed ({Code}); link still returned.", invite.Id, sent.ErrorCode);
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Workspace invite {InviteId} email delivery raised an exception; link still returned.", invite.Id);
            return false;
        }
    }

    private string? ResolveBaseUrl(string? appOrigin)
    {
        if (!string.IsNullOrWhiteSpace(appOrigin)
            && Uri.TryCreate(appOrigin.Trim(), UriKind.Absolute, out var originUri)
            && (originUri.Scheme == Uri.UriSchemeHttps || originUri.Scheme == Uri.UriSchemeHttp))
        {
            return originUri.GetLeftPart(UriPartial.Authority);
        }

        var configured = configuration?["GEEK_SOCIAL_BASE_URL"] ?? configuration?["PUBLIC_APP_URL"];
        if (!string.IsNullOrWhiteSpace(configured)
            && Uri.TryCreate(configured.Trim(), UriKind.Absolute, out var configUri)
            && (configUri.Scheme == Uri.UriSchemeHttps || configUri.Scheme == Uri.UriSchemeHttp))
        {
            return configUri.GetLeftPart(UriPartial.Authority);
        }

        return null;
    }

    internal static string GenerateOpaqueToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    internal static string HashToken(string rawToken) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))).ToLowerInvariant();
}

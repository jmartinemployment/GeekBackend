using System.Text.RegularExpressions;
using GeekAPI.Auth;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Inbox;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Publishing;

/// <summary>
/// Unified <c>geek_publishing</c> social inbox routes (<c>/api/publishing/inbox/*</c>):
/// thread queue, detail, assignment, status, 120s collision locks, human-approved reply dispatch
/// (guarded by <see cref="UnifiedCopyGuardrail"/>), on-demand account resync, and saved replies CRUD.
/// </summary>
[ApiController]
[Route("api/publishing/inbox")]
[Authorize(Policy = PublishingAuthConstants.ManagePolicy)]
public sealed partial class PublishingInboxController(
    IWorkspaceStore workspaces,
    IInboxStore inbox,
    ISocialAccountStore accounts,
    IBrandBrainStore brandBrain,
    IEnumerable<IPlatformInboxClient> platformClients,
    InboxPlatformFailureHandler failureHandler,
    IInboxSlaScheduler slaScheduler,
    IPublishingNotifier notifier,
    TimeProvider clock,
    IWorkspaceMemberStore? members = null,
    IInboxTriageStore? triageStore = null,
    InboxTriageService? triageService = null,
    InboxTriageWake? triageWake = null) : ControllerBase
{
    private readonly IReadOnlyList<IPlatformInboxClient> _platformClients = platformClients.ToList();

    [GeneratedRegex(@"https?://[^\s<>()""']+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    public sealed record AssignThreadRequest(Guid? AssignedToUserId);
    public sealed record UpdateStatusRequest(string? Status);
    public sealed record AcquireLockRequest(int? LeaseSeconds = null);
    public sealed record SendReplyRequest(string? BodyText);
    public sealed record SavedReplyRequest(string? Title, string? BodyText);

    [HttpGet("threads")]
    public async Task<IActionResult> ListThreads(
        [FromQuery] string? status,
        [FromQuery] string? platform,
        [FromQuery] Guid? assignedToUserId,
        [FromQuery] bool slaBreachedOnly = false,
        [FromQuery] int limit = 100,
        [FromQuery] string? channelType = null,
        CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await inbox.ListThreadsAsync(workspace!.Id, status, platform, assignedToUserId, slaBreachedOnly, limit, ct, channelType));
    }

    [HttpPost("threads/{threadId:guid}/read")]
    public async Task<IActionResult> MarkRead(Guid threadId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        var marked = await inbox.MarkThreadReadAsync(workspace!.Id, threadId, ct);
        if (marked.IsSuccess)
            await notifier.InboxThreadUpdatedAsync(workspace.Id, threadId, marked.Value!.Status, ct);
        return Answer(this, marked);
    }

    [HttpGet("threads/{threadId:guid}")]
    public async Task<IActionResult> GetThread(Guid threadId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await inbox.GetThreadDetailAsync(workspace!.Id, threadId, ct));
    }

    /// <summary>Latest AI triage verdict, grounded reply draft options, and resolved cited Brand Brain facts for a thread.</summary>
    [HttpGet("threads/{threadId:guid}/triage")]
    public async Task<IActionResult> GetTriage(Guid threadId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        if (triageStore is null)
            return Failure(this, "Inbox triage store is not configured.", StoreFailureCodes.NotConfigured);
        return Answer(this, await triageStore.GetLatestForThreadAsync(workspace!.Id, threadId, ct));
    }

    /// <summary>Explicit operator-triggered triage and Brand Brain grounded reply draft run (RBAC: owner/admin/editor/reviewer).</summary>
    [HttpPost("threads/{threadId:guid}/triage")]
    public async Task<IActionResult> RunTriage(Guid threadId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        if (triageService is null)
            return Failure(this, "Inbox triage service is not configured.", StoreFailureCodes.NotConfigured);
        return Answer(this, await triageService.TriageThreadAsync(workspace!.Id, threadId, ct));
    }

    [HttpPut("threads/{threadId:guid}/assign")]
    public async Task<IActionResult> Assign(Guid threadId, [FromBody] AssignThreadRequest? request, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        if (request is null) return Failure(this, "An assignment request is required.", StoreFailureCodes.InvalidRequest);

        var assigned = await inbox.AssignThreadAsync(workspace!.Id, threadId, new AssignInboxThreadCommand(request.AssignedToUserId, userId), ct);
        if (assigned.IsSuccess)
            await notifier.InboxThreadUpdatedAsync(workspace.Id, threadId, assigned.Value!.Status, ct);
        return Answer(this, assigned);
    }

    [HttpPut("threads/{threadId:guid}/status")]
    public async Task<IActionResult> UpdateStatus(Guid threadId, [FromBody] UpdateStatusRequest? request, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        if (request is null || string.IsNullOrWhiteSpace(request.Status))
            return Failure(this, "A thread status is required.", StoreFailureCodes.InvalidRequest);

        var updated = await inbox.UpdateThreadStatusAsync(
            workspace!.Id, threadId, new UpdateInboxThreadStatusCommand(request.Status.Trim(), userId), ct);
        if (updated.IsSuccess)
        {
            if (!InboxThreadStatuses.IsActiveForSla(updated.Value!.Status))
                slaScheduler.ForgetThread(threadId);
            await notifier.InboxThreadUpdatedAsync(workspace.Id, threadId, updated.Value.Status, ct);
        }

        return Answer(this, updated);
    }

    [HttpPost("threads/{threadId:guid}/lock")]
    public async Task<IActionResult> AcquireLock(Guid threadId, [FromBody] AcquireLockRequest? request, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        var lease = request?.LeaseSeconds ?? InboxRetentionPolicy.LockLeaseSeconds;
        var locked = await inbox.AcquireLockAsync(workspace!.Id, threadId, new AcquireInboxLockCommand(userId, lease), ct);
        if (locked.IsSuccess)
        {
            await notifier.InboxLockChangedAsync(
                workspace.Id, threadId, locked.Value!.LockedByUserId, locked.Value.LockedUntil, ct);
        }

        return Answer(this, locked);
    }

    [HttpDelete("threads/{threadId:guid}/lock")]
    public async Task<IActionResult> ReleaseLock(Guid threadId, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        var unlocked = await inbox.ReleaseLockAsync(workspace!.Id, threadId, new ReleaseInboxLockCommand(userId), ct);
        if (unlocked.IsSuccess)
        {
            await notifier.InboxLockChangedAsync(
                workspace.Id, threadId, unlocked.Value!.LockedByUserId, unlocked.Value.LockedUntil, ct);
        }

        return Answer(this, unlocked);
    }

    /// <summary>
    /// Human-approved reply dispatch: enforces RBAC (owner/admin/editor/reviewer only), runs
    /// <see cref="UnifiedCopyGuardrail"/> (with PII and approved-link checks), verifies collision lock
    /// ownership (409 if another teammate holds an active lock), dispatches to the external platform,
    /// records outbound message + audit event, clears SLA timer, and pushes SignalR updates.
    /// </summary>
    [HttpPost("threads/{threadId:guid}/reply")]
    public async Task<IActionResult> SendReply(Guid threadId, [FromBody] SendReplyRequest? request, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        if (request is null || string.IsNullOrWhiteSpace(request.BodyText))
            return Failure(this, "Reply text is required.", StoreFailureCodes.InvalidRequest);

        var body = request.BodyText.Trim();
        var detailResult = await inbox.GetThreadDetailAsync(workspace!.Id, threadId, ct);
        if (!detailResult.IsSuccess) return Failure(this, detailResult.Error, detailResult.ErrorCode);
        var thread = detailResult.Value!.Thread;

        var maxChars = InboxMessagingPolicy.MaxReplyCharsFor(thread.Platform, thread.ChannelType);
        if (body.Length > maxChars)
            return Failure(this, $"Reply text cannot exceed {maxChars} characters for this channel.", StoreFailureCodes.InvalidRequest);

        // 0) Direct Message 24-hour Meta reply window gate (refuse cleanly before hitting Meta).
        var now = clock.GetUtcNow();
        if (thread.ChannelType == InboxChannelTypes.Dm && !InboxMessagingPolicy.IsWindowOpen(thread, now))
        {
            var expiredLabel = thread.MessagingWindowExpiresAt is { } exp ? $" ({exp:O})" : "";
            return StatusCode(StatusCodes.Status409Conflict, new
            {
                error = $"The 24-hour Meta reply window for this direct message has expired{expiredLabel}. Wait for the customer to message again before replying.",
                code = "messaging_window_expired",
                messagingWindowExpiresAt = thread.MessagingWindowExpiresAt,
            });
        }

        // 1) Collision lock guard: refuse with 409 naming active holder if another teammate holds an unexpired lock.
        if (thread.LockedByUserId is { } holder && holder != userId && thread.LockedUntil is { } until && until > now)
        {
            return StatusCode(StatusCodes.Status409Conflict, new
            {
                error = $"Another teammate ({holder}) is currently replying to this thread until {until:O}.",
                code = StoreFailureCodes.Conflict,
                lockedByUserId = holder,
                lockedUntil = until,
            });
        }

        // 2) Load Brand Brain policy (fail-closed on store failure) and run UnifiedCopyGuardrail + PII + approved-link checks.
        var policy = WorkspaceBrandPolicy.Empty;
        var profile = await brandBrain.GetBaseProfileAsync(workspace.Id, ct);
        if (!profile.IsSuccess && profile.ErrorCode != StoreFailureCodes.NotFound)
            return Failure(this, $"Brand Brain could not be read, so the reply was not sent: {profile.Error}", StoreFailureCodes.StoreUnavailable);

        var rules = await brandBrain.ListPolicyRulesAsync(workspace.Id, profile.IsSuccess ? profile.Value!.Id : null, activeOnly: true, ct);
        if (!rules.IsSuccess)
            return Failure(this, $"Brand Brain policy rules could not be read, so the reply was not sent: {rules.Error}", StoreFailureCodes.StoreUnavailable);

        var brandProfile = profile.IsSuccess ? profile.Value : null;
        policy = WorkspaceBrandPolicy.FromBrandBrain(brandProfile, rules.Value);

        var platformKey = thread.Platform == InboxPlatforms.LinkedInOrganization ? PostPlatforms.LinkedIn : thread.Platform;
        var guardrail = UnifiedCopyGuardrail.Evaluate(
            new CopyGuardrailInput(platformKey, "firstComment", body, EnforcePiiChecks: true),
            policy,
            now);

        var blockers = guardrail.Violations
            .Where(v => string.Equals(v.Severity, BrandPolicySeverities.Blocker, StringComparison.Ordinal))
            .ToList();
        if (blockers.Count > 0)
        {
            return StatusCode(StatusCodes.Status400BadRequest, new
            {
                error = $"Reply blocked by copy guardrail: {string.Join(" ", blockers.Select(b => b.Message))}",
                code = PublishingFailureCodes.CopyGuardrailBlocked,
                violations = blockers,
            });
        }

        // Approved-link check: if the reply contains external URLs and Brand Brain configures a canonicalDomain or primaryCtaUrl,
        // only links matching the workspace's configured approved domain are allowed.
        var approvedDomain = brandProfile?.CanonicalDomain ?? brandProfile?.PrimaryCtaUrl;
        if (UnapprovedLinkProblem(body, approvedDomain) is { } linkProblem)
        {
            return StatusCode(StatusCodes.Status400BadRequest, new
            {
                error = linkProblem,
                code = PublishingFailureCodes.CopyGuardrailBlocked,
            });
        }

        // 3) Dispatch to platform client (one attempt, zero blind retry).
        var client = _platformClients.FirstOrDefault(c => c.Supports(thread.Platform));
        if (client is null)
            return Failure(this, $"No inbox reply dispatcher is registered for platform '{thread.Platform}'.", SocialFailureCodes.NotSupported);

        var dispatched = await client.SendReplyAsync(thread, body, ct);
        if (!dispatched.Success)
        {
            await failureHandler.HandleFailureAsync(
                workspace.Id, thread.AccountId, $"inbox_reply:{thread.Platform}",
                dispatched.ErrorCode, dispatched.ErrorMessage, dispatched.AuthRefused, ct);

            var status = dispatched.ErrorCode switch
            {
                PublishingFailureCodes.PlatformDailyQuotaReached => StatusCodes.Status429TooManyRequests,
                SocialFailureCodes.RateLimited => StatusCodes.Status429TooManyRequests,
                SocialFailureCodes.TokenInvalid => StatusCodes.Status409Conflict,
                SocialFailureCodes.Forbidden => StatusCodes.Status403Forbidden,
                SocialFailureCodes.NotSupported => StatusCodes.Status422UnprocessableEntity,
                _ => StatusCodes.Status502BadGateway,
            };
            return StatusCode(status, new
            {
                error = dispatched.ErrorMessage ?? "Reply dispatch failed.",
                code = dispatched.ErrorCode ?? SocialFailureCodes.PlatformUnavailable,
            });
        }

        // 4) Record outbound message + audit event, clear SLA timer, push SignalR updates.
        var recorded = await inbox.RecordOutboundReplyAsync(
            workspace.Id,
            threadId,
            new RecordOutboundReplyCommand(dispatched.ExternalMessageId!, body, userId, clock.GetUtcNow()),
            ct);

        if (!recorded.IsSuccess) return Failure(this, recorded.Error, recorded.ErrorCode);

        slaScheduler.ForgetThread(threadId);
        await notifier.InboxThreadUpdatedAsync(workspace.Id, threadId, recorded.Value!.Thread.Status, ct);
        await notifier.InboxLockChangedAsync(workspace.Id, threadId, recorded.Value.Thread.LockedByUserId, recorded.Value.Thread.LockedUntil, ct);
        return Ok(recorded.Value);
    }

    /// <summary>Explicit on-demand comment and DM resync for one connected account (zero background polling).</summary>
    [HttpPost("accounts/{accountId:guid}/resync")]
    public async Task<IActionResult> ResyncAccount(Guid accountId, [FromQuery] string channel = "all", CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        if (accountId == Guid.Empty) return Failure(this, "An account id is required.", StoreFailureCodes.InvalidRequest);

        var listed = await accounts.ListAsync(workspace!.Id, ct);
        if (!listed.IsSuccess) return Failure(this, listed.Error, listed.ErrorCode);

        var account = listed.Value!.FirstOrDefault(a => a.Id == accountId);
        if (account is null) return Failure(this, "No connected social account of this workspace has that id.", StoreFailureCodes.NotFound);
        if (account.Demo) return Failure(this, "Demo connections cannot resync live comments or messages.", StoreFailureCodes.Conflict);

        var client = _platformClients.FirstOrDefault(c => c.Supports(account.Platform));
        if (client is null)
            return Failure(this, $"Inbox resync is not supported for platform '{account.Platform}'.", SocialFailureCodes.NotSupported);

        var pullComments = channel is "all" or "comments";
        var pullDms = channel is "all" or "dms";

        var combinedMessages = new List<UpsertInboxMessageCommand>();
        var pulled = pullComments
            ? await client.ResyncAsync(account, ct)
            : PlatformInboxResyncResult.Ok([]);
        if (!pulled.Success)
        {
            await failureHandler.HandleFailureAsync(
                workspace.Id, account.Id, $"inbox_resync:{account.Platform}",
                pulled.ErrorCode, pulled.ErrorMessage, pulled.AuthRefused, ct);

            var status = pulled.ErrorCode switch
            {
                PublishingFailureCodes.PlatformDailyQuotaReached => StatusCodes.Status429TooManyRequests,
                SocialFailureCodes.RateLimited => StatusCodes.Status429TooManyRequests,
                SocialFailureCodes.TokenInvalid => StatusCodes.Status409Conflict,
                SocialFailureCodes.Forbidden => StatusCodes.Status403Forbidden,
                SocialFailureCodes.NotSupported => StatusCodes.Status422UnprocessableEntity,
                _ => StatusCodes.Status502BadGateway,
            };
            return StatusCode(status, new
            {
                error = pulled.ErrorMessage ?? "Account inbox resync failed.",
                code = pulled.ErrorCode ?? SocialFailureCodes.PlatformUnavailable,
            });
        }
        combinedMessages.AddRange(pulled.Messages);

        if (pullDms && InboxMessagingPolicy.SupportsDirectMessages(account.Platform))
        {
            var pulledDms = await client.ResyncDirectMessagesAsync(account, ct);
            if (pulledDms.Success)
            {
                combinedMessages.AddRange(pulledDms.Messages);
            }
            else if (channel == "dms")
            {
                await failureHandler.HandleFailureAsync(
                    workspace.Id, account.Id, $"inbox_dm_resync:{account.Platform}",
                    pulledDms.ErrorCode, pulledDms.ErrorMessage, pulledDms.AuthRefused, ct);
                return StatusCode(StatusCodes.Status502BadGateway, new
                {
                    error = pulledDms.ErrorMessage ?? "DM resync failed.",
                    code = pulledDms.ErrorCode ?? SocialFailureCodes.PlatformUnavailable,
                });
            }
        }

        pulled = PlatformInboxResyncResult.Ok(combinedMessages);

        var inserted = 0;
        var touchedThreads = new HashSet<Guid>();
        foreach (var msg in pulled.Messages)
        {
            var saved = await inbox.UpsertMessageAsync(workspace.Id, msg, ct);
            if (!saved.IsSuccess) continue;
            if (saved.Value!.MessageInserted)
            {
                inserted++;
                if (msg.Direction == InboxMessageDirections.Inbound)
                    triageWake?.Enqueue(workspace.Id, saved.Value.Thread.Id);
            }
            var thread = saved.Value.Thread;
            if (touchedThreads.Add(thread.Id))
            {
                if (InboxThreadStatuses.IsActiveForSla(thread.Status) && thread.SlaDueAt is { } dueAt && thread.SlaBreachedAt is null)
                    slaScheduler.WatchThread(thread.Id, dueAt);
                await notifier.InboxThreadUpdatedAsync(workspace.Id, thread.Id, thread.Status, ct);
            }
        }

        return Ok(new InboxResyncAnswer(account.Id, account.Platform, pulled.Messages.Count, inserted, touchedThreads.Count));
    }

    // ----- Saved replies CRUD -----

    [HttpGet("saved-replies")]
    public async Task<IActionResult> ListSavedReplies(CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await inbox.ListSavedRepliesAsync(workspace!.Id, ct));
    }

    [HttpPost("saved-replies")]
    public async Task<IActionResult> CreateSavedReply([FromBody] SavedReplyRequest? request, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        if (request is null) return Failure(this, "A saved reply is required.", StoreFailureCodes.InvalidRequest);
        return Answer(this, await inbox.CreateSavedReplyAsync(
            workspace!.Id, new SaveInboxSavedReplyCommand(request.Title ?? "", request.BodyText ?? "", userId), ct));
    }

    [HttpPut("saved-replies/{replyId:guid}")]
    public async Task<IActionResult> UpdateSavedReply(Guid replyId, [FromBody] SavedReplyRequest? request, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        if (request is null) return Failure(this, "A saved reply is required.", StoreFailureCodes.InvalidRequest);
        return Answer(this, await inbox.UpdateSavedReplyAsync(
            workspace!.Id, replyId, new SaveInboxSavedReplyCommand(request.Title ?? "", request.BodyText ?? "", userId), ct));
    }

    [HttpDelete("saved-replies/{replyId:guid}")]
    public async Task<IActionResult> DeleteSavedReply(Guid replyId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await inbox.DeleteSavedReplyAsync(workspace!.Id, replyId, ct));
    }

    internal static string? UnapprovedLinkProblem(string bodyText, string? approvedDomainOrUrl)
    {
        if (string.IsNullOrWhiteSpace(approvedDomainOrUrl)) return null;
        var candidate = approvedDomainOrUrl.Trim();
        var rawHost = Uri.TryCreate(candidate, UriKind.Absolute, out var approvedUri)
            ? approvedUri.Host
            : candidate.Split('/', StringSplitOptions.RemoveEmptyEntries)[0];
        if (string.IsNullOrWhiteSpace(rawHost)) return null;

        var approvedHost = StripWww(rawHost);
        foreach (Match match in UrlPattern().Matches(bodyText))
        {
            if (!Uri.TryCreate(match.Value.TrimEnd('.', ',', ';', '!', '?'), UriKind.Absolute, out var found))
                continue;
            var foundHost = StripWww(found.Host);
            if (!string.Equals(foundHost, approvedHost, StringComparison.OrdinalIgnoreCase)
                && !foundHost.EndsWith("." + approvedHost, StringComparison.OrdinalIgnoreCase))
            {
                return $"Reply contains an unapproved external link ({found.Host}); only links on {approvedHost} are allowed by Brand Brain.";
            }
        }

        return null;
    }

    private static string StripWww(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
}

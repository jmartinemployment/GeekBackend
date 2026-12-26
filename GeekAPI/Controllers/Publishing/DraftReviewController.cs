using System.Net;
using System.Security.Cryptography;
using System.Text;
using GeekAPI.Auth;
using GeekAPI.Services.ContentCreator.DailyPosts;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Voice;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Voice;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Publishing;

/// <summary>
/// Authenticated draft approval workflow, inline comments, and external client review link management.
/// </summary>
[ApiController]
[Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
public sealed class DraftReviewController(
    IWorkspaceStore workspaces,
    IWorkspaceMemberStore members,
    IAgentRunDraftStore drafts,
    IDraftApprovalStore approvals,
    IClientReviewLinkStore reviewLinks,
    DraftCopyValidator validator,
    IAgentRunNotifier notifier,
    ApprovedDrafts? approvedDrafts = null,
    IEmailSender? emailSender = null,
    IConfiguration? configuration = null) : ControllerBase
{
    public sealed record RequestChangesRequest(string? Comment);

    public sealed record AddCommentRequest(string? Body);

    public sealed record ResolveCommentRequest(bool Resolved);

    public sealed record CreateReviewLinkRequest(
        IReadOnlyList<Guid>? DraftIds,
        string? RecipientLabel,
        int? ExpiresInDays = 7,
        string? RecipientEmail = null,
        string? AppOrigin = null);

    public sealed record CreatedReviewLinkView(ClientReviewLink Link, string Token, string ReviewPath, bool EmailSent = false);

    /// <summary>
    /// Submits a draft for review (waiting or changes_requested -> in_review).
    /// Requires passing UnifiedCopyGuardrail against the workspace's active Brand Brain; fails closed with structured violations.
    /// </summary>
    [HttpPost("api/geek-content-creator/drafts/{draftId:guid}/submit-for-review")]
    public async Task<IActionResult> SubmitForReview(Guid draftId, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.SubmitForReview, ct);
        if (refusal is not null) return refusal;

        var read = await drafts.GetAsync(workspace!.Id, draftId, ct);
        if (!read.IsSuccess) return Failure(this, read.Error, read.ErrorCode);
        var draft = read.Value!;

        if (DraftApprovalLimits.StateTransitionProblem(draft.ReviewState, DraftReviewStates.InReview) is { } stateProblem)
            return Failure(this, stateProblem, StoreFailureCodes.Conflict);

        var validation = await validator.ValidateDraftAsync(workspace.Id, draft, ct);
        if (!validation.IsSuccess) return Failure(this, validation.Error, validation.ErrorCode);
        var report = validation.Value!;
        if (!report.Passed)
        {
            var summary = string.Join(" ", report.Violations.Select(v => v.Message).Distinct(StringComparer.Ordinal));
            return StatusCode(StatusCodes.Status400BadRequest, new
            {
                error = string.IsNullOrWhiteSpace(summary) ? "The draft failed copy guardrail checks and cannot be submitted for review." : summary,
                code = StoreFailureCodes.InvalidRequest,
                validationReport = report,
            });
        }

        var command = new TransitionDraftReviewCommand(
            DraftReviewStates.InReview,
            ApprovalActorTypes.Member,
            userId,
            ActorDisplayName(User, userId),
            DraftCopyValidator.ToJson(report),
            report.ContentHash);

        var updated = await approvals.TransitionReviewAsync(workspace.Id, draftId, command, ct);
        if (!updated.IsSuccess) return Answer(this, updated);

        await notifier.DraftUpdatedAsync(workspace.Id, draftId, ct);
        return Ok(updated.Value);
    }

    /// <summary>
    /// Requests changes on a draft in review (in_review -> changes_requested). Requires a non-empty comment.
    /// </summary>
    [HttpPost("api/geek-content-creator/drafts/{draftId:guid}/request-changes")]
    public async Task<IActionResult> RequestChanges(Guid draftId, [FromBody] RequestChangesRequest? request, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ApproveOrRequestChanges, ct);
        if (refusal is not null) return refusal;

        if (string.IsNullOrWhiteSpace(request?.Comment))
            return Failure(this, "Requesting changes requires a non-empty comment explaining what to revise.", StoreFailureCodes.InvalidRequest);

        var command = new TransitionDraftReviewCommand(
            DraftReviewStates.ChangesRequested,
            ApprovalActorTypes.Member,
            userId,
            ActorDisplayName(User, userId),
            Comment: request.Comment.Trim(),
            AlsoAddComment: true);

        var updated = await approvals.TransitionReviewAsync(workspace!.Id, draftId, command, ct);
        if (!updated.IsSuccess) return Answer(this, updated);

        await notifier.DraftUpdatedAsync(workspace.Id, draftId, ct);
        return Ok(updated.Value);
    }

    /// <summary>
    /// Approves a draft (waiting or in_review -> approved), recording validation_content_hash in approval_events.
    /// Planned daily/campaign drafts are scheduled automatically via ApprovedDrafts.
    /// </summary>
    [HttpPost("api/geek-content-creator/drafts/{draftId:guid}/review-approve")]
    public async Task<IActionResult> ReviewApprove(Guid draftId, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ApproveOrRequestChanges, ct);
        if (refusal is not null) return refusal;

        var read = await drafts.GetAsync(workspace!.Id, draftId, ct);
        if (!read.IsSuccess) return Failure(this, read.Error, read.ErrorCode);
        var draft = read.Value!;

        if (DraftApprovalLimits.StateTransitionProblem(draft.ReviewState, DraftReviewStates.Approved) is { } stateProblem)
            return Failure(this, stateProblem, StoreFailureCodes.Conflict);

        var validation = await validator.ValidateDraftAsync(workspace.Id, draft, ct);
        if (!validation.IsSuccess) return Failure(this, validation.Error, validation.ErrorCode);
        var report = validation.Value!;
        if (!report.Passed)
        {
            var summary = string.Join(" ", report.Violations.Select(v => v.Message).Distinct(StringComparer.Ordinal));
            return StatusCode(StatusCodes.Status400BadRequest, new
            {
                error = string.IsNullOrWhiteSpace(summary) ? "The draft failed copy guardrail checks and cannot be approved." : summary,
                code = StoreFailureCodes.InvalidRequest,
                validationReport = report,
            });
        }

        var command = new TransitionDraftReviewCommand(
            DraftReviewStates.Approved,
            ApprovalActorTypes.Member,
            userId,
            ActorDisplayName(User, userId),
            DraftCopyValidator.ToJson(report),
            report.ContentHash);

        var updated = await approvals.TransitionReviewAsync(workspace.Id, draftId, command, ct);
        if (!updated.IsSuccess) return Answer(this, updated);

        await notifier.DraftUpdatedAsync(workspace.Id, draftId, ct);
        if (approvedDrafts is not null && AgentRunDraftMethods.Planned.Contains(updated.Value!.Method))
        {
            var settled = await approvedDrafts.ScheduleAsync(workspace.Id, [updated.Value!], ct);
            return Ok(settled[0]);
        }

        return Ok(updated.Value);
    }

    [HttpGet("api/geek-content-creator/drafts/{draftId:guid}/approval-events")]
    public async Task<IActionResult> ListApprovalEvents(Guid draftId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await approvals.ListApprovalEventsAsync(workspace!.Id, draftId, ct));
    }

    [HttpGet("api/geek-content-creator/drafts/{draftId:guid}/comments")]
    public async Task<IActionResult> ListComments(Guid draftId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.CommentOnDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await approvals.ListCommentsAsync(workspace!.Id, draftId, ct));
    }

    [HttpPost("api/geek-content-creator/drafts/{draftId:guid}/comments")]
    public async Task<IActionResult> AddComment(Guid draftId, [FromBody] AddCommentRequest? request, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.CommentOnDrafts, ct);
        if (refusal is not null) return refusal;

        var command = new CreateDraftCommentCommand(userId, ActorDisplayName(User, userId), request?.Body ?? "");
        if (DraftApprovalLimits.CommentProblem(command) is { } problem)
            return Failure(this, problem, StoreFailureCodes.InvalidRequest);

        var created = await approvals.AddCommentAsync(workspace!.Id, draftId, command, ct);
        if (!created.IsSuccess) return Answer(this, created);

        await notifier.DraftUpdatedAsync(workspace.Id, draftId, ct);
        return Ok(created.Value);
    }

    [HttpPut("api/geek-content-creator/drafts/{draftId:guid}/comments/{commentId:guid}")]
    public async Task<IActionResult> ResolveComment(Guid draftId, Guid commentId, [FromBody] ResolveCommentRequest? request, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.CommentOnDrafts, ct);
        if (refusal is not null) return refusal;
        if (request is null) return Failure(this, "Specify whether the comment is resolved.", StoreFailureCodes.InvalidRequest);

        var updated = await approvals.ResolveCommentAsync(workspace!.Id, draftId, commentId, new ResolveDraftCommentCommand(request.Resolved), ct);
        if (!updated.IsSuccess) return Answer(this, updated);

        await notifier.DraftUpdatedAsync(workspace.Id, draftId, ct);
        return Ok(updated.Value);
    }

    // ----- Client Review Magic Links -----

    [HttpPost("api/publishing/review-links")]
    public async Task<IActionResult> CreateReviewLink([FromBody] CreateReviewLinkRequest? request, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.CreateReviewLinks, ct);
        if (refusal is not null) return refusal;
        if (request is null) return Failure(this, "A client review link request is required.", StoreFailureCodes.InvalidRequest);

        var days = request.ExpiresInDays ?? 7;
        if (days < 1 || days > DraftApprovalLimits.MaxReviewLinkDays)
            return Failure(this, $"Expiration must be between 1 and {DraftApprovalLimits.MaxReviewLinkDays} days.", StoreFailureCodes.InvalidRequest);

        var recipientEmail = string.IsNullOrWhiteSpace(request.RecipientEmail) ? null : request.RecipientEmail.Trim().ToLowerInvariant();
        if (recipientEmail is not null && WorkspaceInviteLimits.EmailProblem(recipientEmail) is { } emailProblem)
            return Failure(this, emailProblem, StoreFailureCodes.InvalidRequest);

        var rawToken = GenerateOpaqueToken();
        var tokenHash = HashReviewToken(rawToken);
        var expiresAt = DateTimeOffset.UtcNow.AddDays(days);

        var command = new CreateClientReviewLinkCommand(
            tokenHash,
            request.DraftIds ?? [],
            request.RecipientLabel ?? "",
            expiresAt,
            userId);
        if (DraftApprovalLimits.ReviewLinkProblem(command, DateTimeOffset.UtcNow) is { } problem)
            return Failure(this, problem, StoreFailureCodes.InvalidRequest);

        var created = await reviewLinks.CreateAsync(workspace!.Id, command, ct);
        if (!created.IsSuccess) return Answer(this, created);

        var reviewPath = $"/review/{rawToken}";
        var emailSent = recipientEmail is not null
            && await TrySendReviewLinkEmailAsync(workspace.Name, recipientEmail, created.Value!, reviewPath, request.AppOrigin, ct);

        return Ok(new CreatedReviewLinkView(created.Value!, rawToken, reviewPath, emailSent));
    }

    private async Task<bool> TrySendReviewLinkEmailAsync(
        string workspaceName, string recipientEmail, ClientReviewLink link, string reviewPath, string? appOrigin, CancellationToken ct)
    {
        if (emailSender is null) return false;

        var baseUrl = ResolveOrigin(appOrigin);
        var reviewUrl = baseUrl is not null ? $"{baseUrl.TrimEnd('/')}{reviewPath}" : reviewPath;
        var safeWorkspace = WebUtility.HtmlEncode(workspaceName);
        var safeLabel = WebUtility.HtmlEncode(link.RecipientLabel);
        var safeUrl = WebUtility.HtmlEncode(reviewUrl);
        var postCount = link.DraftIds.Count;
        var postWord = postCount == 1 ? "post" : "posts";

        var subject = $"Ready for review: {postCount} {postWord} from {workspaceName}";
        var textBody = $"""
            Hi {link.RecipientLabel},

            {workspaceName} shared {postCount} {postWord} for your review and approval.

            Open your review portal:
            {reviewUrl}

            This link expires on {link.ExpiresAt:MMM d, yyyy 'at' HH:mm 'UTC'}.
            """;
        var htmlBody = $"""
            <p>Hi {safeLabel},</p>
            <p><strong>{safeWorkspace}</strong> shared {postCount} {postWord} for your review and approval.</p>
            <p><a href="{safeUrl}" style="display:inline-block;padding:10px 18px;background:#0b162a;color:#ffffff;text-decoration:none;border-radius:6px;font-weight:600;">Review &amp; Approve Posts</a></p>
            <p style="font-size:13px;color:#555;">Or open this direct link:<br />{safeUrl}</p>
            <p style="font-size:12px;color:#777;">Expires on {link.ExpiresAt:MMM d, yyyy 'at' HH:mm 'UTC'}.</p>
            """;

        try
        {
            var sent = await emailSender.SendAsync(new EmailMessage(recipientEmail, subject, textBody, htmlBody, "client_review_link"), ct);
            return sent.IsSuccess;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private string? ResolveOrigin(string? appOrigin)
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

    [HttpGet("api/publishing/review-links")]
    public async Task<IActionResult> ListReviewLinks(CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await reviewLinks.ListAsync(workspace!.Id, ct));
    }

    [HttpPost("api/publishing/review-links/{linkId:guid}/revoke")]
    public async Task<IActionResult> RevokeReviewLink(Guid linkId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.CreateReviewLinks, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await reviewLinks.RevokeAsync(workspace!.Id, linkId, ct));
    }

    public static string GenerateOpaqueToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public static string HashReviewToken(string rawToken)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken ?? ""));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

/// <summary>
/// Public external client review magic-link endpoints (/api/publishing/review/{token}).
/// Strictly scoped to the link's draft_ids; fails closed on expired, revoked, or unknown tokens;
/// never schedules, publishes, or exposes workspace settings.
/// </summary>
[ApiController]
[Route("api/publishing/review")]
[AllowAnonymous]
public sealed class PublicClientReviewController(
    IClientReviewLinkStore reviewLinks,
    IDraftApprovalStore approvals,
    DraftCopyValidator validator,
    IAgentRunNotifier notifier,
    DrawnMedia? drawnMedia = null,
    IVpsMediaClient? vpsMedia = null,
    GeekAPI.Services.Publishing.Notifications.PublishingAlertMailer? alertMailer = null) : ControllerBase
{
    private const long MaxPublicVideoPreviewBytes = 100L * 1024 * 1024;

    public sealed record ScopedDraftView(
        Guid Id,
        string Platform,
        string PostType,
        string? Title,
        string BodyText,
        string? Callout,
        string ReviewState,
        DateTimeOffset? ReviewedAt,
        DateOnly? PlannedFor,
        DateTimeOffset? PlannedAt,
        bool HasGraphic,
        System.Text.Json.JsonElement? ValidationReport,
        string? ValidationContentHash,
        bool HasVideo = false,
        bool HasCarouselPdf = false,
        int CarouselSlideCount = 0);

    public sealed record PublicReviewView(
        string RecipientLabel,
        DateTimeOffset ExpiresAt,
        IReadOnlyList<ScopedDraftView> Drafts,
        IReadOnlyList<DraftComment> Comments);

    public sealed record PublicReviewActionRequest(string? Action, Guid DraftId, string? Comment = null, string? AuthorName = null);

    [HttpGet("{token}")]
    public async Task<IActionResult> GetReview(string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length < 16 || token.Length > 128)
            return Failure(this, "This review link is invalid, expired, or revoked.", StoreFailureCodes.NotFound);

        var hash = DraftReviewController.HashReviewToken(token);
        var lookup = await reviewLinks.GetByTokenHashAsync(hash, ct);
        if (!lookup.IsSuccess) return Failure(this, lookup.Error, lookup.ErrorCode);

        var value = lookup.Value!;
        var scoped = value.Drafts.Select(d => new ScopedDraftView(
            d.Id,
            d.Platform,
            d.PostType,
            d.Title,
            d.BodyText,
            d.Callout,
            d.ReviewState,
            d.ReviewedAt,
            d.PlannedFor,
            d.PlannedAt,
            d.PostType == PostTypes.Graphic && d.MediaId is not null,
            d.ValidationReport,
            d.ValidationContentHash,
            HasVideo: (d.PostType == PostTypes.ShortVideo || d.PostType == PostTypes.VideoLongForm) && d.MediaId is not null,
            HasCarouselPdf: d.PostType == PostTypes.CarouselPdf && d.MediaId is not null,
            CarouselSlideCount: d.PostType == PostTypes.CarouselImages ? (d.SlideMediaIds?.Count ?? 0) : 0)).ToList();

        return Ok(new PublicReviewView(value.Link.RecipientLabel, value.Link.ExpiresAt, scoped, value.Comments));
    }

    private async Task<(ClientReviewLinkLookup? Link, AgentRunDraft? Draft, IActionResult? Refusal)> ResolveScopedDraftAsync(
        string token, Guid draftId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length < 16 || token.Length > 128)
            return (null, null, Failure(this, "This review link is invalid, expired, or revoked.", StoreFailureCodes.NotFound));

        var hash = DraftReviewController.HashReviewToken(token);
        var lookup = await reviewLinks.GetByTokenHashAsync(hash, ct);
        if (!lookup.IsSuccess) return (null, null, Failure(this, lookup.Error, lookup.ErrorCode));

        var value = lookup.Value!;
        if (!value.Link.DraftIds.Contains(draftId))
            return (null, null, Failure(this, "That draft is not part of this review link.", StoreFailureCodes.NotFound));

        var draft = value.Drafts.FirstOrDefault(d => d.Id == draftId);
        if (draft is null)
            return (null, null, Failure(this, "That draft is no longer available.", StoreFailureCodes.NotFound));

        return (value, draft, null);
    }

    [HttpGet("{token}/drafts/{draftId:guid}/graphic.jpg")]
    public async Task<IActionResult> GetScopedGraphic(string token, Guid draftId, CancellationToken ct)
    {
        var (value, draft, refusal) = await ResolveScopedDraftAsync(token, draftId, ct);
        if (refusal is not null) return refusal;
        if (draft!.PostType != PostTypes.Graphic || draft.MediaId is not { } mediaId)
            return Failure(this, "No graphic is available for that draft.", StoreFailureCodes.NotFound);

        var jpeg = drawnMedia is not null
            ? await drawnMedia.ReadAsync(value!.Link.WorkspaceId, mediaId, MediaFileKinds.Image, ct)
            : vpsMedia is not null
                ? await vpsMedia.FetchAsync(value!.Link.WorkspaceId, mediaId, MediaUploadToken.MaxBytesFor(MediaFileKinds.Image), ct)
                : GeekApplication.Results.Result<byte[]>.Failure("No media store configured.", StoreFailureCodes.NotFound);
        if (!jpeg.IsSuccess) return Failure(this, jpeg.Error, jpeg.ErrorCode);
        Response.Headers.CacheControl = "no-store";
        return File(jpeg.Value!, RunGraphics.ContentType, $"review-graphic-{draftId:N}.jpg");
    }

    [HttpGet("{token}/drafts/{draftId:guid}/video")]
    public async Task<IActionResult> GetScopedVideo(string token, Guid draftId, CancellationToken ct)
    {
        var (value, draft, refusal) = await ResolveScopedDraftAsync(token, draftId, ct);
        if (refusal is not null) return refusal;
        if ((draft!.PostType != PostTypes.ShortVideo && draft.PostType != PostTypes.VideoLongForm) || draft.MediaId is not { } mediaId || vpsMedia is null)
            return Failure(this, "No video is available for that draft.", StoreFailureCodes.NotFound);

        var video = await vpsMedia.FetchAsync(value!.Link.WorkspaceId, mediaId, MaxPublicVideoPreviewBytes, ct);
        if (!video.IsSuccess) return Failure(this, video.Error, video.ErrorCode);
        Response.Headers.CacheControl = "no-store";
        return File(video.Value!, "video/mp4", enableRangeProcessing: true);
    }

    [HttpGet("{token}/drafts/{draftId:guid}/carousel.pdf")]
    public async Task<IActionResult> GetScopedCarouselPdf(string token, Guid draftId, CancellationToken ct)
    {
        var (value, draft, refusal) = await ResolveScopedDraftAsync(token, draftId, ct);
        if (refusal is not null) return refusal;
        if (draft!.PostType != PostTypes.CarouselPdf || draft.MediaId is not { } mediaId)
            return Failure(this, "No PDF carousel is available for that draft.", StoreFailureCodes.NotFound);

        var pdf = vpsMedia is not null
            ? await vpsMedia.FetchAsync(value!.Link.WorkspaceId, mediaId, MediaUploadToken.MaxBytesFor(MediaFileKinds.Pdf), ct)
            : drawnMedia is not null
                ? await drawnMedia.ReadAsync(value!.Link.WorkspaceId, mediaId, MediaFileKinds.Pdf, ct)
                : GeekApplication.Results.Result<byte[]>.Failure("No media store configured.", StoreFailureCodes.NotFound);
        if (!pdf.IsSuccess) return Failure(this, pdf.Error, pdf.ErrorCode);
        Response.Headers.CacheControl = "no-store";
        return File(pdf.Value!, "application/pdf", enableRangeProcessing: true);
    }

    [HttpGet("{token}/drafts/{draftId:guid}/slides/{slideIndex:int}.jpg")]
    public async Task<IActionResult> GetScopedSlide(string token, Guid draftId, int slideIndex, CancellationToken ct)
    {
        var (value, draft, refusal) = await ResolveScopedDraftAsync(token, draftId, ct);
        if (refusal is not null) return refusal;
        if (draft!.PostType != PostTypes.CarouselImages || draft.SlideMediaIds is not { Count: > 0 } slides || slideIndex < 0 || slideIndex >= slides.Count)
            return Failure(this, "No carousel slide is available at that index.", StoreFailureCodes.NotFound);

        var slideId = slides[slideIndex];
        var image = vpsMedia is not null
            ? await vpsMedia.FetchAsync(value!.Link.WorkspaceId, slideId, MediaUploadToken.MaxBytesFor(MediaFileKinds.Image), ct)
            : drawnMedia is not null
                ? await drawnMedia.ReadAsync(value!.Link.WorkspaceId, slideId, MediaFileKinds.Image, ct)
                : GeekApplication.Results.Result<byte[]>.Failure("No media store configured.", StoreFailureCodes.NotFound);
        if (!image.IsSuccess) return Failure(this, image.Error, image.ErrorCode);
        Response.Headers.CacheControl = "no-store";
        return File(image.Value!, RunGraphics.ContentType);
    }

    [HttpPost("{token}")]
    public async Task<IActionResult> Act(string token, [FromBody] PublicReviewActionRequest? request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length < 16 || token.Length > 128)
            return Failure(this, "This review link is invalid, expired, or revoked.", StoreFailureCodes.NotFound);
        if (request is null || request.DraftId == Guid.Empty)
            return Failure(this, "An action and draftId are required.", StoreFailureCodes.InvalidRequest);

        var hash = DraftReviewController.HashReviewToken(token);
        var lookup = await reviewLinks.GetByTokenHashAsync(hash, ct);
        if (!lookup.IsSuccess) return Failure(this, lookup.Error, lookup.ErrorCode);

        var value = lookup.Value!;
        if (!value.Link.DraftIds.Contains(request.DraftId))
            return Failure(this, "That draft is not part of this review link.", StoreFailureCodes.NotFound);

        var draft = value.Drafts.FirstOrDefault(d => d.Id == request.DraftId);
        if (draft is null)
            return Failure(this, "That draft is no longer available.", StoreFailureCodes.NotFound);

        var actorLabel = string.IsNullOrWhiteSpace(request.AuthorName)
            ? value.Link.RecipientLabel
            : request.AuthorName.Trim();
        var action = request.Action?.Trim().ToLowerInvariant() ?? "";

        if (action == "comment")
        {
            var commentCmd = new CreateDraftCommentCommand(null, actorLabel, request.Comment ?? "");
            if (DraftApprovalLimits.CommentProblem(commentCmd) is { } commentProblem)
                return Failure(this, commentProblem, StoreFailureCodes.InvalidRequest);

            var added = await approvals.AddCommentAsync(value.Link.WorkspaceId, draft.Id, commentCmd, ct);
            if (!added.IsSuccess) return Answer(this, added);
            await notifier.DraftUpdatedAsync(value.Link.WorkspaceId, draft.Id, ct);
            if (alertMailer is not null)
                await alertMailer.SendClientReviewActionAlertAsync(value.Link.WorkspaceId, draft, "comment", actorLabel, request.Comment, ct);
            return Ok(added.Value);
        }

        if (action == "request_changes")
        {
            if (string.IsNullOrWhiteSpace(request.Comment))
                return Failure(this, "Requesting changes requires a non-empty comment explaining what to revise.", StoreFailureCodes.InvalidRequest);

            var cmd = new TransitionDraftReviewCommand(
                DraftReviewStates.ChangesRequested,
                ApprovalActorTypes.ClientMagicLink,
                null,
                actorLabel,
                Comment: request.Comment.Trim(),
                AlsoAddComment: true);
            var changed = await approvals.TransitionReviewAsync(value.Link.WorkspaceId, draft.Id, cmd, ct);
            if (!changed.IsSuccess) return Answer(this, changed);
            await notifier.DraftUpdatedAsync(value.Link.WorkspaceId, draft.Id, ct);
            if (alertMailer is not null)
                await alertMailer.SendClientReviewActionAlertAsync(value.Link.WorkspaceId, draft, "request_changes", actorLabel, request.Comment, ct);
            return Ok(changed.Value);
        }

        if (action == "approve")
        {
            var validation = await validator.ValidateDraftAsync(value.Link.WorkspaceId, draft, ct);
            if (!validation.IsSuccess) return Failure(this, validation.Error, validation.ErrorCode);
            var report = validation.Value!;
            if (!report.Passed)
            {
                var summary = string.Join(" ", report.Violations.Select(v => v.Message).Distinct(StringComparer.Ordinal));
                return StatusCode(StatusCodes.Status400BadRequest, new
                {
                    error = string.IsNullOrWhiteSpace(summary) ? "The draft failed copy guardrail checks and cannot be approved." : summary,
                    code = StoreFailureCodes.InvalidRequest,
                    validationReport = report,
                });
            }

            var cmd = new TransitionDraftReviewCommand(
                DraftReviewStates.Approved,
                ApprovalActorTypes.ClientMagicLink,
                null,
                actorLabel,
                DraftCopyValidator.ToJson(report),
                report.ContentHash,
                Comment: string.IsNullOrWhiteSpace(request.Comment) ? null : request.Comment.Trim());
            var approved = await approvals.TransitionReviewAsync(value.Link.WorkspaceId, draft.Id, cmd, ct);
            if (!approved.IsSuccess) return Answer(this, approved);
            await notifier.DraftUpdatedAsync(value.Link.WorkspaceId, draft.Id, ct);
            if (alertMailer is not null)
                await alertMailer.SendClientReviewActionAlertAsync(value.Link.WorkspaceId, draft, "approve", actorLabel, request.Comment, ct);
            // Client magic links NEVER schedule or publish directly; a workspace member schedules/releases.
            return Ok(approved.Value);
        }

        return Failure(this, "Supported actions are comment, request_changes, and approve.", StoreFailureCodes.InvalidRequest);
    }
}

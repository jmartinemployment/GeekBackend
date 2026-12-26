using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Social;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Social.Content;
using GeekAPI.Services.Workflow.Services;
using GeekAPI.Services.Workflow.Services.Export;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.ContentCreator.MultiAgent;

/// <summary>
/// Content Creator's multi-agent methods (api/geek-content-creator/agent-runs, drafts and ctas), for any client holding Content Creator's
/// scope or Geek-Social-v2's. The workspace is always the one the signed-in person owns, found from the token's subject and never taken
/// from the request, so one workspace can never name another's rows. A run writes drafts; Publishing copies a draft into a post. A
/// failure is answered with its message and its code.
/// </summary>
[ApiController]
[Route("api/geek-content-creator")]
[Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
public sealed class MultiAgentRunsController(
    IWorkspaceStore workspaces,
    IAgentRunStore runs,
    IAgentRunStepStore steps,
    IAgentRunDraftStore drafts,
    ICtaStore ctas,
    RepurposeWorkflowStarter starter,
    CarouselPdfs carouselPdfs,
    DrawnMedia drawnMedia,
    IAgentRunNotifier notifier,
    IMediaStaging staging,
    GeekAPI.Services.ContentCreator.DailyPosts.ApprovedDrafts approvedDrafts,
    IWorkspaceMemberStore? members = null,
    DraftCopyValidator? validator = null,
    IPublishSchedule? publishSchedule = null,
    IPublishingNotifier? postNotifier = null,
    UnifiedCarouselRenderer? carouselRenderer = null) : ControllerBase
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// A person's edit of a draft: its title and text, a carousel's slides, a LinkedIn post's hashtags. A carousel's PDF is never taken
    /// from the request; GeekAPI draws it from the slides.
    /// </summary>
    public sealed record DraftEdit(string? Title, string BodyText, JsonElement? CarouselSlides, JsonElement? Hashtags = null);

    /// <summary>Structured carousel edit request updating caption, slide blueprint, and triggering deterministic re-render.</summary>
    public sealed record CarouselEditRequest(
        string? Title,
        string BodyText,
        CarouselBlueprint? Blueprint,
        JsonElement? Hashtags = null);

    /// <summary>Result of a validated, deterministically rendered carousel edit.</summary>
    public sealed record CarouselEditView(
        AgentRunDraft Draft,
        CarouselRenderPreflightReport Preflight,
        IReadOnlyList<Guid> SlideMediaIds);

    /// <summary>A manually authored standalone draft created outside an AI run.</summary>
    public sealed record CreateDraftRequest(
        string? Platform,
        string? PostType,
        string? Title,
        string? BodyText,
        Guid? MediaId = null,
        JsonElement? Hashtags = null,
        string? LinkUrl = null,
        string? FirstCommentText = null,
        IReadOnlyList<Guid>? SlideMediaIds = null);

    // ----- Runs -----

    /// <summary>Starts a repurpose run: queued at its first step, its worker woken.</summary>
    [HttpPost("agent-runs")]
    public async Task<IActionResult> StartRun([FromBody] StartRepurposeRequest? request, CancellationToken ct)
    {
        var (workspace, _, actorId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await starter.StartAsync(workspace!.Id, actorId, workspace.Demo, request, ct));
    }

    [HttpGet("agent-runs")]
    public async Task<IActionResult> ListRuns([FromQuery] int? limit, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await runs.ListAsync(workspace!.Id, limit ?? StoreLimits.DefaultListLimit, ct));
    }

    [HttpGet("agent-runs/{runId:guid}")]
    public async Task<IActionResult> GetRun(Guid runId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await runs.GetAsync(workspace!.Id, runId, ct));
    }

    /// <summary>The run's timeline in order; only the steps after <paramref name="after"/> when a page is catching up.</summary>
    [HttpGet("agent-runs/{runId:guid}/steps")]
    public async Task<IActionResult> Steps(Guid runId, [FromQuery] long? after, [FromQuery] int? limit, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await steps.ListAsync(workspace!.Id, runId, after, limit ?? StoreLimits.MaxListLimit, ct));
    }

    /// <summary>A run's article as it reads, rendered by <see cref="SectionHtmlRenderer"/>.</summary>
    /// <param name="Html">The body fragment, the one renderer's output; the app shows it as it is.</param>
    /// <param name="Cta">The CTA it closes on, attached as a link once the run has passed; null before that, or when it chose none.</param>
    public sealed record ArticleView(string Title, string Html, int Words, ChosenCta? Cta);

    /// <summary>
    /// The run's long-form article. 404 for a run that starts from a published page (the page is its long-form piece) and for one whose
    /// article is not written yet. A stored article that cannot be read is a fault and is not answered as missing.
    /// </summary>
    [HttpGet("agent-runs/{runId:guid}/article")]
    public async Task<IActionResult> Article(Guid runId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        var run = await runs.GetAsync(workspace!.Id, runId, ct);
        if (!run.IsSuccess) return Failure(this, run.Error, run.ErrorCode);
        if (run.Value!.RagPageId is not null)
            return Failure(this, "This run starts from a published page, which is its long-form piece; it writes no article.", StoreFailureCodes.NotFound);

        var outputs = RepurposeOutputs.From(run.Value);
        if (outputs.Article is not { } article) return Failure(this, "The article is not written yet.", StoreFailureCodes.NotFound);
        var document = outputs.Cta is { } cta ? ContentDocumentText.AppendClosingLink(article.Document, cta.Label, cta.TargetUrl) : article.Document;
        var title = string.IsNullOrWhiteSpace(article.Lede.Heading) ? run.Value.SourceTitle ?? "" : article.Lede.Heading;
        return Ok(new ArticleView(title, SectionHtmlRenderer.RenderFragment(document), ContentDocumentText.CountWords(document), outputs.Cta));
    }

    // ----- Drafts -----

    /// <summary>
    /// The workspace's drafts, newest first. Publishing's posts name the draft they were scheduled from (<c>draftId</c>). An approved
    /// draft still waiting for its account whose place has one connected now is looked at again at once, in the background
    /// (<see cref="GeekAPI.Services.ContentCreator.DailyPosts.ApprovedDrafts.WakeConnectedAsync"/>); this answer is not held for it.
    /// </summary>
    [HttpGet("drafts")]
    public async Task<IActionResult> ListDrafts([FromQuery] int? limit, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        var listed = await drafts.ListAsync(workspace!.Id, limit ?? StoreLimits.DefaultListLimit, ct);
        if (listed.IsSuccess) await approvedDrafts.WakeConnectedAsync(workspace.Id, listed.Value!, ct);
        return Answer(this, listed);
    }

    [HttpGet("drafts/{draftId:guid}")]
    public async Task<IActionResult> GetDraft(Guid draftId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await drafts.GetAsync(workspace!.Id, draftId, ct));
    }

    /// <summary>
    /// Creates a manually authored standalone draft outside an AI run, validates copy via UnifiedCopyGuardrail,
    /// stores it as <c>approved</c> (ready to schedule immediately through <c>POST /api/publishing/posts</c>), and notifies live listeners.
    /// </summary>
    [HttpPost("drafts")]
    public async Task<IActionResult> CreateDraft([FromBody] CreateDraftRequest? request, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;
        if (request is null) return Failure(this, "A draft is required.", StoreFailureCodes.InvalidRequest);

        var platform = request.Platform?.Trim().ToLowerInvariant() ?? "";
        var postType = string.IsNullOrWhiteSpace(request.PostType) ? PostTypes.AuthorityPost : request.PostType.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(platform) || !PostPlatforms.All.Contains(platform))
            return Failure(this, $"A place is one of {string.Join(", ", PostPlatforms.All)}.", StoreFailureCodes.InvalidRequest);
        if (!PostTypes.All.Contains(postType))
            return Failure(this, $"A draft's kind is one of {string.Join(", ", PostTypes.All)}.", StoreFailureCodes.InvalidRequest);
        if (!PostTypes.Fits(postType, platform))
            return Failure(this, $"A {postType} is not written for {platform}.", StoreFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(request.BodyText))
            return Failure(this, "Post text is required.", StoreFailureCodes.InvalidRequest);

        Guid? mediaId = request.MediaId;
        IReadOnlyList<Guid>? slideMediaIds = null;
        if (postType == PostTypes.CarouselPdf)
        {
            if (mediaId is null || mediaId == Guid.Empty)
                return Failure(this, "A PDF carousel requires a PDF file on the media server.", StoreFailureCodes.InvalidRequest);
            if (request.SlideMediaIds is { Count: > 0 })
                return Failure(this, "A PDF carousel uses a single PDF file, not slide image ids.", StoreFailureCodes.InvalidRequest);
        }
        else if (postType == PostTypes.CarouselImages)
        {
            if (request.SlideMediaIds is not { Count: >= 2 and <= 10 } slides)
                return Failure(this, "A photo carousel requires between 2 and 10 slide images.", StoreFailureCodes.InvalidRequest);
            if (slides.Any(id => id == Guid.Empty))
                return Failure(this, "Every carousel slide media id must be a non-empty UUID.", StoreFailureCodes.InvalidRequest);
            slideMediaIds = slides;
            mediaId ??= slides[0];
        }
        else if (request.SlideMediaIds is { Count: > 0 })
        {
            return Failure(this, "Only a photo carousel takes slide images.", StoreFailureCodes.InvalidRequest);
        }

        var title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
        var bodyText = request.BodyText.Trim();
        var linkUrl = string.IsNullOrWhiteSpace(request.LinkUrl) ? null : request.LinkUrl.Trim();
        if (PostLinks.Problem(linkUrl) is { } linkProblem)
            return Failure(this, linkProblem, StoreFailureCodes.InvalidRequest);

        JsonElement? renderPreflightJson = null;
        if (!string.IsNullOrWhiteSpace(request.FirstCommentText))
        {
            if (!FirstCommentStatuses.SupportedForPlatform(platform))
                return Failure(this, "First comments are supported on LinkedIn and Facebook posts only.", StoreFailureCodes.InvalidRequest);
            renderPreflightJson = JsonSerializer.SerializeToElement(new { firstCommentText = request.FirstCommentText.Trim() });
        }

        var workspaceId = workspace!.Id;
        var copyValidator = validator ?? new DraftCopyValidator();
        var validated = await copyValidator.ValidateAsync(
            workspaceId,
            platform,
            title,
            bodyText,
            callout: null,
            mediaId,
            carouselSlides: null,
            linkUrl,
            ct);
        if (!validated.IsSuccess)
            return Failure(this, validated.Error, validated.ErrorCode);

        var report = validated.Value!;
        if (!report.Passed)
        {
            var reason = string.Join(" ", report.Violations
                .Where(v => string.Equals(v.Severity, BrandPolicySeverities.Blocker, StringComparison.Ordinal))
                .Select(v => v.Message));
            return BadRequest(new
            {
                error = string.IsNullOrWhiteSpace(reason) ? "Draft copy failed guardrail validation." : reason,
                code = StoreFailureCodes.InvalidRequest,
                violations = report.Violations,
            });
        }

        var created = await drafts.CreateStandaloneAsync(
            workspaceId,
            new CreateStandaloneDraftCommand(
                Platform: platform,
                PostType: postType,
                Title: title,
                BodyText: bodyText,
                MediaId: mediaId,
                Hashtags: request.Hashtags,
                LinkUrl: linkUrl,
                ReviewState: DraftReviewStates.Approved,
                ValidationReport: DraftCopyValidator.ToJson(report),
                ValidationContentHash: report.ContentHash,
                RenderPreflightJson: renderPreflightJson,
                SlideMediaIds: slideMediaIds),
            ct);
        if (!created.IsSuccess)
            return Answer(this, created);

        await notifier.DraftUpdatedAsync(workspaceId, created.Value!.Id, ct);
        return StatusCode(StatusCodes.Status201Created, created.Value);
    }

    /// <summary>
    /// Edits a draft. Re-runs UnifiedCopyGuardrail and enforces deterministic edit-invalidates-approval: editing an approved draft
    /// stores validation_report and hash, reverts review_state to waiting, appends an approval_events audit row, and deletes any linked
    /// un-sent scheduled posts.
    /// </summary>
    [HttpPatch("drafts/{draftId:guid}")]
    public async Task<IActionResult> UpdateDraft(Guid draftId, [FromBody] DraftEdit? edit, CancellationToken ct)
    {
        var (workspace, _, actorId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;
        if (edit is null) return Failure(this, "A draft is required.", StoreFailureCodes.InvalidRequest);
        var workspaceId = workspace!.Id;
        var command = new UpdateDraftCommand(edit.Title, edit.BodyText, edit.CarouselSlides, edit.Hashtags);

        var current = await drafts.GetAsync(workspaceId, draftId, ct);
        if (!current.IsSuccess) return Failure(this, current.Error, current.ErrorCode);
        var draft = current.Value!;
        // A graphic's file is drawn from its words, and an ad's files with its words: an edit that changes them is refused, here and by
        // GeekRepository's own guard.
        var title = string.IsNullOrWhiteSpace(edit.Title) ? null : edit.Title.Trim();
        if (draft.PostType == PostTypes.Graphic && (title != draft.Title || edit.BodyText != draft.BodyText))
            return Failure(this, PostTypes.GraphicWordsAreDrawn, StoreFailureCodes.InvalidRequest);

        Guid? drawn = null;
        Guid? replaced = null;
        if (edit.CarouselSlides is { ValueKind: JsonValueKind.Array } sent)
        {
            if (draft.PostType == PostTypes.CarouselPdf
                && (draft.MediaId is null || draft.CarouselSlides is not { } stored || !JsonElement.DeepEquals(stored, sent)))
            {
                List<CarouselSlide> slides;
                try
                {
                    slides = sent.Deserialize<List<CarouselSlide>>(Web) ?? [];
                }
                catch (JsonException ex)
                {
                    return Failure(this, $"The carousel's slides do not read as slides ({ex.Message}).", StoreFailureCodes.InvalidRequest);
                }

                var deckTitle = title ?? slides.FirstOrDefault()?.Heading ?? "";
                var staged = await carouselPdfs.StageAsync(workspaceId, draft.RunId, deckTitle, slides, ct);
                if (!staged.IsSuccess) return Failure(this, staged.Error, staged.ErrorCode);
                (drawn, replaced) = (staged.Value, draft.MediaId);
                command = command with { PdfMediaId = drawn };
            }
        }

        var copyValidator = validator ?? new DraftCopyValidator();
        var validated = await copyValidator.ValidateAsync(
            workspaceId,
            draft.Platform,
            title,
            edit.BodyText,
            draft.Callout,
            drawn ?? draft.MediaId,
            edit.CarouselSlides ?? draft.CarouselSlides,
            draft.LinkUrl,
            ct);
        if (!validated.IsSuccess)
        {
            if (drawn is { } failedPdf) await carouselPdfs.AbandonAsync(workspaceId, failedPdf, CancellationToken.None);
            return Failure(this, validated.Error, validated.ErrorCode);
        }

        var report = validated.Value!;
        command = command with
        {
            ValidationReport = DraftCopyValidator.ToJson(report),
            ValidationContentHash = report.ContentHash,
            ActorUserId = actorId,
            ActorLabel = ActorDisplayName(User, actorId),
        };

        Result<AgentRunDraft> updated;
        IReadOnlyList<Guid> removedPostIds = [];
        try
        {
            var audited = await drafts.UpdateWithAuditAsync(workspaceId, draftId, command, ct);
            if (audited is not null)
            {
                updated = audited.IsSuccess
                    ? Result<AgentRunDraft>.Success(audited.Value!.Draft)
                    : Result<AgentRunDraft>.Failure(audited.Error, audited.ErrorCode);
                if (audited.IsSuccess)
                {
                    removedPostIds = audited.Value!.RemovedPostIds is { Count: > 0 } many
                        ? many
                        : audited.Value.RemovedPostId is { } single ? [single] : [];
                }
            }
            else
            {
                updated = await drafts.UpdateAsync(workspaceId, draftId, command, ct);
            }
        }
        catch (NotImplementedException)
        {
            updated = await drafts.UpdateAsync(workspaceId, draftId, command, ct);
        }
        catch (NotSupportedException)
        {
            updated = await drafts.UpdateAsync(workspaceId, draftId, command, ct);
        }
        catch (Exception)
        {
            if (drawn is { } begun) await carouselPdfs.AbandonAsync(workspaceId, begun, CancellationToken.None);
            throw;
        }

        if (!updated.IsSuccess)
        {
            if (drawn is { } unnamed) await carouselPdfs.AbandonAsync(workspaceId, unnamed, CancellationToken.None);
            return Answer(this, updated);
        }

        foreach (var removedPostId in removedPostIds)
        {
            publishSchedule?.Forget(removedPostId);
            if (postNotifier is not null)
                await postNotifier.PostRemovedAsync(workspaceId, removedPostId, CancellationToken.None);
        }

        await notifier.DraftUpdatedAsync(workspaceId, draftId, ct);
        if (drawn is { } made)
        {
            await notifier.MediaMadeAsync(workspaceId, made, MediaFileKinds.Pdf, MediaOrigins.Ai, ct);
            if (replaced is { } old) await staging.ClearIfDoneAsync(workspaceId, old, ct);
        }

        return Answer(this, updated);
    }

    /// <summary>
    /// Updates a carousel draft's structured <see cref="CarouselBlueprint"/>, re-runs UnifiedCopyGuardrail,
    /// CarouselBlueprintLimits, and UnifiedCarouselRenderer (staging refreshed PDF or Instagram JPEG slides),
    /// invalidates prior approval per the edit-invalidates-approval invariant, and pushes SignalR DraftUpdated.
    /// </summary>
    [HttpPost("drafts/{draftId:guid}/carousel/edit")]
    public async Task<IActionResult> EditCarousel(Guid draftId, [FromBody] CarouselEditRequest? request, CancellationToken ct)
    {
        var (workspace, _, actorId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;
        if (request is null || request.Blueprint is null)
            return Failure(this, "A carousel blueprint is required.", StoreFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(request.BodyText))
            return Failure(this, "A carousel caption is required.", StoreFailureCodes.InvalidRequest);

        var workspaceId = workspace!.Id;
        var current = await drafts.GetAsync(workspaceId, draftId, ct);
        if (!current.IsSuccess) return Failure(this, current.Error, current.ErrorCode);
        var draft = current.Value!;
        if (!PostTypes.IsCarousel(draft.PostType))
            return Failure(this, "Only carousel drafts can be edited through this route.", StoreFailureCodes.InvalidRequest);

        var title = string.IsNullOrWhiteSpace(request.Title)
            ? (string.IsNullOrWhiteSpace(request.Blueprint.Title) ? null : request.Blueprint.Title.Trim())
            : request.Title.Trim();
        var blueprint = request.Blueprint with { Title = title ?? request.Blueprint.Title };
        var legacySlides = blueprint.ToLegacySlidesJsonElement();

        var copyValidator = validator ?? new DraftCopyValidator();
        var validated = await copyValidator.ValidateAsync(
            workspaceId,
            draft.Platform,
            title,
            request.BodyText,
            draft.Callout,
            draft.MediaId,
            legacySlides,
            draft.LinkUrl,
            ct);
        if (!validated.IsSuccess)
            return Failure(this, validated.Error, validated.ErrorCode);

        var copyReport = validated.Value!;
        if (!copyReport.Passed)
        {
            var reason = string.Join(" ", copyReport.Violations.Where(v => v.Severity == BrandPolicySeverities.Blocker).Select(v => v.Message));
            return BadRequest(new
            {
                error = string.IsNullOrWhiteSpace(reason) ? "Carousel copy failed guardrail validation." : reason,
                code = StoreFailureCodes.InvalidRequest,
                violations = copyReport.Violations,
            });
        }

        var renderer = carouselRenderer ?? new UnifiedCarouselRenderer(drawnMedia);
        var rendered = await renderer.RenderAndStageAsync(workspaceId, draft.RunId, draft.Platform, draft.PostType, blueprint, ct);
        if (!rendered.IsSuccess)
            return Failure(this, rendered.Error, rendered.ErrorCode);

        var staged = rendered.Value!;
        var replaced = draft.MediaId;
        var command = new UpdateDraftCommand(
            Title: title,
            BodyText: request.BodyText,
            CarouselSlides: legacySlides,
            Hashtags: request.Hashtags,
            PdfMediaId: staged.PrimaryMediaId,
            ValidationReport: DraftCopyValidator.ToJson(copyReport),
            ValidationContentHash: copyReport.ContentHash,
            ActorUserId: actorId,
            ActorLabel: ActorDisplayName(User, actorId),
            CarouselSpecJson: blueprint.ToSpecJsonElement(),
            RenderPreflightJson: UnifiedCarouselRenderer.ToPreflightJson(staged.Preflight));

        Result<AgentRunDraft> updated;
        IReadOnlyList<Guid> removedPostIds = [];
        try
        {
            var audited = await drafts.UpdateWithAuditAsync(workspaceId, draftId, command, ct);
            if (audited is not null)
            {
                updated = audited.IsSuccess
                    ? Result<AgentRunDraft>.Success(audited.Value!.Draft)
                    : Result<AgentRunDraft>.Failure(audited.Error, audited.ErrorCode);
                if (audited.IsSuccess)
                {
                    removedPostIds = audited.Value!.RemovedPostIds is { Count: > 0 } many
                        ? many
                        : audited.Value.RemovedPostId is { } single ? [single] : [];
                }
            }
            else
            {
                updated = await drafts.UpdateAsync(workspaceId, draftId, command, ct);
            }
        }
        catch (NotImplementedException)
        {
            updated = await drafts.UpdateAsync(workspaceId, draftId, command, ct);
        }
        catch (NotSupportedException)
        {
            updated = await drafts.UpdateAsync(workspaceId, draftId, command, ct);
        }
        catch (Exception)
        {
            await renderer.AbandonStagedAsync(workspaceId, staged, CancellationToken.None);
            throw;
        }

        if (!updated.IsSuccess)
        {
            await renderer.AbandonStagedAsync(workspaceId, staged, CancellationToken.None);
            return Answer(this, updated);
        }

        foreach (var removedPostId in removedPostIds)
        {
            publishSchedule?.Forget(removedPostId);
            if (postNotifier is not null)
                await postNotifier.PostRemovedAsync(workspaceId, removedPostId, CancellationToken.None);
        }

        await notifier.DraftUpdatedAsync(workspaceId, draftId, ct);
        var madeKind = draft.PostType == PostTypes.CarouselImages ? MediaFileKinds.Image : MediaFileKinds.Pdf;
        await notifier.MediaMadeAsync(workspaceId, staged.PrimaryMediaId, madeKind, MediaOrigins.Ai, ct);
        if (replaced is { } oldMedia && oldMedia != staged.PrimaryMediaId)
            await staging.ClearIfDoneAsync(workspaceId, oldMedia, ct);

        return Ok(new CarouselEditView(updated.Value!, staged.Preflight, staged.SlideMediaIds));
    }

    /// <summary>
    /// Returns one rendered JPEG slide image for a <c>carousel_images</c> draft from its preflight staged slide IDs.
    /// </summary>
    [HttpGet("drafts/{draftId:guid}/carousel/slides/{slideIndex:int}")]
    public async Task<IActionResult> CarouselSlideImage(Guid draftId, int slideIndex, CancellationToken ct)
    {
        if (slideIndex < 0)
            return Failure(this, "Slide index must be zero or greater.", StoreFailureCodes.InvalidRequest);
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        var draft = await drafts.GetAsync(workspace!.Id, draftId, ct);
        if (!draft.IsSuccess) return Failure(this, draft.Error, draft.ErrorCode);
        if (!PostTypes.IsCarousel(draft.Value!.PostType))
            return Failure(this, "That draft is not a carousel.", StoreFailureCodes.InvalidRequest);

        Guid? slideMediaId = null;
        if (draft.Value.SlideMediaIds is { Count: > 0 } storedSlides && slideIndex < storedSlides.Count)
        {
            slideMediaId = storedSlides[slideIndex];
        }
        else if (draft.Value.RenderPreflightJson is { ValueKind: JsonValueKind.Object } preflight
            && preflight.TryGetProperty("stagedSlideMediaIds", out var ids)
            && ids.ValueKind == JsonValueKind.Array
            && slideIndex < ids.GetArrayLength()
            && ids[slideIndex].TryGetGuid(out var stagedId))
        {
            slideMediaId = stagedId;
        }
        else if (slideIndex == 0 && draft.Value.PostType == PostTypes.CarouselImages && draft.Value.MediaId is { } coverId)
        {
            slideMediaId = coverId;
        }

        if (slideMediaId is null)
            return Failure(this, $"Carousel slide {slideIndex + 1} has not been rendered yet.", StoreFailureCodes.NotFound);

        var jpeg = await drawnMedia.ReadAsync(workspace.Id, slideMediaId.Value, MediaFileKinds.Image, ct);
        if (!jpeg.IsSuccess) return Failure(this, $"Carousel slide could not be read from the media server: {jpeg.Error}", jpeg.ErrorCode);
        return File(jpeg.Value!, UnifiedCarouselRenderer.JpegContentType, $"carousel-{draftId:N}-slide-{slideIndex + 1}.jpg");
    }

    /// <summary>
    /// Deletes a draft and answers it as it was. 409 while a post from it is scheduled or being sent; its sent and failed posts stay.
    /// Then the staging rule runs for the draft's file; its outcome never changes this answer.
    /// </summary>
    [HttpDelete("drafts/{draftId:guid}")]
    public async Task<IActionResult> DeleteDraft(Guid draftId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.DeleteDrafts, ct);
        if (refusal is not null) return refusal;
        var deleted = await drafts.DeleteAsync(workspace!.Id, draftId, ct);
        if (deleted.IsSuccess)
        {
            await notifier.DraftRemovedAsync(workspace.Id, draftId, ct);
            await staging.ClearIfDoneAsync(workspace.Id, [deleted.Value!.MediaId, deleted.Value.PictureMediaId], ct);
        }

        return Answer(this, deleted);
    }

    /// <summary>
    /// A carousel draft's PDF: the file its draft names, as the media server holds it, the very bytes its post will send. Nothing is
    /// drawn here. 400 for a draft that is not a carousel; 404 for a carousel with no PDF (one written before PDFs were staged: editing
    /// its slides draws one) or whose PDF is no longer on the media server; a server that cannot be reached is answered as such.
    /// </summary>
    [HttpGet("drafts/{draftId:guid}/carousel.pdf")]
    public async Task<IActionResult> CarouselPdf(Guid draftId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        var draft = await drafts.GetAsync(workspace!.Id, draftId, ct);
        if (!draft.IsSuccess) return Failure(this, draft.Error, draft.ErrorCode);
        if (draft.Value!.PostType != PostTypes.CarouselPdf) return Failure(this, "That draft is not a carousel.", StoreFailureCodes.InvalidRequest);
        if (draft.Value.MediaId is not { } mediaId)
            return Failure(this, "This carousel has no PDF on the media server. Edit its slides to draw one.", StoreFailureCodes.NotFound);

        var pdf = await carouselPdfs.ReadAsync(workspace.Id, mediaId, ct);
        if (!pdf.IsSuccess) return Failure(this, $"The carousel's PDF could not be read from the media server: {pdf.Error}", pdf.ErrorCode);
        return File(pdf.Value!, CarouselPdfs.ContentType, $"carousel-{draftId:N}.pdf");
    }

    /// <summary>
    /// A graphic draft's file: the JPEG its draft names (one size of one graphic, for a social place or an ad), as the media server holds
    /// it, the very bytes its post will send. Nothing is drawn here. 400 for a draft that is not a graphic; 404 for a file no longer on the
    /// media server; a server that cannot be reached is answered as such.
    /// </summary>
    [HttpGet("drafts/{draftId:guid}/graphic.jpg")]
    public async Task<IActionResult> GraphicJpeg(Guid draftId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        var draft = await drafts.GetAsync(workspace!.Id, draftId, ct);
        if (!draft.IsSuccess) return Failure(this, draft.Error, draft.ErrorCode);
        Guid? resolvedMediaId = draft.Value!.PostType switch
        {
            PostTypes.Graphic => draft.Value.MediaId,
            PostTypes.CarouselImages => draft.Value.SlideMediaIds is { Count: > 0 } slides ? slides[0] : draft.Value.MediaId,
            _ => null,
        };
        if (draft.Value.PostType is not (PostTypes.Graphic or PostTypes.CarouselImages))
            return Failure(this, "That draft is not a graphic.", StoreFailureCodes.InvalidRequest);
        if (resolvedMediaId is not { } mediaId)
            return Failure(this, "This draft names no image file on the media server.", StoreFailureCodes.NotFound);

        var jpeg = await drawnMedia.ReadAsync(workspace.Id, mediaId, MediaFileKinds.Image, ct);
        if (!jpeg.IsSuccess) return Failure(this, $"The graphic could not be read from the media server: {jpeg.Error}", jpeg.ErrorCode);
        return File(jpeg.Value!, RunGraphics.ContentType, $"graphic-{draftId:N}.jpg");
    }

    // ----- CTA library -----

    [HttpGet("ctas")]
    public async Task<IActionResult> ListCtas([FromQuery] bool activeOnly, [FromQuery] int? limit, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await ctas.ListAsync(workspace!.Id, activeOnly, limit ?? StoreLimits.MaxListLimit, ct));
    }

    [HttpGet("ctas/{ctaId:guid}")]
    public async Task<IActionResult> GetCta(Guid ctaId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await ctas.GetAsync(workspace!.Id, ctaId, ct));
    }

    [HttpPost("ctas")]
    public async Task<IActionResult> CreateCta([FromBody] SaveCtaCommand? command, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;
        return command is null ? Failure(this, "A CTA is required.", StoreFailureCodes.InvalidRequest) : Answer(this, await ctas.CreateAsync(workspace!.Id, command, ct));
    }

    [HttpPut("ctas/{ctaId:guid}")]
    public async Task<IActionResult> UpdateCta(Guid ctaId, [FromBody] SaveCtaCommand? command, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;
        return command is null ? Failure(this, "A CTA is required.", StoreFailureCodes.InvalidRequest) : Answer(this, await ctas.UpdateAsync(workspace!.Id, ctaId, command, ct));
    }

    [HttpDelete("ctas/{ctaId:guid}")]
    public async Task<IActionResult> DeleteCta(Guid ctaId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await ctas.DeleteAsync(workspace!.Id, ctaId, ct));
    }
}

/// <summary>
/// The RAG owner's Content Creator projects, to start a run from (api/geek-content-creator/rag-projects). 403 for every other workspace.
/// The project reads are Content Creator's own and raise on a store fault, which <see cref="StoreFailureIsSaidAttribute"/> answers 503.
/// </summary>
[ApiController]
[Route("api/geek-content-creator/rag-projects")]
[Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
[StoreFailureIsSaid]
public sealed class MultiAgentRagProjectsController(
    IWorkspaceStore workspaces,
    RepurposingRagAccess rag,
    IGccOwnProjectRepository ownProjects,
    HttpGccRepository projects,
    IContentPageAddress addresses) : ControllerBase
{
    /// <summary>One of the project's long-form pages a run may start from or link its short pieces to.</summary>
    /// <param name="Address">
    /// Where the page is published, as the crawl of the person's site holds it, found as a run's start finds it; null when the crawl holds
    /// no one page that is it.
    /// </param>
    /// <param name="NoAddress">Why it has no address, in the words a start from it (or linking to it) is refused with; null when it has one.</param>
    /// <param name="CrawledAt">
    /// When the crawl of the site its address was looked for in was made (the newest finished one, Step 2b), so the Post page can say
    /// which crawl it read; null when it could not be read.
    /// </param>
    public sealed record RagPageView(Guid Id, string Type, string Name, DateTime WrittenAt, string? Address, string? NoAddress, DateTimeOffset? CrawledAt = null);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var (owner, refusal) = await RagOwnerAsync(ct);
        if (refusal is not null) return refusal;
        return Ok(new { projects = await ownProjects.ListAsync(rag.ViewerOf(owner), ct) });
    }

    /// <summary>
    /// The project and its Content Creator brief, read-only, for the run screens' Project and Brief columns (<see cref="ProjectBriefView"/>):
    /// its site, partners and competitors; each brief field by its label on Content Creator's form; and the unfinished fields a run from
    /// it would be refused for, by the rule the start refuses it by.
    /// </summary>
    [HttpGet("{projectId:guid}")]
    public async Task<IActionResult> Get(Guid projectId, CancellationToken ct)
    {
        var (owner, refusal) = await RagOwnerAsync(ct);
        if (refusal is not null) return refusal;
        return await ownProjects.GetAsync(projectId, rag.ViewerOf(owner), ct) is { } project
            ? Ok(ProjectBrief.ViewOf(project))
            : Failure(this, "That project is not one of yours.", StoreFailureCodes.NotFound);
    }

    /// <summary>
    /// The project's long-form pages a run may start from or link its short pieces to, each with its address (<see cref="RagPageView"/>),
    /// found one page at a time as a run's start finds it (<see cref="IContentPageAddress"/>), so New run shows the address a run would
    /// use and says, before a start is refused, why a page has none. A lookup that fails fails the whole answer with its own error and
    /// code: no page is answered without its address, and none is left out.
    /// </summary>
    /// <summary>
    /// The pages of the project's site from its newest finished crawl, whatever started it (Step 2c; Jeff, 8 Dec 2026): the crawl, when
    /// it was made, and each page's id in it, title, address and section, to start a batch from (sitePageId and siteRunId).
    /// </summary>
    [HttpGet("{projectId:guid}/site-pages")]
    public async Task<IActionResult> SitePagesOf(Guid projectId, [FromServices] SitePages sitePages, CancellationToken ct)
    {
        var (owner, refusal) = await RagOwnerAsync(ct);
        if (refusal is not null) return refusal;
        var listed = await sitePages.ListAsync(rag.ViewerOf(owner), projectId, ct);
        if (!listed.IsSuccess)
            return Failure(this, RepurposeWorkflowStarter.AddressFailure(listed.Error), RepurposeWorkflowStarter.AddressFailureCode(listed.ErrorCode));
        return Ok(new { runId = listed.Value!.RunId, crawledAt = listed.Value.CrawledAt, previousCrawledAt = listed.Value.PreviousCrawledAt, pages = listed.Value.Pages });
    }

    [HttpGet("{projectId:guid}/pages")]
    public async Task<IActionResult> Pages(Guid projectId, CancellationToken ct)
    {
        var (owner, refusal) = await RagOwnerAsync(ct);
        if (refusal is not null) return refusal;
        var viewer = rag.ViewerOf(owner);
        if (await ownProjects.GetAsync(projectId, viewer, ct) is null)
            return Failure(this, "That project is not one of yours.", StoreFailureCodes.NotFound);

        var listed = (await projects.ListProjectArtifactsAsync(projectId, ct))
            .Where(RepurposeWorkflowStarter.IsLongFormPage)
            .OrderBy(page => page.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var pages = new List<RagPageView>(listed.Count);
        // Read once: when the crawl the pages are looked for in was made.
        var crawledAt = listed.Count == 0 ? null : await addresses.CrawledAtAsync(viewer, projectId, ct);
        foreach (var page in listed)
        {
            var address = await addresses.OfAsync(viewer, projectId, page.Id, ct);
            if (!address.IsSuccess)
            {
                return Failure(this, RepurposeWorkflowStarter.AddressFailure(address.Error),
                    RepurposeWorkflowStarter.AddressFailureCode(address.ErrorCode));
            }

            pages.Add(new RagPageView(page.Id, page.Type, page.Name, page.LatestVersionAtUtc ?? page.CreatedAtUtc, address.Value,
                address.Value is null ? RepurposeWorkflowStarter.NoAddress(page.Name, crawledAt) : null, crawledAt));
        }

        return Ok(new { pages });
    }

    /// <summary>The signed-in person, when their workspace may use the RAG library: the RAG owner's, or the demo account's.</summary>
    private async Task<(Guid Owner, IActionResult? Refusal)> RagOwnerAsync(CancellationToken ct)
    {
        var (workspace, owner, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return (owner, refusal);
        if (!rag.Allows(owner) && !workspace!.Demo)
            return (owner, Failure(this, "The RAG library is not available to this workspace.", StoreFailureCodes.Forbidden));
        return (owner, null);
    }
}

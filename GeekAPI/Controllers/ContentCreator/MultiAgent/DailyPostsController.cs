using GeekAPI.Services.Publishing;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Social;
using GeekAPI.Services.ContentCreator.DailyPosts;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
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
/// The daily posts, for the operator (GeekOAuth's operator role, <see cref="RepurposingRagAccess"/>): approving a draft in the Planner
/// (which schedules it), moving one to another time on its calendar, the workspace's daily plan, and asking for a day to be written now.
/// The posts are written from the RAG library, which only the operator may use, so every route here asks for the role.
/// </summary>
[ApiController]
[Route("api/geek-content-creator")]
[Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
[StoreFailureIsSaid]
public sealed class DailyPostsController(
    IWorkspaceStore workspaces,
    RepurposingRagAccess rag,
    IDailyDraftStore daily,
    IDailyPostPlanStore plans,
    IGccOwnProjectRepository ownProjects,
    IAgentRunNotifier notifier,
    DailyPostQueue queue,
    ApprovedDrafts approvedDrafts,
    MovedDrafts movedDrafts,
    EditedDrafts editedDrafts,
    IWorkspaceMemberStore? members = null) : ControllerBase
{
    /// <summary>The time a draft is moved to: an instant with its offset on a whole minute, such as 2026-12-11T17:30:00Z.</summary>
    public sealed record RescheduleRequest(DateTimeOffset? PlannedAt);

    /// <summary>
    /// Jeff approves a draft in the Planner's modal, and approving is scheduling (9 Dec 2026): a daily or campaign draft is scheduled on
    /// its place's connected account for its slot, waits for its account, or is missed when its slot has passed
    /// (<see cref="ApprovedDrafts"/>). Answers the draft as it then stands. Approving it again schedules nothing twice.
    /// </summary>
    [HttpPost("drafts/{draftId:guid}/approve")]
    public async Task<IActionResult> Approve(Guid draftId, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        var (_, _, _, permRefusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ApproveOrRequestChanges, ct);
        if (permRefusal is not null) return permRefusal;
        var approved = await daily.ApproveAsync(workspace!.Id, draftId, ct);
        if (!approved.IsSuccess) return Answer(this, approved);
        await notifier.DraftUpdatedAsync(workspace.Id, draftId, ct);
        var settled = await approvedDrafts.ScheduleAsync(workspace.Id, [approved.Value!], ct);
        return Ok(settled[0]);
    }

    /// <summary>
    /// Jeff approves every daily and campaign draft waiting for approval and planned for a day from <c>from</c> to <c>to</c> (the
    /// Planner's "Approve this day" and "Approve this week"), in one write, and each is then scheduled as one approved alone is
    /// (<see cref="ApprovedDrafts"/>). A draft being rewritten, stopped or already approved is left as it is. Answers the drafts approved,
    /// each as it then stands.
    /// </summary>
    [HttpPost("drafts/approve-range")]
    public async Task<IActionResult> ApproveRange([FromBody] ApproveDraftsCommand? command, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        var (_, _, _, permRefusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ApproveOrRequestChanges, ct);
        if (permRefusal is not null) return permRefusal;
        if (CampaignLimits.Problem(command) is { } problem) return Failure(this, problem, StoreFailureCodes.InvalidRequest);
        var approved = await daily.ApproveRangeAsync(workspace!.Id, command!, ct);
        if (!approved.IsSuccess) return Answer(this, approved);
        foreach (var draft in approved.Value!) await notifier.DraftUpdatedAsync(workspace.Id, draft.Id, ct);
        return Ok(await approvedDrafts.ScheduleAsync(workspace.Id, approved.Value!, ct));
    }

    /// <summary>
    /// Jeff drags a daily or campaign draft to another time on the Planner's calendar (10 Dec 2026): its day (in New York) and its time
    /// change, to any whole minute ahead, and when it is scheduled its post moves to the same instant in the same write, so it goes out
    /// once, at the new time (<see cref="MovedDrafts"/>). An approved draft not yet scheduled is scheduled again for its new time, as
    /// approving does. A draft that never published and cannot where it stands (stopped, missed, refused by the schedule, or its time
    /// passed) is revived: it comes back waiting for approval at its new time, and a post of it that could still go out is deleted in the
    /// same write. The draft and its post are announced. Answers the draft as it then stands. 400 for a time that has passed, is under a
    /// minute away or is not a whole minute, and for a draft that is not a daily or campaign draft; 409 for a draft being rewritten or
    /// being scheduled, one whose post is being sent, sent, or failed in a way whose cause must be fixed, a slot another draft holds, and a
    /// day the daily plan is writing at that moment.
    /// </summary>
    [HttpPost("drafts/{draftId:guid}/reschedule")]
    public async Task<IActionResult> Reschedule(Guid draftId, [FromBody] RescheduleRequest? request, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        if (request?.PlannedAt is not { } plannedAt)
            return Failure(this, "A draft is moved to a time: plannedAt, an instant such as 2026-12-11T17:30:00Z.", StoreFailureCodes.InvalidRequest);
        return Answer(this, await movedDrafts.MoveAsync(workspace!.Id, draftId, plannedAt, ct));
    }

    /// <summary>
    /// Jeff edits a daily or campaign draft in the Planner (10 Dec 2026): <c>{ "bodyText", "headline", "callout" }</c>, each optional,
    /// one left out kept as it is (<see cref="EditedDrafts"/>). The words are held to the copy rules their writer is held to; a new headline
    /// or callout draws the graphic again (a new <c>mediaId</c>). The draft keeps its time, its review and its approval, and its scheduled
    /// post takes the new words and graphic in the same write. Answers the draft as it then stands. 400 for words that break a rule (each
    /// named) or an empty edit; 404; 409 for a draft being rewritten, stopped or being scheduled, one changed while it was being edited, and
    /// one whose post is being sent, sent, failed or prepared; 503 when the new graphic could not be drawn and put on the media server.
    /// </summary>
    [HttpPost("drafts/{draftId:guid}/edit")]
    public async Task<IActionResult> Edit(Guid draftId, [FromBody] DraftEditRequest? request, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(this, await editedDrafts.EditAsync(workspace!.Id, draftId, request, ct));
    }

    [HttpGet("daily-posts/plans")]
    public async Task<IActionResult> Plans(CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(this, await plans.ListAsync(workspace!.Id, ct));
    }

    /// <summary>Saves the workspace's daily plan; its project must be one of the operator's and list the partner.</summary>
    [HttpPut("daily-posts/plans")]
    public async Task<IActionResult> SavePlan([FromBody] SaveDailyPostPlanCommand? command, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        if (DailyPostPlanLimits.Problem(command) is { } problem) return Failure(this, problem, StoreFailureCodes.InvalidRequest);
        var viewer = RepurposingRagAccess.ViewerOf(workspace!.OwnerUserId, isOperator: true);
        if (await DailyPostPlanning.PartnerRefusalAsync(ownProjects, viewer, command!.ProjectId, command.PartnerUrl, ct) is { } notListed)
            return Failure(this, notListed, StoreFailureCodes.InvalidRequest);
        var saved = await plans.SaveAsync(workspace.Id, command, ct);
        if (saved.IsSuccess) queue.Wake();
        return Answer(this, saved);
    }

    /// <summary>The plan's partner rotation: the day it starts and its partners in order.</summary>
    [HttpGet("daily-posts/plans/{planId:guid}/rotation")]
    public async Task<IActionResult> Rotation(Guid planId, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(this, await plans.GetRotationAsync(workspace!.Id, planId, ct));
    }

    /// <summary>
    /// Saves the plan's partner rotation whole. A partner named without a project is grounded on the operator's project that lists its
    /// site (the plan's own when several do); one that no project lists is kept, and its days fail naming why.
    /// </summary>
    [HttpPut("daily-posts/plans/{planId:guid}/rotation")]
    public async Task<IActionResult> SaveRotation(Guid planId, [FromBody] SaveDailyPostRotationCommand? command, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        var listed = await plans.ListAsync(workspace!.Id, ct);
        if (!listed.IsSuccess) return Failure(this, listed.Error, listed.ErrorCode);
        if (listed.Value!.FirstOrDefault(p => p.Id == planId) is not { } plan) return Failure(this, "That daily plan is not one of yours.", StoreFailureCodes.NotFound);
        var viewer = RepurposingRagAccess.ViewerOf(workspace.OwnerUserId, isOperator: true);
        var (resolved, problem, code) = await DailyPostPlanning.ResolveRotationAsync(ownProjects, viewer, plan, command, ct);
        if (problem is not null) return Failure(this, problem, code!);
        return Answer(this, await plans.SaveRotationAsync(workspace.Id, planId, resolved!, ct));
    }

    /// <summary>Writes a day of the plan now, again if it was written before. 202: the day ends ready or failed on the plan.</summary>
    [HttpPost("daily-posts/plans/{planId:guid}/days/{day}")]
    public async Task<IActionResult> WriteDay(Guid planId, string day, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", out var date)) return Failure(this, "A day is written as yyyy-MM-dd.", StoreFailureCodes.InvalidRequest);
        var listed = await plans.ListAsync(workspace!.Id, ct);
        if (!listed.IsSuccess) return Failure(this, listed.Error, listed.ErrorCode);
        if (!listed.Value!.Any(p => p.Id == planId)) return Failure(this, "That daily plan is not one of yours.", StoreFailureCodes.NotFound);
        queue.Ask(new DailyPostRequest(planId, date, Again: true));
        return Accepted(new { planId, day = date, kind = DailyPostKinds.On(date) });
    }

    private Task<(Workspace? Workspace, IActionResult? Refusal)> OperatorAsync(CancellationToken ct) =>
        OperatorWithPermissionAsync(WorkspacePermission.ViewRunsAndDrafts, ct);

    private async Task<(Workspace? Workspace, IActionResult? Refusal)> OperatorWithPermissionAsync(WorkspacePermission permission, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, permission, ct);
        if (refusal is not null) return (null, refusal);
        return rag.Allows(userId) || rag.Allows(workspace!.OwnerUserId)
            ? (workspace, null)
            : (null, Failure(this, "The daily posts are the operator's alone.", StoreFailureCodes.Forbidden));
    }
}

/// <summary>
/// The daily posts behind the internal key (ApiKeyMiddleware's <c>/api/{x}/internal/*</c> convention, as <c>GccInternalController</c>),
/// never a browser session: they act for the operator's workspace (<see cref="IOperatorWorkspaces"/>), for operations run outside the
/// app. A plan is saved for the operator's project that lists the partner, found by reading the operator's projects; none, or more than
/// one, is refused rather than guessed. The reads answer the same drafts the Planner reads.
/// </summary>
[ApiController]
[Route("api/geek-content-creator/internal/daily-posts")]
[StoreFailureIsSaid]
public sealed partial class DailyPostsInternalController(
    IOperatorWorkspaces operators,
    IDailyPostPlanStore plans,
    IAgentRunDraftStore drafts,
    IGccOwnProjectRepository ownProjects,
    DrawnMedia drawn,
    DailyPostQueue queue,
    DailyPostDays days,
    IDailyDraftStore daily,
    IAgentRunNotifier notifier,
    DailyPostWriter writer,
    ILogger<DailyPostsInternalController> logger) : ControllerBase
{
    /// <summary>The partner's landing page a waiting daily draft's caption is to name.</summary>
    public sealed record LandingRequest(string? Url);
    /// <summary>
    /// A plan as an internal caller saves it: the partner's address, and optionally the project, hour, zone, switch, mascot and landing page.
    /// A field left out keeps the saved plan's value (or the default, for a new plan); an empty <see cref="LandingUrl"/> takes the landing
    /// page away.
    /// </summary>
    public sealed record PlanRequest(
        string? PartnerUrl, Guid? ProjectId = null, short? Hour = null, string? TimeZone = null, bool? Enabled = null, Guid? MascotMediaId = null,
        string? LandingUrl = null);

    [HttpGet("plans")]
    public async Task<IActionResult> Plans(CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(this, await plans.ListAsync(workspace!.Id, ct));
    }

    [HttpPut("plans")]
    public async Task<IActionResult> SavePlan([FromBody] PlanRequest? request, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        if (string.IsNullOrWhiteSpace(request?.PartnerUrl)) return Failure(this, "A plan names its partner's address.", StoreFailureCodes.InvalidRequest);
        var viewer = RepurposingRagAccess.ViewerOf(workspace!.OwnerUserId, isOperator: true);

        Guid projectId;
        if (request.ProjectId is { } chosen) projectId = chosen;
        else
        {
            var found = await DailyPostPlanning.ProjectsListingAsync(ownProjects, viewer, request.PartnerUrl, ct);
            if (found.Count == 0)
                return Failure(this, $"No project of the operator lists {request.PartnerUrl} as a partner, so no plan was saved.", StoreFailureCodes.NotFound);
            if (found.Count > 1)
                return Failure(this,
                    $"{found.Count} projects of the operator list {request.PartnerUrl} as a partner ({string.Join("; ", found.Select(p => $"{p.Name} {p.Id}"))}). Name one with projectId.",
                    StoreFailureCodes.Conflict);
            projectId = found[0].Id;
        }

        // The saved plan for this project and partner, whose values stand for every field the request leaves out: a plan is written whole.
        var partnerUrl = request.PartnerUrl.Trim();
        var listed = await plans.ListAsync(workspace.Id, ct);
        if (!listed.IsSuccess) return Failure(this, listed.Error, listed.ErrorCode);
        var existing = listed.Value!.FirstOrDefault(p => p.ProjectId == projectId && p.PartnerUrl == partnerUrl);
        var landingUrl = request.LandingUrl is { } asked ? (string.IsNullOrWhiteSpace(asked) ? null : asked.Trim()) : existing?.LandingUrl;
        var command = new SaveDailyPostPlanCommand(projectId, partnerUrl, request.Enabled ?? existing?.Enabled ?? true,
            request.Hour ?? existing?.Hour ?? 7, request.TimeZone ?? existing?.TimeZone ?? "America/New_York",
            request.MascotMediaId ?? existing?.MascotMediaId, landingUrl);
        if (DailyPostPlanLimits.Problem(command) is { } problem) return Failure(this, problem, StoreFailureCodes.InvalidRequest);
        if (await DailyPostPlanning.PartnerRefusalAsync(ownProjects, viewer, projectId, command.PartnerUrl, ct) is { } notListed)
            return Failure(this, notListed, StoreFailureCodes.InvalidRequest);

        var saved = await plans.SaveAsync(workspace.Id, command, ct);
        if (saved.IsSuccess)
        {
            LogPlanSaved(Caller, saved.Value!.Id, projectId);
            queue.Wake();
        }

        return Answer(this, saved);
    }

    /// <summary>
    /// The plan's partner rotation, with whether each partner's posts can be grounded: the operator's project that lists its site and
    /// that site's indexed crawl, found as a day's writing finds them (nothing is searched or crawled), or why not. And the first turn:
    /// each day from the start, its kind and its partner.
    /// </summary>
    [HttpGet("plans/{planId:guid}/rotation")]
    public async Task<IActionResult> Rotation(Guid planId, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        var listed = await plans.ListAsync(workspace!.Id, ct);
        if (!listed.IsSuccess) return Failure(this, listed.Error, listed.ErrorCode);
        if (listed.Value!.FirstOrDefault(p => p.Id == planId) is not { } plan) return Failure(this, "That daily plan is not the operator's.", StoreFailureCodes.NotFound);
        var rotation = await plans.GetRotationAsync(workspace.Id, planId, ct);
        if (!rotation.IsSuccess) return Failure(this, rotation.Error, rotation.ErrorCode);

        var partners = new List<object>();
        foreach (var partner in rotation.Value!.Partners)
        {
            var dayPartner = DailyPostRotationDays.Of(plan, partner);
            string grounding;
            Guid? crawlRunId = null;
            string? projectName = null;
            try
            {
                var (run, name) = await writer.PartnerCrawlAsync(workspace, dayPartner, ct);
                (grounding, crawlRunId, projectName) = ("ready", run.RunId, name);
            }
            catch (DailyPostRefusal ex)
            {
                grounding = ex.Message;
            }

            partners.Add(new
            {
                partner.Position, name = partner.PartnerName, partner.PartnerUrl, partner.LandingUrl,
                projectId = dayPartner.ProjectId, projectListsIt = partner.ProjectId is not null, projectName, grounding, crawlRunId,
            });
        }

        var firstTurn = rotation.Value.StartsOn is { } start
            ? Enumerable.Range(0, rotation.Value.Partners.Count).Select(i => start.AddDays(i))
                .Select(d => new { day = d, kind = DailyPostKinds.On(d), partner = DailyPostRotationDays.PartnerOn(plan, rotation.Value, d).Name }).ToList()
            : [];
        return Ok(new { planId, rotation.Value.StartsOn, partners, firstTurn });
    }

    /// <summary>
    /// Saves the plan's partner rotation whole (<see cref="SaveDailyPostRotationCommand"/>). A partner named without a project is grounded
    /// on the operator's project that lists its site (the plan's own when several do); one no project lists is kept, and its days fail
    /// naming why, as <c>GET plans/{planId}/rotation</c> says beforehand.
    /// </summary>
    [HttpPut("plans/{planId:guid}/rotation")]
    public async Task<IActionResult> SaveRotation(Guid planId, [FromBody] SaveDailyPostRotationCommand? command, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        var listed = await plans.ListAsync(workspace!.Id, ct);
        if (!listed.IsSuccess) return Failure(this, listed.Error, listed.ErrorCode);
        if (listed.Value!.FirstOrDefault(p => p.Id == planId) is not { } plan) return Failure(this, "That daily plan is not the operator's.", StoreFailureCodes.NotFound);
        var viewer = RepurposingRagAccess.ViewerOf(workspace.OwnerUserId, isOperator: true);
        var (resolved, problem, code) = await DailyPostPlanning.ResolveRotationAsync(ownProjects, viewer, plan, command, ct);
        if (problem is not null) return Failure(this, problem, code!);
        var saved = await plans.SaveRotationAsync(workspace.Id, planId, resolved!, ct);
        if (saved.IsSuccess) LogRotationSaved(Caller, planId, saved.Value!.Partners.Count, saved.Value.StartsOn);
        return Answer(this, saved);
    }

    [HttpPost("plans/{planId:guid}/days/{day}")]
    public async Task<IActionResult> WriteDay(Guid planId, string day, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", out var date)) return Failure(this, "A day is written as yyyy-MM-dd.", StoreFailureCodes.InvalidRequest);
        var listed = await plans.ListAsync(workspace!.Id, ct);
        if (!listed.IsSuccess) return Failure(this, listed.Error, listed.ErrorCode);
        if (!listed.Value!.Any(p => p.Id == planId)) return Failure(this, "That daily plan is not the operator's.", StoreFailureCodes.NotFound);
        LogDayAsked(Caller, planId, date);
        queue.Ask(new DailyPostRequest(planId, date, Again: true));
        return Accepted(new { planId, day = date, kind = DailyPostKinds.On(date) });
    }

    /// <summary>
    /// Draws a written day's graphics again for its existing drafts, from the words each keeps and the plan's art as it is now, and saves
    /// each draft with its new graphic: the same drafts, their words unchanged, waiting for approval. The writer is not asked anything; the
    /// old graphics stay on the media server.
    /// </summary>
    [HttpPost("plans/{planId:guid}/days/{day}/redraw")]
    public async Task<IActionResult> Redraw(Guid planId, string day, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", out var date)) return Failure(this, "A day is written as yyyy-MM-dd.", StoreFailureCodes.InvalidRequest);
        var listed = await plans.ListAsync(workspace!.Id, ct);
        if (!listed.IsSuccess) return Failure(this, listed.Error, listed.ErrorCode);
        if (listed.Value!.FirstOrDefault(p => p.Id == planId) is not { } plan) return Failure(this, "That daily plan is not the operator's.", StoreFailureCodes.NotFound);
        LogRedraw(Caller, planId, date);
        var redrawn = await days.RedrawAsync(plan, date, ct);
        if (!redrawn.IsSuccess) return Failure(this, redrawn.Error, redrawn.ErrorCode);
        return Ok(redrawn.Value!.Select(pair => new
        {
            draftId = pair.After.Id,
            platform = pair.After.Platform,
            oldMediaId = pair.Before.MediaId,
            newMediaId = pair.After.MediaId,
            reviewState = pair.After.ReviewState,
        }).ToList());
    }

    /// <summary>
    /// Puts the partner's landing page in a waiting daily draft's caption (Jeff, 9 Dec 2026): "Learn more: " and the address on its own line
    /// just before the closing lines, every other character of the caption kept as it is, by code and never by the writer. The caption is
    /// checked by the copy rules with that one address allowed, and saved alone: the headline, the graphic and the waiting state are kept.
    /// </summary>
    [HttpPost("drafts/{draftId:guid}/learn-more")]
    public async Task<IActionResult> LearnMore(Guid draftId, [FromBody] LandingRequest? request, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        var url = request?.Url?.Trim();
        if (DailyPostCopyRules.LandingUrlProblem(url) is { } bad) return Failure(this, bad, StoreFailureCodes.InvalidRequest);

        var draft = await drafts.GetAsync(workspace!.Id, draftId, ct);
        if (!draft.IsSuccess) return Failure(this, draft.Error, draft.ErrorCode);
        var current = draft.Value!;
        if (current.Method != AgentRunDraftMethods.DailyPost) return Failure(this, "Only a daily post's caption is changed this way.", StoreFailureCodes.InvalidRequest);

        string caption;
        try
        {
            caption = DailyPostCopyRules.WithLandingLine(current.BodyText, url!);
        }
        catch (ArgumentException ex)
        {
            return Failure(this, ex.Message, StoreFailureCodes.InvalidRequest);
        }

        if (caption == current.BodyText) return Ok(current);
        var graphic = current.Graphic is { } kept ? kept : default;
        string Field(string name) => graphic.ValueKind == System.Text.Json.JsonValueKind.Object && graphic.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
        // The figures were checked against their sources when the day was written; the edit adds none, so the caption's own words stand for them.
        var problems = DailyPostCopyRules.Check(
            new DailyPostText(current.Platform, caption, current.Title ?? "", Field("burst"), Field("line")),
            $"{current.BodyText}\n{current.Title}\n{Field("burst")}\n{Field("line")}", url);
        if (problems.Count > 0) return Failure(this, string.Join(" ", problems), StoreFailureCodes.InvalidRequest);

        var saved = await daily.UpdateCaptionAsync(workspace.Id, draftId, new DailyCaptionCommand(caption), ct);
        if (!saved.IsSuccess) return Failure(this, saved.Error, saved.ErrorCode);
        await notifier.DraftUpdatedAsync(workspace.Id, draftId, ct);
        LogLanding(Caller, draftId, url!);
        return Ok(saved.Value);
    }

    /// <summary>The operator's daily drafts of one day, from the same store and in the same shape as the Planner reads them.</summary>
    [HttpGet("drafts")]
    public async Task<IActionResult> Drafts([FromQuery] string? day, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", out var date)) return Failure(this, "A day is written as yyyy-MM-dd.", StoreFailureCodes.InvalidRequest);
        var listed = await drafts.ListAsync(workspace!.Id, StoreLimits.MaxListLimit, ct);
        if (!listed.IsSuccess) return Failure(this, listed.Error, listed.ErrorCode);
        return Ok(listed.Value!.Where(d => AgentRunDraftMethods.Planned.Contains(d.Method) && d.PlannedFor == date)
            .OrderBy(d => d.PlannedAt).ThenBy(d => d.Platform, StringComparer.Ordinal).ToList());
    }

    /// <summary>A daily draft's graphic, as the Planner shows it.</summary>
    [HttpGet("drafts/{draftId:guid}/graphic.jpg")]
    public async Task<IActionResult> Graphic(Guid draftId, CancellationToken ct)
    {
        var (workspace, refusal) = await OperatorAsync(ct);
        if (refusal is not null) return refusal;
        var draft = await drafts.GetAsync(workspace!.Id, draftId, ct);
        if (!draft.IsSuccess) return Failure(this, draft.Error, draft.ErrorCode);
        Guid? resolvedMediaId = draft.Value!.PostType switch
        {
            PostTypes.Graphic => draft.Value.MediaId,
            PostTypes.CarouselImages => draft.Value.SlideMediaIds is { Count: > 0 } slides ? slides[0] : draft.Value.MediaId,
            _ => null,
        };
        if (resolvedMediaId is not { } mediaId)
            return Failure(this, "That draft has no graphic.", StoreFailureCodes.InvalidRequest);
        var jpeg = await drawn.ReadAsync(workspace.Id, mediaId, MediaFileKinds.Image, ct);
        return jpeg.IsSuccess ? File(jpeg.Value!, RunGraphics.ContentType) : Failure(this, jpeg.Error, jpeg.ErrorCode);
    }

    private string Caller => HttpContext.Items[ApiCallerKeys.CallerItem] as string ?? "unknown";

    private async Task<(Workspace? Workspace, IActionResult? Refusal)> OperatorAsync(CancellationToken ct)
    {
        var workspace = await operators.GetOperatorAsync(ct);
        return workspace.IsSuccess ? (workspace.Value, null) : (null, Failure(this, workspace.Error, workspace.ErrorCode));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Internal caller {Caller} saved daily plan {PlanId} for project {ProjectId}.")]
    private partial void LogPlanSaved(string caller, Guid planId, Guid projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Internal caller {Caller} asked daily plan {PlanId} to draw {Day}'s graphics again.")]
    private partial void LogRedraw(string caller, Guid planId, DateOnly day);

    [LoggerMessage(Level = LogLevel.Information, Message = "Internal caller {Caller} put the landing page {Url} in daily draft {DraftId}'s caption.")]
    private partial void LogLanding(string caller, Guid draftId, string url);

    [LoggerMessage(Level = LogLevel.Information, Message = "Internal caller {Caller} asked daily plan {PlanId} to write {Day}.")]
    private partial void LogDayAsked(string caller, Guid planId, DateOnly day);

    [LoggerMessage(Level = LogLevel.Information, Message = "Internal caller {Caller} saved daily plan {PlanId}'s rotation: {Count} partner(s) from {StartsOn}.")]
    private partial void LogRotationSaved(string caller, Guid planId, int count, DateOnly? startsOn);
}

/// <summary>
/// The Planner's move and edit behind the internal key (ApiKeyMiddleware's <c>/api/{x}/internal/*</c> convention), for the operator's
/// workspace (<see cref="IOperatorWorkspaces"/>), never a browser session: so a move or an edit can be checked without Jeff's sign-in. Each
/// runs the very path the operator's route runs (<see cref="MovedDrafts.MoveAsync"/>, <see cref="EditedDrafts.EditAsync"/>), with the same
/// rules and answers. Neither approves, schedules or publishes anything: a move keeps a draft's approval or revives it to waiting.
/// </summary>
[ApiController]
[Route("api/geek-content-creator/internal/drafts")]
[StoreFailureIsSaid]
public sealed partial class DraftsInternalController(
    IOperatorWorkspaces operators,
    MovedDrafts movedDrafts,
    EditedDrafts editedDrafts,
    DrawnMedia drawnMedia,
    IDailyDraftStore dailyDrafts,
    IAgentRunDraftStore draftStore,
    ILogger<DraftsInternalController> logger) : ControllerBase
{
    /// <summary>
    /// Creates or replaces one campaign draft as <c>waiting</c> for approval (never approved, scheduled, or published),
    /// staging uploaded media on the VPS media server: a PDF for LinkedIn (<c>carousel_pdf</c>), ordered images for
    /// Instagram/Facebook (<c>carousel_images</c>), or a single image (<c>graphic</c>).
    /// </summary>
    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(104_857_600)]
    public async Task<IActionResult> Create(CancellationToken ct)
    {
        var workspace = await operators.GetOperatorAsync(ct);
        if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        var workspaceId = workspace.Value!.Id;

        if (!Request.HasFormContentType)
            return Failure(this, "Send multipart/form-data with platform, plannedAt, campaign, title, caption, and media files.", StoreFailureCodes.InvalidRequest);

        var form = await Request.ReadFormAsync(ct);
        string Field(params string[] names)
        {
            foreach (var n in names)
                if (form.TryGetValue(n, out var v) && !string.IsNullOrWhiteSpace(v.ToString()))
                    return v.ToString().Trim();
            return "";
        }

        var platform = Field("platform").ToLowerInvariant();
        if (!DailyPostPlaces.All.Contains(platform))
            return Failure(this, $"platform must be one of: {string.Join(", ", DailyPostPlaces.All)}.", StoreFailureCodes.InvalidRequest);

        var plannedAtRaw = Field("plannedAt", "planned_at", "scheduledFor", "scheduled_for");
        if (!DateTimeOffset.TryParse(plannedAtRaw, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var plannedAt))
            return Failure(this, "plannedAt must be a valid ISO-8601 timestamp (e.g. 2026-12-21T13:30:00Z).", StoreFailureCodes.InvalidRequest);

        var campaign = Field("campaign");
        if (string.IsNullOrWhiteSpace(campaign) || campaign.Length > CampaignLimits.MaxCampaignCharacters)
            return Failure(this, $"campaign is required (1 to {CampaignLimits.MaxCampaignCharacters} characters).", StoreFailureCodes.InvalidRequest);

        var title = Field("title", "headline");
        var caption = Field("caption", "bodyText", "body_text");
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(caption))
            return Failure(this, "title and caption are required.", StoreFailureCodes.InvalidRequest);

        var postKind = Field("postKind", "post_kind", "kind").ToLowerInvariant();
        if (string.IsNullOrEmpty(postKind)) postKind = DailyPostKinds.Problem;
        if (!DailyPostKinds.All.Contains(postKind))
            return Failure(this, $"postKind must be one of: {string.Join(", ", DailyPostKinds.All)}.", StoreFailureCodes.InvalidRequest);

        var variant = Field("variant").ToUpperInvariant();
        if (string.IsNullOrEmpty(variant)) variant = "A";
        if (!CampaignVariants.All.Contains(variant))
            return Failure(this, $"variant must be one of: {string.Join(", ", CampaignVariants.All)}.", StoreFailureCodes.InvalidRequest);

        var callout = Field("callout");
        if (string.IsNullOrEmpty(callout)) callout = title.Length <= CampaignLimits.MaxCalloutCharacters ? title : title[..CampaignLimits.MaxCalloutCharacters];
        var tool = Field("tool");
        if (string.IsNullOrEmpty(tool)) tool = "AI Employee";
        var useCase = Field("useCase", "use_case");
        if (string.IsNullOrEmpty(useCase)) useCase = "Small Business AI";

        var linkUrlRaw = Field("linkUrl", "link_url");
        var linkUrl = string.IsNullOrEmpty(linkUrlRaw) ? null : linkUrlRaw;
        if (PostLinks.Problem(linkUrl) is { } linkProblem)
            return Failure(this, linkProblem, StoreFailureCodes.InvalidRequest);

        JsonElement? carouselSlides = null;
        var slidesJsonRaw = Field("slidesJson", "slides_json", "carouselSlides", "carousel_slides");
        if (!string.IsNullOrEmpty(slidesJsonRaw))
        {
            try
            {
                using var doc = JsonDocument.Parse(slidesJsonRaw);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return Failure(this, "slidesJson must be a JSON array.", StoreFailureCodes.InvalidRequest);
                carouselSlides = doc.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                return Failure(this, $"slidesJson is not valid JSON: {ex.Message}", StoreFailureCodes.InvalidRequest);
            }
        }

        var pdfFile = form.Files.GetFile("pdf");
        var slideFiles = form.Files
            .Where(f => f.Name is "slides" or "images" or "slide" or "image" or "file")
            .ToList();

        var postType = Field("postType", "post_type").ToLowerInvariant();
        if (string.IsNullOrEmpty(postType))
        {
            postType = (platform, pdfFile is not null, slideFiles.Count) switch
            {
                (PostPlatforms.LinkedIn, true, _) => PostTypes.CarouselPdf,
                (PostPlatforms.Instagram or PostPlatforms.Facebook, false, >= 2) => PostTypes.CarouselImages,
                _ => PostTypes.Graphic,
            };
        }

        if (postType is not (PostTypes.Graphic or PostTypes.CarouselPdf or PostTypes.CarouselImages) || !PostTypes.Fits(postType, platform))
            return Failure(this, $"postType '{postType}' is not valid for platform '{platform}'.", StoreFailureCodes.InvalidRequest);

        if (!drawnMedia.IsConfigured)
            return Failure(this, RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);

        var stagedIds = new List<Guid>();
        try
        {
            Guid primaryMediaId;
            List<Guid>? slideMediaIds = null;

            if (postType == PostTypes.CarouselPdf)
            {
                if (pdfFile is null || pdfFile.Length == 0)
                    return Failure(this, "A LinkedIn carousel_pdf draft requires a non-empty 'pdf' file.", StoreFailureCodes.InvalidRequest);

                var bytes = await ReadFormFileBytesAsync(pdfFile, ct);
                var facts = MediaPreflightInspector.InspectPdfBytes(bytes);
                if (facts.PdfPageCount is null or <= 0)
                    return Failure(this, "The uploaded PDF could not be read or has zero pages.", StoreFailureCodes.InvalidRequest);

                var preflight = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
                    platform, postType, title, caption, Guid.NewGuid(), carouselSlides, plannedAt, null, facts, null, RequireMediaId: false),
                    DateTimeOffset.UtcNow);
                if (!preflight.Passed)
                    return Failure(this, string.Join(" ", preflight.Violations.Select(v => v.Message)), StoreFailureCodes.InvalidRequest);

                var safeName = string.IsNullOrWhiteSpace(pdfFile.FileName) ? "carousel.pdf" : Path.GetFileName(pdfFile.FileName);
                var staged = await drawnMedia.StageAsync(workspaceId, null, MediaFileKinds.Pdf, "application/pdf", safeName, bytes, "The carousel PDF", ct);
                if (!staged.IsSuccess) return Failure(this, staged.Error, staged.ErrorCode);
                primaryMediaId = staged.Value;
                stagedIds.Add(primaryMediaId);
            }
            else if (postType == PostTypes.CarouselImages)
            {
                if (slideFiles.Count < MediaPreflightInspector.InstagramCarouselMinSlides
                    || slideFiles.Count > MediaPreflightInspector.InstagramCarouselMaxSlides)
                    return Failure(this,
                        $"A carousel_images draft requires {MediaPreflightInspector.InstagramCarouselMinSlides} to {MediaPreflightInspector.InstagramCarouselMaxSlides} image files under 'slides' or 'images'; got {slideFiles.Count}.",
                        StoreFailureCodes.InvalidRequest);

                slideMediaIds = new List<Guid>(slideFiles.Count);
                for (var i = 0; i < slideFiles.Count; i++)
                {
                    var file = slideFiles[i];
                    var bytes = await ReadFormFileBytesAsync(file, ct);
                    var facts = MediaPreflightInspector.InspectImageBytes(bytes);
                    var allowed = platform == PostPlatforms.Instagram
                        ? string.Equals(facts.ContentType, "image/jpeg", StringComparison.OrdinalIgnoreCase)
                        : facts.ContentType is "image/jpeg" or "image/png";
                    if (!allowed)
                        return Failure(this,
                            $"Slide {i + 1} has unsupported image format '{facts.ContentType}' for {platform}.",
                            StoreFailureCodes.InvalidRequest);

                    var maxBytes = platform == PostPlatforms.Instagram
                        ? MediaPreflightInspector.InstagramMaxImageBytes
                        : MediaPreflightInspector.FacebookMaxImageBytes;
                    if (bytes.LongLength > maxBytes)
                        return Failure(this, $"Slide {i + 1} is {bytes.LongLength:N0} bytes (max {maxBytes:N0}).", StoreFailureCodes.InvalidRequest);

                    var safeName = string.IsNullOrWhiteSpace(file.FileName) ? $"slide-{i + 1}.jpg" : Path.GetFileName(file.FileName);
                    var staged = await drawnMedia.StageAsync(workspaceId, null, MediaFileKinds.Image, facts.ContentType!, safeName, bytes, $"Carousel slide {i + 1}", ct);
                    if (!staged.IsSuccess) return Failure(this, staged.Error, staged.ErrorCode);
                    stagedIds.Add(staged.Value);
                    slideMediaIds.Add(staged.Value);
                }

                primaryMediaId = slideMediaIds[0];
            }
            else
            {
                if (slideFiles.Count == 0)
                    return Failure(this, "A graphic draft requires an image file under 'file', 'image', or 'slides'.", StoreFailureCodes.InvalidRequest);

                var file = slideFiles[0];
                var bytes = await ReadFormFileBytesAsync(file, ct);
                var facts = MediaPreflightInspector.InspectImageBytes(bytes);
                var preflight = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
                    platform, postType, title, caption, Guid.NewGuid(), null, plannedAt, null, facts, null, RequireMediaId: false),
                    DateTimeOffset.UtcNow);
                if (!preflight.Passed)
                    return Failure(this, string.Join(" ", preflight.Violations.Select(v => v.Message)), StoreFailureCodes.InvalidRequest);

                var safeName = string.IsNullOrWhiteSpace(file.FileName) ? "graphic.jpg" : Path.GetFileName(file.FileName);
                var staged = await drawnMedia.StageAsync(workspaceId, null, MediaFileKinds.Image, facts.ContentType!, safeName, bytes, "The graphic", ct);
                if (!staged.IsSuccess) return Failure(this, staged.Error, staged.ErrorCode);
                primaryMediaId = staged.Value;
                stagedIds.Add(primaryMediaId);
            }

            var plannedFor = RescheduleLimits.DayOf(plannedAt);
            var saveCmd = new SaveCampaignDraftsCommand(
                campaign,
                plannedFor,
                postKind,
                tool,
                useCase,
                [new NewCampaignDraft(
                    platform,
                    variant,
                    callout,
                    plannedAt,
                    title,
                    caption,
                    primaryMediaId,
                    Graphic: null,
                    PostType: postType,
                    CarouselSlides: carouselSlides,
                    SlideMediaIds: slideMediaIds,
                    LinkUrl: linkUrl)]);

            var saved = await dailyDrafts.SaveCampaignAsync(workspaceId, saveCmd, ct);
            if (!saved.IsSuccess)
            {
                foreach (var id in stagedIds) await drawnMedia.AbandonAsync(workspaceId, id, CancellationToken.None);
                return Failure(this, saved.Error, saved.ErrorCode);
            }

            var draft = saved.Value![0];
            LogCreatedDraft(Caller, draft.Id, platform, postType, plannedAt);
            return StatusCode(StatusCodes.Status201Created, draft);
        }
        catch (Exception)
        {
            foreach (var id in stagedIds) await drawnMedia.AbandonAsync(workspaceId, id, CancellationToken.None);
            throw;
        }
    }

    private static async Task<byte[]> ReadFormFileBytesAsync(IFormFile file, CancellationToken ct)
    {
        await using var ms = new MemoryStream((int)Math.Min(file.Length, int.MaxValue));
        await file.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    [HttpPost("{draftId:guid}/reschedule")]
    public async Task<IActionResult> Reschedule(Guid draftId, [FromBody] DailyPostsController.RescheduleRequest? request, CancellationToken ct)
    {
        var workspace = await operators.GetOperatorAsync(ct);
        if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        if (request?.PlannedAt is not { } plannedAt)
            return Failure(this, "A draft is moved to a time: plannedAt, an instant such as 2026-12-11T17:30:00Z.", StoreFailureCodes.InvalidRequest);
        LogMove(Caller, draftId, plannedAt);
        return Answer(this, await movedDrafts.MoveAsync(workspace.Value!.Id, draftId, plannedAt, ct));
    }

    [HttpPost("{draftId:guid}/edit")]
    public async Task<IActionResult> Edit(Guid draftId, [FromBody] DraftEditRequest? request, CancellationToken ct)
    {
        var workspace = await operators.GetOperatorAsync(ct);
        if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        LogEdit(Caller, draftId);
        return Answer(this, await editedDrafts.EditAsync(workspace.Value!.Id, draftId, request, ct));
    }

    [HttpDelete("{draftId:guid}")]
    public async Task<IActionResult> Delete(Guid draftId, CancellationToken ct)
    {
        var workspace = await operators.GetOperatorAsync(ct);
        if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        return Answer(this, await draftStore.DeleteAsync(workspace.Value!.Id, draftId, ct));
    }

    private string Caller => HttpContext.Items[ApiCallerKeys.CallerItem] as string ?? "unknown";

    [LoggerMessage(Level = LogLevel.Information, Message = "Internal caller {Caller} asked to move draft {DraftId} to {PlannedAt}.")]
    private partial void LogMove(string caller, Guid draftId, DateTimeOffset plannedAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Internal caller {Caller} asked to edit draft {DraftId}.")]
    private partial void LogEdit(string caller, Guid draftId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Internal caller {Caller} imported draft {DraftId} ({Platform}/{PostType}) for {PlannedAt} as waiting.")]
    private partial void LogCreatedDraft(string caller, Guid draftId, string platform, string postType, DateTimeOffset plannedAt);
}

/// <summary>Which of the operator's projects lists a partner, read only, so a plan names a project that does.</summary>
public static class DailyPostPlanning
{
    /// <summary>The operator's projects whose partners include <paramref name="partnerUrl"/>'s site (www. set aside).</summary>
    public static async Task<IReadOnlyList<(Guid Id, string Name)>> ProjectsListingAsync(
        IGccOwnProjectRepository projects, GeekApplication.Models.ContentCreator.GccViewer viewer, string partnerUrl, CancellationToken ct)
    {
        var host = DailyPostWriter.HostOf(partnerUrl);
        var found = new List<(Guid, string)>();
        foreach (var listed in await projects.ListAsync(viewer, ct))
        {
            var project = await projects.GetAsync(listed.Id, viewer, ct);
            if (project is not null && project.PartnerUrls.Any(u => DailyPostWriter.HostOf(u) == host)) found.Add((listed.Id, listed.Name));
        }

        return found;
    }

    /// <summary>
    /// The rotation as it is saved: each partner with the operator's project that grounds it. A project named is checked to list the
    /// partner's site; with none named, the one project that lists it is taken, the plan's own when several do (more than one other is
    /// refused, to be named), and none when no project lists it: that partner's days then fail, naming why. The operator's projects are
    /// read once.
    /// </summary>
    public static async Task<(SaveDailyPostRotationCommand? Command, string? Problem, string? Code)> ResolveRotationAsync(
        IGccOwnProjectRepository projects, GeekApplication.Models.ContentCreator.GccViewer viewer, DailyPostPlan plan,
        SaveDailyPostRotationCommand? command, CancellationToken ct)
    {
        if (DailyPostRotationLimits.Problem(command) is { } problem) return (null, problem, StoreFailureCodes.InvalidRequest);
        var partners = command!.Partners ?? [];
        var known = new List<(Guid Id, string Name, HashSet<string> Hosts)>();
        if (partners.Count > 0)
        {
            foreach (var listed in await projects.ListAsync(viewer, ct))
            {
                var project = await projects.GetAsync(listed.Id, viewer, ct);
                if (project is not null)
                    known.Add((listed.Id, listed.Name, project.PartnerUrls.Select(DailyPostWriter.HostOf).ToHashSet(StringComparer.Ordinal)));
            }
        }

        var resolved = new List<NewDailyPostPartner>(partners.Count);
        foreach (var partner in partners)
        {
            var host = DailyPostWriter.HostOf(partner.PartnerUrl);
            var listing = known.Where(p => p.Hosts.Contains(host)).ToList();
            Guid? projectId;
            if (partner.ProjectId is { } chosen)
            {
                if (!known.Any(p => p.Id == chosen)) return (null, $"{partner.PartnerName}: that project is not one of the operator's.", StoreFailureCodes.InvalidRequest);
                if (!listing.Any(p => p.Id == chosen))
                    return (null, $"{partner.PartnerName}: project '{known.First(p => p.Id == chosen).Name}' does not list {partner.PartnerUrl} as a partner.", StoreFailureCodes.InvalidRequest);
                projectId = chosen;
            }
            else if (listing.Count <= 1) projectId = listing.Count == 1 ? listing[0].Id : null;
            else if (listing.Any(p => p.Id == plan.ProjectId)) projectId = plan.ProjectId;
            else
                return (null,
                    $"{listing.Count} projects of the operator list {partner.PartnerUrl} ({string.Join("; ", listing.Select(p => $"{p.Name} {p.Id}"))}). Name one with projectId.",
                    StoreFailureCodes.Conflict);

            resolved.Add(new NewDailyPostPartner(partner.PartnerName.Trim(), partner.PartnerUrl.Trim(), partner.LandingUrl?.Trim(), projectId));
        }

        return (command with { Partners = resolved }, null, null);
    }

    /// <summary>Why the project cannot carry a plan for the partner (not the operator's, or not listing it), or null when it can.</summary>
    public static async Task<string?> PartnerRefusalAsync(
        IGccOwnProjectRepository projects, GeekApplication.Models.ContentCreator.GccViewer viewer, Guid projectId, string partnerUrl, CancellationToken ct)
    {
        var project = await projects.GetAsync(projectId, viewer, ct);
        if (project is null) return "That project is not one of the operator's.";
        var host = DailyPostWriter.HostOf(partnerUrl);
        return project.PartnerUrls.Any(u => DailyPostWriter.HostOf(u) == host)
            ? null
            : $"Project '{project.Name}' does not list {partnerUrl} as a partner.";
    }
}

using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Workspaces;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.ContentCreator.MultiAgent;

/// <summary>
/// repo/content-creator/agent-runs: one workspace's multi-agent runs, named by the X-Workspace-Id header on every call. The media
/// server's reports arrive here too, through GeekAPI, because they carry the workspace the file belongs to.
/// </summary>
[ApiController]
[Route("repo/content-creator/agent-runs")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class AgentRunsStoreController(IAgentRunStore runs, IAgentRunStepStore steps) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateAgentRunCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A run") : ToAction(this, await runs.CreateAsync(workspaceId, command, ct));
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int limit = StoreLimits.DefaultListLimit, CancellationToken ct = default)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await runs.ListAsync(workspaceId, limit, ct));
    }

    [HttpGet("{runId:guid}")]
    public async Task<IActionResult> Get(Guid runId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await runs.GetAsync(workspaceId, runId, ct));
    }

    /// <summary>The run's timeline, in order; only the steps after <paramref name="after"/> when a page is catching up.</summary>
    [HttpGet("{runId:guid}/steps")]
    public async Task<IActionResult> Steps(Guid runId, [FromQuery] long? after, [FromQuery] int limit = StoreLimits.MaxListLimit, CancellationToken ct = default)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await steps.ListAsync(workspaceId, runId, after, limit, ct));
    }

    [HttpPost("{runId:guid}/vps-completed")]
    public async Task<IActionResult> VpsCompleted(Guid runId, [FromBody] ResumeAfterVpsCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "The media server's report") : ToAction(this, await runs.ResumeAfterVpsAsync(workspaceId, runId, command, ct));
    }

    [HttpPost("{runId:guid}/vps-failed")]
    public async Task<IActionResult> VpsFailed(Guid runId, [FromBody] FailAfterVpsCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "The media server's report") : ToAction(this, await runs.FailAfterVpsAsync(workspaceId, runId, command, ct));
    }
}

/// <summary>
/// repo/content-creator/worker: GeekAPI's run worker. Its calls name a run by id and carry the worker's lock id, which guards every
/// write; they carry no workspace, because the worker serves every workspace and reads the workspace off the run it claims.
/// </summary>
[ApiController]
[Route("repo/content-creator/worker")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class AgentRunWorkerStoreController(IAgentRunStore runs, IAgentRunStepStore steps) : ControllerBase
{
    [HttpGet("recoverable")]
    public async Task<IActionResult> Recoverable(CancellationToken ct) =>
        ToAction(this, await runs.ListRecoverableAsync(ct));

    [HttpGet("vps-waits")]
    public async Task<IActionResult> VpsWaits(CancellationToken ct) =>
        ToAction(this, await runs.ListVpsWaitsAsync(ct));

    [HttpPost("runs/{runId:guid}/expire-vps-wait")]
    public async Task<IActionResult> ExpireVpsWait(Guid runId, [FromBody] ExpireVpsWaitCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "The wait") : ToAction(this, await runs.ExpireVpsWaitAsync(runId, command, ct));

    [HttpPost("runs/{runId:guid}/claim")]
    public async Task<IActionResult> Claim(Guid runId, [FromBody] ClaimAgentRunCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A claim") : ToAction(this, await runs.ClaimAsync(runId, command, ct));

    [HttpPost("runs/{runId:guid}/advance")]
    public async Task<IActionResult> Advance(Guid runId, [FromBody] AdvanceAgentRunCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "An advance") : ToAction(this, await runs.AdvanceAsync(runId, command, ct));

    [HttpPost("runs/{runId:guid}/wait-for-vps")]
    public async Task<IActionResult> WaitForVps(Guid runId, [FromBody] WaitForVpsCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A step") : ToAction(this, await runs.WaitForVpsAsync(runId, command, ct));

    [HttpPost("runs/{runId:guid}/release")]
    public async Task<IActionResult> Release(Guid runId, [FromBody] ReleaseAgentRunCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A release") : ToAction(this, await runs.ReleaseAsync(runId, command, ct));

    [HttpPost("runs/{runId:guid}/fail")]
    public async Task<IActionResult> Fail(Guid runId, [FromBody] FailAgentRunCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A failure") : ToAction(this, await runs.FailAsync(runId, command, ct));

    /// <summary>The run's drafts written and the run completed, in one transaction.</summary>
    [HttpPost("runs/{runId:guid}/complete")]
    public async Task<IActionResult> Complete(Guid runId, [FromBody] CompleteAgentRunCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A completion") : ToAction(this, await runs.CompleteWithDraftsAsync(runId, command, ct));

    [HttpPost("runs/{runId:guid}/steps")]
    public async Task<IActionResult> StartStep(Guid runId, [FromBody] StartAgentRunStepCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A step") : ToAction(this, await steps.StartAsync(runId, command, ct));

    [HttpPost("runs/{runId:guid}/steps/{stepId:guid}/finish")]
    public async Task<IActionResult> FinishStep(Guid runId, Guid stepId, [FromBody] FinishAgentRunStepCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A finish") : ToAction(this, await steps.FinishAsync(runId, stepId, command, ct));
}

/// <summary>
/// repo/content-creator/drafts: one workspace's drafts, the pieces its runs wrote and its daily posts: read, edited, approved and deleted.
/// Publishing reads one to copy it into a post; a draft with a post under way is not deleted (409). A day's daily posts are saved here
/// together (POST), and a draft is approved here (POST {id}/approve).
/// </summary>
[ApiController]
[Route("repo/content-creator/drafts")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class AgentRunDraftsStoreController(IAgentRunDraftStore drafts, IDailyDraftStore daily) : ControllerBase
{
    /// <summary>One day's daily drafts, saved in one transaction, each replacing the draft already saved for its day and place.</summary>
    [HttpPost]
    public async Task<IActionResult> SaveDaily([FromBody] SaveDailyDraftsCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A day's daily drafts") : ToAction(this, await daily.SaveDailyAsync(workspaceId, command, ct));
    }

    /// <summary>One day of a test campaign's drafts, saved in one transaction, each replacing the draft saved for its slot and place.</summary>
    [HttpPost("campaign")]
    public async Task<IActionResult> SaveCampaign([FromBody] SaveCampaignDraftsCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A campaign day's drafts") : ToAction(this, await daily.SaveCampaignAsync(workspaceId, command, ct));
    }

    /// <summary>Every daily and campaign draft waiting for approval in a range of days, approved in one write.</summary>
    [HttpPost("approve-range")]
    public async Task<IActionResult> ApproveRange([FromBody] ApproveDraftsCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "The days to approve") : ToAction(this, await daily.ApproveRangeAsync(workspaceId, command, ct));
    }

    [HttpPost("{draftId:guid}/approve")]
    public async Task<IActionResult> Approve(Guid draftId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await daily.ApproveAsync(workspaceId, draftId, ct));
    }

    /// <summary>A daily or campaign draft moved to another time (the Planner's calendar), its scheduled post moved with it in one write.</summary>
    [HttpPost("{draftId:guid}/reschedule")]
    public async Task<IActionResult> Reschedule(Guid draftId, [FromBody] RescheduleDraftCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A time to move the draft to") : ToAction(this, await daily.RescheduleAsync(workspaceId, draftId, command, ct));
    }

    /// <summary>A daily or campaign draft's words (and graphic, when GeekAPI drew it again) edited in the Planner, its scheduled post with it in one write.</summary>
    [HttpPost("{draftId:guid}/edit")]
    public async Task<IActionResult> Edit(Guid draftId, [FromBody] EditDraftCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "The edit") : ToAction(this, await daily.EditAsync(workspaceId, draftId, command, ct));
    }

    /// <summary>A waiting daily draft's caption, changed alone.</summary>
    [HttpPost("{draftId:guid}/daily-caption")]
    public async Task<IActionResult> DailyCaption(Guid draftId, [FromBody] DailyCaptionCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A caption") : ToAction(this, await daily.UpdateCaptionAsync(workspaceId, draftId, command, ct));
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int limit = StoreLimits.DefaultListLimit, CancellationToken ct = default)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await drafts.ListAsync(workspaceId, limit, ct));
    }

    [HttpGet("{draftId:guid}")]
    public async Task<IActionResult> Get(Guid draftId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await drafts.GetAsync(workspaceId, draftId, ct));
    }

    [HttpPatch("{draftId:guid}")]
    public async Task<IActionResult> Update(Guid draftId, [FromBody] UpdateDraftCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "An edit") : ToAction(this, await drafts.UpdateAsync(workspaceId, draftId, command, ct));
    }

    [HttpPatch("{draftId:guid}/audited")]
    public async Task<IActionResult> UpdateAudited(Guid draftId, [FromBody] UpdateDraftCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "An edit") : ToAction(this, await drafts.UpdateWithAuditAsync(workspaceId, draftId, command, ct));
    }

    [HttpDelete("{draftId:guid}")]
    public async Task<IActionResult> Delete(Guid draftId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await drafts.DeleteAsync(workspaceId, draftId, ct));
    }

    [HttpPost("standalone")]
    public async Task<IActionResult> CreateStandalone([FromBody] CreateStandaloneDraftCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A standalone draft") : ToAction(this, await drafts.CreateStandaloneAsync(workspaceId, command, ct));
    }

    [HttpGet("by-video-project/{videoProjectId:guid}")]
    public async Task<IActionResult> ListByVideoProject(Guid videoProjectId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await drafts.ListByVideoProjectAsync(workspaceId, videoProjectId, ct));
    }

    [HttpPost("{draftId:guid}/resolve-youtube-url")]
    public async Task<IActionResult> ResolveVideoYouTubeUrl(Guid draftId, [FromBody] ResolveDraftYouTubeUrlCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null
            ? Missing(this, "A YouTube URL update")
            : ToAction(this, await drafts.ResolveVideoYouTubeUrlAsync(workspaceId, draftId, command, ct));
    }
}

/// <summary>repo/content-creator/ctas: one workspace's CTA library, the addresses a long-form article may link to.</summary>
[ApiController]
[Route("repo/content-creator/ctas")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class CtasStoreController(ICtaStore ctas) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] bool activeOnly = false, [FromQuery] int limit = StoreLimits.MaxListLimit, CancellationToken ct = default)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await ctas.ListAsync(workspaceId, activeOnly, limit, ct));
    }

    [HttpGet("{ctaId:guid}")]
    public async Task<IActionResult> Get(Guid ctaId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await ctas.GetAsync(workspaceId, ctaId, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SaveCtaCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A CTA") : ToAction(this, await ctas.CreateAsync(workspaceId, command, ct));
    }

    [HttpPut("{ctaId:guid}")]
    public async Task<IActionResult> Update(Guid ctaId, [FromBody] SaveCtaCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A CTA") : ToAction(this, await ctas.UpdateAsync(workspaceId, ctaId, command, ct));
    }

    [HttpDelete("{ctaId:guid}")]
    public async Task<IActionResult> Delete(Guid ctaId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await ctas.DeleteAsync(workspaceId, ctaId, ct));
    }
}

/// <summary>
/// repo/content-creator/project-marks: the wordmark each of one workspace's projects carries on its graphics, made once by GeekAPI and
/// kept. A save that finds a mark already kept answers that one.
/// </summary>
[ApiController]
[Route("repo/content-creator/project-marks")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class ProjectMarksStoreController(IProjectMarkStore marks) : ControllerBase
{
    [HttpGet("{projectId:guid}")]
    public async Task<IActionResult> Get(Guid projectId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await marks.GetAsync(workspaceId, projectId, ct));
    }

    [HttpPut("{projectId:guid}")]
    public async Task<IActionResult> Save(Guid projectId, [FromBody] SaveProjectMarkCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A mark") : ToAction(this, await marks.SaveAsync(workspaceId, projectId, command, ct));
    }
}

/// <summary>repo/content-creator/daily-post-plans: one workspace's daily plans, read and saved.</summary>
[ApiController]
[Route("repo/content-creator/daily-post-plans")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class DailyPostPlansStoreController(IDailyPostPlanStore plans) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await plans.ListAsync(workspaceId, ct));
    }

    [HttpPut]
    public async Task<IActionResult> Save([FromBody] SaveDailyPostPlanCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A daily plan") : ToAction(this, await plans.SaveAsync(workspaceId, command, ct));
    }

    [HttpGet("{planId:guid}/rotation")]
    public async Task<IActionResult> Rotation(Guid planId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await plans.GetRotationAsync(workspaceId, planId, ct));
    }

    [HttpPut("{planId:guid}/rotation")]
    public async Task<IActionResult> SaveRotation(Guid planId, [FromBody] SaveDailyPostRotationCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A rotation") : ToAction(this, await plans.SaveRotationAsync(workspaceId, planId, command, ct));
    }
}

/// <summary>
/// repo/content-creator/daily-post-worker: GeekAPI's daily writing, which serves every workspace as the run worker does: the plans that
/// are on, a day started by a compare-and-set, a day ended ready or failed, and the days GeekAPI's start finds still running.
/// </summary>
[ApiController]
[Route("repo/content-creator/daily-post-worker")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class DailyPostWorkerStoreController(IDailyPostPlanStore plans) : ControllerBase
{
    /// <summary>The reason a day still running at GeekAPI's start is failed with.</summary>
    public sealed record InterruptedCommand(string Reason);

    [HttpGet("plans")]
    public async Task<IActionResult> Enabled(CancellationToken ct) => ToAction(this, await plans.ListEnabledAsync(ct));

    [HttpPost("plans/{planId:guid}/start")]
    public async Task<IActionResult> Start(Guid planId, [FromBody] StartDailyPostDayCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A day") : ToAction(this, await plans.StartDayAsync(planId, command, ct));

    [HttpPost("plans/{planId:guid}/finish")]
    public async Task<IActionResult> Finish(Guid planId, [FromBody] FinishDailyPostDayCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "How the day ended") : ToAction(this, await plans.FinishDayAsync(planId, command, ct));

    [HttpPost("interrupted")]
    public async Task<IActionResult> Interrupted([FromBody] InterruptedCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A reason") : ToAction(this, await plans.FailInterruptedAsync(command.Reason, ct));
}

/// <summary>
/// repo/content-creator/draft-publish-worker: GeekAPI's scheduling of approved daily and campaign drafts, which serves every workspace as
/// the run worker does: the drafts not settled, a draft taken to be scheduled by a compare-and-set, and how its scheduling ended.
/// </summary>
[ApiController]
[Route("repo/content-creator/draft-publish-worker")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class DraftPublishWorkerStoreController(IDraftPublishStore publish) : ControllerBase
{
    [HttpGet("unsettled")]
    public async Task<IActionResult> Unsettled(CancellationToken ct) => ToAction(this, await publish.ListUnsettledAsync(ct));

    [HttpPost("drafts/{draftId:guid}/claim")]
    public async Task<IActionResult> Claim(Guid draftId, CancellationToken ct) => ToAction(this, await publish.ClaimPublishAsync(draftId, ct));

    [HttpPost("drafts/{draftId:guid}/post-gone")]
    public async Task<IActionResult> PostGone(Guid draftId, CancellationToken ct) => ToAction(this, await publish.SettlePostGoneAsync(draftId, ct));

    [HttpPost("drafts/{draftId:guid}/finish")]
    public async Task<IActionResult> Finish(Guid draftId, [FromBody] FinishDraftPublishCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "How the scheduling ended") : ToAction(this, await publish.FinishPublishAsync(draftId, command, ct));
}

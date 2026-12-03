using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace GeekAPI.Controllers.Workflow.Hubs;

/// <summary>
/// Realtime channel at <c>/hubs/workflow-realtime</c> for Workflow tools generation jobs, Content Creator's generate jobs, and the
/// multi-agent runs of the caller's own workspace (<see cref="JoinAgentRuns"/>).
/// </summary>
[Authorize]
public sealed class WorkflowRealtimeHub : Hub
{
    private readonly ToolsGenerationJobStore _jobs;
    private readonly GccJobStore _gccJobs;
    private readonly IWorkspaceStore _workspaces;
    private readonly ILogger<WorkflowRealtimeHub> _logger;

    public WorkflowRealtimeHub(ToolsGenerationJobStore jobs, GccJobStore gccJobs, IWorkspaceStore workspaces, ILogger<WorkflowRealtimeHub> logger)
    {
        _jobs = jobs;
        _gccJobs = gccJobs;
        _workspaces = workspaces;
        _logger = logger;
    }

    /// <summary>The SignalR group of one workspace's multi-agent run connections.</summary>
    public static string AgentRunsGroup(Guid workspaceId) => $"agent-runs:{workspaceId:N}";

    /// <summary>
    /// Joins the group of the workspace the caller owns, found from the token's subject and never taken from the caller, so one workspace
    /// never hears about another's runs: AgentRunUpdated, MediaStored, DraftUpdated and DraftRemoved, ids and states only. Needs Content
    /// Creator's scope or Geek-Social-v2's (the hub itself asks only for a valid token). A caller with no workspace is refused, so the
    /// screen shows the failure instead of sitting quiet. A client calls it again after a reconnect, which is a new connection.
    /// </summary>
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task JoinAgentRuns()
    {
        var subject = Context.User?.FindFirstValue("sub") ?? Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(subject, out var owner) || owner == Guid.Empty)
            throw new HubException("The token's subject is not a user id.");

        var workspace = await _workspaces.GetByOwnerAsync(owner, Context.ConnectionAborted).ConfigureAwait(false);
        if (!workspace.IsSuccess)
        {
            if (workspace.ErrorCode != StoreFailureCodes.NotFound)
                _logger.LogError("The workspace for a live connection could not be found: {Code}. {Error}", workspace.ErrorCode, workspace.Error);
            throw new HubException(workspace.ErrorCode == StoreFailureCodes.NotFound
                ? "Create your workspace before connecting."
                : "Your workspace could not be found just now. Try again.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, AgentRunsGroup(workspace.Value!.Id)).ConfigureAwait(false);
    }

    public static string ToolsJobGroup(Guid jobId) => $"tools-job:{jobId:D}";

    public async Task JoinToolsJob(Guid jobId)
    {
        var job = _jobs.Get(jobId);
        if (job is null)
            throw new HubException("Tools job not found");

        await Groups.AddToGroupAsync(Context.ConnectionId, ToolsJobGroup(jobId));
        await Clients.Caller.SendAsync("ToolsJobEvent", ToolsJobEventMapper.Map(job), Context.ConnectionAborted);
    }

    public Task LeaveToolsJob(Guid jobId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, ToolsJobGroup(jobId));

    public static string GccGenerateGroup(Guid jobId) => $"gcc-generate:{jobId:D}";

    /// <summary>
    /// Join a Content Creator generate job and immediately receive its current state, so a
    /// reconnect catches up without polling.
    /// </summary>
    /// <remarks>
    /// Authorises against the job's owner. JoinToolsJob above checks only that the job exists,
    /// which lets any authenticated caller attach to another user's job; generate carries create
    /// content, so it checks the subject. An unknown id is "not found", never a silent join that
    /// leaves the caller waiting on events that will never arrive -- the job store is in-memory, so
    /// a redeploy genuinely loses jobs and the client has to be told that rather than spin.
    /// </remarks>
    public async Task JoinGccGenerate(Guid jobId)
    {
        var userId = Context.User?.FindFirst("sub")?.Value
            ?? Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(userId)) throw new HubException("Unauthorized");

        var job = _gccJobs.Get(jobId);
        if (job is null || !SameUser(job.OwnerUserId, userId))
            throw new HubException("Generate job not found");

        await Groups.AddToGroupAsync(Context.ConnectionId, GccGenerateGroup(jobId));
        await Clients.Caller.SendAsync(
            "GccGenerateEvent", GccGenerateEventMapper.Map(job), Context.ConnectionAborted);
    }

    public Task LeaveGccGenerate(Guid jobId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, GccGenerateGroup(jobId));

    /// <summary>
    /// The job records ICurrentUserContext.UserId (a Guid) while the token carries `sub` as a
    /// string, and the two can be formatted differently. Compare as Guids when both parse, so an
    /// owner is never refused their own job over brace or casing differences, and fall back to an
    /// ordinal comparison otherwise rather than letting a mismatch pass.
    /// </summary>
    private static bool SameUser(string jobOwner, string caller) =>
        Guid.TryParse(jobOwner, out var a) && Guid.TryParse(caller, out var b)
            ? a == b
            : string.Equals(jobOwner, caller, StringComparison.OrdinalIgnoreCase);
}

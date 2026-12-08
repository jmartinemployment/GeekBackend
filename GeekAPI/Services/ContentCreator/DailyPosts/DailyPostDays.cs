using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>How a day's writing went: ready, failed with its reason, or not started (another writing of it holds it, or it is done).</summary>
public sealed record DailyPostDayOutcome(Guid PlanId, DateOnly Day, string State, string? Error, IReadOnlyList<AgentRunDraft> Drafts);

/// <summary>
/// Writes one day of a daily plan from start to end (AGENTS.md, "Job orchestration"): the day is started by a compare-and-set on the
/// plan, so it is written once; then its art is read, its sources searched, its four posts written and checked, each graphic drawn and
/// staged, and the four drafts saved in one write that marks the graphics stored. The day then ends ready, or failed with the reason in
/// words, and never stays running: a failure part way takes back every graphic staged for it, and nothing of the day is saved.
/// </summary>
public sealed partial class DailyPostDays(
    IDailyPostPlanStore plans,
    IDailyDraftStore drafts,
    IWorkspaceStore workspaces,
    DailyPostWriter writer,
    DailyPostGraphics graphics,
    IAgentRunNotifier notifier,
    ILogger<DailyPostDays> logger)
{
    public const string NotStarted = "not_started";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public async Task<DailyPostDayOutcome> WriteAsync(Guid planId, DateOnly day, bool again, CancellationToken ct)
    {
        var started = await plans.StartDayAsync(planId, new StartDailyPostDayCommand(day, again), ct).ConfigureAwait(false);
        if (!started.IsSuccess)
        {
            LogNotStarted(planId, day, started.Error);
            return new DailyPostDayOutcome(planId, day, NotStarted, started.Error, []);
        }

        var plan = started.Value!;
        var staged = new List<Guid>();
        try
        {
            var saved = await WriteStartedAsync(plan, day, staged, ct).ConfigureAwait(false);
            await FinishAsync(plan, day, DailyPostPlanStates.Ready, null).ConfigureAwait(false);
            foreach (var draft in saved) await notifier.DraftUpdatedAsync(plan.WorkspaceId, draft.Id, CancellationToken.None).ConfigureAwait(false);
            LogReady(plan.Id, day, saved.Count);
            return new DailyPostDayOutcome(plan.Id, day, DailyPostPlanStates.Ready, null, saved);
        }
        catch (Exception ex) when (ex is DailyPostRefusal || ex is not OperationCanceledException)
        {
            var reason = ex is DailyPostRefusal ? ex.Message : $"The day could not be written ({ex.GetType().Name}: {ex.Message}).";
            if (ex is not DailyPostRefusal) LogFault(ex, plan.Id, day);
            foreach (var mediaId in staged) await graphics.AbandonAsync(plan.WorkspaceId, mediaId).ConfigureAwait(false);
            await FinishAsync(plan, day, DailyPostPlanStates.Failed, reason).ConfigureAwait(false);
            LogFailed(plan.Id, day, reason);
            return new DailyPostDayOutcome(plan.Id, day, DailyPostPlanStates.Failed, reason, []);
        }
        catch (OperationCanceledException)
        {
            // A stop part way: what was staged is taken back and the day ends failed, never running.
            foreach (var mediaId in staged) await graphics.AbandonAsync(plan.WorkspaceId, mediaId).ConfigureAwait(false);
            await FinishAsync(plan, day, DailyPostPlanStates.Failed, "GeekAPI stopped while the day was being written. Write the day again.").ConfigureAwait(false);
            throw;
        }
    }

    private async Task<IReadOnlyList<AgentRunDraft>> WriteStartedAsync(DailyPostPlan plan, DateOnly day, List<Guid> staged, CancellationToken ct)
    {
        var workspace = await workspaces.GetAsync(plan.WorkspaceId, ct).ConfigureAwait(false);
        if (!workspace.IsSuccess) throw new DailyPostRefusal($"The plan's workspace could not be read: {workspace.Error}");
        if (workspace.Value!.OperatorSince is null)
            throw new DailyPostRefusal("The daily posts are written from the RAG library, which only the operator's workspace may use, and this workspace is not the operator's.");

        var kind = DailyPostKinds.On(day);
        var art = await graphics.ArtAsync(plan.WorkspaceId, plan, ct).ConfigureAwait(false);
        var sources = await writer.GroundAsync(workspace.Value, plan, kind, day, ct).ConfigureAwait(false);
        var posts = await writer.WriteAsync(sources, kind, day, ct).ConfigureAwait(false);

        var drafted = new List<NewDailyDraft>(posts.Count);
        foreach (var post in posts)
        {
            var mediaId = await graphics.StageAsync(plan.WorkspaceId, post, art, day, ct).ConfigureAwait(false);
            staged.Add(mediaId);
            var size = DailyPostGraphics.SizeOf(post.Place);
            var graphic = JsonSerializer.SerializeToElement(new
            {
                headline = post.Headline,
                burst = post.Burst,
                line = post.Line,
                callToAction = DailyPostCopyRules.CallToAction,
                address = DailyPostCopyRules.SiteAddress,
                shape = DailyPostGraphics.Shape,
                width = size.Width,
                height = size.Height,
                logo = art.LogoName,
                mascot = art.MascotName,
                partner = sources.PartnerName,
                partnerRunId = sources.PartnerRunId,
                passages = sources.Passages.Count,
                headlines = sources.Headlines.Select(h => h.Headline).ToList(),
            }, Web);
            drafted.Add(new NewDailyDraft(post.Place, post.Headline, post.Caption, mediaId, graphic));
        }

        var saved = await drafts.SaveDailyAsync(plan.WorkspaceId, new SaveDailyDraftsCommand(day, kind, drafted), ct).ConfigureAwait(false);
        if (!saved.IsSuccess) throw new DailyPostRefusal($"The day's drafts could not be saved: {saved.Error}");
        staged.Clear(); // Saved: the graphics are the drafts' now, and are kept.
        return saved.Value!;
    }

    private async Task FinishAsync(DailyPostPlan plan, DateOnly day, string state, string? error)
    {
        var finished = await plans.FinishDayAsync(plan.Id, new FinishDailyPostDayCommand(day, state, error), CancellationToken.None).ConfigureAwait(false);
        if (!finished.IsSuccess) LogNotFinished(plan.Id, day, state, finished.Error);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Daily plan {PlanId}: {Day} was not started: {Reason}")]
    private partial void LogNotStarted(Guid planId, DateOnly day, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Daily plan {PlanId}: {Day} is ready, {Count} drafts waiting for approval.")]
    private partial void LogReady(Guid planId, DateOnly day, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Daily plan {PlanId}: {Day} failed: {Reason}")]
    private partial void LogFailed(Guid planId, DateOnly day, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Daily plan {PlanId}: {Day} failed on a fault.")]
    private partial void LogFault(Exception ex, Guid planId, DateOnly day);

    [LoggerMessage(Level = LogLevel.Error, Message = "Daily plan {PlanId}: how {Day} ended ({State}) could not be recorded: {Error}")]
    private partial void LogNotFinished(Guid planId, DateOnly day, string state, string? error);
}

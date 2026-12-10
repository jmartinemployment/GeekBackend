using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Workspaces;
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
    IDailyDraftStore dailyDrafts,
    IAgentRunDraftStore drafts,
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
        // The day's partner: the rotation's for the day (migration 0129), or the plan's own before it starts or with none.
        var rotation = await plans.GetRotationAsync(plan.WorkspaceId, plan.Id, ct).ConfigureAwait(false);
        if (!rotation.IsSuccess) throw new DailyPostRefusal($"The plan's partner rotation could not be read: {rotation.Error}");
        var partner = DailyPostRotationDays.PartnerOn(plan, rotation.Value, day);
        var art = await graphics.ArtAsync(plan.WorkspaceId, plan, ct).ConfigureAwait(false);
        var sources = await writer.GroundAsync(workspace.Value, partner, kind, day, ct).ConfigureAwait(false);
        var posts = await writer.WriteAsync(sources, kind, day, partner.LandingUrl, ct).ConfigureAwait(false);

        var orangeLine = DailyPostGraphics.OrangeLine(kind, sources.PartnerName);
        var drafted = new List<NewDailyDraft>(posts.Count);
        foreach (var post in posts)
        {
            var (mediaId, heroShare) = await graphics.StageAsync(plan.WorkspaceId, post, art, day, ct).ConfigureAwait(false);
            staged.Add(mediaId);
            drafted.Add(new NewDailyDraft(post.Place, post.Headline, post.Caption, mediaId, GraphicOf(post, orangeLine, art, heroShare, new
            {
                partnerRunId = sources.PartnerRunId,
                partnerUrl = sources.PartnerUrl,
                passages = sources.Passages.Count,
                headlines = sources.Headlines.Select(h => h.Headline).ToList(),
            }, sources.PartnerName)));
        }

        var saved = await dailyDrafts.SaveDailyAsync(plan.WorkspaceId, new SaveDailyDraftsCommand(day, kind, drafted), ct).ConfigureAwait(false);
        if (!saved.IsSuccess) throw new DailyPostRefusal($"The day's drafts could not be saved: {saved.Error}");
        // Saved: the graphics are the drafts' now, and are kept. A place a draft written for another day was moved onto is left to that
        // draft and saved nothing, so its graphic, drawn for nothing, is taken back.
        var kept = saved.Value!.Select(d => d.MediaId).ToHashSet();
        var unused = staged.Where(mediaId => !kept.Contains(mediaId)).ToList();
        staged.Clear();
        foreach (var mediaId in unused) await graphics.AbandonAsync(plan.WorkspaceId, mediaId).ConfigureAwait(false);
        foreach (var place in drafted.Where(d => !kept.Contains(d.MediaId))) LogPlaceKept(plan.Id, day, place.Platform);
        return saved.Value!;
    }

    /// <summary>What a daily graphic is made of, kept on its draft for the person to read (and for drawing the day again); nothing else reads it.</summary>
    private static JsonElement GraphicOf(DailyPostWords post, string orangeLine, DailyPostArt art, double heroShare, object sources, string partner)
    {
        var size = DailyPostGraphics.SizeOf(post.Place);
        return JsonSerializer.SerializeToElement(new
        {
            headline = post.Headline,
            orangeLine,
            tagline = DailyPostGraphics.Tagline,
            burst = post.Burst,
            line = post.Line,
            address = DailyPostGraphics.Address,
            width = size.Width,
            height = size.Height,
            heroShare = Math.Round(heroShare, 3),
            logo = art.LogoName,
            mascot = art.MascotName,
            partner,
            sources,
        }, Web);
    }

    /// <summary>A daily draft's graphic as it was written: what was drawn and what it was written from.</summary>
    private sealed record Kept(string? Burst, string? Line, string? Partner, JsonElement? Sources, Guid? PartnerRunId, int? Passages, List<string>? Headlines);

    /// <summary>
    /// Draws a written day's graphics again from what each draft keeps (its headline, its starburst's words, its line, its partner), with
    /// the plan's art as it is now, and saves each draft with its new graphic in one write that keeps its words and puts it back to waiting.
    /// The writer is not asked anything. The old graphics stay on the media server. Refused while the plan is writing a day.
    /// </summary>
    public async Task<Result<IReadOnlyList<(AgentRunDraft Before, AgentRunDraft After)>>> RedrawAsync(DailyPostPlan plan, DateOnly day, CancellationToken ct)
    {
        if (plan.LastState == DailyPostPlanStates.Running)
            return Result<IReadOnlyList<(AgentRunDraft, AgentRunDraft)>>.Failure("The plan is writing a day; draw its graphics again once it ends.", StoreFailureCodes.Conflict);
        var listed = await drafts.ListAsync(plan.WorkspaceId, StoreLimits.MaxListLimit, ct).ConfigureAwait(false);
        if (!listed.IsSuccess) return Result<IReadOnlyList<(AgentRunDraft, AgentRunDraft)>>.Failure($"The drafts could not be read: {listed.Error}", listed.ErrorCode!);
        // The drafts written for the day, wherever they were moved (migration 0135); each keeps its time.
        var day_drafts = listed.Value!.Where(d => d.Method == AgentRunDraftMethods.DailyPost && (d.WrittenFor ?? d.PlannedFor) == day).ToList();
        if (day_drafts.Count == 0) return Result<IReadOnlyList<(AgentRunDraft, AgentRunDraft)>>.Failure($"No daily draft is planned for {day:yyyy-MM-dd}.", StoreFailureCodes.NotFound);
        var kind = day_drafts[0].PostKind ?? DailyPostKinds.On(day);

        var staged = new List<Guid>();
        try
        {
            var art = await graphics.ArtAsync(plan.WorkspaceId, plan, ct).ConfigureAwait(false);
            var redrawn = new List<NewDailyDraft>(day_drafts.Count);
            foreach (var draft in day_drafts)
            {
                var kept = draft.Graphic?.Deserialize<Kept>(Web) ?? throw new DailyPostRefusal($"The {draft.Platform} draft keeps no record of its graphic's words.");
                var partner = kept.Partner ?? DailyPostWriter.PartnerNameOf(plan.PartnerUrl);
                var words = new DailyPostWords(draft.Platform, draft.Title ?? "", kept.Burst ?? "", kept.Line ?? "", draft.BodyText);
                var orangeLine = DailyPostGraphics.OrangeLine(kind, partner);
                var (mediaId, heroShare) = await graphics.StageAsync(plan.WorkspaceId, words, art, day, ct).ConfigureAwait(false);
                staged.Add(mediaId);
                redrawn.Add(new NewDailyDraft(draft.Platform, words.Headline, draft.BodyText, mediaId,
                    GraphicOf(words, orangeLine, art, heroShare,
                        (object?)kept.Sources ?? new { partnerRunId = kept.PartnerRunId, passages = kept.Passages, headlines = kept.Headlines ?? [] }, partner)));
            }

            var saved = await dailyDrafts.SaveDailyAsync(plan.WorkspaceId, new SaveDailyDraftsCommand(day, kind, redrawn), ct).ConfigureAwait(false);
            if (!saved.IsSuccess) throw new DailyPostRefusal($"The day's drafts could not be saved with their new graphics: {saved.Error}");
            staged.Clear();
            foreach (var draft in saved.Value!) await notifier.DraftUpdatedAsync(plan.WorkspaceId, draft.Id, CancellationToken.None).ConfigureAwait(false);
            return Result<IReadOnlyList<(AgentRunDraft, AgentRunDraft)>>.Success(
                day_drafts.Select(before => (before, saved.Value!.Single(after => after.Platform == before.Platform))).ToList());
        }
        catch (DailyPostRefusal ex)
        {
            foreach (var mediaId in staged) await graphics.AbandonAsync(plan.WorkspaceId, mediaId).ConfigureAwait(false);
            return Result<IReadOnlyList<(AgentRunDraft, AgentRunDraft)>>.Failure(ex.Message, StoreFailureCodes.InvalidRequest);
        }
    }

    private async Task FinishAsync(DailyPostPlan plan, DateOnly day, string state, string? error)
    {
        var finished = await plans.FinishDayAsync(plan.Id, new FinishDailyPostDayCommand(day, state, error), CancellationToken.None).ConfigureAwait(false);
        if (!finished.IsSuccess) LogNotFinished(plan.Id, day, state, finished.Error);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Daily plan {PlanId}: {Day}'s {Place} post was not saved: a draft written for another day was moved onto that place, and keeps it.")]
    private partial void LogPlaceKept(Guid planId, DateOnly day, string place);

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

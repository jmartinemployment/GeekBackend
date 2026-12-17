using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>What an approved draft's scheduling came to, before it is recorded.</summary>
public sealed record DraftPublishDecision(string State, DateTimeOffset PublishAt, Guid? PostId, string? Note);

/// <summary>
/// Approving is scheduling (Jeff, 9 Dec 2026): an approved daily or campaign draft is scheduled on its place's connected account for its
/// slot, through <see cref="DraftPosts"/>, the Planner's own Schedule, with no other step. Its slot is a campaign draft's planned instant,
/// or a daily draft's day at its plan's hour in the plan's time zone (7:00 AM America/New_York when the workspace has no plan).
/// <list type="bullet">
/// <item>Its place has one connected account (not a demo one; a LinkedIn Page for LinkedIn): it is scheduled, and its post publishes it
/// at its slot.</item>
/// <item>Its place has none yet: it waits (<see cref="DraftPublishStates.WaitingAccount"/>) and is looked at again when the Planner reads
/// the drafts and finds the account connected, at GeekAPI's start, and at the latest <see cref="FinalCheckLead"/> before its slot,
/// by a timer on GeekAPI's scheduler (no polling). Still none by then: it is missed.</item>
/// <item>Its slot has passed, or is nearer than <see cref="MinLead"/>: it is missed (<see cref="DraftPublishStates.Missed"/>) and never
/// published late.</item>
/// <item>Anything the schedule refuses (two accounts of the place, a kind not published) is refused, with the schedule's words.</item>
/// </list>
/// Each draft is taken by one compare-and-set before anything is written, so approving twice, or two GeekAPI instances, never make two
/// posts; GeekRepository's one-post-under-way rule stands behind it.
/// </summary>
public sealed partial class ApprovedDrafts(
    IDraftPublishStore store,
    ISocialAccountStore accounts,
    IDailyPostPlanStore plans,
    IPostStore posts,
    DraftPosts draftPosts,
    IAgentRunNotifier notifier,
    IScheduler scheduler,
    TimeProvider clock,
    ILogger<ApprovedDrafts> logger)
{
    /// <summary>The last look at a draft waiting for its account, this long before its slot: a post is scheduled that far ahead at least.</summary>
    public static readonly TimeSpan FinalCheckLead = TimeSpan.FromMinutes(5);

    /// <summary>A slot nearer than this when the draft would be scheduled is missed: the post could not be armed in time.</summary>
    public static readonly TimeSpan MinLead = TimeSpan.FromMinutes(1);

    /// <summary>A daily draft's hour when the workspace has no plan to say it.</summary>
    public const short DefaultDailyHour = 7;

    public const string DefaultTimeZone = "America/New_York";

    /// <summary>What one pass knows of a workspace, read once: its accounts and its daily plan.</summary>
    internal sealed class Known(Guid workspaceId)
    {
        public Guid WorkspaceId { get; } = workspaceId;
        public IReadOnlyList<SocialAccount>? Accounts { get; set; }
        public string? AccountsProblem { get; set; }
        public (short Hour, string TimeZone)? Daily { get; set; }
    }

    /// <summary>
    /// Schedules each approved daily or campaign draft of <paramref name="approved"/> (the approve routes), and answers each as it ended;
    /// a draft not approved, of another method, or already settled is answered as it is.
    /// </summary>
    public async Task<IReadOnlyList<AgentRunDraft>> ScheduleAsync(Guid workspaceId, IReadOnlyList<AgentRunDraft> approved, CancellationToken ct)
    {
        var known = new Known(workspaceId);
        var answered = new List<AgentRunDraft>(approved.Count);
        foreach (var draft in approved)
        {
            var settled = draft.ReviewState == DraftReviewStates.Approved && AgentRunDraftMethods.Planned.Contains(draft.Method)
                ? await AttemptAsync(draft.Id, known, ct).ConfigureAwait(false)
                : null;
            answered.Add(settled ?? draft);
        }

        return answered;
    }

    /// <summary>
    /// The approved drafts of <paramref name="listed"/> the program looks at again now, on GeekAPI's scheduler: what the Planner's read of
    /// the drafts does (and GeekAPI's start, through <see cref="ApprovedDraftWork"/>).
    /// <list type="bullet">
    /// <item>One waiting for its account whose place now has one connected.</item>
    /// <item>One refused (Jeff, 16 Dec 2026: drafts refused by a check since lifted stayed refused, showing the old reason, until he
    /// edited or moved them): its slot still ahead, the scheduling checks run again and it is scheduled if they pass, or stays refused
    /// with today's reason; its slot passed, it is missed, never published late.</item>
    /// <item>One scheduled whose post no longer exists (Gusto's Google draft aaec17d1 named post ab60a542, gone since 13 Dec, after it
    /// had published): settled as not scheduled, saying when it was published if it was. It is never scheduled again or sent.</item>
    /// </list>
    /// Nothing is read when no listed draft needs a look. A draft approved before approving scheduled (its state null) is never picked
    /// up here: it is scheduled only when it is approved again. The claim is one compare-and-set, so a look never makes a second post.
    /// </summary>
    public async Task WakeConnectedAsync(Guid workspaceId, IReadOnlyList<AgentRunDraft> listed, CancellationToken ct)
    {
        var approved = listed.Where(d => d.ReviewState == DraftReviewStates.Approved && AgentRunDraftMethods.Planned.Contains(d.Method)).ToList();
        var waiting = approved.Where(d => d.PublishState == DraftPublishStates.WaitingAccount).ToList();
        var refused = approved.Where(d => d.PublishState == DraftPublishStates.Refused).ToList();
        var scheduled = approved.Where(d => d.PublishState == DraftPublishStates.Scheduled).ToList();
        var now = clock.GetUtcNow();
        var look = new List<Guid>(refused.Select(d => d.Id));

        if (waiting.Count > 0)
        {
            var read = await accounts.ListAsync(workspaceId, ct).ConfigureAwait(false);
            if (read.IsSuccess) look.AddRange(waiting.Where(d => AccountsFor(d.Platform, read.Value!).Count > 0).Select(d => d.Id));
        }

        if (scheduled.Count > 0)
        {
            // A post missing from this read is only a reason to look: the claim takes the draft only if its post is truly gone.
            var read = await posts.ListAsync(workspaceId, null, StoreLimits.MaxListLimit, ct).ConfigureAwait(false);
            if (read.IsSuccess)
            {
                var existing = read.Value!.Select(p => p.Id).ToHashSet();
                look.AddRange(scheduled.Where(d => d.PostId is not { } named || !existing.Contains(named)).Select(d => d.Id));
            }
        }

        foreach (var id in look) scheduler.Watch(new ScheduledItem(ApprovedDraftWork.KindName, id, now));
    }

    /// <summary>
    /// Takes the draft, decides, records how it ended and announces it; a draft left waiting gets its timer for the last look. Answers
    /// the draft as recorded, or null when it was not taken (settled, or another caller has it).
    /// </summary>
    internal async Task<AgentRunDraft?> AttemptAsync(Guid draftId, Known? known, CancellationToken ct)
    {
        var claimed = await store.ClaimPublishAsync(draftId, ct).ConfigureAwait(false);
        if (!claimed.IsSuccess) return claimed.ErrorCode == StoreFailureCodes.Conflict ? await SettlePostGoneAsync(draftId, ct).ConfigureAwait(false) : null;
        var draft = claimed.Value!;
        known = known is not null && known.WorkspaceId == draft.WorkspaceId ? known : new Known(draft.WorkspaceId);

        DraftPublishDecision decision;
        try
        {
            // Looked at before (refused): a post of it still scheduled or being sent publishes it, and no
            // second one is made, whatever its slot.
            decision = (draft.PostId is not null || draft.PublishNote is not null ? await LivePostOfAsync(draft, ct).ConfigureAwait(false) : null)
                ?? await DecideAsync(draft, known, clock.GetUtcNow(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never left being scheduled: it waits, and is looked at again (at the latest before its slot).
            LogFault(ex, draft.Id);
            var at = await SlotOfAsync(draft, known, ct).ConfigureAwait(false);
            decision = new DraftPublishDecision(DraftPublishStates.WaitingAccount, at, null,
                $"It could not be scheduled just now ({ex.GetType().Name}); it is tried again before its slot.");
        }

        var finished = await store.FinishPublishAsync(draft.Id, new FinishDraftPublishCommand(decision.State, decision.PublishAt, decision.PostId, decision.Note), ct)
            .ConfigureAwait(false);
        if (!finished.IsSuccess)
        {
            LogNotFinished(draft.Id, decision.State, finished.Error);
            return null;
        }

        if (decision.State == DraftPublishStates.WaitingAccount)
            scheduler.Watch(new ScheduledItem(ApprovedDraftWork.KindName, draft.Id, decision.PublishAt - FinalCheckLead));
        // Announced only when something changed: a look that came out as before (a draft still refused for the same reason) is not
        // announced, so the Planner's read that asked for it is not asked again, and again.
        var unchanged = decision.State is DraftPublishStates.Refused or DraftPublishStates.WaitingAccount
            && decision.Note == draft.PublishNote && decision.PostId == draft.PostId && decision.PublishAt == draft.PublishAt;
        if (!unchanged) await notifier.DraftUpdatedAsync(draft.WorkspaceId, draft.Id, CancellationToken.None).ConfigureAwait(false);
        LogSettled(draft.Id, draft.Platform, decision.State, decision.PublishAt, decision.Note);
        return finished.Value;
    }

    /// <summary>
    /// A draft not taken to be scheduled that is scheduled while the post it names is gone (Gusto's Google draft aaec17d1, published on
    /// 13 Dec, then its scheduled post ab60a542 removed): settled as not scheduled, saying when it was published if it was. It is never
    /// scheduled again here and nothing is sent. Null for any other draft (settled, or another caller has it).
    /// </summary>
    private async Task<AgentRunDraft?> SettlePostGoneAsync(Guid draftId, CancellationToken ct)
    {
        var settled = await store.SettlePostGoneAsync(draftId, ct).ConfigureAwait(false);
        if (!settled.IsSuccess) return null;
        var draft = settled.Value!;
        await notifier.DraftUpdatedAsync(draft.WorkspaceId, draft.Id, CancellationToken.None).ConfigureAwait(false);
        LogSettled(draft.Id, draft.Platform, "not scheduled", draft.PublishAt ?? clock.GetUtcNow(), draft.PublishNote);
        return draft;
    }

    /// <summary>How the draft's scheduling comes out at <paramref name="now"/>, scheduling its post when it can.</summary>
    internal async Task<DraftPublishDecision> DecideAsync(AgentRunDraft draft, Known known, DateTimeOffset now, CancellationToken ct)
    {
        var at = await SlotOfAsync(draft, known, ct).ConfigureAwait(false);
        var place = DailyPostWriter.PlaceWords(draft.Platform);
        if (at - now < MinLead)
            return new DraftPublishDecision(DraftPublishStates.Missed, at, null,
                $"Its slot, {Words(at)}, had passed when it was to be scheduled, so it is not published.");

        var final = now >= at - FinalCheckLead;
        if (PostPlatforms.CopiedOut(draft.Platform) is { } copiedOut)
            return new DraftPublishDecision(final ? DraftPublishStates.Missed : DraftPublishStates.WaitingAccount, at, null, copiedOut);

        if (known.Accounts is null && known.AccountsProblem is null)
        {
            var read = await accounts.ListAsync(draft.WorkspaceId, ct).ConfigureAwait(false);
            if (read.IsSuccess) known.Accounts = read.Value;
            else known.AccountsProblem = read.Error;
        }

        if (known.Accounts is null)
            throw new InvalidOperationException($"The connected accounts could not be read: {known.AccountsProblem}");

        var through = AccountsFor(draft.Platform, known.Accounts);
        if (through.Count == 0)
            return final
                ? new DraftPublishDecision(DraftPublishStates.Missed, at, null, $"No {place} account was connected by its slot, {Words(at)}, so it is not published.")
                : new DraftPublishDecision(DraftPublishStates.WaitingAccount, at, null,
                    $"No {place} account is connected yet. It is scheduled for {Words(at)} once one connects.");
        if (through.Count > 1)
            return new DraftPublishDecision(DraftPublishStates.Refused, at, null,
                $"{through.Count} {place} accounts are connected, so it was not scheduled on its own: schedule it in the Planner's list through the one it goes to.");

        if (draftPosts.Refusal(draft) is { } cannot) return new DraftPublishDecision(DraftPublishStates.Refused, at, null, cannot);

        var account = through[0];
        var created = await draftPosts.ScheduleAsync(draft.WorkspaceId, draft, account.Id, at, null, ct).ConfigureAwait(false);
        if (created.IsSuccess)
            return new DraftPublishDecision(DraftPublishStates.Scheduled, at, created.Value!.Id, $"Scheduled on {account.DisplayName} for {Words(at)}.");

        // Already scheduled through that account (a schedule by hand, or an earlier pass): that post publishes it.
        if (created.ErrorCode == StoreFailureCodes.Conflict && await PostOfAsync(draft, account.Id, ct).ConfigureAwait(false) is { } existing)
            return new DraftPublishDecision(DraftPublishStates.Scheduled, existing.ScheduledFor, existing.Id, $"Already scheduled on {account.DisplayName}.");
        return new DraftPublishDecision(DraftPublishStates.Refused, at, null, created.Error);
    }

    /// <summary>The connected accounts a draft for <paramref name="place"/> is sent through: real ones, of its network (a LinkedIn Page for LinkedIn).</summary>
    public static IReadOnlyList<SocialAccount> AccountsFor(string place, IReadOnlyList<SocialAccount> connected) =>
        connected.Where(a => a.Status == SocialAccountStatuses.Connected && !a.Demo && a.Platform == AccountPlatformOf(place)).ToList();

    /// <summary>The account a daily or campaign place is posted through.</summary>
    public static string AccountPlatformOf(string place) => place == PostPlatforms.LinkedIn ? SocialAccountPlatforms.LinkedInOrganization : place;

    /// <summary>The instant the draft is to publish: a campaign draft's slot; a daily draft's day at its plan's hour and time zone.</summary>
    internal async Task<DateTimeOffset> SlotOfAsync(AgentRunDraft draft, Known known, CancellationToken ct)
    {
        if (draft.PlannedAt is { } planned) return planned;
        if (draft.PlannedFor is not { } day) throw new InvalidOperationException("A daily draft has no day.");
        if (known.Daily is null)
        {
            var read = await plans.ListAsync(draft.WorkspaceId, ct).ConfigureAwait(false);
            var plan = read.IsSuccess ? read.Value!.FirstOrDefault() : null;
            known.Daily = plan is null ? (DefaultDailyHour, DefaultTimeZone) : (plan.Hour, plan.TimeZone);
        }

        return DailySlot(day, known.Daily.Value.Hour, known.Daily.Value.TimeZone);
    }

    /// <summary>A daily draft's slot: its day at <paramref name="hour"/> o'clock in <paramref name="timeZone"/> (New York's when unknown).</summary>
    public static DateTimeOffset DailySlot(DateOnly day, short hour, string timeZone)
    {
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(DefaultTimeZone);
        }

        var wall = day.ToDateTime(new TimeOnly(hour, 0), DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall)).ToUniversalTime();
    }

    /// <summary>The draft settled as scheduled by a post of it still scheduled or being sent, or null when it has none.</summary>
    private async Task<DraftPublishDecision?> LivePostOfAsync(AgentRunDraft draft, CancellationToken ct)
    {
        var listed = await posts.ListAsync(draft.WorkspaceId, null, StoreLimits.MaxListLimit, ct).ConfigureAwait(false);
        if (!listed.IsSuccess) throw new InvalidOperationException($"Its posts could not be read: {listed.Error}");
        var live = listed.Value!.Where(p => p.DraftId == draft.Id && p.Status is PostStatuses.Scheduled or PostStatuses.Publishing)
            .OrderBy(p => p.ScheduledFor).FirstOrDefault();
        return live is null ? null : new DraftPublishDecision(DraftPublishStates.Scheduled, live.ScheduledFor, live.Id, $"Scheduled for {Words(live.ScheduledFor)}.");
    }

    private async Task<Post?> PostOfAsync(AgentRunDraft draft, Guid accountId, CancellationToken ct)
    {
        var listed = await posts.ListAsync(draft.WorkspaceId, PostStatuses.Scheduled, StoreLimits.MaxListLimit, ct).ConfigureAwait(false);
        return listed.IsSuccess ? listed.Value!.FirstOrDefault(p => p.DraftId == draft.Id && p.AccountId == accountId) : null;
    }

    /// <summary>An instant as Jeff reads it: in New York, "Thu 10 Dec, 9:00 AM ET".</summary>
    public static string Words(DateTimeOffset at)
    {
        var local = TimeZoneInfo.ConvertTime(at, TimeZoneInfo.FindSystemTimeZoneById(DefaultTimeZone));
        return local.ToString("ddd d MMM, h:mm tt", System.Globalization.CultureInfo.InvariantCulture) + " ET";
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Approved draft {DraftId} ({Platform}): {State}, for {PublishAt}. {Note}")]
    private partial void LogSettled(Guid draftId, string platform, string state, DateTimeOffset publishAt, string? note);

    [LoggerMessage(Level = LogLevel.Error, Message = "Approved draft {DraftId} could not be scheduled.")]
    private partial void LogFault(Exception ex, Guid draftId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Approved draft {DraftId}: its scheduling ({State}) could not be recorded: {Error}")]
    private partial void LogNotFinished(Guid draftId, string state, string? error);
}

/// <summary>
/// The last look at approved drafts on GeekAPI's scheduler (one single-shot timer per draft, no polling): a draft waiting for its account
/// is looked at again <see cref="ApprovedDrafts.FinalCheckLead"/> before its slot, and one the Planner's read found connected is looked at
/// now. At GeekAPI's start every draft waiting for its account is loaded with its last look, one refused or scheduled with its post gone
/// is looked at now, and one left being scheduled by an earlier start is settled by the post it made, or waits again. A draft approved
/// and never looked at (approved before approving scheduled) is left as it is: it is scheduled only when Jeff approves it again. A store
/// that cannot answer is logged and the start goes on: these drafts are looked at again by the next approval, read or start, never left
/// to stop GeekAPI.
/// </summary>
public sealed partial class ApprovedDraftWork(IServiceScopeFactory scopes, TimeProvider clock, ILogger<ApprovedDraftWork> logger) : IScheduledWork
{
    public const string KindName = "approved-draft";

    public string Kind => KindName;

    /// <summary>Never too late to look: a draft whose slot has passed is missed by the look itself, in its own words.</summary>
    public string? TooLate(TimeSpan late) => null;

    public async Task<Result<IReadOnlyList<ScheduledItem>>> LoadAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IDraftPublishStore>();
        var listed = await store.ListUnsettledAsync(ct).ConfigureAwait(false);
        if (!listed.IsSuccess)
        {
            LogNotLoaded(listed.Error);
            return Result<IReadOnlyList<ScheduledItem>>.Success([]);
        }

        var now = clock.GetUtcNow();
        var items = new List<ScheduledItem>();
        foreach (var draft in listed.Value!)
        {
            if (draft.PublishState == DraftPublishStates.Scheduling)
            {
                await SettleLeftAsync(scope.ServiceProvider, draft, ct).ConfigureAwait(false);
                items.Add(new ScheduledItem(KindName, draft.Id, now));
            }
            else if (draft.PublishState == DraftPublishStates.WaitingAccount && draft.PublishAt is { } at)
                items.Add(new ScheduledItem(KindName, draft.Id, at - ApprovedDrafts.FinalCheckLead));
            else if (draft.PublishState is DraftPublishStates.Refused or DraftPublishStates.Scheduled)
                // Refused, or scheduled with its post gone (GeekRepository lists only those): looked at again now.
                items.Add(new ScheduledItem(KindName, draft.Id, now));
        }

        LogLoaded(items.Count);
        return Result<IReadOnlyList<ScheduledItem>>.Success(items);
    }

    public Task<ScheduledClaim> ClaimAsync(ScheduledItem item, CancellationToken ct) =>
        Task.FromResult(ScheduledClaim.Taken(new Look(scopes, item.Id)));

    /// <summary>
    /// A draft an earlier start left being scheduled: the post it made, if any, schedules it; otherwise it waits and is looked at again.
    /// </summary>
    private async Task SettleLeftAsync(IServiceProvider services, AgentRunDraft draft, CancellationToken ct)
    {
        var store = services.GetRequiredService<IDraftPublishStore>();
        var posts = services.GetRequiredService<IPostStore>();
        var listed = await posts.ListAsync(draft.WorkspaceId, null, StoreLimits.MaxListLimit, ct).ConfigureAwait(false);
        var made = listed.IsSuccess
            ? listed.Value!.FirstOrDefault(p => p.DraftId == draft.Id && p.Status is PostStatuses.Scheduled or PostStatuses.Publishing or PostStatuses.Published)
            : null;
        var at = draft.PublishAt ?? draft.PlannedAt ?? clock.GetUtcNow();
        var command = made is not null
            ? new FinishDraftPublishCommand(DraftPublishStates.Scheduled, made.ScheduledFor, made.Id, "Scheduled before GeekAPI stopped.")
            : new FinishDraftPublishCommand(DraftPublishStates.WaitingAccount, at, null, "GeekAPI stopped while it was being scheduled; it is looked at again.");
        var finished = await store.FinishPublishAsync(draft.Id, command, ct).ConfigureAwait(false);
        if (!finished.IsSuccess) LogNotSettled(draft.Id, finished.Error);
    }

    /// <summary>One look at one draft, in a scope of its own: <see cref="ApprovedDrafts.AttemptAsync"/> takes it, decides and records.</summary>
    private sealed class Look(IServiceScopeFactory scopes, Guid draftId) : IClaimedItem
    {
        public async Task<ScheduledOutcome> RunAsync(CancellationToken ct)
        {
            await using var scope = scopes.CreateAsyncScope();
            var drafts = scope.ServiceProvider.GetRequiredService<ApprovedDrafts>();
            var settled = await drafts.AttemptAsync(draftId, null, ct).ConfigureAwait(false);
            return ScheduledOutcome.Succeeded(settled?.PublishState ?? "settled already");
        }

        public Task FinishAsync(ScheduledOutcome outcome, CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The approved drafts not yet scheduled could not be read at GeekAPI's start: {Error}. They are looked at again by the next approval or read.")]
    private partial void LogNotLoaded(string? error);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} approved draft(s) not yet scheduled were loaded.")]
    private partial void LogLoaded(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Approved draft {DraftId}, left being scheduled, could not be settled: {Error}")]
    private partial void LogNotSettled(Guid draftId, string? error);
}

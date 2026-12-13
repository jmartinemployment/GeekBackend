namespace GeekApplication.Models.Catering;

/// <summary>
/// A quote's stage (blueprint Sprint 7.1, Reference: Quote stage). New and Contacted are before any Send; Sent, Viewed and Accepted are
/// set by the system from the newest link and the acceptance; Confirmed is the booking's job confirmed; Lost is staff's, with a reason.
/// </summary>
public static class CateringQuoteStages
{
    public const string New = "new";
    public const string Contacted = "contacted";
    public const string Sent = "sent";
    public const string Viewed = "viewed";
    public const string Accepted = "accepted";
    public const string Confirmed = "confirmed";
    public const string Lost = "lost";

    /// <summary>Every stage, in pipeline order.</summary>
    public static readonly IReadOnlyList<string> All = [New, Contacted, Sent, Viewed, Accepted, Confirmed, Lost];

    /// <summary>The stages an open quote can be in: what the Quotes list and board show, with Lost for the last 30 days.</summary>
    public static readonly IReadOnlyList<string> Open = [New, Contacted, Sent, Viewed, Accepted];

    /// <summary>How long a lost quote stays on the Quotes list's "Lost (30 days)".</summary>
    public const int LostWindowDays = 30;

    public static bool IsKnown(string? stage) => stage is not null && All.Contains(stage);
}

/// <summary>When each stage's fact happened; null when it has not.</summary>
public sealed record CateringStageFacts(
    DateTime CreatedAt,
    DateTime? ContactedAt,
    DateTime? SentAt,
    DateTime? ViewedAt,
    DateTime? AcceptedAt,
    DateTime? ConfirmedAt,
    DateTime? LostAt);

/// <summary>A stage and the moment the quote entered it (the "In stage" age counts from Since).</summary>
public sealed record CateringStage(string Stage, DateTime Since);

/// <summary>The quote pipeline's rules (Sprint 7): the stage, follow-up days, the business's lists, and what staff may do in each stage.</summary>
public static class CateringQuotePipeline
{
    public const int MaxListItems = 30;
    public const int MaxListItemLength = 60;
    public const int MaxActivityLength = 2000;
    public const int DefaultUnopenedDays = 3;
    public const int DefaultUnansweredDays = 2;

    public static readonly IReadOnlyList<string> DefaultLostReasons = ["Price", "Date not available", "Chose another caterer", "Event cancelled", "No reply"];
    public static readonly IReadOnlyList<string> DefaultLeadSources = ["Website", "Phone", "Email", "Referral", "Repeat client", "Walk-in"];

    /// <summary>
    /// The stage: Lost, then Confirmed, Accepted, Viewed, Sent, Contacted, New, whichever holds first. Viewed is the newest link's first
    /// open, so a quote sent again is Sent until the new link is opened.
    /// </summary>
    public static CateringStage StageOf(CateringStageFacts f)
    {
        if (f.LostAt is { } lost) return new(CateringQuoteStages.Lost, lost);
        if (f.ConfirmedAt is { } confirmed) return new(CateringQuoteStages.Confirmed, confirmed);
        if (f.AcceptedAt is { } accepted) return new(CateringQuoteStages.Accepted, accepted);
        if (f.SentAt is { } sent)
            return f.ViewedAt is { } viewed && viewed >= sent ? new(CateringQuoteStages.Viewed, viewed) : new(CateringQuoteStages.Sent, sent);
        if (f.ContactedAt is { } contacted) return new(CateringQuoteStages.Contacted, contacted);
        return new(CateringQuoteStages.New, f.CreatedAt);
    }

    /// <summary>Whole days between two local days, never below zero ("In stage 2 days").</summary>
    public static int DaysBetween(DateOnly from, DateOnly to) => Math.Max(0, to.DayNumber - from.DayNumber);

    /// <summary>
    /// The follow-up day a fact sets (7.7): a Send asks again after the unopened days, the first open after the unanswered days, and
    /// a logged follow-up or call from today by whichever applies to the quote's stage now.
    /// </summary>
    public static DateOnly FollowUpAfter(DateOnly day, string stage, int unopenedDays, int unansweredDays) =>
        day.AddDays(stage == CateringQuoteStages.Viewed ? unansweredDays : unopenedDays);

    /// <summary>Stages a follow-up is kept in. Accepted, Confirmed and Lost clear it.</summary>
    public static bool KeepsFollowUp(string stage) => stage is CateringQuoteStages.New or CateringQuoteStages.Contacted or CateringQuoteStages.Sent or CateringQuoteStages.Viewed;

    /// <summary>Today's words for a due follow-up, by stage: how long since it was sent or opened, or the day staff chose.</summary>
    public static string FollowUpNote(CateringStage stage, DateOnly sinceDay, DateOnly today) => stage.Stage switch
    {
        CateringQuoteStages.Sent => $"Quote not opened for {Days(DaysBetween(sinceDay, today))}",
        CateringQuoteStages.Viewed => $"Opened, not answered for {Days(DaysBetween(sinceDay, today))}",
        _ => "Follow-up due",
    };

    public static string Days(int n) => n == 1 ? "1 day" : $"{n} days";

    /// <summary>Why staff can't mark this quote lost, or null. An accepted or confirmed quote is the job's now.</summary>
    public static string? LostRefusal(string stage) => stage switch
    {
        CateringQuoteStages.Lost => "This quote is already marked lost.",
        CateringQuoteStages.Accepted => "The client accepted this quote. Cancel the job instead.",
        CateringQuoteStages.Confirmed => "This quote is a confirmed job. Cancel the job instead.",
        _ => null,
    };

    /// <summary>Why staff can't mark this quote contacted, or null: only a New quote can be.</summary>
    public static string? ContactedRefusal(string stage) =>
        stage == CateringQuoteStages.New ? null : "Only a new quote can be marked contacted.";

    /// <summary>The reason, as written on the business's list, or null when it is not one of them (case aside).</summary>
    public static string? ReasonOn(IReadOnlyList<string> reasons, string? reason)
    {
        var wanted = reason?.Trim();
        if (string.IsNullOrEmpty(wanted)) return null;
        return reasons.FirstOrDefault(r => string.Equals(r, wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A list as Settings › Lists saves it: trimmed, blanks dropped, one to 30 items of at most 60 characters, no repeats (case aside).
    /// The cleaned list is in <paramref name="cleaned"/>; the refusal is in words.
    /// </summary>
    public static string? CheckList(string what, IReadOnlyList<string>? items, out IReadOnlyList<string> cleaned)
    {
        cleaned = (items ?? []).Select(i => (i ?? "").Trim()).Where(i => i.Length > 0).ToList();
        if (cleaned.Count == 0) return $"Keep at least one {what}.";
        if (cleaned.Count > MaxListItems) return $"Keep at most {MaxListItems} {what}s.";
        if (cleaned.FirstOrDefault(i => i.Length > MaxListItemLength) is { } longOne)
            return $"\"{longOne[..20]}…\" is longer than {MaxListItemLength} characters.";
        var repeat = cleaned.GroupBy(i => i, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        return repeat is null ? null : $"\"{repeat.Key}\" is on the list twice.";
    }

    /// <summary>Follow-up days are 1 to 30.</summary>
    public static string? CheckDays(int? unopened, int? unanswered) =>
        unopened is < 1 or > 30 || unanswered is < 1 or > 30 ? "Follow-up days are 1 to 30." : null;
}

/// <summary>What staff log on a quote (7.4): a follow-up, a call or a note. The system logs contacted, lost and reopened.</summary>
public static class CateringQuoteActivityKinds
{
    public const string FollowUp = "follow_up";
    public const string Call = "call";
    public const string Note = "note";
    public const string Contacted = "contacted";
    public const string Lost = "lost";
    public const string Reopened = "reopened";

    /// <summary>The kinds staff log by hand.</summary>
    public static readonly IReadOnlyList<string> Logged = [FollowUp, Call, Note];

    /// <summary>Why this entry can't be logged, or null. A note needs words; a follow-up or call may be bare.</summary>
    public static string? Check(string? kind, string? body)
    {
        if (kind is null || !Logged.Contains(kind)) return "Log a follow-up, a call or a note.";
        var text = body?.Trim() ?? "";
        if (kind == Note && text.Length == 0) return "Write the note.";
        return text.Length > CateringQuotePipeline.MaxActivityLength ? $"Keep it under {CateringQuotePipeline.MaxActivityLength} characters." : null;
    }

    /// <summary>The Activity line's words.</summary>
    public static string Text(string kind, string? body, string? by, string? reason = null)
    {
        var who = string.IsNullOrWhiteSpace(by) ? "" : $" by {by}";
        var what = kind switch
        {
            FollowUp => $"Followed up{who}",
            Call => $"Call logged{who}",
            Note => $"Note{who}",
            Contacted => $"Marked contacted{who}",
            Lost => $"Marked lost{who}",
            Reopened => $"Reopened{who}",
            _ => kind,
        };
        var detail = string.IsNullOrWhiteSpace(body) ? "" : $": {body.Trim()}";
        return what + detail;
    }
}

/// <summary>The business's quote lists and follow-up days (Settings › Lists, 7.1, 7.7).</summary>
public sealed record CateringQuoteLists(
    IReadOnlyList<string> LostReasons,
    IReadOnlyList<string> LeadSources,
    int FollowUpUnopenedDays,
    int FollowUpUnansweredDays);

/// <summary>Settings › Lists' save: null keeps a field.</summary>
public sealed record UpdateCateringQuoteListsCommand(
    IReadOnlyList<string>? LostReasons = null,
    IReadOnlyList<string>? LeadSources = null,
    int? FollowUpUnopenedDays = null,
    int? FollowUpUnansweredDays = null);

/// <summary>Where a quote stands (7.1, 7.4): its stage and since when, who marked it, its follow-up day, and the client's past jobs.</summary>
public sealed record CateringQuotePipelineFacts(
    string Stage,
    DateTime StageSince,
    DateTime? ContactedAt,
    DateTime? LostAt,
    string? LostReason,
    DateOnly? FollowUpOn,
    int BookedBefore,
    DateTime? LastBookedAt);

/// <summary>Mark lost (7.1): a reason from the business's list and an optional note.</summary>
public sealed record CateringMarkLostCommand(string? Reason, string? Note);

/// <summary>Log a follow-up, a call or a note on a quote (7.4, 7.7). Name is the person logging it, as GeekAPI knows them.</summary>
public sealed record CateringQuoteActivityCommand(string? Kind, string? Body, string UserId, string? UserName);

/// <summary>Who did a staff action on a quote: the token's subject and the person's name.</summary>
public sealed record CateringActor(string UserId, string? Name);

/// <summary>The quote's follow-up day, set or cleared by staff (7.4).</summary>
public sealed record CateringFollowUpCommand(DateOnly? On);

/// <summary>A staff member of the business (7.5), as last seen signing in.</summary>
public sealed record CateringPerson(string UserId, string Name, string? Email);

/// <summary>Records the signed-in person (7.5).</summary>
public sealed record CateringPersonCommand(string UserId, string? Name, string? Email);

/// <summary>What a task is about.</summary>
public static class CateringTaskSubjects
{
    public const string Quote = "quote";
    public const string Job = "job";
    public const string Account = "account";

    public static bool IsKnown(string? kind) => kind is Quote or Job or Account;
}

/// <summary>A task (7.5) on a quote, a job or an account, due on a day, owned by one person.</summary>
public sealed record CateringTask(
    Guid Id,
    string SubjectKind,
    string SubjectId,
    string? SubjectName,
    string Title,
    DateOnly DueOn,
    string OwnerId,
    string OwnerName,
    string CreatedBy,
    DateTime CreatedAt,
    DateTime? DoneAt);

/// <summary>Add a task (7.5). OwnerId null gives it to the person adding it.</summary>
public sealed record CateringAddTaskCommand(string? SubjectKind, string? SubjectId, string? Title, DateOnly? DueOn, string? OwnerId, string CreatedBy, string? CreatedByName);

public static class CateringTasks
{
    public const int MaxTitle = 200;

    /// <summary>Why this task can't be added, or null.</summary>
    public static string? Check(CateringAddTaskCommand command)
    {
        if (!CateringTaskSubjects.IsKnown(command.SubjectKind)) return "A task belongs to a quote, a job or an account.";
        if (string.IsNullOrWhiteSpace(command.SubjectId) || command.SubjectId.Trim().Length > 100) return "The task's record is missing.";
        var title = command.Title?.Trim() ?? "";
        if (title.Length == 0) return "Say what the task is.";
        if (title.Length > MaxTitle) return $"Keep the task under {MaxTitle} characters.";
        return command.DueOn is null ? "Choose the day it is due." : null;
    }
}

/// <summary>What a version says, for comparing it with the version before (7.4).</summary>
public sealed record CateringVersionShape(
    int? GuestCount,
    string? ServiceStyle,
    DateTime? DeliverByAt,
    string? Venue,
    IReadOnlyList<(string Name, int Quantity, string Status)> Lines,
    int? TotalCents);

public static class CateringVersionChanges
{
    /// <summary>
    /// The Versions tab's "changes from the previous version", in words: guests, style, the event's day or time, the venue, each line
    /// added, removed or changed in quantity or status, and the total. Empty when nothing a client would see changed.
    /// </summary>
    public static IReadOnlyList<string> Between(CateringVersionShape before, CateringVersionShape after)
    {
        var changes = new List<string>();
        if (before.GuestCount != after.GuestCount) changes.Add($"Guests {Or(before.GuestCount)} → {Or(after.GuestCount)}");
        if (before.ServiceStyle != after.ServiceStyle) changes.Add($"Style {Words(before.ServiceStyle)} → {Words(after.ServiceStyle)}");
        if (before.DeliverByAt != after.DeliverByAt) changes.Add("Event day or time changed");
        if (!string.Equals(before.Venue?.Trim(), after.Venue?.Trim(), StringComparison.Ordinal)) changes.Add("Venue changed");
        var old = before.Lines.GroupBy(l => l.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var now = after.Lines.GroupBy(l => l.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var line in after.Lines.Where(l => !old.ContainsKey(l.Name)).Select(l => l.Name).Distinct()) changes.Add($"Added {line}");
        foreach (var line in before.Lines.Where(l => !now.ContainsKey(l.Name)).Select(l => l.Name).Distinct()) changes.Add($"Removed {line}");
        foreach (var (name, line) in now)
        {
            if (!old.TryGetValue(name, out var was)) continue;
            if (was.Quantity != line.Quantity) changes.Add($"{name} {was.Quantity} → {line.Quantity}");
            if (was.Status != line.Status) changes.Add($"{name} now {line.Status}");
        }
        if (before.TotalCents is int a && after.TotalCents is int b && a != b)
            changes.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Total ${a / 100m:0.00} → ${b / 100m:0.00}"));
        return changes;
    }

    private static string Or(int? n) => n?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "not set";

    private static string Words(string? style) => style is null ? "not set" : style.Replace('_', ' ');
}

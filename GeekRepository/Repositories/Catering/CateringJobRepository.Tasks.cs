using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

/// <summary>
/// Tasks (Sprint 7.5): a task on a quote, a job or an account, due on a day and owned by one person, and the people of the business it
/// can be given to. My tasks on Today are the signed-in person's own, due today or before.
/// </summary>
public sealed partial class CateringJobRepository
{
    /// <summary>How long a done task stays in its record's list.</summary>
    private const int DoneTaskDays = 30;

    /// <summary>Records the signed-in person, so others can give them a task by name.</summary>
    public async Task<Result<CateringPerson>> SeePersonAsync(CateringPersonCommand command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command.UserId))
            return Result<CateringPerson>.Failure("Who is signed in is missing.", CateringFailureCodes.InvalidRequest);
        var name = Clip(command.Name, 120) ?? Clip(command.Email, 120) ?? "Staff member";
        var email = Clip(command.Email, 200);
        var row = await db.People.FirstOrDefaultAsync(x => x.UserId == command.UserId, ct);
        if (row is null)
        {
            row = new CateringPersonRow { UserId = command.UserId, Name = name, Email = email, LastSeenAt = DateTime.UtcNow };
            db.People.Add(row);
        }
        else
        {
            row.Name = name;
            row.Email = email;
            row.LastSeenAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        return Result<CateringPerson>.Success(new CateringPerson(row.UserId, row.Name, row.Email));
    }

    public async Task<Result<IReadOnlyList<CateringPerson>>> ListPeopleAsync(CancellationToken ct = default)
    {
        IReadOnlyList<CateringPerson> people = (await db.People.AsNoTracking().ToListAsync(ct))
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => new CateringPerson(x.UserId, x.Name, x.Email)).ToList();
        return Result<IReadOnlyList<CateringPerson>>.Success(people);
    }

    /// <summary>A record's tasks: open ones by due day, then the ones done in the last 30 days.</summary>
    public async Task<Result<IReadOnlyList<CateringTask>>> ListTasksAsync(string subjectKind, string subjectId, CancellationToken ct = default)
    {
        if (!CateringTaskSubjects.IsKnown(subjectKind))
            return Result<IReadOnlyList<CateringTask>>.Failure("A task belongs to a quote, a job or an account.", CateringFailureCodes.InvalidRequest);
        var since = DateTime.UtcNow.AddDays(-DoneTaskDays);
        var rows = await db.Tasks.AsNoTracking()
            .Where(x => x.SubjectKind == subjectKind && x.SubjectId == subjectId && (x.DoneAt == null || x.DoneAt >= since))
            .ToListAsync(ct);
        IReadOnlyList<CateringTask> tasks = rows
            .OrderBy(x => x.DoneAt is null ? 0 : 1).ThenBy(x => x.DueOn).ThenBy(x => x.CreatedAt)
            .Select(x => ToTask(x, null)).ToList();
        return Result<IReadOnlyList<CateringTask>>.Success(tasks);
    }

    /// <summary>My tasks on Today (7.5): the person's own open tasks due on or before <paramref name="through"/> (their location's today).</summary>
    public async Task<Result<IReadOnlyList<CateringTask>>> MyTasksAsync(string userId, DateOnly through, CancellationToken ct = default)
    {
        var rows = await db.Tasks.AsNoTracking()
            .Where(x => x.OwnerId == userId && x.DoneAt == null && x.DueOn <= through)
            .OrderBy(x => x.DueOn).ThenBy(x => x.CreatedAt)
            .ToListAsync(ct);
        var tasks = new List<CateringTask>();
        foreach (var row in rows) tasks.Add(ToTask(row, await SubjectNameAsync(row.SubjectKind, row.SubjectId, ct)));
        return Result<IReadOnlyList<CateringTask>>.Success(tasks);
    }

    /// <summary>
    /// Adds a task (7.5) to a quote, a job or an account that exists, for its owner (the person adding it when none is chosen, or anyone
    /// of the business who has signed in). Its due day refreshes Today when it comes.
    /// </summary>
    public async Task<Result<CateringTask>> AddTaskAsync(CateringAddTaskCommand command, CancellationToken ct = default)
    {
        if (CateringTasks.Check(command) is { } refusal) return Result<CateringTask>.Failure(refusal, CateringFailureCodes.InvalidRequest);
        var subjectId = command.SubjectId!.Trim();
        var location = await SubjectLocationAsync(command.SubjectKind!, subjectId, ct);
        if (location is null) return Result<CateringTask>.Failure("That record does not exist.", CateringFailureCodes.NotFound);
        var today = CateringTime.LocalDate(DateTime.UtcNow, await ZoneOfAsync(location.Value, ct));
        if (command.DueOn < today.AddDays(-1) || command.DueOn > today.AddDays(730))
            return Result<CateringTask>.Failure("Choose a due day from today to two years away.", CateringFailureCodes.InvalidRequest);

        var ownerId = string.IsNullOrWhiteSpace(command.OwnerId) ? command.CreatedBy : command.OwnerId.Trim();
        var owner = await db.People.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == ownerId, ct);
        string ownerName;
        if (owner is not null) ownerName = owner.Name;
        else if (ownerId == command.CreatedBy) ownerName = Clip(command.CreatedByName, 120) ?? "Me";
        else return Result<CateringTask>.Failure("Give the task to someone who has signed in to this business.", CateringFailureCodes.InvalidRequest);

        var row = new CateringTaskRow
        {
            Id = Guid.NewGuid(),
            SubjectKind = command.SubjectKind!,
            SubjectId = subjectId,
            Title = command.Title!.Trim(),
            DueOn = command.DueOn!.Value,
            OwnerId = ownerId,
            OwnerName = ownerName,
            CreatedBy = command.CreatedBy,
            CreatedAt = DateTime.UtcNow,
        };
        db.Tasks.Add(row);
        await ScheduleTaskAsync(row, location.Value, ct);
        await db.SaveChangesAsync(ct);
        return Result<CateringTask>.Success(ToTask(row, null));
    }

    /// <summary>Ticks a task done, or back to open.</summary>
    public async Task<Result<CateringTask>> SetTaskDoneAsync(Guid id, bool done, string userId, CancellationToken ct = default)
    {
        var row = await db.Tasks.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return Result<CateringTask>.Failure("That task does not exist.", CateringFailureCodes.NotFound);
        if (done && row.DoneAt is null)
        {
            row.DoneAt = DateTime.UtcNow;
            row.DoneBy = userId;
        }
        else if (!done && row.DoneAt is not null)
        {
            row.DoneAt = null;
            row.DoneBy = null;
        }
        var location = await SubjectLocationAsync(row.SubjectKind, row.SubjectId, ct);
        if (location is not null) await ScheduleTaskAsync(row, location.Value, ct);
        await db.SaveChangesAsync(ct);
        return Result<CateringTask>.Success(ToTask(row, null));
    }

    private static CateringTask ToTask(CateringTaskRow x, string? subjectName) =>
        new(x.Id, x.SubjectKind, x.SubjectId, subjectName, x.Title, x.DueOn, x.OwnerId, x.OwnerName, x.CreatedBy, Utc(x.CreatedAt), UtcOrNull(x.DoneAt));

    /// <summary>The location whose time a task's day is counted in, or null when the record does not exist. An account uses the first location.</summary>
    private async Task<Guid?> SubjectLocationAsync(string kind, string subjectId, CancellationToken ct)
    {
        switch (kind)
        {
            case CateringTaskSubjects.Quote:
                if (!Guid.TryParse(subjectId, out var leadId)) return null;
                return await db.Leads.AsNoTracking().Where(x => x.Id == leadId).Select(x => (Guid?)x.LocationId).FirstOrDefaultAsync(ct);
            case CateringTaskSubjects.Job:
                if (!Guid.TryParse(subjectId, out var jobId)) return null;
                return await db.Fulfillments.AsNoTracking().Where(x => x.Id == jobId).Select(x => (Guid?)x.LocationId).FirstOrDefaultAsync(ct);
            case CateringTaskSubjects.Account:
                return await db.Locations.AsNoTracking().OrderBy(x => x.CreatedAt).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
            default:
                return null;
        }
    }

    /// <summary>The words My tasks shows for the task's record: the client's name, or the venue.</summary>
    private async Task<string?> SubjectNameAsync(string kind, string subjectId, CancellationToken ct)
    {
        switch (kind)
        {
            case CateringTaskSubjects.Quote when Guid.TryParse(subjectId, out var leadId):
                var lead = await db.Leads.AsNoTracking().FirstOrDefaultAsync(x => x.Id == leadId, ct);
                if (lead is null) return null;
                var booking = await db.Bookings.AsNoTracking().FirstAsync(x => x.Id == lead.BookingId, ct);
                var quoteNames = await NamesAsync([booking.AccountGoCustomerId], [booking.AccountGoContactId], ct);
                return NameOf(quoteNames.Customers, booking.AccountGoCustomerId) ?? NameOf(quoteNames.Contacts, booking.AccountGoContactId)
                    ?? lead.RequesterCompany ?? lead.RequesterName;
            case CateringTaskSubjects.Job when Guid.TryParse(subjectId, out var jobId):
                var job = await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == jobId, ct);
                if (job is null) return null;
                var jobNames = await NamesAsync([job.AccountGoCustomerId], [job.AccountGoContactId], ct);
                return NameOf(jobNames.Customers, job.AccountGoCustomerId) ?? NameOf(jobNames.Contacts, job.AccountGoContactId) ?? job.Venue;
            case CateringTaskSubjects.Account:
                var accountNames = await NamesAsync([subjectId], [], ct);
                return NameOf(accountNames.Customers, subjectId);
            default:
                return null;
        }
    }

    /// <summary>An open task's due day refreshes Today at its start in the location's time; a done one has no step.</summary>
    private async Task ScheduleTaskAsync(CateringTaskRow row, Guid locationId, CancellationToken ct)
    {
        if (db.ActiveBusinessId is not Guid business || !db.Database.IsRelational()) return;
        var scheduler = new CateringScheduler(db, CateringTenant.For(business));
        var key = CateringTodayRefresh.TaskKey(row.Id);
        if (row.DoneAt is not null)
        {
            await scheduler.CancelAsync(CateringTodayRefresh.TaskKind, key, ct);
            return;
        }
        var start = CateringTime.LocalDay(row.DueOn, await ZoneOfAsync(locationId, ct)).StartUtc;
        await scheduler.ScheduleAsync(CateringTodayRefresh.TaskKind, new CateringTodayRefresh.Payload(row.Id),
            new DateTimeOffset(DateTime.SpecifyKind(start, DateTimeKind.Utc)), key, ct);
    }
}

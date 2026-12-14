using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data.Entities.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

/// <summary>
/// Sprint 9: the papers' last printed revision, prep check-offs that a revision clears only where it changed a quantity, drivers and the
/// order of their stops, and On my way and Arrived at the phone's own time.
/// </summary>
public sealed partial class CateringProductionRepository
{
    /// <summary>Tick or untick one prep task (9.2). A tick keeps the task's quantity now, so a later revision can tell what it changed.</summary>
    public async Task<Result<IReadOnlyList<CateringTaskCheck>>> CheckPrepAsync(Guid jobId, CheckCateringPrepCommand command, CancellationToken ct = default)
    {
        var key = command.Key?.Trim() ?? "";
        if (key.Length is 0 or > CateringPrepChecks.KeyMax)
            return Result<IReadOnlyList<CateringTaskCheck>>.Failure("That prep task is unknown.", CateringFailureCodes.InvalidRequest);
        var job = await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == jobId, ct);
        if (job is null) return Result<IReadOnlyList<CateringTaskCheck>>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        if (!CateringJobStatuses.Kitchen.Contains(job.Status))
            return Result<IReadOnlyList<CateringTaskCheck>>.Failure("Prep is checked off while the job is in the kitchen.", CateringFailureCodes.InvalidRequest);
        var tasks = await TasksOfAsync(job, ct);
        var task = tasks.FirstOrDefault(t => t.Key == key);
        if (task is null) return Result<IReadOnlyList<CateringTaskCheck>>.Failure("That prep task is not on this job's revision.", CateringFailureCodes.InvalidRequest);

        var row = await db.PrepChecks.FirstOrDefaultAsync(x => x.FulfillmentId == jobId && x.TaskKey == key, ct);
        if (command.Done)
        {
            if (row is null)
            {
                row = new CateringPrepCheckRow { FulfillmentId = jobId, TaskKey = key };
                db.PrepChecks.Add(row);
            }
            row.Quantity = task.Quantity;
            row.Revision = job.Revision;
            row.CheckedAt = clock.GetUtcNow().UtcDateTime;
            row.CheckedBy = command.CheckedBy?.Trim() is { Length: > 0 } by ? by : null;
        }
        else if (row is not null)
        {
            db.PrepChecks.Remove(row);
        }
        await db.SaveChangesAsync(ct);
        var checks = await db.PrepChecks.AsNoTracking().Where(x => x.FulfillmentId == jobId).ToListAsync(ct);
        return Result<IReadOnlyList<CateringTaskCheck>>.Success(ChecksOf(tasks, checks));
    }

    /// <summary>
    /// The papers printed together (9.1, 8.7): each job's paper of that kind now stands printed at the revision it was printed at. A
    /// reprint of an older revision never moves it back.
    /// </summary>
    public async Task<Result<int>> RecordPrintsAsync(RecordCateringPrintsCommand command, CancellationToken ct = default)
    {
        if (!CateringDocumentKinds.IsStaff(command.Kind))
            return Result<int>.Failure("Only staff papers are recorded as printed.", CateringFailureCodes.InvalidRequest);
        var ids = command.Papers.Select(p => p.JobId).Distinct().ToList();
        var existing = await db.PaperPrints.Where(x => ids.Contains(x.FulfillmentId) && x.Kind == command.Kind).ToDictionaryAsync(x => x.FulfillmentId, ct);
        var known = await db.Fulfillments.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var by = command.PrintedBy?.Trim() is { Length: > 0 } who ? who : null;
        var recorded = 0;
        foreach (var paper in command.Papers.Where(p => known.Contains(p.JobId) && p.Revision >= 1).GroupBy(p => p.JobId).Select(g => g.MaxBy(p => p.Revision)!))
        {
            if (existing.TryGetValue(paper.JobId, out var row))
            {
                if (row.Revision > paper.Revision) continue;
            }
            else
            {
                row = new CateringPaperPrintRow { FulfillmentId = paper.JobId, Kind = command.Kind };
                db.PaperPrints.Add(row);
            }
            row.Revision = paper.Revision;
            row.PrintedAt = now;
            row.PrintedBy = by;
            recorded++;
        }
        await db.SaveChangesAsync(ct);
        return Result<int>.Success(recorded);
    }

    /// <summary>
    /// A driver and vehicle for a delivery (9.5). The driver is a person of the business (anyone who has signed in to it); their name is
    /// kept with the job. A null driver unassigns it.
    /// </summary>
    public async Task<Result<CateringDriverAssignment>> AssignDriverAsync(Guid jobId, AssignCateringDriverCommand command, CancellationToken ct = default)
    {
        var job = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == jobId, ct);
        if (job is null) return Result<CateringDriverAssignment>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        if (!CateringProduction.OnDriverRoute(job.ServiceStyle))
            return Result<CateringDriverAssignment>.Failure("A pickup has no driver.", CateringFailureCodes.InvalidRequest);
        var vehicle = command.Vehicle?.Trim();
        if (vehicle is { Length: > 60 }) return Result<CateringDriverAssignment>.Failure("A vehicle is at most 60 characters.", CateringFailureCodes.InvalidRequest);
        if (command.DriverId?.Trim() is { Length: > 0 } driverId)
        {
            var person = await db.People.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == driverId, ct);
            if (person is null)
                return Result<CateringDriverAssignment>.Failure("That driver has not signed in to this business yet.", CateringFailureCodes.InvalidRequest);
            job.DriverId = person.UserId;
            job.DriverName = person.Name;
        }
        else
        {
            job.DriverId = null;
            job.DriverName = null;
        }
        job.Vehicle = string.IsNullOrEmpty(vehicle) ? null : vehicle;
        await db.SaveChangesAsync(ct);
        return Result<CateringDriverAssignment>.Success(new(job.Id, job.DriverId, job.DriverName, job.Vehicle, job.StopOrder));
    }

    /// <summary>The order the stops are run in (9.5): the jobs named, first to last. A driver's phone lists their stops in this order.</summary>
    public async Task<Result<int>> OrderStopsAsync(OrderCateringStopsCommand command, CancellationToken ct = default)
    {
        var ids = command.JobIds ?? [];
        if (ids.Count == 0 || ids.Count > 200 || ids.Distinct().Count() != ids.Count)
            return Result<int>.Failure("Name each stop once, at most 200.", CateringFailureCodes.InvalidRequest);
        var jobs = await db.Fulfillments.Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        if (jobs.Count != ids.Count) return Result<int>.Failure("A stop is not a job of this business.", CateringFailureCodes.NotFound);
        for (var i = 0; i < ids.Count; i++) jobs.Single(x => x.Id == ids[i]).StopOrder = i + 1;
        await db.SaveChangesAsync(ct);
        return Result<int>.Success(ids.Count);
    }

    /// <summary>
    /// On my way or Arrived (9.6), at the phone's own time. Sending a step again keeps the first time, so a phone that resends after
    /// losing its signal changes nothing.
    /// </summary>
    public async Task<Result<CateringStopTimes>> StopStepAsync(Guid jobId, CateringStopStepCommand command, CancellationToken ct = default)
    {
        var job = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == jobId, ct);
        if (job is null) return Result<CateringStopTimes>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        if (CateringStopSteps.Happened(command.At, clock.GetUtcNow().UtcDateTime, out var at) is { } badTime)
            return Result<CateringStopTimes>.Failure(badTime, CateringFailureCodes.InvalidRequest);
        var step = command.Step?.Trim() ?? "";
        var resent = (step == CateringStopSteps.OnMyWay && job.OnMyWayAt is not null) || (step == CateringStopSteps.Arrived && job.ArrivedAt is not null);
        if (!resent)
        {
            if (CateringStopSteps.Refusal(step, job.Status, job.ServiceStyle, job.OnMyWayAt) is { } refusal)
                return Result<CateringStopTimes>.Failure(refusal, CateringFailureCodes.InvalidRequest);
            if (step == CateringStopSteps.OnMyWay) job.OnMyWayAt = at;
            else job.ArrivedAt = at < job.OnMyWayAt ? job.OnMyWayAt : at;
            await db.SaveChangesAsync(ct);
        }
        return Result<CateringStopTimes>.Success(new(job.Id, Utc(job.OnMyWayAt), Utc(job.ArrivedAt)));
    }

    /// <summary>The job's prep tasks on its current revision, as the kitchen sees them.</summary>
    private async Task<IReadOnlyList<CateringKitchenTask>> TasksOfAsync(CateringFulfillmentRow job, CancellationToken ct)
    {
        var lines = (await LinesAsync([job.Id], ct)).OrderBy(x => x.SortOrder).Select(MapLine).ToList();
        var recipes = await StitchAsync(await db.Recipes.AsNoTracking().Where(x => x.LocationId == job.LocationId).ToListAsync(ct), ct);
        return CateringProduction.Expand(lines, recipes);
    }

    /// <summary>Each checked task's state on the current revision: checked, or changed when its quantity moved since the check.</summary>
    private static List<CateringTaskCheck> ChecksOf(IReadOnlyList<CateringKitchenTask> tasks, IEnumerable<CateringPrepCheckRow> checks)
    {
        var quantities = tasks.Where(t => t.Key is not null).GroupBy(t => t.Key!).ToDictionary(g => g.Key, g => g.Sum(t => t.Quantity));
        return checks
            .Where(c => quantities.ContainsKey(c.TaskKey))
            .Select(c => new CateringTaskCheck(c.TaskKey, CateringPrepChecks.StateOf(quantities[c.TaskKey], c.Quantity)!, c.Quantity, c.Revision, c.CheckedBy,
                Utc(c.CheckedAt)))
            .ToList();
    }

    /// <summary>The revisions after each job's printed one, for "Changed since printed".</summary>
    private async Task<List<(Guid FulfillmentId, CateringRevisionEntry Entry)>> RevisionsAfterAsync(Dictionary<Guid, int> printed, CancellationToken ct)
    {
        if (printed.Count == 0) return [];
        var ids = printed.Keys.ToList();
        var rows = await db.FulfillmentRevisions.AsNoTracking().Where(x => ids.Contains(x.FulfillmentId)).ToListAsync(ct);
        return rows
            .Where(x => x.Revision > printed[x.FulfillmentId])
            .Select(x => (x.FulfillmentId, new CateringRevisionEntry(x.Revision, x.Summary, x.CreatedAt, x.AuthorId, x.AuthorName, CateringFieldChanges.Of(x.Changes))))
            .ToList();
    }

    /// <summary>Who each job is for, from Geek-Accounting's copy: the customer, the contact and the contact's phone.</summary>
    private async Task<Dictionary<Guid, (string? Client, string? Contact, string? Phone)>> ClientsAsync(IReadOnlyList<CateringFulfillmentRow> jobs, CancellationToken ct)
    {
        var customerIds = jobs.Select(x => x.AccountGoCustomerId).OfType<string>().Distinct().ToList();
        var contactIds = jobs.Select(x => x.AccountGoContactId).OfType<string>().Distinct().ToList();
        var customers = customerIds.Count == 0
            ? []
            : await db.BooksCustomers.AsNoTracking().Where(x => customerIds.Contains(x.CustomerId)).ToDictionaryAsync(x => x.CustomerId, ct);
        var contacts = contactIds.Count == 0
            ? []
            : (await db.BooksContacts.AsNoTracking().Where(x => contactIds.Contains(x.ContactId)).ToListAsync(ct))
                .GroupBy(x => x.ContactId).ToDictionary(g => g.Key, g => g.First());
        return jobs.ToDictionary(job => job.Id, job =>
        {
            var customer = job.AccountGoCustomerId is { } c ? customers.GetValueOrDefault(c) : null;
            var contact = job.AccountGoContactId is { } k ? contacts.GetValueOrDefault(k) : null;
            return (customer?.Name ?? contact?.Name, contact?.Name, contact?.Phone ?? customer?.Phone);
        });
    }
}

using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

public sealed class CateringOperationsRepository(
    CateringDbContext db,
    TimeProvider clock,
    ICateringScheduler scheduler) : ICateringOperationsStore
{
    public async Task<Result<IReadOnlyList<CateringHaccpLog>>> ListHaccpLogsAsync(Guid jobId, CancellationToken ct = default)
    {
        var exists = await db.Fulfillments.AsNoTracking().AnyAsync(x => x.Id == jobId, ct);
        if (!exists) return Result<IReadOnlyList<CateringHaccpLog>>.Failure("That job does not exist.", CateringFailureCodes.NotFound);

        var rows = await db.HaccpTempLogs.AsNoTracking()
            .Where(x => x.FulfillmentId == jobId)
            .OrderByDescending(x => x.RecordedAt)
            .ToListAsync(ct);

        IReadOnlyList<CateringHaccpLog> list = rows.Select(ToModel).ToList();
        return Result<IReadOnlyList<CateringHaccpLog>>.Success(list);
    }

    public async Task<Result<CateringHaccpLog>> RecordHaccpLogAsync(Guid jobId, RecordHaccpLogCommand command, CancellationToken ct = default)
    {
        var error = CateringHaccpRules.Validate(command, out var isInRange);
        if (error is not null)
            return Result<CateringHaccpLog>.Failure(error, CateringFailureCodes.InvalidRequest);

        var exists = await db.Fulfillments.AsNoTracking().AnyAsync(x => x.Id == jobId, ct);
        if (!exists) return Result<CateringHaccpLog>.Failure("That job does not exist.", CateringFailureCodes.NotFound);

        var now = clock.GetUtcNow().UtcDateTime;
        var recordedAt = command.RecordedAt is { } at ? (at.Kind == DateTimeKind.Utc ? at : at.ToUniversalTime()) : now;
        var row = new CateringHaccpTempLogRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = jobId,
            Stage = command.Stage,
            ItemLabel = command.ItemLabel.Trim(),
            TempF = Math.Round(command.TempF, 1),
            TargetMinF = command.TargetMinF is { } min ? Math.Round(min, 1) : null,
            TargetMaxF = command.TargetMaxF is { } max ? Math.Round(max, 1) : null,
            IsInRange = isInRange,
            CorrectiveAction = string.IsNullOrWhiteSpace(command.CorrectiveAction) ? null : command.CorrectiveAction.Trim(),
            RecordedBy = string.IsNullOrWhiteSpace(command.RecordedBy) ? null : command.RecordedBy.Trim(),
            RecordedAt = recordedAt,
        };
        db.HaccpTempLogs.Add(row);
        await db.SaveChangesAsync(ct);
        return Result<CateringHaccpLog>.Success(ToModel(row));
    }

    public async Task<Result<CateringReminderRules>> GetReminderRulesAsync(CancellationToken ct = default)
    {
        var row = await db.ReminderRules.AsNoTracking().FirstOrDefaultAsync(ct);
        if (row is null)
            return Result<CateringReminderRules>.Success(CateringReminderRules.Default(clock.GetUtcNow().UtcDateTime));
        return Result<CateringReminderRules>.Success(ToModel(row));
    }

    public async Task<Result<CateringReminderRules>> SaveReminderRulesAsync(SaveCateringReminderRulesCommand command, CancellationToken ct = default)
    {
        var error = command.Validate();
        if (error is not null)
            return Result<CateringReminderRules>.Failure(error, CateringFailureCodes.InvalidRequest);

        var now = clock.GetUtcNow().UtcDateTime;
        var row = await db.ReminderRules.FirstOrDefaultAsync(ct);
        if (row is null)
        {
            row = new CateringReminderRuleRow
            {
                Enabled = command.Enabled,
                HeadcountHoursBefore = command.HeadcountHoursBefore,
                DepositDaysBefore = command.DepositDaysBefore,
                EventEveHoursBefore = command.EventEveHoursBefore,
                PostEventHoursAfter = command.PostEventHoursAfter,
                UpdatedAt = now,
            };
            db.ReminderRules.Add(row);
        }
        else
        {
            row.Enabled = command.Enabled;
            row.HeadcountHoursBefore = command.HeadcountHoursBefore;
            row.DepositDaysBefore = command.DepositDaysBefore;
            row.EventEveHoursBefore = command.EventEveHoursBefore;
            row.PostEventHoursAfter = command.PostEventHoursAfter;
            row.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);

        // Sync pending scheduled_jobs for active future fulfillments (event-driven, zero polling).
        var upcoming = await db.Fulfillments.AsNoTracking()
            .Where(x => x.DeliverByAt > now && x.Status != CateringJobStatuses.Cancelled && x.Status != CateringJobStatuses.Completed)
            .Select(x => new { x.Id, x.Venue, x.DeliverByAt, x.ServeEndAt })
            .ToListAsync(ct);

        foreach (var job in upcoming)
        {
            if (!row.Enabled)
            {
                foreach (var kind in CateringReminders.AllKinds)
                    await scheduler.CancelAsync(kind, CateringReminders.DedupeKey(job.Id, kind), ct);
                continue;
            }
            var items = CateringReminders.ComputeSchedule(
                job.DeliverByAt,
                job.ServeEndAt,
                row.HeadcountHoursBefore,
                row.DepositDaysBefore,
                row.EventEveHoursBefore,
                row.PostEventHoursAfter,
                now);
            var scheduledKinds = items.Select(i => i.Kind).ToHashSet();
            foreach (var (kind, runAt) in items)
            {
                var payload = new CateringReminders.Payload(job.Id, kind, job.Venue, job.DeliverByAt);
                await scheduler.ScheduleAsync(kind, payload, new DateTimeOffset(runAt, TimeSpan.Zero), CateringReminders.DedupeKey(job.Id, kind), ct);
            }
            foreach (var kind in CateringReminders.AllKinds.Where(k => !scheduledKinds.Contains(k)))
                await scheduler.CancelAsync(kind, CateringReminders.DedupeKey(job.Id, kind), ct);
        }

        return Result<CateringReminderRules>.Success(ToModel(row));
    }

    private static CateringHaccpLog ToModel(CateringHaccpTempLogRow row) => new(
        row.Id,
        row.FulfillmentId,
        row.Stage,
        row.ItemLabel,
        row.TempF,
        row.TargetMinF,
        row.TargetMaxF,
        row.IsInRange,
        row.CorrectiveAction,
        row.RecordedBy,
        row.RecordedAt);

    private static CateringReminderRules ToModel(CateringReminderRuleRow row) => new(
        row.Enabled,
        row.HeadcountHoursBefore,
        row.DepositDaysBefore,
        row.EventEveHoursBefore,
        row.PostEventHoursAfter,
        row.UpdatedAt);
}

using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekApplication.Storage;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GeekRepository.Repositories.Catering;

/// <summary>
/// File records and retention for the active business (0151_geek_catering_files.sql). Each proof photo and signature has at most one
/// pending <see cref="CateringFileExpiryHandler.JobKind"/> step, keyed by its object key, at created_at + the retention period.
/// </summary>
public sealed class CateringFileRepository(CateringDbContext db, ICateringTenant tenant, ICateringScheduler scheduler) : ICateringFileStore
{
    public async Task<Result<Guid>> RecordAsync(RecordCateringFileCommand command, CancellationToken ct = default)
    {
        if (tenant.BusinessId is not { } business)
            return Result<Guid>.Failure("No business is active.", CateringFailureCodes.InvalidRequest);
        if (!CateringFileKeys.Owns(business, command.Key, out var purpose) || purpose != command.Purpose)
            return Result<Guid>.Failure("That file key does not belong to this business.", CateringFailureCodes.InvalidRequest);

        var row = new CateringFileRow { Id = Guid.NewGuid(), Key = command.Key, Purpose = purpose, CreatedAt = DateTime.UtcNow };
        db.Files.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Result<Guid>.Failure("That file is already recorded.", CateringFailureCodes.Conflict);
        }

        if (CateringFileKeys.Expiring.Contains(purpose) && await RetentionDaysAsync(business, ct) is { } days)
        {
            await scheduler.ScheduleAsync(CateringFileExpiryHandler.JobKind, new CateringFileExpiryHandler.Payload(row.Key),
                new DateTimeOffset(row.CreatedAt, TimeSpan.Zero).AddDays(days), row.Key, ct);
        }
        return Result<Guid>.Success(row.Id);
    }

    public async Task<Result<CateringFileRetention>> GetRetentionAsync(CancellationToken ct = default)
    {
        if (tenant.BusinessId is not { } business)
            return Result<CateringFileRetention>.Failure("No business is active.", CateringFailureCodes.InvalidRequest);
        var found = await db.Businesses.AsNoTracking().Where(x => x.Id == business).Select(x => new { x.FileRetentionDays }).FirstOrDefaultAsync(ct);
        return found is null
            ? Result<CateringFileRetention>.Failure("That business does not exist.", CateringFailureCodes.NotFound)
            : Result<CateringFileRetention>.Success(new(found.FileRetentionDays));
    }

    public async Task<Result<CateringFileRetention>> SetRetentionAsync(CateringFileRetention retention, CancellationToken ct = default)
    {
        if (tenant.BusinessId is not { } business)
            return Result<CateringFileRetention>.Failure("No business is active.", CateringFailureCodes.InvalidRequest);
        if (!CateringFileKeys.IsValidRetention(retention.Days))
            return Result<CateringFileRetention>.Failure(
                $"Keep files for 1 to {CateringFileKeys.MaxRetentionDays} days, or leave it empty to keep them forever.", CateringFailureCodes.InvalidRequest);

        var row = await db.Businesses.FirstOrDefaultAsync(x => x.Id == business, ct);
        if (row is null) return Result<CateringFileRetention>.Failure("That business does not exist.", CateringFailureCodes.NotFound);
        row.FileRetentionDays = retention.Days;
        await db.SaveChangesAsync(ct);

        if (retention.Days is not { } days)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM geek_catering.scheduled_jobs
                WHERE business_id = {business} AND kind = {CateringFileExpiryHandler.JobKind} AND status = 'pending'
                """, ct);
            return Result<CateringFileRetention>.Success(retention);
        }

        // One statement moves every live proof photo's and signature's deletion; one already past its new date is due at once.
        string[] expiring = [.. CateringFileKeys.Expiring];
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO geek_catering.scheduled_jobs (id, business_id, kind, payload, run_at, dedupe_key)
            SELECT gen_random_uuid(), f.business_id, {CateringFileExpiryHandler.JobKind}, jsonb_build_object('Key', f.key),
                   f.created_at + make_interval(days => {days}), f.key
            FROM geek_catering.files f
            WHERE f.business_id = {business} AND f.deleted_at IS NULL AND f.purpose = ANY({expiring})
            ON CONFLICT (business_id, kind, dedupe_key) WHERE status = 'pending' AND dedupe_key IS NOT NULL
            DO UPDATE SET run_at = EXCLUDED.run_at, updated_at = now()
            """, ct);
        return Result<CateringFileRetention>.Success(retention);
    }

    private async Task<int?> RetentionDaysAsync(Guid business, CancellationToken ct) =>
        await db.Businesses.AsNoTracking().Where(x => x.Id == business).Select(x => x.FileRetentionDays).FirstOrDefaultAsync(ct);
}

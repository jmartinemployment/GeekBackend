using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

/// <summary>Track P4: the active business's messages (row-level security), and the platform's suppressed addresses.</summary>
public sealed class CateringEmailRepository(CateringDbContext db, CateringTenant tenant) : ICateringEmailStore
{
    public async Task<Result<bool>> IsSuppressedAsync(string address, CancellationToken ct = default)
    {
        var key = Normalize(address);
        var found = await db.Database.SqlQuery<int>($"SELECT 1 AS \"Value\" FROM geek_catering.email_suppressions WHERE address = {key}").AnyAsync(ct);
        return Result<bool>.Success(found);
    }

    public async Task<Result<CateringEmailRecord>> RecordAsync(RecordCateringEmailCommand command, CancellationToken ct = default)
    {
        if (tenant.BusinessId is not { } business) return Result<CateringEmailRecord>.Failure("No business is active.", CateringFailureCodes.InvalidRequest);
        var now = DateTime.UtcNow;
        var row = new CateringEmailMessageRow
        {
            BusinessId = business, Id = Guid.NewGuid(), ProviderId = command.ProviderId, Recipient = Normalize(command.Recipient), Purpose = command.Purpose,
            Subject = command.Subject.Length > 300 ? command.Subject[..300] : command.Subject, FulfillmentId = command.FulfillmentId, Status = command.Status,
            Detail = command.Detail, CreatedAt = now, UpdatedAt = now,
        };
        db.EmailMessages.Add(row);
        await db.SaveChangesAsync(ct);
        return Result<CateringEmailRecord>.Success(ToModel(row));
    }

    public async Task<Result<bool>> ApplyProviderEventAsync(string providerId, string status, string? detail, string? address, CancellationToken ct = default)
    {
        var row = await db.EmailMessages.FirstOrDefaultAsync(x => x.ProviderId == providerId, ct);
        if (row is not null && Rank(status) >= Rank(row.Status))
        {
            row.Status = status;
            row.Detail = detail ?? row.Detail;
            row.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        if (status is CateringEmailStatuses.Bounced or CateringEmailStatuses.Complained && (address ?? row?.Recipient) is { Length: > 0 } suppressed)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO geek_catering.email_suppressions (address, reason) VALUES ({Normalize(suppressed)}, {status})
                ON CONFLICT (address) DO NOTHING
                """, ct);
        return Result<bool>.Success(row is not null);
    }

    public async Task<Result<IReadOnlyList<CateringEmailRecord>>> ForJobAsync(Guid fulfillmentId, CancellationToken ct = default) =>
        Result<IReadOnlyList<CateringEmailRecord>>.Success(await db.EmailMessages.AsNoTracking().Where(x => x.FulfillmentId == fulfillmentId)
            .OrderByDescending(x => x.CreatedAt).Select(x => ToModel(x)).ToListAsync(ct));

    /// <summary>A later word never goes back to an earlier one: delivered after bounced stays bounced.</summary>
    private static int Rank(string status) => status switch
    {
        CateringEmailStatuses.Sent => 0,
        CateringEmailStatuses.Delivered => 1,
        _ => 2,
    };

    private static string Normalize(string address) => address.Trim().ToLowerInvariant();

    private static CateringEmailRecord ToModel(CateringEmailMessageRow r) =>
        new(r.Id, r.ProviderId, r.Recipient, r.Purpose, r.Subject, r.FulfillmentId, r.Status, r.Detail, DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc));
}

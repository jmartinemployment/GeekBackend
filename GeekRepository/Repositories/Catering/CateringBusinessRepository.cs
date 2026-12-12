using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GeekRepository.Repositories.Catering;

public sealed class CateringBusinessRepository(CateringDbContext db, CateringTenant tenant) : ICateringBusinessStore
{
    public async Task<Result<ProvisionedCateringBusiness>> ProvisionAsync(ProvisionCateringBusinessCommand command, CancellationToken ct = default)
    {
        var name = command.Name?.Trim() ?? "";
        var slug = command.Slug?.Trim().ToLowerInvariant() ?? "";
        var locationName = command.LocationName?.Trim() ?? "";
        if (name.Length is 0 or > 120)
            return Result<ProvisionedCateringBusiness>.Failure("A business name of 1 to 120 characters is required.", CateringFailureCodes.InvalidRequest);
        if (locationName.Length is 0 or > 120)
            return Result<ProvisionedCateringBusiness>.Failure("A location name of 1 to 120 characters is required.", CateringFailureCodes.InvalidRequest);
        if (!CateringTime.IsValidZone(command.TimeZone))
            return Result<ProvisionedCateringBusiness>.Failure("Choose the location's time zone, such as America/New_York.", CateringFailureCodes.InvalidRequest);
        if (!CateringBusinessRules.IsValidSlug(slug))
            return Result<ProvisionedCateringBusiness>.Failure("The address must be 2 to 42 lowercase letters, digits, or hyphens, and not start or end with a hyphen.", CateringFailureCodes.InvalidRequest);
        if (CateringBusinessRules.ReservedSlugs.Contains(slug) || await db.Businesses.AnyAsync(x => x.Slug == slug, ct))
            return Result<ProvisionedCateringBusiness>.Failure("That address is taken.", CateringFailureCodes.Conflict);

        var business = new CateringBusinessRow
        {
            Id = Guid.NewGuid(),
            Name = name,
            Slug = slug,
            Brand = System.Text.Json.JsonSerializer.Serialize(new { displayName = name }),
            CreatedAt = DateTime.UtcNow,
        };
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = locationName, TimeZone = command.TimeZone, CreatedAt = DateTime.UtcNow };

        // The location row is tenant-scoped, so the new business becomes the active one inside this request's transaction.
        // The business row goes in first (no policy on it), then the role and app.business_id switch to it for the location.
        try
        {
            db.Businesses.Add(business);
            db.BusinessHosts.Add(new CateringBusinessHostRow
            {
                Host = CateringBusinessRules.PlatformHost(slug),
                BusinessId = business.Id,
                Kind = "platform",
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);
            tenant.BusinessId = business.Id;
            await db.UseBusinessAsync(business.Id, ct);
            db.Locations.Add(location);
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Result<ProvisionedCateringBusiness>.Failure("That address is taken.", CateringFailureCodes.Conflict);
        }
        return Result<ProvisionedCateringBusiness>.Success(new(ToModel(business), new(location.Id, location.Name, location.TaxRatePpm, location.DailyGuestCap, 0, location.TimeZone)));
    }

    public async Task<Result<CateringBusiness>> GetAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.Businesses.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return row is null
            ? Result<CateringBusiness>.Failure("That business does not exist.", CateringFailureCodes.NotFound)
            : Result<CateringBusiness>.Success(ToModel(row));
    }

    public async Task<Result<CateringBusiness>> FindByHostAsync(string host, CancellationToken ct = default)
    {
        var canonical = CateringBusinessRules.CanonicalHost(host);
        if (canonical is null) return Result<CateringBusiness>.Failure("That is not a host name.", CateringFailureCodes.InvalidRequest);
        var row = await (from h in db.BusinessHosts.AsNoTracking()
                         join b in db.Businesses.AsNoTracking() on h.BusinessId equals b.Id
                         where h.Host == canonical
                         select b).FirstOrDefaultAsync(ct);
        return row is null
            ? Result<CateringBusiness>.Failure("No business is served at that host.", CateringFailureCodes.NotFound)
            : Result<CateringBusiness>.Success(ToModel(row));
    }

    public async Task<Result<IReadOnlyList<CateringBusiness>>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        var rows = await db.Businesses.AsNoTracking().Where(x => ids.Contains(x.Id)).OrderBy(x => x.Name).ToListAsync(ct);
        IReadOnlyList<CateringBusiness> items = rows.Select(ToModel).ToList();
        return Result<IReadOnlyList<CateringBusiness>>.Success(items);
    }

    public async Task<Result<Guid>> DeleteUnusedAsync(Guid id, CancellationToken ct = default)
    {
        var business = await db.Businesses.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (business is null) return Result<Guid>.Failure("That business does not exist.", CateringFailureCodes.NotFound);

        tenant.BusinessId = id;
        await db.UseBusinessAsync(id, ct);
        if (await db.Items.AnyAsync(ct) || await db.Bookings.AnyAsync(ct) || await db.Fulfillments.AnyAsync(ct) || await db.Accounts.AnyAsync(ct))
            return Result<Guid>.Failure("That business is already in use.", CateringFailureCodes.Conflict);

        db.Locations.RemoveRange(await db.Locations.ToListAsync(ct));
        db.BusinessHosts.RemoveRange(await db.BusinessHosts.Where(x => x.BusinessId == id).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
        db.Businesses.Remove(business);
        await db.SaveChangesAsync(ct);
        return Result<Guid>.Success(id);
    }

    private static CateringBusiness ToModel(CateringBusinessRow row) =>
        new(row.Id, row.Name, row.Slug, row.LogoKey, row.ReplyToEmail, row.Brand, row.CreatedAt, row.FileRetentionDays);
}

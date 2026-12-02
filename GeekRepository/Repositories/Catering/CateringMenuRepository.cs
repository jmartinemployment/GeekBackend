using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

public sealed class CateringMenuRepository(CateringDbContext db) : ICateringMenuStore
{
    public async Task<Result<IReadOnlyList<CateringLocation>>> ListLocationsAsync(CancellationToken ct = default)
    {
        var rows = await db.Locations.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct);
        IReadOnlyList<CateringLocation> items = rows.Select(x => new CateringLocation(x.Id, x.Name)).ToList();
        return Result<IReadOnlyList<CateringLocation>>.Success(items);
    }

    public async Task<Result<IReadOnlyList<CateringItem>>> ListItemsAsync(Guid locationId, CancellationToken ct = default)
    {
        if (locationId == Guid.Empty)
            return Result<IReadOnlyList<CateringItem>>.Failure("A location is required.", CateringFailureCodes.InvalidRequest);
        if (!await db.Locations.AsNoTracking().AnyAsync(x => x.Id == locationId, ct))
            return Result<IReadOnlyList<CateringItem>>.Failure("That location does not exist.", CateringFailureCodes.NotFound);

        var rows = await db.Items.AsNoTracking().Where(x => x.LocationId == locationId).OrderBy(x => x.Name).ToListAsync(ct);
        IReadOnlyList<CateringItem> items = rows.Select(ToModel).ToList();
        return Result<IReadOnlyList<CateringItem>>.Success(items);
    }

    public async Task<Result<CateringItem>> GetItemAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.Items.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return row is null
            ? Result<CateringItem>.Failure("That menu item does not exist.", CateringFailureCodes.NotFound)
            : Result<CateringItem>.Success(ToModel(row));
    }

    public async Task<Result<CateringItem>> CreateItemAsync(CreateCateringItemCommand command, CancellationToken ct = default)
    {
        var error = Validate(command.Name, command.PricingMode, command.Servings, command.LeadTimeMinutes, command.MinQty, command.MaxQty, command.UnitPriceCents);
        if (error is not null)
            return Result<CateringItem>.Failure(error, CateringFailureCodes.InvalidRequest);
        if (!await db.Locations.AsNoTracking().AnyAsync(x => x.Id == command.LocationId, ct))
            return Result<CateringItem>.Failure("That location does not exist.", CateringFailureCodes.NotFound);

        var row = new CateringItemRow
        {
            Id = Guid.NewGuid(),
            LocationId = command.LocationId,
            Name = command.Name.Trim(),
            PricingMode = command.PricingMode,
            Servings = command.PricingMode == CateringPricingModes.PerPerson ? command.Servings : null,
            LeadTimeMinutes = command.LeadTimeMinutes,
            MinQty = command.MinQty,
            MaxQty = command.MaxQty,
            UnitPriceCents = command.UnitPriceCents,
            CreatedAt = DateTime.UtcNow,
        };
        db.Items.Add(row);
        await db.SaveChangesAsync(ct);
        return Result<CateringItem>.Success(ToModel(row));
    }

    public async Task<CateringWrite> UpdateItemAsync(Guid id, uint version, UpdateCateringItemCommand command, CancellationToken ct = default)
    {
        var error = Validate(command.Name, command.PricingMode, command.Servings, command.LeadTimeMinutes, command.MinQty, command.MaxQty, command.UnitPriceCents);
        if (error is not null)
            return CateringWrite.Fail(error, CateringFailureCodes.InvalidRequest);

        var row = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return CateringWrite.Fail("That menu item does not exist.", CateringFailureCodes.NotFound);

        // The WHERE clause uses the xmin the caller read. The loaded value is whatever the row holds now.
        db.Entry(row).Property(x => x.Version).OriginalValue = version;
        row.Name = command.Name.Trim();
        row.PricingMode = command.PricingMode;
        row.Servings = command.PricingMode == CateringPricingModes.PerPerson ? command.Servings : null;
        row.LeadTimeMinutes = command.LeadTimeMinutes;
        row.MinQty = command.MinQty;
        row.MaxQty = command.MaxQty;
        row.UnitPriceCents = command.UnitPriceCents;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await db.Items.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            return current is null
                ? CateringWrite.Fail("That menu item does not exist.", CateringFailureCodes.NotFound)
                : CateringWrite.Stale(ToModel(current));
        }

        return CateringWrite.Ok(ToModel(row));
    }

    public static string? Validate(string? name, string? pricingMode, int? servings, int leadTimeMinutes, int? minQty, int? maxQty, int unitPriceCents)
    {
        if (string.IsNullOrWhiteSpace(name)) return "A name is required.";
        if (!CateringPricingModes.IsKnown(pricingMode)) return "pricingMode must be per_person or fixed.";
        if (pricingMode == CateringPricingModes.PerPerson && servings is null or < 1)
            return "A per-person item requires servings of at least 1.";
        if (pricingMode == CateringPricingModes.Fixed && servings is not null)
            return "A fixed item has no servings.";
        if (leadTimeMinutes < 0) return "Lead time cannot be negative.";
        if (unitPriceCents < 0) return "Price cannot be negative.";
        if (minQty is < 0 || maxQty is < 0) return "Quantity bounds cannot be negative.";
        if (minQty is { } min && maxQty is { } max && min > max) return "Minimum quantity cannot exceed maximum quantity.";
        return null;
    }

    private static CateringItem ToModel(CateringItemRow row) => new(
        row.Id,
        row.LocationId,
        row.Name,
        row.PricingMode,
        row.Servings,
        row.LeadTimeMinutes,
        row.MinQty,
        row.MaxQty,
        row.UnitPriceCents,
        row.Version);
}

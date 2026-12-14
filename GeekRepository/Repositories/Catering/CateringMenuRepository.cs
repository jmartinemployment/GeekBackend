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
        IReadOnlyList<CateringLocation> items = rows.Select(ToLocation).ToList();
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

        var details = await ValidateDetailsAsync(command.Details, ct);
        if (details.Error is not null)
            return Result<CateringItem>.Failure(details.Error, CateringFailureCodes.InvalidRequest);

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
        Apply(row, details.Details ?? new CateringItemDetails(null, null, null, [], [], null));
        db.Items.Add(row);
        await db.SaveChangesAsync(ct);
        return Result<CateringItem>.Success(ToModel(row));
    }

    public async Task<CateringWrite> UpdateItemAsync(Guid id, uint version, UpdateCateringItemCommand command, CancellationToken ct = default)
    {
        var error = Validate(command.Name, command.PricingMode, command.Servings, command.LeadTimeMinutes, command.MinQty, command.MaxQty, command.UnitPriceCents);
        if (error is not null)
            return CateringWrite.Fail(error, CateringFailureCodes.InvalidRequest);

        var details = await ValidateDetailsAsync(command.Details, ct);
        if (details.Error is not null)
            return CateringWrite.Fail(details.Error, CateringFailureCodes.InvalidRequest);
        var row = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return CateringWrite.Fail("That menu item does not exist.", CateringFailureCodes.NotFound);
        if (details.Details is { } given) Apply(row, given);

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

    public async Task<CateringLocationWrite> UpdateLocationAsync(Guid id, uint version, UpdateCateringLocationCommand command, CancellationToken ct = default)
    {
        var error = ValidateLocation(command.TaxRatePpm, command.DailyGuestCap)
            ?? (command.DailyJobCap is <= 0 ? "A daily job cap is a positive whole number, or empty." : null)
            ?? (command.TimeZone is not null && !CateringTime.IsValidZone(command.TimeZone) ? "That is not a time zone. Choose one such as America/New_York." : null)
            ?? (command.QuoteReplyTime is { } reply && reply.Trim().Length > 60 ? "A quote reply time is at most 60 characters, such as \"2 business hours\"." : null);
        if (error is not null)
            return CateringLocationWrite.Fail(error, CateringFailureCodes.InvalidRequest);

        var row = await db.Locations.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return CateringLocationWrite.Fail("That location does not exist.", CateringFailureCodes.NotFound);

        db.Entry(row).Property(x => x.Version).OriginalValue = version;
        row.TaxRatePpm = command.TaxRatePpm;
        row.DailyGuestCap = command.DailyGuestCap;
        row.DailyJobCap = command.DailyJobCap;
        if (command.TimeZone is not null) row.TimeZone = command.TimeZone;
        if (command.QuoteReplyTime is not null) row.QuoteReplyTime = command.QuoteReplyTime.Trim() is { Length: > 0 } promise ? promise : null;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await db.Locations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            return current is null
                ? CateringLocationWrite.Fail("That location does not exist.", CateringFailureCodes.NotFound)
                : CateringLocationWrite.Stale(ToLocation(current));
        }

        return CateringLocationWrite.Ok(ToLocation(row));
    }

    public async Task<Result<IReadOnlyList<CateringDeliveryZone>>> ListZonesAsync(Guid locationId, CancellationToken ct = default)
    {
        if (locationId == Guid.Empty)
            return Result<IReadOnlyList<CateringDeliveryZone>>.Failure("A location is required.", CateringFailureCodes.InvalidRequest);
        if (!await db.Locations.AsNoTracking().AnyAsync(x => x.Id == locationId, ct))
            return Result<IReadOnlyList<CateringDeliveryZone>>.Failure("That location does not exist.", CateringFailureCodes.NotFound);

        var rows = await db.DeliveryZones.AsNoTracking().Where(x => x.LocationId == locationId).OrderBy(x => x.Name).ToListAsync(ct);
        var codes = await db.ZonePostalCodes.AsNoTracking().Where(x => x.LocationId == locationId).ToListAsync(ct);
        IReadOnlyList<CateringDeliveryZone> zones = rows.Select(row => ToZone(row, codes)).ToList();
        return Result<IReadOnlyList<CateringDeliveryZone>>.Success(zones);
    }

    public async Task<Result<CateringDeliveryZone>> CreateZoneAsync(CreateCateringDeliveryZoneCommand command, CancellationToken ct = default)
    {
        var name = command.Name?.Trim() ?? "";
        if (name.Length == 0)
            return Result<CateringDeliveryZone>.Failure("A zone name is required.", CateringFailureCodes.InvalidRequest);
        if (command.MinimumSubtotalCents < 0 || command.FeeCents < 0)
            return Result<CateringDeliveryZone>.Failure("A zone minimum and fee cannot be negative.", CateringFailureCodes.InvalidRequest);
        if (command.TravelMinutes is < 0 or > 1440)
            return Result<CateringDeliveryZone>.Failure("Travel is 0 to 1440 minutes, or empty.", CateringFailureCodes.InvalidRequest);
        if (!await db.Locations.AsNoTracking().AnyAsync(x => x.Id == command.LocationId, ct))
            return Result<CateringDeliveryZone>.Failure("That location does not exist.", CateringFailureCodes.NotFound);
        if (await db.DeliveryZones.AsNoTracking().AnyAsync(x => x.LocationId == command.LocationId && x.Name == name, ct))
            return Result<CateringDeliveryZone>.Failure("That location already has a zone with this name.", CateringFailureCodes.InvalidRequest);

        var row = new CateringDeliveryZoneRow
        {
            Id = Guid.NewGuid(),
            LocationId = command.LocationId,
            Name = name,
            MinimumSubtotalCents = command.MinimumSubtotalCents,
            FeeCents = command.FeeCents,
            TravelMinutes = command.TravelMinutes,
            CreatedAt = DateTime.UtcNow,
        };
        db.DeliveryZones.Add(row);
        await db.SaveChangesAsync(ct);
        return Result<CateringDeliveryZone>.Success(ToZone(row));
    }

    public async Task<Result<CateringDeliveryZone>> DeleteZoneAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.DeliveryZones.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return Result<CateringDeliveryZone>.Failure("That zone does not exist.", CateringFailureCodes.NotFound);
        var zone = ToZone(row);
        db.DeliveryZones.Remove(row);
        await db.SaveChangesAsync(ct);
        return Result<CateringDeliveryZone>.Success(zone);
    }

    // ----- Special menus (Sprint 5.8) -----

    public async Task<Result<IReadOnlyList<CateringSpecialMenu>>> ListSpecialMenusAsync(Guid locationId, CancellationToken ct = default)
    {
        var rows = await db.SpecialMenus.AsNoTracking().Where(x => x.LocationId == locationId).OrderBy(x => x.StartsOn).ThenBy(x => x.Name).ToListAsync(ct);
        return Result<IReadOnlyList<CateringSpecialMenu>>.Success(rows.Select(ToSpecialMenu).ToList());
    }

    /// <summary>Creates a special menu, or replaces one under the version the caller read (<paramref name="version"/>).</summary>
    public async Task<Result<CateringSpecialMenu>> SaveSpecialMenuAsync(SaveCateringSpecialMenuCommand command, uint? version, CancellationToken ct = default)
    {
        if (CateringSpecialMenus.Check(command) is { } refusal) return Result<CateringSpecialMenu>.Failure(refusal, CateringFailureCodes.InvalidRequest);
        if (!await db.Locations.AsNoTracking().AnyAsync(x => x.Id == command.LocationId, ct))
            return Result<CateringSpecialMenu>.Failure("That location does not exist.", CateringFailureCodes.NotFound);
        var ids = command.ItemIds.ToArray();
        if (await db.Items.AsNoTracking().CountAsync(x => ids.Contains(x.Id) && x.LocationId == command.LocationId, ct) != ids.Length)
            return Result<CateringSpecialMenu>.Failure("An item is not on this location's menu.", CateringFailureCodes.InvalidRequest);
        var slug = command.Slug.Trim().ToLowerInvariant();
        if (await db.SpecialMenus.AsNoTracking().AnyAsync(x => x.Slug == slug && x.Id != (command.Id ?? Guid.Empty), ct))
            return Result<CateringSpecialMenu>.Failure("Another special menu has that link.", CateringFailureCodes.Conflict);

        CateringSpecialMenuRow row;
        if (command.Id is Guid id)
        {
            var found = await db.SpecialMenus.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (found is null) return Result<CateringSpecialMenu>.Failure("That special menu does not exist.", CateringFailureCodes.NotFound);
            if (version is null) return Result<CateringSpecialMenu>.Failure("If-Match is required to change a special menu.", CateringFailureCodes.InvalidRequest);
            db.Entry(found).Property(x => x.Version).OriginalValue = version.Value;
            row = found;
        }
        else
        {
            row = new CateringSpecialMenuRow { Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow };
            db.SpecialMenus.Add(row);
        }
        row.LocationId = command.LocationId;
        row.Name = command.Name.Trim();
        row.Slug = slug;
        row.StartsOn = command.StartsOn;
        row.EndsOn = command.EndsOn;
        row.Mode = command.Mode;
        row.ItemIds = System.Text.Json.JsonSerializer.Serialize(ids);
        row.Overrides = System.Text.Json.JsonSerializer.Serialize(command.Overrides ?? new CateringSpecialMenuOverrides(), SpecialJson);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return Result<CateringSpecialMenu>.Failure("Someone changed this special menu first. Reload it.", CateringFailureCodes.Conflict);
        }
        return Result<CateringSpecialMenu>.Success(ToSpecialMenu(row));
    }

    public async Task<Result<CateringSpecialMenu>> DeleteSpecialMenuAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.SpecialMenus.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return Result<CateringSpecialMenu>.Failure("That special menu does not exist.", CateringFailureCodes.NotFound);
        var menu = ToSpecialMenu(row);
        db.SpecialMenus.Remove(row);
        await db.SaveChangesAsync(ct);
        return Result<CateringSpecialMenu>.Success(menu);
    }

    private static readonly System.Text.Json.JsonSerializerOptions SpecialJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    internal static CateringSpecialMenu ToSpecialMenu(CateringSpecialMenuRow row) =>
        new(row.Id, row.LocationId, row.Name, row.Slug, row.StartsOn, row.EndsOn, row.Mode,
            System.Text.Json.JsonSerializer.Deserialize<List<Guid>>(string.IsNullOrWhiteSpace(row.ItemIds) ? "[]" : row.ItemIds) ?? [],
            System.Text.Json.JsonSerializer.Deserialize<CateringSpecialMenuOverrides>(string.IsNullOrWhiteSpace(row.Overrides) ? "{}" : row.Overrides, SpecialJson)
                ?? new CateringSpecialMenuOverrides(),
            row.Version);

    public static string? ValidateLocation(int? taxRatePpm, int? dailyGuestCap)
    {
        if (taxRatePpm is < 0 or > 1_000_000) return "A tax rate is a percent from 0 through 100.";
        if (dailyGuestCap is <= 0) return "A daily guest cap is a positive whole number, or empty.";
        return null;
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

    private static CateringLocation ToLocation(CateringLocationRow row) =>
        new(row.Id, row.Name, row.TaxRatePpm, row.DailyGuestCap, row.Version, row.TimeZone, row.LoadingBufferMinutes, ServeMinutesOf(row.ServeMinutes), row.QuoteReplyTime,
            row.DailyJobCap, CateringDepositRule.ListOf(row.DepositRules), CateringOrderingSettings.FromJson(row.Ordering));

    private static IReadOnlyDictionary<string, int> ServeMinutesOf(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(string.IsNullOrWhiteSpace(json) ? "{}" : json) ?? [];

    public async Task<CateringLocationWrite> UpdateOrderingAsync(Guid id, uint version, UpdateCateringOrderingCommand command, CancellationToken ct = default)
    {
        if (CateringOrderingSettings.Check(command?.Settings) is { } refusal)
            return CateringLocationWrite.Fail(refusal, CateringFailureCodes.InvalidRequest);
        var row = await db.Locations.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return CateringLocationWrite.Fail("That location does not exist.", CateringFailureCodes.NotFound);
        db.Entry(row).Property(x => x.Version).OriginalValue = version;
        row.Ordering = CateringOrderingSettings.ToJson(CateringOrderingSettings.Clean(command!.Settings));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await db.Locations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            return current is null
                ? CateringLocationWrite.Fail("That location does not exist.", CateringFailureCodes.NotFound)
                : CateringLocationWrite.Stale(ToLocation(current));
        }
        return CateringLocationWrite.Ok(ToLocation(row));
    }

    public async Task<CateringLocationWrite> UpdateDepositRulesAsync(Guid id, uint version, UpdateCateringDepositRulesCommand command, CancellationToken ct = default)
    {
        if (CateringDepositRule.Check(command.Rules) is { } refusal)
            return CateringLocationWrite.Fail(refusal, CateringFailureCodes.InvalidRequest);
        var row = await db.Locations.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return CateringLocationWrite.Fail("That location does not exist.", CateringFailureCodes.NotFound);
        db.Entry(row).Property(x => x.Version).OriginalValue = version;
        row.DepositRules = CateringDepositRule.ToJson(command.Rules);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await db.Locations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            return current is null
                ? CateringLocationWrite.Fail("That location does not exist.", CateringFailureCodes.NotFound)
                : CateringLocationWrite.Stale(ToLocation(current));
        }
        return CateringLocationWrite.Ok(ToLocation(row));
    }

    public async Task<CateringLocationWrite> UpdateLocationClocksAsync(Guid id, uint version, UpdateCateringLocationClocksCommand command, CancellationToken ct = default)
    {
        var serve = command.ServeMinutes ?? new Dictionary<string, int>();
        if (command.LoadingBufferMinutes is < 0 or > 1440)
            return CateringLocationWrite.Fail("A loading buffer is 0 to 1440 minutes, or empty.", CateringFailureCodes.InvalidRequest);
        if (serve.Keys.Any(style => !CateringServiceStyles.IsKnown(style)))
            return CateringLocationWrite.Fail($"Serve durations name a service style: {string.Join(", ", CateringServiceStyles.All)}.", CateringFailureCodes.InvalidRequest);
        if (serve.Values.Any(minutes => minutes is < 1 or > 1440))
            return CateringLocationWrite.Fail("A serve duration is 1 to 1440 minutes.", CateringFailureCodes.InvalidRequest);

        var row = await db.Locations.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return CateringLocationWrite.Fail("That location does not exist.", CateringFailureCodes.NotFound);
        db.Entry(row).Property(x => x.Version).OriginalValue = version;
        row.LoadingBufferMinutes = command.LoadingBufferMinutes;
        row.ServeMinutes = System.Text.Json.JsonSerializer.Serialize(serve);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await db.Locations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            return current is null
                ? CateringLocationWrite.Fail("That location does not exist.", CateringFailureCodes.NotFound)
                : CateringLocationWrite.Stale(ToLocation(current));
        }
        return CateringLocationWrite.Ok(ToLocation(row));
    }

    public async Task<Result<CateringDeliveryZone>> UpdateZoneAsync(Guid id, UpdateCateringDeliveryZoneCommand command, CancellationToken ct = default)
    {
        if (command.TravelMinutes is < 0 or > 1440)
            return Result<CateringDeliveryZone>.Failure("Travel is 0 to 1440 minutes, or empty.", CateringFailureCodes.InvalidRequest);
        IReadOnlyList<string>? wanted = null;
        if (command.PostalCodes is not null)
        {
            var (parsed, error) = CateringPostalCodes.ParseList(command.PostalCodes);
            if (error is not null)
                return Result<CateringDeliveryZone>.Failure(error, CateringFailureCodes.InvalidRequest);
            wanted = parsed;
        }
        var row = await db.DeliveryZones.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return Result<CateringDeliveryZone>.Failure("That zone does not exist.", CateringFailureCodes.NotFound);
        row.TravelMinutes = command.TravelMinutes;

        if (wanted is not null)
        {
            // 1.4: one code belongs to at most one zone at a location.
            var others = await db.ZonePostalCodes.AsNoTracking()
                .Where(x => x.LocationId == row.LocationId && x.ZoneId != id && wanted.Contains(x.PostalCode))
                .ToListAsync(ct);
            if (others.OrderBy(x => x.PostalCode, StringComparer.Ordinal).FirstOrDefault() is { } taken)
            {
                var owner = await db.DeliveryZones.AsNoTracking().Where(x => x.Id == taken.ZoneId).Select(x => x.Name).FirstOrDefaultAsync(ct);
                return Result<CateringDeliveryZone>.Failure(
                    $"{taken.PostalCode} is already served by the {owner} zone.", CateringFailureCodes.InvalidRequest);
            }
            var current = await db.ZonePostalCodes.Where(x => x.ZoneId == id).ToListAsync(ct);
            db.ZonePostalCodes.RemoveRange(current.Where(x => !wanted.Contains(x.PostalCode)));
            foreach (var code in wanted.Where(code => current.All(x => x.PostalCode != code)))
            {
                db.ZonePostalCodes.Add(new CateringZonePostalCodeRow
                {
                    ZoneId = id,
                    LocationId = row.LocationId,
                    PostalCode = code,
                    CreatedAt = DateTime.UtcNow,
                });
            }
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            return Result<CateringDeliveryZone>.Failure("One of those postal codes was just given to another zone. Try again.", CateringFailureCodes.Conflict);
        }
        var saved = await db.ZonePostalCodes.AsNoTracking().Where(x => x.ZoneId == id).ToListAsync(ct);
        return Result<CateringDeliveryZone>.Success(ToZone(row, saved));
    }

    private static CateringDeliveryZone ToZone(CateringDeliveryZoneRow row) =>
        new(row.Id, row.LocationId, row.Name, row.MinimumSubtotalCents, row.FeeCents, row.TravelMinutes, []);

    private static CateringDeliveryZone ToZone(CateringDeliveryZoneRow row, IEnumerable<CateringZonePostalCodeRow> codes) =>
        new(row.Id, row.LocationId, row.Name, row.MinimumSubtotalCents, row.FeeCents, row.TravelMinutes,
            codes.Where(x => x.ZoneId == row.Id).Select(x => x.PostalCode).Order(StringComparer.Ordinal).ToList());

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
        row.Version,
        row.Category,
        row.Description,
        row.PhotoKey,
        row.Allergens.ToList(),
        row.DietaryTags.ToList(),
        row.TaxCategory,
        row.OnStorefront,
        row.Active,
        null,
        row.UnitCostCents,
        CateringChoices.GroupsOf(row.ChoiceGroups),
        CateringPackList.EquipmentFromJson(row.Equipment));

    private static void Apply(CateringItemRow row, CateringItemDetails d)
    {
        row.Category = Clean(d.Category);
        row.Description = Clean(d.Description);
        row.PhotoKey = Clean(d.PhotoKey);
        row.Allergens = (d.Allergens ?? []).Distinct().ToList();
        row.DietaryTags = (d.DietaryTags ?? []).Distinct().ToList();
        row.TaxCategory = Clean(d.TaxCategory);
        row.OnStorefront = d.OnStorefront;
        row.Active = d.Active;
        row.UnitCostCents = d.UnitCostCents;
        if (d.ChoiceGroups is { } groups) row.ChoiceGroups = CateringChoices.ToJson(CateringChoices.Clean(groups));
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Allergens from the business's own list (Settings › Lists), known dietary tags, and lengths the columns keep.</summary>
    private async Task<(CateringItemDetails? Details, string? Error)> ValidateDetailsAsync(CateringItemDetails? d, CancellationToken ct)
    {
        if (d is null) return (null, null);
        if (Clean(d.Category) is { Length: > 60 }) return (null, "A category is at most 60 characters.");
        if (Clean(d.Description) is { Length: > 1000 }) return (null, "A description is at most 1,000 characters.");
        if (Clean(d.TaxCategory) is { Length: > 50 }) return (null, "A tax category is at most 50 characters.");
        if (d.UnitCostCents is < 0) return (null, "A cost cannot be negative.");
        if (CateringChoices.Check(d.ChoiceGroups) is { } choiceError) return (null, choiceError);
        var list = await db.Businesses.AsNoTracking().Where(b => b.Id == db.CurrentBusinessId).Select(b => b.AllergenList).FirstOrDefaultAsync(ct)
            ?? CateringMenuLists.Us;
        var allowed = CateringMenuLists.AllergensOf(list).Select(a => a.Key).ToHashSet(StringComparer.Ordinal);
        if ((d.Allergens ?? []).FirstOrDefault(a => !allowed.Contains(a)) is { } unknown)
            return (null, $"\"{unknown}\" is not on this business's allergen list.");
        var tags = CateringMenuLists.DietaryTags.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
        if ((d.DietaryTags ?? []).FirstOrDefault(t => !tags.Contains(t)) is { } tag)
            return (null, $"\"{tag}\" is not a dietary tag.");
        return (d, null);
    }
}

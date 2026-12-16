using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

public sealed class CateringSupplierRepository(CateringDbContext db, TimeProvider clock) : ICateringSupplierStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public async Task<Result<IReadOnlyList<CateringSupplierTemplate>>> ListTemplatesAsync(CancellationToken ct = default)
    {
        var rows = await db.SupplierTemplates.AsNoTracking()
            .Where(x => x.Active)
            .OrderBy(x => x.DisplayName)
            .ToListAsync(ct);
        IReadOnlyList<CateringSupplierTemplate> list = rows.Select(r => new CateringSupplierTemplate(
            r.Slug,
            r.DisplayName,
            r.Category,
            r.OrderingMode,
            r.WebsiteUrl,
            Deserialize<List<string>>(r.RequiredFields) ?? [],
            r.DeliveryNotes,
            r.Active)).ToList();
        return Result<IReadOnlyList<CateringSupplierTemplate>>.Success(list);
    }

    public async Task<Result<IReadOnlyList<CateringPortalSupplier>>> ListSuppliersAsync(CancellationToken ct = default)
    {
        var rows = await db.PortalSuppliers.AsNoTracking().OrderBy(x => x.DisplayName).ToListAsync(ct);
        IReadOnlyList<CateringPortalSupplier> list = rows.Select(ToSupplier).ToList();
        return Result<IReadOnlyList<CateringPortalSupplier>>.Success(list);
    }

    public async Task<Result<CateringPortalSupplier>> GetSupplierAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.PortalSuppliers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return row is null
            ? Result<CateringPortalSupplier>.Failure("That supplier does not exist.", CateringFailureCodes.NotFound)
            : Result<CateringPortalSupplier>.Success(ToSupplier(row));
    }

    public async Task<Result<string?>> GetSupplierSealedCredentialsAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.PortalSuppliers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return row is null
            ? Result<string?>.Failure("That supplier does not exist.", CateringFailureCodes.NotFound)
            : Result<string?>.Success(row.CredentialsSealed);
    }

    public async Task<Result<CateringPortalSupplier>> SaveSupplierAsync(Guid? id, SavePortalSupplierCommand command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command.DisplayName) || command.DisplayName.Trim().Length > 120)
            return Result<CateringPortalSupplier>.Failure("Supplier display name is required (at most 120 characters).", CateringFailureCodes.InvalidRequest);
        if (!CateringSupplierOrderingModes.IsKnown(command.OrderingMode))
            return Result<CateringPortalSupplier>.Failure("Ordering mode is invalid.", CateringFailureCodes.InvalidRequest);
        if (command.MinimumOrderCents < 0)
            return Result<CateringPortalSupplier>.Failure("Minimum order cannot be negative.", CateringFailureCodes.InvalidRequest);
        if (!string.IsNullOrWhiteSpace(command.OrderEndpointUrl) && !SupplierReadinessValidator.IsSafeExternalHttpsUrl(command.OrderEndpointUrl, out var urlErr))
            return Result<CateringPortalSupplier>.Failure(urlErr!, CateringFailureCodes.InvalidRequest);

        var now = clock.GetUtcNow().UtcDateTime;
        CateringPortalSupplierRow row;
        if (id is { } existingId && existingId != Guid.Empty)
        {
            var found = await db.PortalSuppliers.FirstOrDefaultAsync(x => x.Id == existingId, ct);
            if (found is null)
                return Result<CateringPortalSupplier>.Failure("That supplier does not exist.", CateringFailureCodes.NotFound);
            row = found;
        }
        else
        {
            row = new CateringPortalSupplierRow { Id = Guid.NewGuid(), CreatedAt = now };
            db.PortalSuppliers.Add(row);
        }

        row.TemplateSlug = BlankToNull(command.TemplateSlug);
        row.DisplayName = command.DisplayName.Trim();
        row.OrderingMode = command.OrderingMode;
        row.AccountNumber = BlankToNull(command.AccountNumber);
        row.OrderEndpointUrl = BlankToNull(command.OrderEndpointUrl);
        row.OrderEmail = BlankToNull(command.OrderEmail);
        row.ShipToAddress = BlankToNull(command.ShipToAddress);
        row.DeliveryDays = JsonSerializer.Serialize(command.DeliveryDays ?? [], JsonOpts);
        row.CutoffTime = BlankToNull(command.CutoffTime);
        row.MinimumOrderCents = command.MinimumOrderCents;
        if (command.CredentialsSealed is not null)
            row.CredentialsSealed = command.CredentialsSealed;
        row.AccountingVendorId = BlankToNull(command.AccountingVendorId);

        var readiness = SupplierReadinessValidator.Evaluate(
            row.OrderingMode,
            row.AccountNumber,
            row.OrderEndpointUrl,
            row.OrderEmail,
            row.ShipToAddress,
            !string.IsNullOrEmpty(row.CredentialsSealed));
        if (command.OnlineOrderingEnabled && !readiness.Ready)
        {
            var missing = readiness.MissingFields.Count > 0 ? $"Missing required fields: {string.Join(", ", readiness.MissingFields)}." : string.Join(" ", readiness.Errors);
            return Result<CateringPortalSupplier>.Failure($"Cannot enable online ordering yet. {missing}", CateringFailureCodes.InvalidRequest);
        }

        row.OnlineOrderingEnabled = command.OnlineOrderingEnabled && readiness.Ready;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return Result<CateringPortalSupplier>.Success(ToSupplier(row));
    }

    public async Task<Result<bool>> DeleteSupplierAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.PortalSuppliers.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return Result<bool>.Failure("That supplier does not exist.", CateringFailureCodes.NotFound);
        var hasPos = await db.PurchaseOrders.AsNoTracking().AnyAsync(x => x.PortalSupplierId == id, ct);
        if (hasPos)
            return Result<bool>.Failure("This supplier has purchase orders and cannot be deleted.", CateringFailureCodes.Conflict);
        db.PortalSuppliers.Remove(row);
        await db.SaveChangesAsync(ct);
        return Result<bool>.Success(true);
    }

    public async Task<Result<bool>> SeedStarterSuppliersAsync(Guid businessId, CancellationToken ct = default)
    {
        if (db.Database.IsRelational())
            await db.UseBusinessAsync(businessId, ct);
        if (await db.PortalSuppliers.IgnoreQueryFilters().AnyAsync(x => x.BusinessId == businessId, ct))
            return Result<bool>.Success(true);

        var now = clock.GetUtcNow().UtcDateTime;
        var starters = new (string Slug, string Name, string Mode)[]
        {
            ("sysco", "Sysco", CateringSupplierOrderingModes.CsvOrderGuide),
            ("us_foods", "US Foods", CateringSupplierOrderingModes.CsvOrderGuide),
            ("restaurant_depot", "Restaurant Depot", CateringSupplierOrderingModes.Manual),
        };
        foreach (var s in starters)
        {
            db.PortalSuppliers.Add(new CateringPortalSupplierRow
            {
                Id = Guid.NewGuid(),
                BusinessId = businessId,
                TemplateSlug = s.Slug,
                DisplayName = s.Name,
                OrderingMode = s.Mode,
                OnlineOrderingEnabled = false,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
        await db.SaveChangesAsync(ct);
        return Result<bool>.Success(true);
    }

    public async Task<Result<IReadOnlyList<CateringSupplierProduct>>> ListProductsAsync(Guid supplierId, CancellationToken ct = default)
    {
        var exists = await db.PortalSuppliers.AsNoTracking().AnyAsync(x => x.Id == supplierId, ct);
        if (!exists) return Result<IReadOnlyList<CateringSupplierProduct>>.Failure("That supplier does not exist.", CateringFailureCodes.NotFound);
        var rows = await db.SupplierProducts.AsNoTracking()
            .Where(x => x.PortalSupplierId == supplierId)
            .OrderBy(x => x.Name)
            .ToListAsync(ct);
        IReadOnlyList<CateringSupplierProduct> list = rows.Select(ToProduct).ToList();
        return Result<IReadOnlyList<CateringSupplierProduct>>.Success(list);
    }

    public async Task<Result<int>> UpsertProductsAsync(Guid supplierId, IReadOnlyList<UpsertSupplierProductCommand> products, CancellationToken ct = default)
    {
        var exists = await db.PortalSuppliers.AsNoTracking().AnyAsync(x => x.Id == supplierId, ct);
        if (!exists) return Result<int>.Failure("That supplier does not exist.", CateringFailureCodes.NotFound);
        if (products.Count == 0) return Result<int>.Failure("Provide at least one product to import.", CateringFailureCodes.InvalidRequest);

        var now = clock.GetUtcNow().UtcDateTime;
        var existing = await db.SupplierProducts.Where(x => x.PortalSupplierId == supplierId).ToDictionaryAsync(x => x.Sku, StringComparer.OrdinalIgnoreCase, ct);
        var count = 0;
        foreach (var item in products)
        {
            if (string.IsNullOrWhiteSpace(item.Sku) || string.IsNullOrWhiteSpace(item.Name)) continue;
            var sku = item.Sku.Trim();
            if (existing.TryGetValue(sku, out var row))
            {
                row.Name = item.Name.Trim();
                row.PackSize = string.IsNullOrWhiteSpace(item.PackSize) ? "1 case" : item.PackSize.Trim();
                row.Unit = string.IsNullOrWhiteSpace(item.Unit) ? "lb" : item.Unit.Trim();
                row.CasePriceCents = Math.Max(0, item.CasePriceCents);
                row.Allergens = JsonSerializer.Serialize(item.Allergens ?? [], JsonOpts);
                row.MayContainAllergens = JsonSerializer.Serialize(item.MayContainAllergens ?? [], JsonOpts);
                row.InStock = item.InStock;
                row.LastSyncedAt = now;
            }
            else
            {
                var created = new CateringSupplierProductRow
                {
                    Id = Guid.NewGuid(),
                    PortalSupplierId = supplierId,
                    Sku = sku,
                    Name = item.Name.Trim(),
                    PackSize = string.IsNullOrWhiteSpace(item.PackSize) ? "1 case" : item.PackSize.Trim(),
                    Unit = string.IsNullOrWhiteSpace(item.Unit) ? "lb" : item.Unit.Trim(),
                    CasePriceCents = Math.Max(0, item.CasePriceCents),
                    Allergens = JsonSerializer.Serialize(item.Allergens ?? [], JsonOpts),
                    MayContainAllergens = JsonSerializer.Serialize(item.MayContainAllergens ?? [], JsonOpts),
                    InStock = item.InStock,
                    LastSyncedAt = now,
                };
                db.SupplierProducts.Add(created);
                existing[sku] = created;
            }
            count++;
        }
        await db.SaveChangesAsync(ct);
        return Result<int>.Success(count);
    }

    public async Task<Result<IReadOnlyList<CateringIngredient>>> ListIngredientsAsync(CancellationToken ct = default)
    {
        var rows = await db.Ingredients.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct);
        IReadOnlyList<CateringIngredient> list = rows.Select(ToIngredient).ToList();
        return Result<IReadOnlyList<CateringIngredient>>.Success(list);
    }

    public async Task<Result<CateringIngredient>> SaveIngredientAsync(Guid? id, SaveCateringIngredientCommand command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command.Name) || command.Name.Trim().Length > 120)
            return Result<CateringIngredient>.Failure("Ingredient name is required (at most 120 characters).", CateringFailureCodes.InvalidRequest);
        if (command.YieldPercent is <= 0 or > 100)
            return Result<CateringIngredient>.Failure("Yield percent must be between 1 and 100.", CateringFailureCodes.InvalidRequest);
        if (command.UnitCostCents < 0)
            return Result<CateringIngredient>.Failure("Unit cost cannot be negative.", CateringFailureCodes.InvalidRequest);

        var now = clock.GetUtcNow().UtcDateTime;
        CateringIngredientRow row;
        if (id is { } existingId && existingId != Guid.Empty)
        {
            var found = await db.Ingredients.FirstOrDefaultAsync(x => x.Id == existingId, ct);
            if (found is null) return Result<CateringIngredient>.Failure("That ingredient does not exist.", CateringFailureCodes.NotFound);
            row = found;
        }
        else
        {
            row = new CateringIngredientRow { Id = Guid.NewGuid() };
            db.Ingredients.Add(row);
        }

        row.Name = command.Name.Trim();
        row.DefaultUnit = string.IsNullOrWhiteSpace(command.DefaultUnit) ? "lb" : command.DefaultUnit.Trim();
        row.PreferredSupplierProductId = command.PreferredSupplierProductId;
        row.YieldPercent = command.YieldPercent;
        row.ParLevel = Math.Max(0m, command.ParLevel);
        row.Allergens = JsonSerializer.Serialize(command.Allergens ?? [], JsonOpts);
        row.MayContainAllergens = JsonSerializer.Serialize(command.MayContainAllergens ?? [], JsonOpts);
        row.UnitCostCents = command.UnitCostCents;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return Result<CateringIngredient>.Success(ToIngredient(row));
    }

    public async Task<Result<CateringItemCostingSummary>> GetItemCostingAsync(Guid cateringItemId, CancellationToken ct = default)
    {
        var item = await db.Items.AsNoTracking().FirstOrDefaultAsync(x => x.Id == cateringItemId, ct);
        if (item is null) return Result<CateringItemCostingSummary>.Failure("That menu item does not exist.", CateringFailureCodes.NotFound);

        var links = await db.RecipeIngredients.AsNoTracking().Where(x => x.CateringItemId == cateringItemId).ToListAsync(ct);
        var ingIds = links.Select(x => x.IngredientId).Distinct().ToList();
        var ingredients = await db.Ingredients.AsNoTracking().Where(x => ingIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);

        var models = links
            .Where(l => ingredients.ContainsKey(l.IngredientId))
            .Select(l =>
            {
                var ing = ingredients[l.IngredientId];
                return new CateringRecipeIngredient(
                    l.Id,
                    l.CateringItemId,
                    l.IngredientId,
                    ing.Name,
                    l.QuantityPerServing,
                    l.Unit,
                    ing.UnitCostCents,
                    ing.YieldPercent,
                    Deserialize<List<string>>(ing.Allergens) ?? [],
                    Deserialize<List<string>>(ing.MayContainAllergens) ?? [],
                    l.PrepNote);
            }).ToList();

        return Result<CateringItemCostingSummary>.Success(
            CateringCostingAndAllergens.Compute(item.Id, item.Name, item.UnitPriceCents, models));
    }

    public async Task<Result<CateringItemCostingSummary>> SaveRecipeIngredientsAsync(Guid cateringItemId, IReadOnlyList<SaveRecipeIngredientInput> ingredients, CancellationToken ct = default)
    {
        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == cateringItemId, ct);
        if (item is null) return Result<CateringItemCostingSummary>.Failure("That menu item does not exist.", CateringFailureCodes.NotFound);

        var existing = await db.RecipeIngredients.Where(x => x.CateringItemId == cateringItemId).ToListAsync(ct);
        db.RecipeIngredients.RemoveRange(existing);

        foreach (var input in ingredients)
        {
            if (input.QuantityPerServing <= 0)
                return Result<CateringItemCostingSummary>.Failure("Ingredient quantity per serving must be positive.", CateringFailureCodes.InvalidRequest);
            db.RecipeIngredients.Add(new CateringRecipeIngredientRow
            {
                Id = Guid.NewGuid(),
                CateringItemId = cateringItemId,
                IngredientId = input.IngredientId,
                QuantityPerServing = input.QuantityPerServing,
                Unit = string.IsNullOrWhiteSpace(input.Unit) ? "oz" : input.Unit.Trim(),
                PrepNote = BlankToNull(input.PrepNote),
            });
        }
        await db.SaveChangesAsync(ct);

        var summary = await GetItemCostingAsync(cateringItemId, ct);
        if (summary.IsSuccess)
        {
            item.UnitCostCents = summary.Value!.FoodCostPerServingCents;
            item.Allergens = summary.Value.ContainsAllergens.ToList();
            await db.SaveChangesAsync(ct);
        }
        return summary;
    }

    public async Task<Result<IReadOnlyList<CateringPurchaseOrder>>> ListPurchaseOrdersAsync(CancellationToken ct = default)
    {
        var rows = await db.PurchaseOrders.AsNoTracking().OrderByDescending(x => x.CreatedAt).Take(100).ToListAsync(ct);
        var suppliers = await db.PortalSuppliers.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.DisplayName, ct);
        var ids = rows.Select(x => x.Id).ToList();
        var lines = await db.PurchaseOrderLines.AsNoTracking().Where(x => ids.Contains(x.PurchaseOrderId)).ToListAsync(ct);
        var byPo = lines.GroupBy(x => x.PurchaseOrderId).ToDictionary(g => g.Key, g => g.Select(ToPoLine).ToList());

        IReadOnlyList<CateringPurchaseOrder> list = rows.Select(r => ToPo(
            r,
            suppliers.TryGetValue(r.PortalSupplierId, out var name) ? name : "Supplier",
            byPo.TryGetValue(r.Id, out var poLines) ? poLines : [])).ToList();
        return Result<IReadOnlyList<CateringPurchaseOrder>>.Success(list);
    }

    public async Task<Result<CateringPurchaseOrder>> GetPurchaseOrderAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.PurchaseOrders.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return Result<CateringPurchaseOrder>.Failure("That purchase order does not exist.", CateringFailureCodes.NotFound);
        var supplierName = await db.PortalSuppliers.AsNoTracking().Where(x => x.Id == row.PortalSupplierId).Select(x => x.DisplayName).FirstOrDefaultAsync(ct) ?? "Supplier";
        var lines = await db.PurchaseOrderLines.AsNoTracking().Where(x => x.PurchaseOrderId == id).ToListAsync(ct);
        return Result<CateringPurchaseOrder>.Success(ToPo(row, supplierName, lines.Select(ToPoLine).ToList()));
    }

    public async Task<Result<CateringPurchaseOrder>> CreatePurchaseOrderAsync(CreatePurchaseOrderCommand command, CancellationToken ct = default)
    {
        var supplier = await db.PortalSuppliers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == command.PortalSupplierId, ct);
        if (supplier is null) return Result<CateringPurchaseOrder>.Failure("Choose a valid supplier.", CateringFailureCodes.NotFound);
        if (command.Lines is null || command.Lines.Count == 0)
            return Result<CateringPurchaseOrder>.Failure("Add at least one line item to the purchase order.", CateringFailureCodes.InvalidRequest);

        var now = clock.GetUtcNow().UtcDateTime;
        var poId = Guid.NewGuid();
        var subtotal = 0;
        var lineRows = new List<CateringPurchaseOrderLineRow>();
        foreach (var l in command.Lines)
        {
            if (l.QuantityOrdered <= 0) return Result<CateringPurchaseOrderLineRow>.Failure("Line quantity must be positive.", CateringFailureCodes.InvalidRequest).IsSuccess
                ? throw new InvalidOperationException()
                : Result<CateringPurchaseOrder>.Failure("Line quantity must be positive.", CateringFailureCodes.InvalidRequest);
            subtotal += (int)Math.Round(l.QuantityOrdered * l.UnitPriceCents, MidpointRounding.AwayFromZero);
            lineRows.Add(new CateringPurchaseOrderLineRow
            {
                Id = Guid.NewGuid(),
                PurchaseOrderId = poId,
                SupplierProductId = l.SupplierProductId,
                Sku = string.IsNullOrWhiteSpace(l.Sku) ? "ITEM" : l.Sku.Trim(),
                Description = string.IsNullOrWhiteSpace(l.Description) ? l.Sku.Trim() : l.Description.Trim(),
                QuantityOrdered = l.QuantityOrdered,
                QuantityReceived = 0,
                UnitPriceCents = Math.Max(0, l.UnitPriceCents),
            });
        }

        var poNumber = $"PO-{now:yyyyMMdd}-{poId.ToString("N")[..6].ToUpperInvariant()}";
        var po = new CateringPurchaseOrderRow
        {
            Id = poId,
            PortalSupplierId = supplier.Id,
            PoNumber = poNumber,
            Status = CateringPurchaseOrderStatuses.Draft,
            RequestedDeliveryDate = command.RequestedDeliveryDate,
            SubtotalCents = subtotal,
            Notes = BlankToNull(command.Notes),
            CreatedAt = now,
        };
        db.PurchaseOrders.Add(po);
        db.PurchaseOrderLines.AddRange(lineRows);
        await db.SaveChangesAsync(ct);
        return Result<CateringPurchaseOrder>.Success(ToPo(po, supplier.DisplayName, lineRows.Select(ToPoLine).ToList()));
    }

    public async Task<Result<CateringPurchaseOrder>> MarkPurchaseOrderSubmittedAsync(Guid id, string? confirmationId, CancellationToken ct = default)
    {
        var po = await db.PurchaseOrders.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (po is null) return Result<CateringPurchaseOrder>.Failure("That purchase order does not exist.", CateringFailureCodes.NotFound);
        if (po.Status != CateringPurchaseOrderStatuses.Draft)
            return Result<CateringPurchaseOrder>.Failure("Only draft purchase orders can be submitted.", CateringFailureCodes.Conflict);

        po.Status = CateringPurchaseOrderStatuses.Submitted;
        po.ExternalConfirmationId = BlankToNull(confirmationId);
        po.SubmittedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return await GetPurchaseOrderAsync(id, ct);
    }

    public async Task<Result<CateringPurchaseOrder>> ReceivePurchaseOrderAsync(
        Guid id,
        ReceivePurchaseOrderCommand command,
        string? accountingBillId = null,
        CancellationToken ct = default)
    {
        var po = await db.PurchaseOrders.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (po is null) return Result<CateringPurchaseOrder>.Failure("That purchase order does not exist.", CateringFailureCodes.NotFound);
        if (po.Status is CateringPurchaseOrderStatuses.Cancelled or CateringPurchaseOrderStatuses.Received)
            return Result<CateringPurchaseOrder>.Failure("That purchase order cannot be received in its current status.", CateringFailureCodes.Conflict);

        var lines = await db.PurchaseOrderLines.Where(x => x.PurchaseOrderId == id).ToListAsync(ct);
        var byId = lines.ToDictionary(x => x.Id);
        foreach (var rec in command.Lines)
        {
            if (byId.TryGetValue(rec.LineId, out var line))
            {
                line.QuantityReceived = Math.Max(0, rec.QuantityReceived);
                if (rec.ReceivedUnitPriceCents is { } p) line.ReceivedUnitPriceCents = Math.Max(0, p);
            }
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var variance = command.InvoiceTotalCents - po.SubtotalCents;
        db.ReceivingLogs.Add(new CateringReceivingLogRow
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = po.Id,
            ReceivedBy = BlankToNull(command.ReceivedBy),
            InvoiceNumber = BlankToNull(command.InvoiceNumber),
            InvoiceTotalCents = Math.Max(0, command.InvoiceTotalCents),
            VarianceCents = variance,
            Notes = BlankToNull(command.Notes),
            ReceivedAt = now,
        });

        po.Status = CateringPurchaseOrderStatuses.Received;
        po.ReceivedAt = now;
        if (!string.IsNullOrWhiteSpace(accountingBillId))
            po.AccountingBillId = accountingBillId.Trim();
        await db.SaveChangesAsync(ct);
        return await GetPurchaseOrderAsync(id, ct);
    }

    private static CateringPortalSupplier ToSupplier(CateringPortalSupplierRow row)
    {
        var hasCreds = !string.IsNullOrEmpty(row.CredentialsSealed);
        var readiness = SupplierReadinessValidator.Evaluate(
            row.OrderingMode,
            row.AccountNumber,
            row.OrderEndpointUrl,
            row.OrderEmail,
            row.ShipToAddress,
            hasCreds);
        return new CateringPortalSupplier(
            row.Id,
            row.TemplateSlug,
            row.DisplayName,
            row.OrderingMode,
            row.AccountNumber,
            row.OrderEndpointUrl,
            row.OrderEmail,
            row.ShipToAddress,
            Deserialize<List<string>>(row.DeliveryDays) ?? [],
            row.CutoffTime,
            row.MinimumOrderCents,
            hasCreds,
            row.OnlineOrderingEnabled,
            row.AccountingVendorId,
            readiness,
            row.UpdatedAt);
    }

    private static CateringSupplierProduct ToProduct(CateringSupplierProductRow row) => new(
        row.Id,
        row.PortalSupplierId,
        row.Sku,
        row.Name,
        row.PackSize,
        row.Unit,
        row.CasePriceCents,
        Deserialize<List<string>>(row.Allergens) ?? [],
        Deserialize<List<string>>(row.MayContainAllergens) ?? [],
        row.InStock,
        row.LastSyncedAt);

    private static CateringIngredient ToIngredient(CateringIngredientRow row) => new(
        row.Id,
        row.Name,
        row.DefaultUnit,
        row.PreferredSupplierProductId,
        row.YieldPercent,
        row.ParLevel,
        Deserialize<List<string>>(row.Allergens) ?? [],
        Deserialize<List<string>>(row.MayContainAllergens) ?? [],
        row.UnitCostCents,
        row.UpdatedAt);

    private static CateringPurchaseOrderLine ToPoLine(CateringPurchaseOrderLineRow row) => new(
        row.Id,
        row.SupplierProductId,
        row.Sku,
        row.Description,
        row.QuantityOrdered,
        row.QuantityReceived,
        row.UnitPriceCents,
        row.ReceivedUnitPriceCents);

    private static CateringPurchaseOrder ToPo(CateringPurchaseOrderRow row, string supplierName, IReadOnlyList<CateringPurchaseOrderLine> lines) => new(
        row.Id,
        row.PortalSupplierId,
        supplierName,
        row.PoNumber,
        row.Status,
        row.RequestedDeliveryDate,
        row.SubtotalCents,
        row.Notes,
        row.ExternalConfirmationId,
        row.AccountingBillId,
        row.SubmittedAt,
        row.ReceivedAt,
        row.CreatedAt,
        lines);

    private static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try { return JsonSerializer.Deserialize<T>(json, JsonOpts); }
        catch { return default; }
    }

    private static string? BlankToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

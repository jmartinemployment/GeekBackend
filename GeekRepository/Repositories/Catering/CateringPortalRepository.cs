using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

public sealed class CateringPortalRepository(CateringDbContext db, TimeProvider clock) : ICateringPortalStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public async Task<Result<CateringPortalSettings>> GetSettingsAsync(CancellationToken ct = default)
    {
        var row = await db.PortalSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        if (row is not null) return Result<CateringPortalSettings>.Success(ToSettings(row));

        var businessName = db.ActiveBusinessId is { } id
            ? (await db.Businesses.AsNoTracking().Where(b => b.Id == id).Select(b => b.Name).FirstOrDefaultAsync(ct)) ?? "Catering Portal"
            : "Catering Portal";
        return Result<CateringPortalSettings>.Success(CateringPortalSettings.Default(businessName, clock.GetUtcNow().UtcDateTime));
    }

    public async Task<Result<CateringPortalSettings>> SaveSettingsAsync(SaveCateringPortalSettingsCommand command, CancellationToken ct = default)
    {
        var err = CateringPortalValidator.ValidateSettings(command);
        if (err is not null)
            return Result<CateringPortalSettings>.Failure(err, CateringFailureCodes.InvalidRequest);

        var now = clock.GetUtcNow().UtcDateTime;
        var row = await db.PortalSettings.FirstOrDefaultAsync(ct);
        var linksJson = JsonSerializer.Serialize(command.HeaderLinks ?? [], JsonOpts);
        if (row is null)
        {
            row = new CateringPortalSettingsRow
            {
                PortalTitle = command.PortalTitle.Trim(),
                ThemeMode = command.ThemeMode,
                PrimaryHex = command.PrimaryHex.Trim().ToUpperInvariant(),
                AccentHex = command.AccentHex.Trim().ToUpperInvariant(),
                SurfaceHex = command.SurfaceHex.Trim().ToUpperInvariant(),
                FontPair = command.FontPair,
                LogoUrl = BlankToNull(command.LogoUrl),
                FaviconUrl = BlankToNull(command.FaviconUrl),
                HeaderLinks = linksJson,
                FooterText = BlankToNull(command.FooterText),
                SupportEmail = BlankToNull(command.SupportEmail),
                SupportPhone = BlankToNull(command.SupportPhone),
                ShowPoweredBy = command.ShowPoweredBy,
                UpdatedAt = now,
            };
            db.PortalSettings.Add(row);
        }
        else
        {
            row.PortalTitle = command.PortalTitle.Trim();
            row.ThemeMode = command.ThemeMode;
            row.PrimaryHex = command.PrimaryHex.Trim().ToUpperInvariant();
            row.AccentHex = command.AccentHex.Trim().ToUpperInvariant();
            row.SurfaceHex = command.SurfaceHex.Trim().ToUpperInvariant();
            row.FontPair = command.FontPair;
            row.LogoUrl = BlankToNull(command.LogoUrl);
            row.FaviconUrl = BlankToNull(command.FaviconUrl);
            row.HeaderLinks = linksJson;
            row.FooterText = BlankToNull(command.FooterText);
            row.SupportEmail = BlankToNull(command.SupportEmail);
            row.SupportPhone = BlankToNull(command.SupportPhone);
            row.ShowPoweredBy = command.ShowPoweredBy;
            row.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        return Result<CateringPortalSettings>.Success(ToSettings(row));
    }

    public async Task<Result<IReadOnlyList<CateringPortalPage>>> ListPagesAsync(CancellationToken ct = default)
    {
        var rows = await db.PortalPages.AsNoTracking()
            .OrderBy(x => x.NavOrder)
            .ThenBy(x => x.Slug)
            .ToListAsync(ct);
        IReadOnlyList<CateringPortalPage> list = rows.Select(ToPage).ToList();
        return Result<IReadOnlyList<CateringPortalPage>>.Success(list);
    }

    public async Task<Result<CateringPortalPage>> SavePageAsync(
        Guid? id,
        uint? expectedVersion,
        SaveCateringPortalPageCommand command,
        CancellationToken ct = default)
    {
        var err = CateringPortalValidator.ValidatePage(command);
        if (err is not null)
            return Result<CateringPortalPage>.Failure(err, CateringFailureCodes.InvalidRequest);

        var slug = command.Slug.Trim().ToLowerInvariant();
        var now = clock.GetUtcNow().UtcDateTime;
        var modulesJson = JsonSerializer.Serialize(command.Modules, JsonOpts);

        CateringPortalPageRow? row = null;
        if (id is { } pageId && pageId != Guid.Empty)
        {
            row = await db.PortalPages.FirstOrDefaultAsync(x => x.Id == pageId, ct);
            if (row is null)
                return Result<CateringPortalPage>.Failure("That portal page does not exist.", CateringFailureCodes.NotFound);
            if (expectedVersion is { } expected && row.Version != expected)
                return Result<CateringPortalPage>.Failure("Someone else updated this page. Reload and try again.", CateringFailureCodes.Conflict);
            var duplicate = await db.PortalPages.AsNoTracking().AnyAsync(x => x.Slug == slug && x.Id != pageId, ct);
            if (duplicate)
                return Result<CateringPortalPage>.Failure("Another page already uses that slug.", CateringFailureCodes.Conflict);
            row.Slug = slug;
            row.Title = command.Title.Trim();
            row.NavOrder = command.NavOrder;
            row.ShowInNav = command.ShowInNav;
            row.Visibility = command.Visibility;
            row.Modules = modulesJson;
            row.Published = command.Published;
            row.UpdatedAt = now;
        }
        else
        {
            var duplicate = await db.PortalPages.AsNoTracking().AnyAsync(x => x.Slug == slug, ct);
            if (duplicate)
                return Result<CateringPortalPage>.Failure("A page with that slug already exists.", CateringFailureCodes.Conflict);
            row = new CateringPortalPageRow
            {
                Id = Guid.NewGuid(),
                Slug = slug,
                Title = command.Title.Trim(),
                NavOrder = command.NavOrder,
                ShowInNav = command.ShowInNav,
                Visibility = command.Visibility,
                Modules = modulesJson,
                Published = command.Published,
                UpdatedAt = now,
            };
            db.PortalPages.Add(row);
        }

        await db.SaveChangesAsync(ct);
        return Result<CateringPortalPage>.Success(ToPage(row));
    }

    public async Task<Result<bool>> DeletePageAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.PortalPages.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return Result<bool>.Failure("That portal page does not exist.", CateringFailureCodes.NotFound);
        if (string.Equals(row.Slug, "home", StringComparison.OrdinalIgnoreCase))
            return Result<bool>.Failure("The portal home page cannot be deleted.", CateringFailureCodes.InvalidRequest);
        db.PortalPages.Remove(row);
        await db.SaveChangesAsync(ct);
        return Result<bool>.Success(true);
    }

    public async Task<Result<bool>> SeedDefaultsAsync(Guid businessId, string businessName, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var title = string.IsNullOrWhiteSpace(businessName) ? "Catering Portal" : businessName.Trim();
        if (db.Database.IsRelational())
            await db.UseBusinessAsync(businessId, ct);

        if (!await db.PortalSettings.IgnoreQueryFilters().AnyAsync(x => x.BusinessId == businessId, ct))
        {
            db.PortalSettings.Add(new CateringPortalSettingsRow
            {
                BusinessId = businessId,
                PortalTitle = title,
                ThemeMode = "dark",
                PrimaryHex = "#0B162A",
                AccentHex = "#C83803",
                SurfaceHex = "#132340",
                FontPair = "sora-figtree",
                FooterText = "Catering orders, event quotes, and delivery support.",
                ShowPoweredBy = false,
                UpdatedAt = now,
            });
        }

        var existingSlugs = (await db.PortalPages.IgnoreQueryFilters()
            .Where(x => x.BusinessId == businessId)
            .Select(x => x.Slug)
            .ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var starters = new (string Slug, string Title, int Order, string Visibility, CateringPortalModule[] Modules)[]
        {
            ("home", "Home", 0, CateringPortalVisibility.PublicAnonymous, [
                new("hero", $"{title} Catering", "Order curated catering trays online or request a tailored event proposal.", null, "Order Now", "/order"),
                new("featured_menu", "Popular Catering Selections", "Freshly prepared trays sized for teams, boardrooms, and celebrations."),
                new("quote_cta", "Planning a larger event?", "Share your date, guest count, and preferences for a custom proposal.", null, "Request a Quote", "/quote"),
            ]),
            ("menu", "Menu", 1, CateringPortalVisibility.PublicAnonymous, [
                new("order_now_cta", "Order Catering Online", "Choose your date, guest count, and items directly from our live menu.", null, "Start an Order", "/order"),
            ]),
            ("quote", "Request a Quote", 2, CateringPortalVisibility.PublicAnonymous, [
                new("quote_cta", "Custom Event Proposals", "Tell us about your event and receive a detailed menu and pricing link.", null, "Request a Quote", "/quote"),
            ]),
            ("my-orders", "My Orders", 3, CateringPortalVisibility.AuthenticatedClient, [
                new("rich_text", "Company Orders & Reordering", null, "View upcoming deliveries, past catering orders, and invoices for your company account."),
            ]),
            ("policies", "Allergens & Policies", 4, CateringPortalVisibility.PublicAnonymous, [
                new("allergen_policy", "Dietary & Allergen Care", null, "Every catering order is labeled with major allergens. Let our team know about severe allergies when placing your order or quote request."),
                new("contact_card", "Questions for our catering team?", null, "Reach out ahead of your event for custom dietary packages, setup requests, or billing questions."),
            ]),
        };

        foreach (var s in starters)
        {
            if (existingSlugs.Contains(s.Slug)) continue;
            db.PortalPages.Add(new CateringPortalPageRow
            {
                Id = Guid.NewGuid(),
                BusinessId = businessId,
                Slug = s.Slug,
                Title = s.Title,
                NavOrder = s.Order,
                ShowInNav = true,
                Visibility = s.Visibility,
                Modules = JsonSerializer.Serialize(s.Modules, JsonOpts),
                Published = true,
                UpdatedAt = now,
            });
        }

        await db.SaveChangesAsync(ct);
        return Result<bool>.Success(true);
    }

    public async Task<Result<IReadOnlyList<CateringClientOrderSummary>>> ListClientOrdersAsync(string customerId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(customerId))
            return Result<IReadOnlyList<CateringClientOrderSummary>>.Success([]);

        var rows = await db.Fulfillments.AsNoTracking()
            .Where(x => x.AccountGoCustomerId == customerId)
            .OrderByDescending(x => x.DeliverByAt)
            .Take(100)
            .ToListAsync(ct);

        var ids = rows.Select(x => x.Id).ToList();
        var lines = await db.FulfillmentLines.AsNoTracking()
            .Where(x => ids.Contains(x.FulfillmentId))
            .ToListAsync(ct);
        var paid = await db.Payments.AsNoTracking()
            .Where(x => x.FulfillmentId != null && ids.Contains(x.FulfillmentId.Value) && x.VoidedAt == null)
            .GroupBy(x => x.FulfillmentId!.Value)
            .Select(g => new { Id = g.Key, Cents = g.Sum(x => x.AmountCents - x.RefundedCents) })
            .ToDictionaryAsync(x => x.Id, x => x.Cents, ct);

        var byJob = lines.GroupBy(x => x.FulfillmentId).ToDictionary(g => g.Key, g => g.ToList());
        IReadOnlyList<CateringClientOrderSummary> list = rows.Select(row =>
        {
            var lineSubtotal = byJob.TryGetValue(row.Id, out var mine)
                ? mine.Where(l => CateringLineStatuses.InTotal(l.Status)).Sum(l => l.Quantity * l.UnitPriceCents)
                : 0;
            var total = lineSubtotal + row.DeliveryFeeCents;
            var balance = Math.Max(0, total - (paid.TryGetValue(row.Id, out var cents) ? cents : 0));
            return new CateringClientOrderSummary(
                row.Id,
                row.Status,
                row.DeliverByAt,
                row.GuestCount,
                row.Venue,
                row.ServiceStyle,
                total,
                balance,
                row.GuestToken);
        }).ToList();

        return Result<IReadOnlyList<CateringClientOrderSummary>>.Success(list);
    }

    private static CateringPortalSettings ToSettings(CateringPortalSettingsRow row) => new(
        row.PortalTitle,
        row.ThemeMode,
        row.PrimaryHex,
        row.AccentHex,
        row.SurfaceHex,
        row.FontPair,
        row.LogoUrl,
        row.FaviconUrl,
        Deserialize<List<CateringPortalLink>>(row.HeaderLinks) ?? [],
        row.FooterText,
        row.SupportEmail,
        row.SupportPhone,
        row.ShowPoweredBy,
        row.UpdatedAt);

    private static CateringPortalPage ToPage(CateringPortalPageRow row) => new(
        row.Id,
        row.Slug,
        row.Title,
        row.NavOrder,
        row.ShowInNav,
        row.Visibility,
        Deserialize<List<CateringPortalModule>>(row.Modules) ?? [],
        row.Published,
        row.Version,
        row.UpdatedAt);

    private static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try { return JsonSerializer.Deserialize<T>(json, JsonOpts); }
        catch { return default; }
    }

    private static string? BlankToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

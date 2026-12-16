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

    public async Task<Result<IReadOnlyList<CateringBusiness>>> ListAllAsync(CancellationToken ct = default)
    {
        var rows = await db.Businesses.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct);
        IReadOnlyList<CateringBusiness> items = rows.Select(ToModel).ToList();
        return Result<IReadOnlyList<CateringBusiness>>.Success(items);
    }

    public async Task<Result<CateringBusiness>> FindByVerifiedAliasAsync(string host, CancellationToken ct = default)
    {
        var canonical = CateringBusinessRules.CanonicalHost(host);
        if (canonical is null) return Result<CateringBusiness>.Failure("That is not a host name.", CateringFailureCodes.InvalidRequest);
        var row = await (from h in db.BusinessHosts.AsNoTracking()
                         join b in db.Businesses.AsNoTracking() on h.BusinessId equals b.Id
                         where h.Host == canonical && h.Kind == "custom" && h.VerifiedAt != null
                         select b).FirstOrDefaultAsync(ct);
        return row is null
            ? Result<CateringBusiness>.Failure("No verified portal is served at that domain.", CateringFailureCodes.NotFound)
            : Result<CateringBusiness>.Success(ToModel(row));
    }

    public async Task<Result<IReadOnlyList<CateringPortalAlias>>> ListAliasesAsync(Guid businessId, CancellationToken ct = default)
    {
        var rows = await db.BusinessHosts.AsNoTracking()
            .Where(x => x.BusinessId == businessId && x.Kind == "custom")
            .OrderByDescending(x => x.IsPrimary).ThenBy(x => x.Host)
            .ToListAsync(ct);
        IReadOnlyList<CateringPortalAlias> aliases = rows.Select(ToAlias).ToList();
        return Result<IReadOnlyList<CateringPortalAlias>>.Success(aliases);
    }

    public async Task<Result<CateringPortalAlias>> UpsertAliasAsync(Guid businessId, CateringPortalAliasCommand command, CancellationToken ct = default)
    {
        if (!CateringBusinessRules.IsValidCustomPortalAlias(command.Host, out var canonical))
            return Result<CateringPortalAlias>.Failure("Enter a valid custom domain such as order.yourcatering.com (platform domains are not allowed).", CateringFailureCodes.InvalidRequest);

        var existing = await db.BusinessHosts.FirstOrDefaultAsync(x => x.Host == canonical, ct);
        if (existing is not null && existing.BusinessId != businessId)
            return Result<CateringPortalAlias>.Failure("That domain is already attached to another portal.", CateringFailureCodes.Conflict);

        if (command.IsPrimary)
        {
            var primaries = await db.BusinessHosts.Where(x => x.BusinessId == businessId && x.IsPrimary && x.Host != canonical).ToListAsync(ct);
            foreach (var p in primaries) p.IsPrimary = false;
        }

        if (existing is null)
        {
            existing = new CateringBusinessHostRow
            {
                Host = canonical,
                BusinessId = businessId,
                Kind = "custom",
                VerifiedAt = command.VerifiedAt,
                IsPrimary = command.IsPrimary,
                VerificationJson = command.VerificationJson,
                CreatedAt = DateTime.UtcNow,
            };
            db.BusinessHosts.Add(existing);
        }
        else
        {
            existing.Kind = "custom";
            if (command.VerificationJson is not null) existing.VerificationJson = command.VerificationJson;
            if (command.VerifiedAt is not null) existing.VerifiedAt = command.VerifiedAt;
            if (command.IsPrimary) existing.IsPrimary = true;
        }
        await db.SaveChangesAsync(ct);
        return Result<CateringPortalAlias>.Success(ToAlias(existing));
    }

    public async Task<Result<CateringPortalAlias>> MarkAliasVerifiedAsync(Guid businessId, string host, bool setPrimary, CancellationToken ct = default)
    {
        var canonical = CateringBusinessRules.CanonicalHost(host);
        if (canonical is null) return Result<CateringPortalAlias>.Failure("Invalid domain.", CateringFailureCodes.InvalidRequest);
        var row = await db.BusinessHosts.FirstOrDefaultAsync(x => x.BusinessId == businessId && x.Host == canonical && x.Kind == "custom", ct);
        if (row is null) return Result<CateringPortalAlias>.Failure("That domain is not registered on this portal.", CateringFailureCodes.NotFound);

        var hasOtherPrimary = await db.BusinessHosts.AnyAsync(x => x.BusinessId == businessId && x.IsPrimary && x.Host != canonical, ct);
        if (setPrimary)
        {
            var primaries = await db.BusinessHosts.Where(x => x.BusinessId == businessId && x.IsPrimary && x.Host != canonical).ToListAsync(ct);
            foreach (var p in primaries) p.IsPrimary = false;
            row.IsPrimary = true;
        }
        else if (!hasOtherPrimary)
        {
            row.IsPrimary = true;
        }

        row.VerifiedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Result<CateringPortalAlias>.Success(ToAlias(row));
    }

    public async Task<Result<string>> RemoveAliasAsync(Guid businessId, string host, CancellationToken ct = default)
    {
        var canonical = CateringBusinessRules.CanonicalHost(host);
        if (canonical is null) return Result<string>.Failure("Invalid domain.", CateringFailureCodes.InvalidRequest);
        var row = await db.BusinessHosts.FirstOrDefaultAsync(x => x.BusinessId == businessId && x.Host == canonical && x.Kind == "custom", ct);
        if (row is null) return Result<string>.Failure("That domain is not registered on this portal.", CateringFailureCodes.NotFound);
        db.BusinessHosts.Remove(row);
        await db.SaveChangesAsync(ct);
        return Result<string>.Success(canonical);
    }

    public async Task<Result<bool>> RecordTokenBusinessAsync(string tokenHash, string kind, Guid businessId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tokenHash) || businessId == Guid.Empty)
            return Result<bool>.Failure("Token hash and business are required.", CateringFailureCodes.InvalidRequest);
        var exists = await db.TokenBusinessIndex.AnyAsync(x => x.TokenHash == tokenHash, ct);
        if (!exists)
        {
            db.TokenBusinessIndex.Add(new CateringTokenBusinessIndexRow
            {
                TokenHash = tokenHash,
                Kind = kind,
                BusinessId = businessId,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);
        }
        return Result<bool>.Success(true);
    }

    public async Task<Result<Guid>> FindBusinessByTokenHashAsync(string tokenHash, string kind, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tokenHash))
            return Result<Guid>.Failure("Not found.", CateringFailureCodes.NotFound);
        var row = await db.TokenBusinessIndex.AsNoTracking()
            .FirstOrDefaultAsync(x => x.TokenHash == tokenHash && x.Kind == kind, ct);
        return row is null
            ? Result<Guid>.Failure("Not found.", CateringFailureCodes.NotFound)
            : Result<Guid>.Success(row.BusinessId);
    }

    public async Task<Result<Guid>> FindSaasProvisionAsync(string idempotencyKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return Result<Guid>.Failure("Not found.", CateringFailureCodes.NotFound);
        var row = await db.SaasProvisionRequests.AsNoTracking().FirstOrDefaultAsync(x => x.IdempotencyKey == idempotencyKey.Trim(), ct);
        return row is null
            ? Result<Guid>.Failure("Not found.", CateringFailureCodes.NotFound)
            : Result<Guid>.Success(row.BusinessId);
    }

    public async Task<Result<bool>> RecordSaasProvisionAsync(string idempotencyKey, Guid businessId, string? ownerEmail, CancellationToken ct = default)
    {
        var key = idempotencyKey.Trim();
        if (string.IsNullOrEmpty(key) || businessId == Guid.Empty)
            return Result<bool>.Failure("Idempotency key and business are required.", CateringFailureCodes.InvalidRequest);
        if (!await db.SaasProvisionRequests.AnyAsync(x => x.IdempotencyKey == key, ct))
        {
            db.SaasProvisionRequests.Add(new CateringSaasProvisionRequestRow
            {
                IdempotencyKey = key,
                BusinessId = businessId,
                OwnerEmail = string.IsNullOrWhiteSpace(ownerEmail) ? null : ownerEmail.Trim(),
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);
        }
        return Result<bool>.Success(true);
    }

    private static CateringPortalAlias ToAlias(CateringBusinessHostRow row) =>
        new(row.Host, row.BusinessId, row.Kind, row.VerifiedAt, row.IsPrimary, row.VerificationJson, row.CreatedAt);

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

    public async Task<Result<CateringBusiness>> UpdateSettingsAsync(Guid id, UpdateCateringBusinessCommand command, CancellationToken ct = default)
    {
        var row = await db.Businesses.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return Result<CateringBusiness>.Failure("That business does not exist.", CateringFailureCodes.NotFound);
        if (command.Name is not null)
        {
            var name = command.Name.Trim();
            if (name.Length is 0 or > 120)
                return Result<CateringBusiness>.Failure("A business name is 1 to 120 characters.", CateringFailureCodes.InvalidRequest);
            row.Name = name;
            // TenantBrand reads displayName before the row's name, so the two never disagree after a rename.
            var brand = System.Text.Json.Nodes.JsonNode.Parse(string.IsNullOrWhiteSpace(row.Brand) ? "{}" : row.Brand) as System.Text.Json.Nodes.JsonObject
                ?? new System.Text.Json.Nodes.JsonObject();
            brand["displayName"] = name;
            row.Brand = brand.ToJsonString();
        }
        if (command.LogoKey is not null)
        {
            var key = command.LogoKey.Trim();
            if (key.Length == 0) row.LogoKey = null;
            else if (!GeekApplication.Storage.CateringFileKeys.Owns(id, key, out var purpose) || purpose != "logo")
                return Result<CateringBusiness>.Failure("That logo is not one this business uploaded.", CateringFailureCodes.InvalidRequest);
            else row.LogoKey = key;
        }
        if (command.AllergenList is not null)
        {
            if (!CateringMenuLists.IsKnownList(command.AllergenList))
                return Result<CateringBusiness>.Failure("The allergen list is \"us\" (nine major allergens) or \"uk_eu\" (14).", CateringFailureCodes.InvalidRequest);
            row.AllergenList = command.AllergenList;
        }
        if (command.DefaultCharges is not null)
        {
            if (CateringCharges.Check(command.DefaultCharges) is { } refusal)
                return Result<CateringBusiness>.Failure(refusal, CateringFailureCodes.InvalidRequest);
            row.DefaultCharges = CateringCharges.ToJson(command.DefaultCharges);
        }
        if (command.ProposalTerms is not null)
        {
            var terms = command.ProposalTerms.Trim();
            if (terms.Length > 20000)
                return Result<CateringBusiness>.Failure("Terms are at most 20,000 characters.", CateringFailureCodes.InvalidRequest);
            row.ProposalTerms = terms.Length == 0 ? null : terms;
        }
        await db.SaveChangesAsync(ct);
        return Result<CateringBusiness>.Success(ToModel(row));
    }

    public async Task<Result<CateringBusiness>> SetAccountingLinkAsync(Guid id, CateringAccountingLink? link, CancellationToken ct = default)
    {
        var row = await db.Businesses.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return Result<CateringBusiness>.Failure("That business does not exist.", CateringFailureCodes.NotFound);
        if (link is not null && new[] { link.CompanyId, link.OrgSlug, link.OrgName, link.ConnectedBy }.Any(string.IsNullOrWhiteSpace))
            return Result<CateringBusiness>.Failure("A Geek-Accounting link needs its workspace and who connected it.", CateringFailureCodes.InvalidRequest);
        row.AccountGoCompanyId = link?.CompanyId.Trim();
        row.AccountGoOrgSlug = link?.OrgSlug.Trim();
        row.AccountGoOrgName = link?.OrgName.Trim();
        row.AccountGoConnectedAt = link is null ? null : DateTime.SpecifyKind(link.ConnectedAt, DateTimeKind.Utc);
        row.AccountGoConnectedBy = link?.ConnectedBy.Trim();
        // A tax belongs to one workspace: a new connection starts with none chosen.
        row.AccountGoDefaultTaxId = string.IsNullOrWhiteSpace(link?.DefaultTaxId) ? null : link.DefaultTaxId.Trim();
        // A new connection subscribes again; disconnecting forgets the subscription and its secret.
        row.AccountGoSubscriptionId = null;
        row.AccountGoWebhookSecret = null;
        await db.SaveChangesAsync(ct);
        return Result<CateringBusiness>.Success(ToModel(row));
    }

    public async Task<Result<CateringBusiness>> SetPaymentsLinkAsync(Guid id, CateringPaymentsLink? link, CancellationToken ct = default)
    {
        var row = await db.Businesses.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return Result<CateringBusiness>.Failure("That business does not exist.", CateringFailureCodes.NotFound);
        if (link is not null && (link.MerchantId == Guid.Empty || string.IsNullOrWhiteSpace(link.Status)))
            return Result<CateringBusiness>.Failure("A payments link needs its Geek-POS merchant and status.", CateringFailureCodes.InvalidRequest);
        row.PosMerchantId = link?.MerchantId;
        row.PosStatus = link?.Status.Trim();
        row.PosStatusDetail = string.IsNullOrWhiteSpace(link?.Detail) ? null : link.Detail.Trim();
        row.PosConnectedAt = link is null ? null : DateTime.SpecifyKind(link.ConnectedAt, DateTimeKind.Utc);
        await db.SaveChangesAsync(ct);
        return Result<CateringBusiness>.Success(ToModel(row));
    }

    public async Task<Result<CateringBusiness>> SetAccountingSubscriptionAsync(Guid id, string subscriptionId, string sealedSecret, CancellationToken ct = default)
    {
        var row = await db.Businesses.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return Result<CateringBusiness>.Failure("That business does not exist.", CateringFailureCodes.NotFound);
        if (row.AccountGoCompanyId is null)
            return Result<CateringBusiness>.Failure("Connect this business to Geek-Accounting first.", CateringFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(subscriptionId) || string.IsNullOrWhiteSpace(sealedSecret))
            return Result<CateringBusiness>.Failure("A subscription needs its id and its sealed secret.", CateringFailureCodes.InvalidRequest);
        row.AccountGoSubscriptionId = subscriptionId.Trim();
        row.AccountGoWebhookSecret = sealedSecret;
        await db.SaveChangesAsync(ct);
        return Result<CateringBusiness>.Success(ToModel(row));
    }

    public async Task<Result<CateringBusiness>> SetAccountingTaxAsync(Guid id, string? taxId, CancellationToken ct = default)
    {
        var row = await db.Businesses.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return Result<CateringBusiness>.Failure("That business does not exist.", CateringFailureCodes.NotFound);
        if (row.AccountGoCompanyId is null)
            return Result<CateringBusiness>.Failure("Connect this business to Geek-Accounting first.", CateringFailureCodes.InvalidRequest);
        row.AccountGoDefaultTaxId = string.IsNullOrWhiteSpace(taxId) ? null : taxId.Trim();
        await db.SaveChangesAsync(ct);
        return Result<CateringBusiness>.Success(ToModel(row));
    }

    private static CateringBusiness ToModel(CateringBusinessRow row) =>
        new(row.Id, row.Name, row.Slug, row.LogoKey, row.ReplyToEmail, row.Brand, row.CreatedAt, row.FileRetentionDays, row.ProposalTerms,
            row.AccountGoCompanyId is { } company
                ? new CateringAccountingLink(company, row.AccountGoOrgSlug!, row.AccountGoOrgName!, row.AccountGoConnectedAt!.Value, row.AccountGoConnectedBy!,
                    row.AccountGoDefaultTaxId, row.AccountGoSubscriptionId, row.AccountGoWebhookSecret)
                : null,
            row.AllergenList,
            row.DefaultCharges is null ? null : CateringCharges.Of(row.DefaultCharges),
            row.PosMerchantId is { } merchant
                ? new CateringPaymentsLink(merchant, row.PosStatus ?? "pending", row.PosStatusDetail, row.PosConnectedAt ?? row.CreatedAt)
                : null);
}

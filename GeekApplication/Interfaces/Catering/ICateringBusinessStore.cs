using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

/// <summary>Businesses (tenants). GeekRepository implements it, and no request needs an active business to reach it.</summary>
public interface ICateringBusinessStore
{
    /// <summary>Creates the business and its first location in one transaction. A taken or reserved slug is a conflict.</summary>
    Task<Result<ProvisionedCateringBusiness>> ProvisionAsync(ProvisionCateringBusinessCommand command, CancellationToken ct = default);

    Task<Result<CateringBusiness>> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>The business a canonical guest host names (0149). <c>not_found</c> for an unknown host; never a guess.</summary>
    Task<Result<CateringBusiness>> FindByHostAsync(string host, CancellationToken ct = default);

    /// <summary>Saves the business's name, logo and proposal terms (1.6).</summary>
    Task<Result<CateringBusiness>> UpdateSettingsAsync(Guid id, UpdateCateringBusinessCommand command, CancellationToken ct = default);

    /// <summary>Records the Geek-Accounting workspace the business was granted (P2.1), or clears it with null.</summary>
    Task<Result<CateringBusiness>> SetAccountingLinkAsync(Guid id, CateringAccountingLink? link, CancellationToken ct = default);

    /// <summary>Sets or clears the business's default Geek-Accounting tax. Refused while the business is not connected.</summary>
    Task<Result<CateringBusiness>> SetAccountingTaxAsync(Guid id, string? taxId, CancellationToken ct = default);

    /// <summary>Records the workspace's event subscription and its sealed signing secret (P2.2). Refused while not connected.</summary>
    Task<Result<CateringBusiness>> SetAccountingSubscriptionAsync(Guid id, string subscriptionId, string sealedSecret, CancellationToken ct = default);

    /// <summary>Track P3: the Geek-POS merchant and its readiness; null disconnects.</summary>
    Task<Result<CateringBusiness>> SetPaymentsLinkAsync(Guid id, CateringPaymentsLink? link, CancellationToken ct = default) =>
        Task.FromResult(Result<CateringBusiness>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    Task<Result<IReadOnlyList<CateringBusiness>>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>Lists all catering businesses (SuperUser host console).</summary>
    Task<Result<IReadOnlyList<CateringBusiness>>> ListAllAsync(CancellationToken ct = default) =>
        Task.FromResult(Result<IReadOnlyList<CateringBusiness>>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    /// <summary>Resolves a business strictly from a verified custom Portal Alias (kind = 'custom' and verified_at IS NOT NULL).</summary>
    Task<Result<CateringBusiness>> FindByVerifiedAliasAsync(string host, CancellationToken ct = default) =>
        Task.FromResult(Result<CateringBusiness>.Failure("No business is served at that host.", CateringFailureCodes.NotFound));

    Task<Result<IReadOnlyList<CateringPortalAlias>>> ListAliasesAsync(Guid businessId, CancellationToken ct = default) =>
        Task.FromResult(Result<IReadOnlyList<CateringPortalAlias>>.Success(Array.Empty<CateringPortalAlias>()));

    Task<Result<CateringPortalAlias>> UpsertAliasAsync(Guid businessId, CateringPortalAliasCommand command, CancellationToken ct = default) =>
        Task.FromResult(Result<CateringPortalAlias>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    Task<Result<CateringPortalAlias>> MarkAliasVerifiedAsync(Guid businessId, string host, bool setPrimary, CancellationToken ct = default) =>
        Task.FromResult(Result<CateringPortalAlias>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    Task<Result<string>> RemoveAliasAsync(Guid businessId, string host, CancellationToken ct = default) =>
        Task.FromResult(Result<string>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    Task<Result<bool>> RecordTokenBusinessAsync(string tokenHash, string kind, Guid businessId, CancellationToken ct = default) =>
        Task.FromResult(Result<bool>.Success(true));

    Task<Result<Guid>> FindBusinessByTokenHashAsync(string tokenHash, string kind, CancellationToken ct = default) =>
        Task.FromResult(Result<Guid>.Failure("Not found.", CateringFailureCodes.NotFound));

    Task<Result<Guid>> FindSaasProvisionAsync(string idempotencyKey, CancellationToken ct = default) =>
        Task.FromResult(Result<Guid>.Failure("Not found.", CateringFailureCodes.NotFound));

    Task<Result<bool>> RecordSaasProvisionAsync(string idempotencyKey, Guid businessId, string? ownerEmail, CancellationToken ct = default) =>
        Task.FromResult(Result<bool>.Success(true));

    /// <summary>
    /// Undoes a provisioning whose next step failed (the creator's membership could not be recorded), so no business is left without an
    /// owner. Removes the business and its locations; refuses with <c>conflict</c> when anything else already belongs to it.
    /// </summary>
    Task<Result<Guid>> DeleteUnusedAsync(Guid id, CancellationToken ct = default);
}

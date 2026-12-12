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

    /// <summary>
    /// Undoes a provisioning whose next step failed (the creator's membership could not be recorded), so no business is left without an
    /// owner. Removes the business and its locations; refuses with <c>conflict</c> when anything else already belongs to it.
    /// </summary>
    Task<Result<Guid>> DeleteUnusedAsync(Guid id, CancellationToken ct = default);
}

using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

public interface ICateringSupplierStore
{
    Task<Result<IReadOnlyList<CateringSupplierTemplate>>> ListTemplatesAsync(CancellationToken ct = default);
    Task<Result<IReadOnlyList<CateringPortalSupplier>>> ListSuppliersAsync(CancellationToken ct = default);
    Task<Result<CateringPortalSupplier>> GetSupplierAsync(Guid id, CancellationToken ct = default);
    Task<Result<string?>> GetSupplierSealedCredentialsAsync(Guid id, CancellationToken ct = default);
    Task<Result<CateringPortalSupplier>> SaveSupplierAsync(Guid? id, SavePortalSupplierCommand command, CancellationToken ct = default);
    Task<Result<bool>> DeleteSupplierAsync(Guid id, CancellationToken ct = default);
    Task<Result<bool>> SeedStarterSuppliersAsync(Guid businessId, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringSupplierProduct>>> ListProductsAsync(Guid supplierId, CancellationToken ct = default);
    Task<Result<int>> UpsertProductsAsync(Guid supplierId, IReadOnlyList<UpsertSupplierProductCommand> products, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringIngredient>>> ListIngredientsAsync(CancellationToken ct = default);
    Task<Result<CateringIngredient>> SaveIngredientAsync(Guid? id, SaveCateringIngredientCommand command, CancellationToken ct = default);
    Task<Result<CateringItemCostingSummary>> GetItemCostingAsync(Guid cateringItemId, CancellationToken ct = default);
    Task<Result<CateringItemCostingSummary>> SaveRecipeIngredientsAsync(Guid cateringItemId, IReadOnlyList<SaveRecipeIngredientInput> ingredients, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringPurchaseOrder>>> ListPurchaseOrdersAsync(CancellationToken ct = default);
    Task<Result<CateringPurchaseOrder>> GetPurchaseOrderAsync(Guid id, CancellationToken ct = default);
    Task<Result<CateringPurchaseOrder>> CreatePurchaseOrderAsync(CreatePurchaseOrderCommand command, CancellationToken ct = default);
    Task<Result<CateringPurchaseOrder>> MarkPurchaseOrderSubmittedAsync(Guid id, string? confirmationId, CancellationToken ct = default);
    Task<Result<CateringPurchaseOrder>> ReceivePurchaseOrderAsync(Guid id, ReceivePurchaseOrderCommand command, string? accountingBillId = null, CancellationToken ct = default);
}

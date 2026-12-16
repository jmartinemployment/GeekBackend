using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

public sealed class HttpCateringSupplierStore(HttpClient http, ILogger<HttpCateringSupplierStore> logger) : ICateringSupplierStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public Task<Result<IReadOnlyList<CateringSupplierTemplate>>> ListTemplatesAsync(CancellationToken ct = default) =>
        SendList<CateringSupplierTemplate>(HttpMethod.Get, "repo/catering/supplier-templates", null, ct);

    public Task<Result<IReadOnlyList<CateringPortalSupplier>>> ListSuppliersAsync(CancellationToken ct = default) =>
        SendList<CateringPortalSupplier>(HttpMethod.Get, "repo/catering/suppliers", null, ct);

    public Task<Result<CateringPortalSupplier>> GetSupplierAsync(Guid id, CancellationToken ct = default) =>
        Send<CateringPortalSupplier>(HttpMethod.Get, $"repo/catering/suppliers/{id}", null, ct);

    public Task<Result<string?>> GetSupplierSealedCredentialsAsync(Guid id, CancellationToken ct = default) =>
        SendNullableString(HttpMethod.Get, $"repo/catering/suppliers/{id}/credentials", ct);

    public Task<Result<CateringPortalSupplier>> SaveSupplierAsync(Guid? id, SavePortalSupplierCommand command, CancellationToken ct = default) =>
        id is { } existingId && existingId != Guid.Empty
            ? Send<CateringPortalSupplier>(HttpMethod.Put, $"repo/catering/suppliers/{existingId}", command, ct)
            : Send<CateringPortalSupplier>(HttpMethod.Post, "repo/catering/suppliers", command, ct);

    public Task<Result<bool>> DeleteSupplierAsync(Guid id, CancellationToken ct = default) =>
        Send<bool>(HttpMethod.Delete, $"repo/catering/suppliers/{id}", null, ct);

    public Task<Result<bool>> SeedStarterSuppliersAsync(Guid businessId, CancellationToken ct = default) =>
        Send<bool>(HttpMethod.Post, $"repo/catering/suppliers/seed/{businessId}", null, ct);

    public Task<Result<IReadOnlyList<CateringSupplierProduct>>> ListProductsAsync(Guid supplierId, CancellationToken ct = default) =>
        SendList<CateringSupplierProduct>(HttpMethod.Get, $"repo/catering/suppliers/{supplierId}/products", null, ct);

    public Task<Result<int>> UpsertProductsAsync(Guid supplierId, IReadOnlyList<UpsertSupplierProductCommand> products, CancellationToken ct = default) =>
        Send<int>(HttpMethod.Post, $"repo/catering/suppliers/{supplierId}/products", products, ct);

    public Task<Result<IReadOnlyList<CateringIngredient>>> ListIngredientsAsync(CancellationToken ct = default) =>
        SendList<CateringIngredient>(HttpMethod.Get, "repo/catering/ingredients", null, ct);

    public Task<Result<CateringIngredient>> SaveIngredientAsync(Guid? id, SaveCateringIngredientCommand command, CancellationToken ct = default) =>
        id is { } existingId && existingId != Guid.Empty
            ? Send<CateringIngredient>(HttpMethod.Put, $"repo/catering/ingredients/{existingId}", command, ct)
            : Send<CateringIngredient>(HttpMethod.Post, "repo/catering/ingredients", command, ct);

    public Task<Result<CateringItemCostingSummary>> GetItemCostingAsync(Guid cateringItemId, CancellationToken ct = default) =>
        Send<CateringItemCostingSummary>(HttpMethod.Get, $"repo/catering/items/{cateringItemId}/costing", null, ct);

    public Task<Result<CateringItemCostingSummary>> SaveRecipeIngredientsAsync(Guid cateringItemId, IReadOnlyList<SaveRecipeIngredientInput> ingredients, CancellationToken ct = default) =>
        Send<CateringItemCostingSummary>(HttpMethod.Put, $"repo/catering/items/{cateringItemId}/recipe-ingredients", ingredients, ct);

    public Task<Result<IReadOnlyList<CateringPurchaseOrder>>> ListPurchaseOrdersAsync(CancellationToken ct = default) =>
        SendList<CateringPurchaseOrder>(HttpMethod.Get, "repo/catering/purchase-orders", null, ct);

    public Task<Result<CateringPurchaseOrder>> GetPurchaseOrderAsync(Guid id, CancellationToken ct = default) =>
        Send<CateringPurchaseOrder>(HttpMethod.Get, $"repo/catering/purchase-orders/{id}", null, ct);

    public Task<Result<CateringPurchaseOrder>> CreatePurchaseOrderAsync(CreatePurchaseOrderCommand command, CancellationToken ct = default) =>
        Send<CateringPurchaseOrder>(HttpMethod.Post, "repo/catering/purchase-orders", command, ct);

    public Task<Result<CateringPurchaseOrder>> MarkPurchaseOrderSubmittedAsync(Guid id, string? confirmationId, CancellationToken ct = default) =>
        Send<CateringPurchaseOrder>(HttpMethod.Post, $"repo/catering/purchase-orders/{id}/mark-submitted", new { externalConfirmationId = confirmationId }, ct);

    public Task<Result<CateringPurchaseOrder>> ReceivePurchaseOrderAsync(Guid id, ReceivePurchaseOrderCommand command, string? accountingBillId = null, CancellationToken ct = default) =>
        Send<CateringPurchaseOrder>(HttpMethod.Post, $"repo/catering/purchase-orders/{id}/receive", new { command, accountingBillId }, ct);

    private async Task<Result<IReadOnlyList<T>>> SendList<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var res = await Send<List<T>>(method, path, body, ct);
        return res.IsSuccess
            ? Result<IReadOnlyList<T>>.Success(res.Value!)
            : Result<IReadOnlyList<T>>.Failure(res.Error ?? "The supplier store failed.", res.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
    }

    private async Task<Result<string?>> SendNullableString(HttpMethod method, string path, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(method, path);
            using var res = await http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
                return Result<string?>.Failure(res.ReasonPhrase ?? "Failed.", CateringFailureCodes.StoreUnavailable);
            var raw = await res.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(raw) || raw == "null") return Result<string?>.Success(null);
            return Result<string?>.Success(JsonSerializer.Deserialize<string?>(raw, JsonOpts));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "HttpCateringSupplierStore failed {Method} {Path}", method, path);
            return Result<string?>.Failure("The supplier store could not be reached.", CateringFailureCodes.StoreUnavailable);
        }
    }

    private async Task<Result<T>> Send<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(method, path);
            if (body is not null)
                req.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
            using var res = await http.SendAsync(req, ct);
            var raw = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode)
            {
                var value = JsonSerializer.Deserialize<T>(raw, JsonOpts);
                return value is not null
                    ? Result<T>.Success(value)
                    : Result<T>.Failure("The supplier store returned an empty body.", CateringFailureCodes.StoreUnavailable);
            }
            var detail = string.IsNullOrWhiteSpace(raw) ? res.ReasonPhrase ?? "Request failed." : raw.Trim('"');
            return res.StatusCode switch
            {
                HttpStatusCode.NotFound => Result<T>.Failure(detail, CateringFailureCodes.NotFound),
                HttpStatusCode.BadRequest => Result<T>.Failure(detail, CateringFailureCodes.InvalidRequest),
                HttpStatusCode.Conflict => Result<T>.Failure(detail, CateringFailureCodes.Conflict),
                _ => Result<T>.Failure(detail, CateringFailureCodes.StoreUnavailable),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "HttpCateringSupplierStore failed {Method} {Path}", method, path);
            return Result<T>.Failure("The supplier store could not be reached.", CateringFailureCodes.StoreUnavailable);
        }
    }
}

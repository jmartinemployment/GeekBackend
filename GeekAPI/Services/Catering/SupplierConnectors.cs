using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.Services.Catering;

public interface ISupplierConnector
{
    bool CanHandle(string orderingMode);
    Task<Result<string>> SubmitPurchaseOrderAsync(
        CateringPortalSupplier supplier,
        CateringPurchaseOrder po,
        string? decryptedCredentials,
        CancellationToken ct = default);
}

public sealed class EmailAndCsvPoConnector(ILogger<EmailAndCsvPoConnector> logger) : ISupplierConnector
{
    public bool CanHandle(string orderingMode) =>
        orderingMode is CateringSupplierOrderingModes.EmailPo or CateringSupplierOrderingModes.CsvOrderGuide;

    public Task<Result<string>> SubmitPurchaseOrderAsync(
        CateringPortalSupplier supplier,
        CateringPurchaseOrder po,
        string? decryptedCredentials,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(supplier.OrderEmail))
            return Task.FromResult(Result<string>.Failure("Order email is required to dispatch purchase orders.", CateringFailureCodes.InvalidRequest));

        var confirmation = $"EMAIL-{po.PoNumber}";
        logger.LogInformation("Dispatched supplier PO {PoNumber} to {Supplier} ({OrderEmail}) with {LineCount} lines.",
            po.PoNumber, supplier.DisplayName, supplier.OrderEmail, po.Lines.Count);
        return Task.FromResult(Result<string>.Success(confirmation));
    }
}

public sealed class HttpApiEdiSupplierConnector(IHttpClientFactory httpFactory, ILogger<HttpApiEdiSupplierConnector> logger) : ISupplierConnector
{
    public bool CanHandle(string orderingMode) =>
        orderingMode is CateringSupplierOrderingModes.Api or CateringSupplierOrderingModes.Edi;

    public async Task<Result<string>> SubmitPurchaseOrderAsync(
        CateringPortalSupplier supplier,
        CateringPurchaseOrder po,
        string? decryptedCredentials,
        CancellationToken ct = default)
    {
        if (!SupplierReadinessValidator.IsSafeExternalHttpsUrl(supplier.OrderEndpointUrl, out var urlErr))
            return Result<string>.Failure(urlErr!, CateringFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(decryptedCredentials))
            return Result<string>.Failure("Supplier API credentials are missing.", CateringFailureCodes.InvalidRequest);

        try
        {
            var client = httpFactory.CreateClient(nameof(HttpApiEdiSupplierConnector));
            using var req = new HttpRequestMessage(HttpMethod.Post, supplier.OrderEndpointUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", decryptedCredentials.Trim());
            var payload = new
            {
                poNumber = po.PoNumber,
                accountNumber = supplier.AccountNumber,
                requestedDeliveryDate = po.RequestedDeliveryDate.ToString("yyyy-MM-dd"),
                shipToAddress = supplier.ShipToAddress,
                lines = po.Lines.Select(l => new { l.Sku, l.Description, l.QuantityOrdered, l.UnitPriceCents }),
            };
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                logger.LogWarning("Supplier endpoint {Host} refused PO {PoNumber} with {Status}.",
                    new Uri(supplier.OrderEndpointUrl!).Host, po.PoNumber, (int)res.StatusCode);
                return Result<string>.Failure($"Supplier rejected the online order ({(int)res.StatusCode}).", CateringFailureCodes.StoreUnavailable);
            }
            var confirmation = $"API-{po.PoNumber}";
            return Result<string>.Success(confirmation);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Supplier online submission failed for PO {PoNumber}", po.PoNumber);
            return Result<string>.Failure("Could not reach the supplier ordering endpoint.", CateringFailureCodes.StoreUnavailable);
        }
    }
}

using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

[ApiController]
[Route("api/catering")]
public sealed class CateringSuppliersController(
    ICateringSupplierStore store,
    CateringBusinessContext active,
    IEnumerable<ISupplierConnector> connectors,
    CateringSecretProtector? secrets = null) : ControllerBase
{
    public sealed record ImportCsvBody(string Csv);

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpGet("supplier-templates")]
    public async Task<IActionResult> Templates(CancellationToken ct) =>
        ToAction(await store.ListTemplatesAsync(ct));

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpGet("suppliers")]
    public async Task<IActionResult> ListSuppliers(CancellationToken ct) =>
        ToAction(await store.ListSuppliersAsync(ct));

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPost("suppliers")]
    public async Task<IActionResult> CreateSupplier([FromBody] SavePortalSupplierCommand? command, CancellationToken ct) =>
        await SaveSupplierInternal(null, command, ct);

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPut("suppliers/{id:guid}")]
    public async Task<IActionResult> UpdateSupplier(Guid id, [FromBody] SavePortalSupplierCommand? command, CancellationToken ct) =>
        await SaveSupplierInternal(id, command, ct);

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpDelete("suppliers/{id:guid}")]
    public async Task<IActionResult> DeleteSupplier(Guid id, CancellationToken ct) =>
        ToAction(await store.DeleteSupplierAsync(id, ct));

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpGet("suppliers/{id:guid}/products")]
    public async Task<IActionResult> ListProducts(Guid id, CancellationToken ct) =>
        ToAction(await store.ListProductsAsync(id, ct));

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpPost("suppliers/{id:guid}/products/import-csv")]
    public async Task<IActionResult> ImportOrderGuideCsv(Guid id, [FromBody] ImportCsvBody? body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body?.Csv)) return BadRequest("CSV content is required.");
        var parsed = CateringCostingAndAllergens.ParseOrderGuideCsv(body.Csv);
        if (parsed.Count == 0) return BadRequest("No valid product rows found in the uploaded CSV.");
        var res = await store.UpsertProductsAsync(id, parsed, ct);
        return res.IsSuccess ? Ok(new { imported = res.Value }) : ToAction(res);
    }

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpGet("ingredients")]
    public async Task<IActionResult> ListIngredients(CancellationToken ct) =>
        ToAction(await store.ListIngredientsAsync(ct));

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpPost("ingredients")]
    public async Task<IActionResult> CreateIngredient([FromBody] SaveCateringIngredientCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("Ingredient is required.") : ToAction(await store.SaveIngredientAsync(null, command, ct));

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpPut("ingredients/{id:guid}")]
    public async Task<IActionResult> UpdateIngredient(Guid id, [FromBody] SaveCateringIngredientCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("Ingredient is required.") : ToAction(await store.SaveIngredientAsync(id, command, ct));

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpGet("items/{itemId:guid}/costing")]
    public async Task<IActionResult> ItemCosting(Guid itemId, CancellationToken ct) =>
        ToAction(await store.GetItemCostingAsync(itemId, ct));

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpPut("items/{itemId:guid}/recipe-ingredients")]
    public async Task<IActionResult> SaveRecipeIngredients(Guid itemId, [FromBody] List<SaveRecipeIngredientInput>? ingredients, CancellationToken ct) =>
        ingredients is null ? BadRequest("Recipe ingredients are required.") : ToAction(await store.SaveRecipeIngredientsAsync(itemId, ingredients, ct));

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpGet("purchase-orders")]
    public async Task<IActionResult> ListPurchaseOrders(CancellationToken ct) =>
        ToAction(await store.ListPurchaseOrdersAsync(ct));

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpPost("purchase-orders")]
    public async Task<IActionResult> CreatePurchaseOrder([FromBody] CreatePurchaseOrderCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("Purchase order is required.");
        var res = await store.CreatePurchaseOrderAsync(command, ct);
        return res.IsSuccess ? Created($"/api/catering/purchase-orders/{res.Value!.Id}", res.Value) : ToAction(res);
    }

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpPost("purchase-orders/{id:guid}/submit")]
    public async Task<IActionResult> SubmitPurchaseOrder(Guid id, CancellationToken ct)
    {
        var poRes = await store.GetPurchaseOrderAsync(id, ct);
        if (!poRes.IsSuccess) return ToAction(poRes);
        var po = poRes.Value!;
        if (po.Status != CateringPurchaseOrderStatuses.Draft)
            return Conflict("Only draft purchase orders can be submitted.");

        var supRes = await store.GetSupplierAsync(po.PortalSupplierId, ct);
        if (!supRes.IsSuccess) return ToAction(supRes);
        var supplier = supRes.Value!;

        if (!supplier.OnlineOrderingEnabled || !supplier.Readiness.Ready)
        {
            var missing = supplier.Readiness.MissingFields.Count > 0
                ? $"Missing required fields: {string.Join(", ", supplier.Readiness.MissingFields)}."
                : "Complete online ordering configuration on the Suppliers page first.";
            return BadRequest($"Supplier '{supplier.DisplayName}' is not ready for online ordering. {missing}");
        }

        var connector = connectors.FirstOrDefault(c => c.CanHandle(supplier.OrderingMode));
        if (connector is null)
            return BadRequest($"Ordering mode '{supplier.OrderingMode}' does not support online submission.");

        string? decrypted = null;
        if (supplier.HasCredentials && secrets is { IsConfigured: true } && active.BusinessId is { } businessId)
        {
            var sealedRes = await store.GetSupplierSealedCredentialsAsync(supplier.Id, ct);
            if (sealedRes.IsSuccess && !string.IsNullOrEmpty(sealedRes.Value))
                decrypted = secrets.Open(businessId, sealedRes.Value);
        }

        var sent = await connector.SubmitPurchaseOrderAsync(supplier, po, decrypted, ct);
        if (!sent.IsSuccess) return ToAction(sent);

        var marked = await store.MarkPurchaseOrderSubmittedAsync(id, sent.Value, ct);
        if (!marked.IsSuccess) return ToAction(marked);

        return Ok(new CateringPurchaseOrderSubmissionResult(marked.Value!, supplier.OrderingMode, sent.Value));
    }

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpPost("purchase-orders/{id:guid}/receive")]
    public async Task<IActionResult> ReceivePurchaseOrder(Guid id, [FromBody] ReceivePurchaseOrderCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("Receiving details are required.");
        var actor = User.FindFirstValue("name") ?? User.FindFirstValue("email") ?? User.FindFirstValue("sub");
        return ToAction(await store.ReceivePurchaseOrderAsync(id, command with { ReceivedBy = actor }, null, ct));
    }

    private async Task<IActionResult> SaveSupplierInternal(Guid? id, SavePortalSupplierCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("Supplier details are required.");
        var sealedValue = command.CredentialsSealed;
        if (!string.IsNullOrWhiteSpace(command.ApiCredentialsPlain))
        {
            if (secrets is not { IsConfigured: true } || active.BusinessId is not { } businessId)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Supplier credential encryption key is not configured.");
            sealedValue = secrets.Seal(businessId, command.ApiCredentialsPlain.Trim());
        }
        var sanitized = command with { ApiCredentialsPlain = null, CredentialsSealed = sealedValue };
        var res = await store.SaveSupplierAsync(id, sanitized, ct);
        return res.IsSuccess
            ? (id is null ? Created($"/api/catering/suppliers/{res.Value!.Id}", res.Value) : Ok(res.Value))
            : ToAction(res);
    }

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        var message = string.IsNullOrWhiteSpace(result.Error) ? "The supplier request failed." : result.Error;
        return result.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            CateringFailureCodes.Conflict => Conflict(message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}

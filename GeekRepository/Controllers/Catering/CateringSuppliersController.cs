using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Catering;

[ApiController]
[Route("repo/catering")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class CateringSuppliersController(ICateringSupplierStore store) : ControllerBase
{
    public sealed record SubmitPoBody(string? ExternalConfirmationId);
    public sealed record ReceivePoBody(ReceivePurchaseOrderCommand Command, string? AccountingBillId);

    [HttpGet("supplier-templates")]
    public async Task<IActionResult> Templates(CancellationToken ct) =>
        ToAction(await store.ListTemplatesAsync(ct));

    [HttpGet("suppliers")]
    public async Task<IActionResult> ListSuppliers(CancellationToken ct) =>
        ToAction(await store.ListSuppliersAsync(ct));

    [HttpGet("suppliers/{id:guid}")]
    public async Task<IActionResult> GetSupplier(Guid id, CancellationToken ct) =>
        ToAction(await store.GetSupplierAsync(id, ct));

    [HttpGet("suppliers/{id:guid}/credentials")]
    public async Task<IActionResult> GetSealedCredentials(Guid id, CancellationToken ct) =>
        ToAction(await store.GetSupplierSealedCredentialsAsync(id, ct));

    [HttpPost("suppliers")]
    public async Task<IActionResult> CreateSupplier([FromBody] SavePortalSupplierCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("Supplier details are required.");
        var res = await store.SaveSupplierAsync(null, command, ct);
        return res.IsSuccess ? Created($"/repo/catering/suppliers/{res.Value!.Id}", res.Value) : ToAction(res);
    }

    [HttpPut("suppliers/{id:guid}")]
    public async Task<IActionResult> UpdateSupplier(Guid id, [FromBody] SavePortalSupplierCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("Supplier details are required.") : ToAction(await store.SaveSupplierAsync(id, command, ct));

    [HttpDelete("suppliers/{id:guid}")]
    public async Task<IActionResult> DeleteSupplier(Guid id, CancellationToken ct) =>
        ToAction(await store.DeleteSupplierAsync(id, ct));

    [HttpPost("suppliers/seed/{businessId:guid}")]
    public async Task<IActionResult> Seed(Guid businessId, CancellationToken ct) =>
        ToAction(await store.SeedStarterSuppliersAsync(businessId, ct));

    [HttpGet("suppliers/{id:guid}/products")]
    public async Task<IActionResult> ListProducts(Guid id, CancellationToken ct) =>
        ToAction(await store.ListProductsAsync(id, ct));

    [HttpPost("suppliers/{id:guid}/products")]
    public async Task<IActionResult> UpsertProducts(Guid id, [FromBody] List<UpsertSupplierProductCommand>? products, CancellationToken ct) =>
        products is null ? BadRequest("Products are required.") : ToAction(await store.UpsertProductsAsync(id, products, ct));

    [HttpGet("ingredients")]
    public async Task<IActionResult> ListIngredients(CancellationToken ct) =>
        ToAction(await store.ListIngredientsAsync(ct));

    [HttpPost("ingredients")]
    public async Task<IActionResult> CreateIngredient([FromBody] SaveCateringIngredientCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("Ingredient is required.") : ToAction(await store.SaveIngredientAsync(null, command, ct));

    [HttpPut("ingredients/{id:guid}")]
    public async Task<IActionResult> UpdateIngredient(Guid id, [FromBody] SaveCateringIngredientCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("Ingredient is required.") : ToAction(await store.SaveIngredientAsync(id, command, ct));

    [HttpGet("items/{itemId:guid}/costing")]
    public async Task<IActionResult> ItemCosting(Guid itemId, CancellationToken ct) =>
        ToAction(await store.GetItemCostingAsync(itemId, ct));

    [HttpPut("items/{itemId:guid}/recipe-ingredients")]
    public async Task<IActionResult> SaveRecipeIngredients(Guid itemId, [FromBody] List<SaveRecipeIngredientInput>? ingredients, CancellationToken ct) =>
        ingredients is null ? BadRequest("Recipe ingredients are required.") : ToAction(await store.SaveRecipeIngredientsAsync(itemId, ingredients, ct));

    [HttpGet("purchase-orders")]
    public async Task<IActionResult> ListPurchaseOrders(CancellationToken ct) =>
        ToAction(await store.ListPurchaseOrdersAsync(ct));

    [HttpGet("purchase-orders/{id:guid}")]
    public async Task<IActionResult> GetPurchaseOrder(Guid id, CancellationToken ct) =>
        ToAction(await store.GetPurchaseOrderAsync(id, ct));

    [HttpPost("purchase-orders")]
    public async Task<IActionResult> CreatePurchaseOrder([FromBody] CreatePurchaseOrderCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("Purchase order is required.");
        var res = await store.CreatePurchaseOrderAsync(command, ct);
        return res.IsSuccess ? Created($"/repo/catering/purchase-orders/{res.Value!.Id}", res.Value) : ToAction(res);
    }

    [HttpPost("purchase-orders/{id:guid}/mark-submitted")]
    public async Task<IActionResult> MarkSubmitted(Guid id, [FromBody] SubmitPoBody? body, CancellationToken ct) =>
        ToAction(await store.MarkPurchaseOrderSubmittedAsync(id, body?.ExternalConfirmationId, ct));

    [HttpPost("purchase-orders/{id:guid}/receive")]
    public async Task<IActionResult> Receive(Guid id, [FromBody] ReceivePoBody? body, CancellationToken ct) =>
        body?.Command is null ? BadRequest("Receiving details are required.") : ToAction(await store.ReceivePurchaseOrderAsync(id, body.Command, body.AccountingBillId, ct));

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        var message = string.IsNullOrWhiteSpace(result.Error) ? "The supplier store failed." : result.Error;
        return result.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            CateringFailureCodes.Conflict => Conflict(message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}

using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Catering;

/// <summary>repo/catering/businesses — tenants. These routes run before any business is active.</summary>
[ApiController]
[Route("repo/catering/businesses")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class CateringBusinessesController(ICateringBusinessStore store) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Provision([FromBody] ProvisionCateringBusinessCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A business is required.");
        var result = await store.ProvisionAsync(command, ct);
        return result.IsSuccess ? Created($"/repo/catering/businesses/{result.Value!.Business.Id}", result.Value) : ToAction(result);
    }

    [HttpGet("by-host/{host}")]
    public async Task<IActionResult> ByHost(string host, CancellationToken ct) => ToAction(await store.FindByHostAsync(host, ct));

    [HttpGet("by-alias/{host}")]
    public async Task<IActionResult> ByVerifiedAlias(string host, CancellationToken ct) => ToAction(await store.FindByVerifiedAliasAsync(host, ct));

    [HttpGet("all")]
    public async Task<IActionResult> ListAll(CancellationToken ct) => ToAction(await store.ListAllAsync(ct));

    [HttpGet("{id:guid}/aliases")]
    public async Task<IActionResult> ListAliases(Guid id, CancellationToken ct) => ToAction(await store.ListAliasesAsync(id, ct));

    [HttpPut("{id:guid}/aliases")]
    public async Task<IActionResult> UpsertAlias(Guid id, [FromBody] CateringPortalAliasCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A domain is required.") : ToAction(await store.UpsertAliasAsync(id, command, ct));

    public sealed record VerifyAliasBody(bool SetPrimary = false);

    [HttpPost("{id:guid}/aliases/{host}/verify")]
    public async Task<IActionResult> VerifyAlias(Guid id, string host, [FromBody] VerifyAliasBody? body, CancellationToken ct) =>
        ToAction(await store.MarkAliasVerifiedAsync(id, host, body?.SetPrimary ?? false, ct));

    [HttpDelete("{id:guid}/aliases/{host}")]
    public async Task<IActionResult> RemoveAlias(Guid id, string host, CancellationToken ct) =>
        ToAction(await store.RemoveAliasAsync(id, host, ct));

    public sealed record TokenBusinessBody(string TokenHash, string Kind, Guid BusinessId);

    [HttpPost("token-index")]
    public async Task<IActionResult> RecordTokenBusiness([FromBody] TokenBusinessBody? body, CancellationToken ct) =>
        body is null ? BadRequest("Token index entry required.") : ToAction(await store.RecordTokenBusinessAsync(body.TokenHash, body.Kind, body.BusinessId, ct));

    [HttpGet("token-index/{kind}/{tokenHash}")]
    public async Task<IActionResult> FindByToken(string kind, string tokenHash, CancellationToken ct) =>
        ToAction(await store.FindBusinessByTokenHashAsync(tokenHash, kind, ct));

    public sealed record SaasProvisionRecordBody(string IdempotencyKey, Guid BusinessId, string? OwnerEmail);

    [HttpGet("saas-provisions/{idempotencyKey}")]
    public async Task<IActionResult> FindSaasProvision(string idempotencyKey, CancellationToken ct) =>
        ToAction(await store.FindSaasProvisionAsync(idempotencyKey, ct));

    [HttpPost("saas-provisions")]
    public async Task<IActionResult> RecordSaasProvision([FromBody] SaasProvisionRecordBody? body, CancellationToken ct) =>
        body is null ? BadRequest("Provision record required.") : ToAction(await store.RecordSaasProvisionAsync(body.IdempotencyKey, body.BusinessId, body.OwnerEmail, ct));

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct) => ToAction(await store.GetAsync(id, ct));

    [HttpPut("{id:guid}/settings")]
    public async Task<IActionResult> UpdateSettings(Guid id, [FromBody] UpdateCateringBusinessCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("Settings are required.") : ToAction(await store.UpdateSettingsAsync(id, command, ct));

    [HttpPut("{id:guid}/accounting-link")]
    public async Task<IActionResult> SetAccountingLink(Guid id, [FromBody] CateringAccountingLink? link, CancellationToken ct) =>
        ToAction(await store.SetAccountingLinkAsync(id, link, ct));

    public sealed record AccountingTaxBody(string? TaxId);

    [HttpPut("{id:guid}/accounting-tax")]
    public async Task<IActionResult> SetAccountingTax(Guid id, [FromBody] AccountingTaxBody? body, CancellationToken ct) =>
        ToAction(await store.SetAccountingTaxAsync(id, body?.TaxId, ct));

    public sealed record AccountingSubscriptionBody(string? SubscriptionId, string? SealedSecret);

    [HttpPut("{id:guid}/accounting-subscription")]
    public async Task<IActionResult> SetAccountingSubscription(Guid id, [FromBody] AccountingSubscriptionBody? body, CancellationToken ct) =>
        ToAction(await store.SetAccountingSubscriptionAsync(id, body?.SubscriptionId ?? "", body?.SealedSecret ?? "", ct));

    [HttpPut("{id:guid}/payments-link")]
    public async Task<IActionResult> SetPaymentsLink(Guid id, [FromBody] CateringPaymentsLink? link, CancellationToken ct) =>
        link is null ? BadRequest("A payments link is required.") : ToAction(await store.SetPaymentsLinkAsync(id, link, ct));

    [HttpDelete("{id:guid}/payments-link")]
    public async Task<IActionResult> RemovePaymentsLink(Guid id, CancellationToken ct) => ToAction(await store.SetPaymentsLinkAsync(id, null, ct));

    [HttpDelete("{id:guid}/accounting-link")]
    public async Task<IActionResult> ClearAccountingLink(Guid id, CancellationToken ct) =>
        ToAction(await store.SetAccountingLinkAsync(id, null, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> DeleteUnused(Guid id, CancellationToken ct) => ToAction(await store.DeleteUnusedAsync(id, ct));

    [HttpPost("lookup")]
    public async Task<IActionResult> Lookup([FromBody] Guid[]? ids, CancellationToken ct) =>
        ToAction(await store.GetManyAsync(ids ?? [], ct));

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        var message = string.IsNullOrWhiteSpace(result.Error) ? "The catering store failed." : result.Error;
        return result.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            CateringFailureCodes.Conflict => Conflict(message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}

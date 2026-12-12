using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// The business's customers (Track P2.3). They live in its Geek-Accounting workspace: reads come from the event-fed copy, edits go to
/// Geek-Accounting through SaveClient and ClientContact. Only the settings catering alone uses are stored here.
/// </summary>
[ApiController]
[Route("api/catering")]
[Authorize(Policy = CateringAuthConstants.SalesPolicy)]
public sealed class CateringCustomersController(ICateringLedgerStore ledger, CateringCustomers customers) : ControllerBase
{
    [HttpGet("customers")]
    public async Task<IActionResult> List([FromQuery] string? search, CancellationToken ct) => ToAction(await ledger.ListCustomersAsync(search, ct));

    /// <summary>Whether customers can be created and orders taken: the business has connected Geek-Accounting (P2.3).</summary>
    [HttpGet("customers-connection")]
    public async Task<IActionResult> Connection(CancellationToken ct)
    {
        var connected = await customers.RequireConnectedAsync(ct);
        if (!connected.IsSuccess && connected.ErrorCode != CateringFailureCodes.NotConnected) return ToAction(connected);
        return Ok(new { connected = connected.IsSuccess });
    }

    [HttpGet("customers/{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken ct) => ToAction(await ledger.GetCustomerAsync(id, ct));

    [PublishCateringChange("BooksChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("customers")]
    public async Task<IActionResult> Create([FromBody] SaveCateringCustomerCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A customer is required.");
        var result = await customers.SaveCustomerAsync(command with { Id = null }, ct);
        return result.IsSuccess ? Created($"/api/catering/customers/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    [PublishCateringChange("BooksChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPut("customers/{id}")]
    public async Task<IActionResult> Update(string id, [FromBody] SaveCateringCustomerCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A customer is required.");
        return ToAction(await customers.SaveCustomerAsync(command with { Id = id }, ct));
    }

    [PublishCateringChange("BooksChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPut("customers/{id}/settings")]
    public async Task<IActionResult> SaveSettings(string id, [FromBody] CateringCustomerSettings? settings, CancellationToken ct)
    {
        if (settings is null) return BadRequest("The customer's settings are required.");
        return ToAction(await ledger.SaveCustomerSettingsAsync(id, settings, ct));
    }

    /// <summary>Adds a contact (no id) or changes one (its id), including which is primary and which is bill-to.</summary>
    [PublishCateringChange("BooksChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("customers/{id}/contacts")]
    public async Task<IActionResult> SaveContact(string id, [FromBody] SaveCateringContactCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A contact is required.");
        return ToAction(await customers.SaveContactAsync(id, command, ct));
    }

    /// <summary>Adds a contact another customer already has, with its role here (Sprint 2.2).</summary>
    [PublishCateringChange("BooksChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("customers/{id}/contacts/link")]
    public async Task<IActionResult> LinkContact(string id, [FromBody] LinkCateringContactCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A contact is required.");
        return ToAction(await customers.LinkContactAsync(id, command, ct));
    }

    /// <summary>Removes the contact from this customer only.</summary>
    [PublishCateringChange("BooksChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpDelete("customers/{id}/contacts/{contactId}")]
    public async Task<IActionResult> RemoveContact(string id, string contactId, CancellationToken ct) =>
        ToAction(await customers.RemoveContactAsync(id, contactId, ct));

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        var message = string.IsNullOrWhiteSpace(result.Error) ? "The customer could not be saved." : result.Error;
        return result.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            CateringFailureCodes.Conflict => Conflict(message),
            CateringFailureCodes.NotConnected => StatusCode(StatusCodes.Status412PreconditionFailed, message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}

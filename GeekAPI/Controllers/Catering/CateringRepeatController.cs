using System.Security.Claims;
using System.Text.RegularExpressions;
using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Repeat business and reports (blueprint Sprint 10): each account's numbers, an account's orders, Reorder, standing orders, and the six
/// reports. Sales and admins.
/// </summary>
[ApiController]
[Route("api/catering")]
[Authorize(Policy = CateringAuthConstants.SalesPolicy)]
public sealed partial class CateringRepeatController(ICateringJobStore store, CateringDocumentIssuer documents) : ControllerBase
{
    [GeneratedRegex("^cus_[A-Za-z0-9_-]{1,80}$")]
    private static partial Regex CustomerId();

    /// <summary>/accounts: jobs and spend in 12 months, last order and days since (10.1).</summary>
    [HttpGet("accounts/stats")]
    public async Task<IActionResult> AccountStats(CancellationToken ct) => ToAction(await store.AccountStatsAsync(ct));

    /// <summary>An account's Orders tab (10.2).</summary>
    [HttpGet("customers/{customerId}/jobs")]
    public async Task<IActionResult> CustomerJobs(string customerId, CancellationToken ct) =>
        CustomerId().IsMatch(customerId) ? ToAction(await store.CustomerJobsAsync(customerId, ct)) : BadRequest("That is not a customer.");

    /// <summary>Reorder (10.2): the job copied to a new deliver-by as a new job at revision 1; its papers are drawn as any new job's are.</summary>
    [PublishCateringChange("JobChanged", JobIdFrom.Result, CateringLiveEvents.Today, CateringLiveEvents.Kitchen)]
    [HttpPost("jobs/{id:guid}/reorder")]
    public async Task<IActionResult> Reorder(Guid id, [FromBody] CateringReorderCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A new deliver-by is required.");
        var result = await store.ReorderAsync(id, command, ct);
        if (!result.IsSuccess) return ToAction(result);
        var issued = await documents.IssueFulfillmentAsync(result.Value!.Id, ct);
        return issued.IsSuccess
            ? Created($"/api/catering/jobs/{result.Value.Id}", result.Value)
            : StatusCode(StatusCodes.Status503ServiceUnavailable, $"The job is saved. The PDF was not stored. {issued.Error}");
    }

    /// <summary>An account's standing orders (10.3).</summary>
    [HttpGet("customers/{customerId}/standing-orders")]
    public async Task<IActionResult> StandingOrders(string customerId, CancellationToken ct) =>
        CustomerId().IsMatch(customerId) ? ToAction(await store.ListStandingOrdersAsync(customerId, ct)) : BadRequest("That is not a customer.");

    /// <summary>A new standing order from one of the account's jobs; saving schedules its next occurrence (10.3).</summary>
    [HttpPost("standing-orders")]
    public async Task<IActionResult> AddStandingOrder([FromBody] SaveCateringStandingOrderCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A standing order is required.") : ToAction(await store.SaveStandingOrderAsync(null, command, User.FindFirstValue("sub"), ct));

    /// <summary>A standing order's schedule, or pausing it (10.3).</summary>
    [HttpPut("standing-orders/{id:guid}")]
    public async Task<IActionResult> SaveStandingOrder(Guid id, [FromBody] SaveCateringStandingOrderCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A standing order is required.") : ToAction(await store.SaveStandingOrderAsync(id, command, User.FindFirstValue("sub"), ct));

    /// <summary>A report over local days, at a location or every location (10.5).</summary>
    [HttpGet("reports/{kind}")]
    public async Task<IActionResult> Report(string kind, [FromQuery] DateOnly from, [FromQuery] DateOnly to, [FromQuery] Guid? locationId,
        [FromQuery] string? group, CancellationToken ct)
    {
        var query = new CateringReportQuery(kind, from, to, locationId, string.IsNullOrWhiteSpace(group) ? CateringReports.Week : group);
        return CateringReports.Check(query) is { } refusal ? BadRequest(refusal) : ToAction(await store.ReportAsync(query, ct));
    }

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        var message = string.IsNullOrWhiteSpace(result.Error) ? "The catering store failed." : result.Error;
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

using System.Globalization;
using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Calendar, rooms, and papers (blueprint Sprint 8): the calendar for a location's days, Settings › Rooms and the room a party-room job
/// holds, the pack defaults and an item's equipment, and one PDF of a paper for a whole day or for chosen jobs.
/// </summary>
[ApiController]
[Route("api/catering")]
[Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
public sealed class CateringCalendarController(ICateringJobStore store, CateringDocumentIssuer documents) : ControllerBase
{
    /// <summary>The calendar from one local day to another, at most six weeks (8.1, 8.2).</summary>
    [HttpGet("calendar")]
    public async Task<IActionResult> Calendar([FromQuery] Guid locationId, [FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken ct) =>
        CateringCalendarRange.Check(locationId, from, to) is { } refusal ? BadRequest(refusal) : ToAction(await store.CalendarAsync(locationId, from, to, ct));

    /// <summary>Every room, or a location's (8.4).</summary>
    [HttpGet("rooms")]
    public async Task<IActionResult> Rooms([FromQuery] Guid? locationId, CancellationToken ct) => ToAction(await store.ListRoomsAsync(locationId, ct));

    /// <summary>Settings › Rooms: a new room. Admins only.</summary>
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPost("rooms")]
    public async Task<IActionResult> AddRoom([FromBody] SaveCateringRoomCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A room is required.") : ToAction(await store.SaveRoomAsync(null, command, ct));

    /// <summary>Settings › Rooms: a room's name, seats and whether it is offered. Admins only.</summary>
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPut("rooms/{id:guid}")]
    public async Task<IActionResult> SaveRoom(Guid id, [FromBody] SaveCateringRoomCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A room is required.") : ToAction(await store.SaveRoomAsync(id, command, ct));

    /// <summary>The room picker on a party-room job: each room available, held or taken (8.4).</summary>
    [HttpGet("jobs/{id:guid}/rooms")]
    public async Task<IActionResult> RoomChoices(Guid id, CancellationToken ct) => ToAction(await store.RoomChoicesAsync(id, ct));

    /// <summary>
    /// The room a party-room job holds (8.4). A clash with another job, or more guests than the room seats, needs a reason. The change
    /// is a new revision, so the job's papers are drawn again.
    /// </summary>
    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("JobChanged", JobIdFrom.Route, CateringLiveEvents.Today, CateringLiveEvents.Kitchen)]
    [HttpPut("jobs/{id:guid}/room")]
    public async Task<IActionResult> SetRoom(Guid id, [FromBody] SetCateringJobRoomCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A room is required, or none.");
        if (!TryIfMatch(out var version)) return BadRequest("If-Match is required and must be the job version.");
        var write = await store.SetJobRoomAsync(id, version, command, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Job is not null)
        {
            SetEtag(write.Job.Version);
            return Conflict(write.Job);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringJob>.Failure(write.Error ?? "The room was not saved.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        SetEtag(write.Job!.Version);
        var issued = await documents.IssueFulfillmentAsync(id, ct);
        return issued.IsSuccess
            ? Ok(write.Job)
            : StatusCode(StatusCodes.Status503ServiceUnavailable, $"The room is saved. The papers were not stored. {issued.Error}");
    }

    /// <summary>What each service style always takes (8.5).</summary>
    [HttpGet("pack-defaults")]
    public async Task<IActionResult> PackDefaults(CancellationToken ct) => ToAction(await store.PackDefaultsAsync(ct));

    /// <summary>Settings › Papers: the pack defaults. Admins only.</summary>
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPut("pack-defaults")]
    public async Task<IActionResult> SavePackDefaults([FromBody] CateringPackDefaults? command, CancellationToken ct) =>
        command is null ? BadRequest("The pack defaults are required.") : ToAction(await store.UpdatePackDefaultsAsync(command, ct));

    /// <summary>What an item needs packed, scaled by how many are ordered (8.5).</summary>
    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [HttpPut("items/{id:guid}/equipment")]
    public async Task<IActionResult> SaveEquipment(Guid id, [FromBody] SaveCateringEquipmentCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("The equipment is required.") : ToAction(await store.SaveItemEquipmentAsync(id, command, ct));

    /// <summary>
    /// Print the day, or Print selected (8.7): one PDF of a paper for a location's day, or for the jobs named. Each job's paper is drawn
    /// from its current revision.
    /// </summary>
    [PublishCateringChange("PapersPrinted", JobIdFrom.None, CateringLiveEvents.Today, CateringLiveEvents.Kitchen)]
    [HttpGet("papers")]
    public async Task<IActionResult> Print(
        [FromQuery] string? kind, [FromQuery] Guid? locationId, [FromQuery] DateOnly? date, [FromQuery] Guid[]? jobs, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(kind)) return BadRequest("Choose the paper to print.");
        var printed = await documents.PrintAsync(kind, locationId, date, jobs, User.FindFirst("sub")?.Value, ct);
        if (!printed.IsSuccess || printed.Value is null) return ToAction(printed);
        var day = date is DateOnly d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "selected";
        return File(printed.Value.Pdf, "application/pdf", $"{kind}-{day}.pdf");
    }

    private bool TryIfMatch(out uint version)
    {
        var raw = Request.Headers.IfMatch.ToString().Trim().Trim('"');
        return uint.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out version);
    }

    private void SetEtag(uint version) => Response.Headers.ETag = $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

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

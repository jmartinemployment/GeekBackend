using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// The quote pipeline and tasks (blueprint Sprint 7): the business's lists, Mark contacted, Mark lost, Reopen, the follow-up day, the
/// quote's Activity, Duplicate, the people of the business, and tasks. Who is acting is the token's subject; the web app sends the
/// person's name, which it read from their sign-in. Writes that change Today publish to it.
/// </summary>
[ApiController]
[Route("api/catering")]
[Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
public sealed class CateringPipelineController(ICateringJobStore store) : ControllerBase
{
    private string? Sub => User.FindFirstValue("sub") is { Length: > 0 } sub ? sub : null;

    public sealed record ActorBody(string? Name);
    public sealed record LostBody(string? Reason, string? Note, string? Name);
    public sealed record ActivityBody(string? Kind, string? Body, string? Name);
    public sealed record PersonBody(string? Name, string? Email);
    public sealed record TaskBody(string? SubjectKind, string? SubjectId, string? Title, DateOnly? DueOn, string? OwnerId, string? Name);
    public sealed record DoneBody(bool Done);

    /// <summary>Lost reasons, lead sources and follow-up days (Settings › Lists), for every staff member.</summary>
    [HttpGet("quotes/lists")]
    public async Task<IActionResult> Lists(CancellationToken ct) => ToAction(await store.QuoteListsAsync(ct));

    /// <summary>Saves Settings › Lists. Admins only.</summary>
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPut("quotes/lists")]
    public async Task<IActionResult> SaveLists([FromBody] UpdateCateringQuoteListsCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("The lists are required.") : ToAction(await store.UpdateQuoteListsAsync(command, ct));

    /// <summary>
    /// /quotes/new (Sprint 7.6): staff enter a lead with the request's fields (name, email or phone, company, date, approximate guests,
    /// style, budget, message) and where it came from. It saves the lead and its empty draft, as a guest's request on /quote does.
    /// </summary>
    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("QuoteChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("quotes/requests")]
    public async Task<IActionResult> NewRequest([FromBody] CateringQuoteRequestCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A request is required.");
        var result = await store.RequestQuoteAsync(command, ct);
        return result.IsSuccess ? Created($"/api/catering/quotes/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("QuoteChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("quotes/{id:guid}/contacted")]
    public async Task<IActionResult> Contacted(Guid id, [FromBody] ActorBody? body, CancellationToken ct) =>
        Sub is not { } sub ? Forbid() : ToAction(await store.MarkQuoteContactedAsync(id, new CateringActor(sub, Name(body?.Name)), ct));

    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("QuoteChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("quotes/{id:guid}/lost")]
    public async Task<IActionResult> Lost(Guid id, [FromBody] LostBody? body, CancellationToken ct)
    {
        if (Sub is not { } sub) return Forbid();
        if (string.IsNullOrWhiteSpace(body?.Reason)) return BadRequest("Choose why the quote was lost.");
        return ToAction(await store.MarkQuoteLostAsync(id, new CateringMarkLostCommand(body.Reason, body.Note), new CateringActor(sub, Name(body.Name)), ct));
    }

    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("QuoteChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("quotes/{id:guid}/reopen")]
    public async Task<IActionResult> Reopen(Guid id, [FromBody] ActorBody? body, CancellationToken ct) =>
        Sub is not { } sub ? Forbid() : ToAction(await store.ReopenQuoteAsync(id, new CateringActor(sub, Name(body?.Name)), ct));

    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("QuoteChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPut("quotes/{id:guid}/follow-up")]
    public async Task<IActionResult> FollowUp(Guid id, [FromBody] CateringFollowUpCommand? body, CancellationToken ct) =>
        ToAction(await store.SetQuoteFollowUpAsync(id, body ?? new CateringFollowUpCommand(null), ct));

    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("QuoteChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("quotes/{id:guid}/activity")]
    public async Task<IActionResult> Activity(Guid id, [FromBody] ActivityBody? body, CancellationToken ct) =>
        Sub is not { } sub
            ? Forbid()
            : ToAction(await store.LogQuoteActivityAsync(id, new CateringQuoteActivityCommand(body?.Kind, body?.Body, sub, Name(body?.Name)), ct));

    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("QuoteChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("quotes/{id:guid}/duplicate")]
    public async Task<IActionResult> Duplicate(Guid id, CancellationToken ct)
    {
        var result = await store.DuplicateQuoteAsync(id, ct);
        return result.IsSuccess ? Created($"/api/catering/quotes/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    /// <summary>Records the signed-in person (7.5) so others can give them a task. The web app calls it when Today loads.</summary>
    [HttpPut("people/me")]
    public async Task<IActionResult> Me([FromBody] PersonBody? body, CancellationToken ct) =>
        Sub is not { } sub ? Forbid() : ToAction(await store.SeePersonAsync(new CateringPersonCommand(sub, Name(body?.Name), body?.Email), ct));

    [HttpGet("people")]
    public async Task<IActionResult> People(CancellationToken ct) => ToAction(await store.ListPeopleAsync(ct));

    [HttpGet("tasks")]
    public async Task<IActionResult> Tasks([FromQuery] string? subjectKind, [FromQuery] string? subjectId, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(subjectKind) || string.IsNullOrWhiteSpace(subjectId) || subjectId.Length > 100
            ? BadRequest("The record is required.")
            : ToAction(await store.ListTasksAsync(subjectKind, subjectId, ct));

    /// <summary>My tasks (7.5): the signed-in person's own open tasks due on or before <paramref name="through"/>.</summary>
    [HttpGet("tasks/mine")]
    public async Task<IActionResult> Mine([FromQuery] DateOnly? through, CancellationToken ct) =>
        Sub is not { } sub ? Forbid()
        : through is null ? BadRequest("The day is required.")
        : ToAction(await store.MyTasksAsync(sub, through.Value, ct));

    [PublishCateringChange("TaskChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("tasks")]
    public async Task<IActionResult> AddTask([FromBody] TaskBody? body, CancellationToken ct)
    {
        if (Sub is not { } sub) return Forbid();
        if (body is null) return BadRequest("A task is required.");
        var result = await store.AddTaskAsync(new CateringAddTaskCommand(body.SubjectKind, body.SubjectId, body.Title, body.DueOn, body.OwnerId, sub, Name(body.Name)), ct);
        return result.IsSuccess ? Created($"/api/catering/tasks/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    [PublishCateringChange("TaskChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPut("tasks/{id:guid}/done")]
    public async Task<IActionResult> Done(Guid id, [FromBody] DoneBody? body, CancellationToken ct) =>
        Sub is not { } sub ? Forbid() : ToAction(await store.SetTaskDoneAsync(id, body?.Done ?? true, sub, ct));

    /// <summary>The token's name claim when it has one, else what the web app sent from the sign-in.</summary>
    private string? Name(string? sent) =>
        User.FindFirstValue("name") is { Length: > 0 } claim ? claim : string.IsNullOrWhiteSpace(sent) ? null : sent.Trim();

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

using System.Globalization;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Catering;

/// <summary>repo/catering jobs and quotes. A quote is not a job until it is confirmed.</summary>
[ApiController]
[Route("repo/catering")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class CateringJobsController(ICateringJobStore store) : ControllerBase
{
    [HttpGet("jobs")]
    public async Task<IActionResult> ListJobs([FromQuery] string? status, [FromQuery] string? channel, [FromQuery] string? q, CancellationToken ct) =>
        ToAction(await store.ListJobsAsync(status, channel, q, ct));

    [HttpGet("jobs/{id:guid}")]
    public async Task<IActionResult> GetJob(Guid id, CancellationToken ct)
    {
        var result = await store.GetJobAsync(id, ct);
        if (result.IsSuccess) SetEtag(result.Value!.Version);
        return ToAction(result);
    }

    [HttpPost("jobs")]
    public async Task<IActionResult> CreateJob([FromBody] CateringEventCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A job is required.");
        var result = await store.CreatePhoneJobAsync(command, ct);
        if (!result.IsSuccess) return ToAction(result);
        SetEtag(result.Value!.Version);
        return Created($"/repo/catering/jobs/{result.Value.Id}", result.Value);
    }

    [HttpGet("action-queue")]
    public async Task<IActionResult> ActionQueue([FromQuery] Guid? locationId, [FromQuery] string? person, CancellationToken ct) =>
        ToAction(await store.ActionQueueAsync(locationId, person, ct));

    [HttpPost("jobs/{id:guid}/parts")]
    public async Task<IActionResult> AddPart(Guid id, [FromBody] AddCateringPartCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A part is required.") : ToAction(await store.AddPartAsync(id, command, ct));

    [HttpGet("bookings/{bookingId:guid}/schedule")]
    public async Task<IActionResult> Schedule(Guid bookingId, CancellationToken ct) => ToAction(await store.ScheduleAsync(bookingId, ct));

    [HttpGet("bookings/{bookingId:guid}/money")]
    public async Task<IActionResult> BookingMoney(Guid bookingId, CancellationToken ct) => ToAction(await store.BookingMoneyAsync(bookingId, ct));

    [HttpPut("bookings/{bookingId:guid}")]
    public async Task<IActionResult> UpdateBooking(Guid bookingId, [FromBody] UpdateCateringBookingCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A booking setting is required.") : ToAction(await store.UpdateBookingAsync(bookingId, command, ct));

    [HttpGet("jobs/{id:guid}/history")]
    public async Task<IActionResult> History(Guid id, CancellationToken ct) => ToAction(await store.HistoryAsync(id, ct));

    [HttpGet("capacity")]
    public async Task<IActionResult> Capacity([FromQuery] Guid locationId, [FromQuery] DateOnly date, CancellationToken ct) =>
        ToAction(await store.CapacityAsync(locationId, date, ct));

    [HttpPost("slots")]
    public async Task<IActionResult> Slots([FromBody] CateringSlotQuery? query, CancellationToken ct) =>
        query is null ? BadRequest("A slot query is required.") : ToAction(await store.SlotsAsync(query, ct));

    [HttpGet("customers/{customerId}/last-order")]
    public async Task<IActionResult> LastOrder(string customerId, CancellationToken ct) =>
        ToAction(await store.LastOrderAsync(customerId, ct));

    [HttpPost("jobs/storefront")]
    public async Task<IActionResult> CreateStorefrontJob([FromBody] CateringEventCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("An order is required.");
        var result = await store.CreateStorefrontJobAsync(command, ct);
        if (!result.IsSuccess) return ToAction(result);
        SetEtag(result.Value!.Version);
        return Created($"/repo/catering/jobs/{result.Value.Id}", result.Value);
    }

    [HttpPut("jobs/{id:guid}")]
    public async Task<IActionResult> UpdateJob(Guid id, [FromBody] UpdateCateringJobCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A job is required.");
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the job version.");
        var write = await store.UpdateJobAsync(id, version, command, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Job is not null)
        {
            SetEtag(write.Job.Version);
            return Conflict(write.Job);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringJob>.Failure(write.Error ?? "The job update failed.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        SetEtag(write.Job!.Version);
        return Ok(write.Job);
    }

    [HttpPost("jobs/{id:guid}/cancel")]
    public async Task<IActionResult> CancelJob(Guid id, [FromBody] CancelCateringJobCommand? command, CancellationToken ct)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.Reason))
            return BadRequest("Say why the job is cancelled.");
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the job version.");
        var write = await store.CancelJobAsync(id, version, command.Reason, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Job is not null)
        {
            SetEtag(write.Job.Version);
            return Conflict(write.Job);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringJob>.Failure(write.Error ?? "The job was not cancelled.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        SetEtag(write.Job!.Version);
        return Ok(write.Job);
    }

    [HttpPost("jobs/{id:guid}/accept")]
    public async Task<IActionResult> AcceptStorefront(Guid id, CancellationToken ct)
    {
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the job version.");
        return Write(await store.AcceptStorefrontAsync(id, version, ct), "The order was not accepted.");
    }

    [HttpPost("jobs/{id:guid}/decline")]
    public async Task<IActionResult> DeclineStorefront(Guid id, [FromBody] CancelCateringJobCommand? command, CancellationToken ct)
    {
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the job version.");
        return Write(await store.DeclineStorefrontAsync(id, version, command?.Reason, ct), "The order was not declined.");
    }

    [HttpPost("storefront/orders")]
    public async Task<IActionResult> PlaceStorefront([FromBody] CateringStorefrontPlaceCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("An order is required.") : ToAction(await store.PlaceStorefrontOrderAsync(command, ct));

    [HttpPost("storefront/orders/{id:guid}/confirm")]
    public async Task<IActionResult> ConfirmStorefront(Guid id, CancellationToken ct) => ToAction(await store.ConfirmStorefrontPaymentAsync(id, ct));

    [HttpGet("storefront/orders/by-token/{token}")]
    public async Task<IActionResult> GuestOrder(string token, CancellationToken ct) => ToAction(await store.GuestOrderAsync(token, ct));

    [HttpPost("storefront/house-codes")]
    public async Task<IActionResult> HouseCode([FromBody] CateringHouseCodeRequest? request, CancellationToken ct) =>
        request is null ? BadRequest("An email is required.") : ToAction(await store.IssueHouseCodeAsync(request, ct));

    [HttpPost("storefront/house-codes/verify")]
    public async Task<IActionResult> VerifyHouseCode([FromBody] CateringHouseCodeCheck? check, CancellationToken ct) =>
        check is null ? BadRequest("A code is required.") : ToAction(await store.VerifyHouseCodeAsync(check, ct));

    private IActionResult Write(CateringJobWrite write, string failed)
    {
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Job is not null)
        {
            SetEtag(write.Job.Version);
            return Conflict(write.Job);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringJob>.Failure(write.Error ?? failed, write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        SetEtag(write.Job!.Version);
        return Ok(write.Job);
    }

    [HttpPost("jobs/{id:guid}/production")]
    public async Task<IActionResult> MoveJob(Guid id, [FromBody] MoveCateringJobCommand? command, CancellationToken ct)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.Status))
            return BadRequest("A production status is required.");
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the job version.");
        var write = await store.MoveJobAsync(id, version, command.Status, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Job is not null)
        {
            SetEtag(write.Job.Version);
            return Conflict(write.Job);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringJob>.Failure(write.Error ?? "The job was not moved.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        SetEtag(write.Job!.Version);
        return Ok(write.Job);
    }

    [HttpGet("quotes")]
    public async Task<IActionResult> ListQuotes(CancellationToken ct) =>
        ToAction(await store.ListQuotesAsync(ct));

    [HttpGet("quotes/{id:guid}")]
    public async Task<IActionResult> GetQuote(Guid id, CancellationToken ct)
    {
        var result = await store.GetQuoteAsync(id, ct);
        if (result.IsSuccess) SetEtag(result.Value!.Current.Version);
        return ToAction(result);
    }

    [HttpPost("quotes")]
    public async Task<IActionResult> CreateQuote([FromBody] CateringEventCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A quote is required.");
        var result = await store.CreateQuoteAsync(command, ct);
        if (!result.IsSuccess) return ToAction(result);
        SetEtag(result.Value!.Current.Version);
        return Created($"/repo/catering/quotes/{result.Value.Id}", result.Value);
    }

    [HttpPost("quote-requests")]
    public async Task<IActionResult> RequestQuote([FromBody] CateringQuoteRequestCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A quote request is required.");
        var result = await store.RequestQuoteAsync(command, ct);
        if (!result.IsSuccess) return ToAction(result);
        SetEtag(result.Value!.Current.Version);
        return Created($"/repo/catering/quotes/{result.Value.Id}", result.Value);
    }

    [HttpPost("quotes/{id:guid}/versions")]
    public async Task<IActionResult> ReviseQuote(Guid id, [FromBody] CateringEventCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A quote is required.");
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the quote version.");
        var write = await store.ReviseQuoteAsync(id, version, command, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Quote is not null)
        {
            SetEtag(write.Quote.Current.Version);
            return Conflict(write.Quote);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringQuote>.Failure(write.Error ?? "The quote revision failed.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        SetEtag(write.Quote!.Current.Version);
        return Ok(write.Quote);
    }

    [HttpPost("quotes/{id:guid}/confirm")]
    public async Task<IActionResult> ConfirmQuote(Guid id, CancellationToken ct)
    {
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the quote version.");
        var write = await store.ConfirmQuoteAsync(id, version, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Quote is not null)
        {
            SetEtag(write.Quote.Current.Version);
            return Conflict(write.Quote);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringJob>.Failure(write.Error ?? "The quote confirmation failed.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        SetEtag(write.Job!.Version);
        return Created($"/repo/catering/jobs/{write.Job.Id}", write.Job);
    }

    [HttpPut("quotes/{id:guid}/customer")]
    public async Task<IActionResult> AttachCustomer(Guid id, [FromBody] AttachCateringCustomerCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A customer is required.");
        return ToAction(await store.AttachCustomerAsync(id, command, ct));
    }

    [HttpPost("quotes/{id:guid}/links")]
    public async Task<IActionResult> SendLink(Guid id, [FromBody] CateringSendOfferCommand? command, CancellationToken ct)
    {
        var result = await store.SendProposalLinkAsync(id, command, ct);
        return result.IsSuccess ? Ok(result.Value) : ToAction(result);
    }

    /// <summary>Sprint 6.7: the client's page for the draft, or for the versions named, never recorded.</summary>
    [HttpGet("quotes/{id:guid}/preview")]
    public async Task<IActionResult> Preview(Guid id, [FromQuery] Guid[]? versions, CancellationToken ct) =>
        ToAction(await store.PreviewProposalAsync(id, versions, ct));

    [HttpGet("proposal-versions/{id:guid}")]
    public async Task<IActionResult> ProposalVersion(Guid id, CancellationToken ct) => ToAction(await store.ProposalVersionAsync(id, ct));

    [HttpPost("proposals/open")]
    public async Task<IActionResult> OpenProposal([FromBody] CateringOpenCommand? command, CancellationToken ct)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.Token)) return BadRequest("A link is required.");
        var result = await store.OpenProposalAsync(command.Token, ct);
        if (result.IsSuccess) SetEtag(result.Value!.BookingVersion);
        return ToAction(result);
    }

    [HttpPost("proposals/accept")]
    public async Task<IActionResult> AcceptProposal([FromBody] CateringProposalAcceptCommand? command, CancellationToken ct)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.Token)) return BadRequest("A link is required.");
        var write = await store.AcceptProposalAsync(command, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Current is not null)
        {
            SetEtag(write.Current.BookingVersion);
            return Conflict(write.Current);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringProposalAccepted>.Failure(write.Error ?? "The proposal was not accepted.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        return Created($"/repo/catering/jobs/{write.Accepted!.Job.Id}", write.Accepted);
    }

    [HttpPost("proposals/price")]
    public async Task<IActionResult> Price([FromBody] CateringProposalPriceCommand? command, CancellationToken ct) =>
        command is null || string.IsNullOrWhiteSpace(command.Token) ? BadRequest("A link is required.") : ToAction(await store.PriceProposalAsync(command, ct));

    [HttpPost("proposals/changes")]
    public async Task<IActionResult> RequestChange([FromBody] CateringChangeRequestCommand? command, CancellationToken ct)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.Token)) return BadRequest("A link is required.");
        var result = await store.RequestProposalChangeAsync(command, ct);
        return result.IsSuccess ? Created($"/repo/catering/quotes/{result.Value!.LeadId}", result.Value) : ToAction(result);
    }

    [HttpPost("proposals/deposits/{fulfillmentId:guid}")]
    public async Task<IActionResult> SettleDeposit(Guid fulfillmentId, [FromQuery] bool paid, CancellationToken ct) =>
        ToAction(await store.SettleProposalDepositAsync(fulfillmentId, paid, ct));

    [HttpPut("proposal-links/{id:guid}/emailed")]
    public async Task<IActionResult> MarkEmailed(Guid id, [FromBody] EmailedBody? body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body?.To)) return BadRequest("An address is required.");
        return ToAction(await store.MarkProposalEmailedAsync(id, body.To, ct));
    }

    public sealed record EmailedBody(string? To);

    // Sprint 7: the quote pipeline and tasks. GeekAPI passes who is acting (the token's subject and the person's name).

    [HttpGet("quotes/lists")]
    public async Task<IActionResult> QuoteLists(CancellationToken ct) => ToAction(await store.QuoteListsAsync(ct));

    [HttpPut("quotes/lists")]
    public async Task<IActionResult> UpdateQuoteLists([FromBody] UpdateCateringQuoteListsCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("The lists are required.") : ToAction(await store.UpdateQuoteListsAsync(command, ct));

    [HttpPost("quotes/{id:guid}/contacted")]
    public async Task<IActionResult> MarkContacted(Guid id, [FromBody] CateringActor? actor, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(actor?.UserId) ? BadRequest("Who is acting is required.") : ToAction(await store.MarkQuoteContactedAsync(id, actor, ct));

    [HttpPost("quotes/{id:guid}/lost")]
    public async Task<IActionResult> MarkLost(Guid id, [FromBody] LostBody? body, CancellationToken ct) =>
        body is null || string.IsNullOrWhiteSpace(body.UserId)
            ? BadRequest("A reason and who is acting are required.")
            : ToAction(await store.MarkQuoteLostAsync(id, new CateringMarkLostCommand(body.Reason, body.Note), new CateringActor(body.UserId, body.Name), ct));

    public sealed record LostBody(string? Reason, string? Note, string? UserId, string? Name);

    [HttpPost("quotes/{id:guid}/reopen")]
    public async Task<IActionResult> Reopen(Guid id, [FromBody] CateringActor? actor, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(actor?.UserId) ? BadRequest("Who is acting is required.") : ToAction(await store.ReopenQuoteAsync(id, actor, ct));

    [HttpPut("quotes/{id:guid}/follow-up")]
    public async Task<IActionResult> SetFollowUp(Guid id, [FromBody] CateringFollowUpCommand? command, CancellationToken ct) =>
        ToAction(await store.SetQuoteFollowUpAsync(id, command ?? new CateringFollowUpCommand(null), ct));

    [HttpPost("quotes/{id:guid}/activity")]
    public async Task<IActionResult> LogActivity(Guid id, [FromBody] CateringQuoteActivityCommand? command, CancellationToken ct) =>
        command is null || string.IsNullOrWhiteSpace(command.UserId)
            ? BadRequest("What to log and who is logging it are required.")
            : ToAction(await store.LogQuoteActivityAsync(id, command, ct));

    [HttpPost("quotes/{id:guid}/duplicate")]
    public async Task<IActionResult> Duplicate(Guid id, CancellationToken ct)
    {
        var result = await store.DuplicateQuoteAsync(id, ct);
        return result.IsSuccess ? Created($"/repo/catering/quotes/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    [HttpPut("people/me")]
    public async Task<IActionResult> SeePerson([FromBody] CateringPersonCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("Who is signed in is required.") : ToAction(await store.SeePersonAsync(command, ct));

    [HttpGet("people")]
    public async Task<IActionResult> People(CancellationToken ct) => ToAction(await store.ListPeopleAsync(ct));

    [HttpGet("tasks")]
    public async Task<IActionResult> Tasks([FromQuery] string? subjectKind, [FromQuery] string? subjectId, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(subjectKind) || string.IsNullOrWhiteSpace(subjectId)
            ? BadRequest("The record is required.")
            : ToAction(await store.ListTasksAsync(subjectKind, subjectId, ct));

    [HttpGet("tasks/mine")]
    public async Task<IActionResult> MyTasks([FromQuery] string? userId, [FromQuery] DateOnly? through, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(userId) || through is null
            ? BadRequest("Who is asking and the day are required.")
            : ToAction(await store.MyTasksAsync(userId, through.Value, ct));

    [HttpPost("tasks")]
    public async Task<IActionResult> AddTask([FromBody] CateringAddTaskCommand? command, CancellationToken ct)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.CreatedBy)) return BadRequest("A task and who is adding it are required.");
        var result = await store.AddTaskAsync(command, ct);
        return result.IsSuccess ? Created($"/repo/catering/tasks/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    [HttpPut("tasks/{id:guid}/done")]
    public async Task<IActionResult> SetTaskDone(Guid id, [FromBody] DoneBody? body, CancellationToken ct) =>
        body is null || string.IsNullOrWhiteSpace(body.UserId)
            ? BadRequest("Done and who is acting are required.")
            : ToAction(await store.SetTaskDoneAsync(id, body.Done, body.UserId, ct));

    public sealed record DoneBody(bool Done, string? UserId);

    // Sprint 8: the calendar, rooms, and what the papers need.

    [HttpGet("calendar")]
    public async Task<IActionResult> Calendar([FromQuery] Guid locationId, [FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken ct) =>
        ToAction(await store.CalendarAsync(locationId, from, to, ct));

    [HttpGet("rooms")]
    public async Task<IActionResult> Rooms([FromQuery] Guid? locationId, CancellationToken ct) => ToAction(await store.ListRoomsAsync(locationId, ct));

    [HttpPost("rooms")]
    public async Task<IActionResult> AddRoom([FromBody] SaveCateringRoomCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A room is required.") : ToAction(await store.SaveRoomAsync(null, command, ct));

    [HttpPut("rooms/{id:guid}")]
    public async Task<IActionResult> SaveRoom(Guid id, [FromBody] SaveCateringRoomCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A room is required.") : ToAction(await store.SaveRoomAsync(id, command, ct));

    [HttpGet("jobs/{id:guid}/rooms")]
    public async Task<IActionResult> RoomChoices(Guid id, CancellationToken ct) => ToAction(await store.RoomChoicesAsync(id, ct));

    [HttpPut("jobs/{id:guid}/room")]
    public async Task<IActionResult> SetJobRoom(Guid id, [FromBody] SetCateringJobRoomCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A room is required, or none.");
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the job version.");
        var write = await store.SetJobRoomAsync(id, version, command, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Job is not null)
        {
            SetEtag(write.Job.Version);
            return Conflict(write.Job);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringJob>.Failure(write.Error ?? "The room was not saved.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        SetEtag(write.Job!.Version);
        return Ok(write.Job);
    }

    [HttpGet("pack-defaults")]
    public async Task<IActionResult> PackDefaults(CancellationToken ct) => ToAction(await store.PackDefaultsAsync(ct));

    [HttpPut("pack-defaults")]
    public async Task<IActionResult> UpdatePackDefaults([FromBody] CateringPackDefaults? command, CancellationToken ct) =>
        command is null ? BadRequest("The pack defaults are required.") : ToAction(await store.UpdatePackDefaultsAsync(command, ct));

    [HttpPut("items/{id:guid}/equipment")]
    public async Task<IActionResult> SaveEquipment(Guid id, [FromBody] SaveCateringEquipmentCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("The equipment is required.") : ToAction(await store.SaveItemEquipmentAsync(id, command, ct));

    [HttpGet("jobs/{id:guid}/paper-facts")]
    public async Task<IActionResult> PaperFacts(Guid id, CancellationToken ct) => ToAction(await store.PaperFactsAsync(id, ct));

    // Clients (the portal).

    [HttpGet("clients")]
    public async Task<IActionResult> ClientRoster(CancellationToken ct) => ToAction(await store.ClientRosterAsync(ct));

    [HttpGet("clients/{userId}")]
    public async Task<IActionResult> ClientLogin(string userId, CancellationToken ct) => ToAction(await store.ClientLoginAsync(userId, ct));

    [HttpPost("clients/join")]
    public async Task<IActionResult> JoinClient([FromBody] CateringClientJoinCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("Your details are required.") : ToAction(await store.JoinClientAsync(command, ct));

    [HttpPost("clients/{userId}/decision")]
    public async Task<IActionResult> DecideClient(string userId, [FromBody] CateringClientDecisionCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A decision is required.") : ToAction(await store.DecideClientAsync(userId, command, ct));

    [HttpPost("clients/invites")]
    public async Task<IActionResult> InviteClient([FromBody] CateringClientInviteCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("An invitation is required.") : ToAction(await store.InviteClientAsync(command, ct));

    [HttpDelete("clients/invites/{id:guid}")]
    public async Task<IActionResult> RevokeClientInvite(Guid id, CancellationToken ct) => ToAction(await store.RevokeClientInviteAsync(id, ct));

    // Sprint 10: accounts, Reorder, standing orders and reports.

    [HttpGet("accounts/stats")]
    public async Task<IActionResult> AccountStats(CancellationToken ct) => ToAction(await store.AccountStatsAsync(ct));

    [HttpGet("customers/{customerId}/jobs")]
    public async Task<IActionResult> CustomerJobs(string customerId, CancellationToken ct) => ToAction(await store.CustomerJobsAsync(customerId, ct));

    [HttpPost("jobs/{id:guid}/reorder")]
    public async Task<IActionResult> Reorder(Guid id, [FromBody] CateringReorderCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A new deliver-by is required.") : ToAction(await store.ReorderAsync(id, command, ct));

    [HttpGet("customers/{customerId}/standing-orders")]
    public async Task<IActionResult> StandingOrders(string customerId, CancellationToken ct) => ToAction(await store.ListStandingOrdersAsync(customerId, ct));

    public sealed record StandingBody(SaveCateringStandingOrderCommand? Command, string? By);

    [HttpPost("standing-orders")]
    public async Task<IActionResult> AddStandingOrder([FromBody] StandingBody? body, CancellationToken ct) =>
        body?.Command is null ? BadRequest("A standing order is required.") : ToAction(await store.SaveStandingOrderAsync(null, body.Command, body.By, ct));

    [HttpPut("standing-orders/{id:guid}")]
    public async Task<IActionResult> SaveStandingOrder(Guid id, [FromBody] StandingBody? body, CancellationToken ct) =>
        body?.Command is null ? BadRequest("A standing order is required.") : ToAction(await store.SaveStandingOrderAsync(id, body.Command, body.By, ct));

    [HttpPost("reports")]
    public async Task<IActionResult> Report([FromBody] CateringReportQuery? query, CancellationToken ct) =>
        query is null ? BadRequest("A report is required.") : ToAction(await store.ReportAsync(query, ct));

    private bool TryIfMatch(out uint version)
    {
        version = 0;
        var raw = Request.Headers.IfMatch.ToString().Trim().Trim('"');
        return uint.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out version);
    }

    private void SetEtag(uint version) =>
        Response.Headers.ETag = $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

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

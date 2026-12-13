using System.Globalization;
using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>Phone orders and quotes. Every route needs a catering.* scope in the active business. The store is GeekRepository.</summary>
[ApiController]
[Route("api/catering")]
[Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
public sealed class CateringJobsController(ICateringJobStore store, CateringDocumentIssuer documents, CateringCustomers customers,
    CateringMailer? mailer = null, CateringBusinessContext? active = null) : ControllerBase
{
    [Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
    [HttpGet("jobs")]
    public async Task<IActionResult> ListJobs([FromQuery] string? status, [FromQuery] string? channel, [FromQuery] string? q, CancellationToken ct) =>
        q is { Length: > 100 } ? BadRequest("A search is at most 100 characters.") : ToAction(await store.ListJobsAsync(status, channel, q, ct));

    /// <summary>
    /// Today's "Needs action" queue (Sprint 3.7) for a location and the signed-in person, by due time. Rows come and go over the live
    /// stream: the writes that change them publish JobChanged to Today.
    /// </summary>
    [Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
    [HttpGet("action-queue")]
    public async Task<IActionResult> ActionQueue([FromQuery] Guid? locationId, CancellationToken ct) =>
        ToAction(await store.ActionQueueAsync(locationId, User.FindFirst("sub")?.Value, ct));

    /// <summary>"Add a part" (Sprint 3.5): the next fulfillment on the job's booking, with its own clocks.</summary>
    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("JobChanged", JobIdFrom.Result, CateringLiveEvents.Today, CateringLiveEvents.Kitchen)]
    [HttpPost("jobs/{id:guid}/parts")]
    public async Task<IActionResult> AddPart(Guid id, [FromBody] AddCateringPartCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A part is required.");
        var result = await store.AddPartAsync(id, command, ct);
        if (!result.IsSuccess) return ToAction(result);
        SetEtag(result.Value!.Version);
        return Created($"/api/catering/jobs/{result.Value.Id}", result.Value);
    }

    /// <summary>The booking's payment schedule (Sprint 4.3): installment, due, amount, paid and state.</summary>
    [Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
    [HttpGet("bookings/{bookingId:guid}/schedule")]
    public async Task<IActionResult> Schedule(Guid bookingId, CancellationToken ct) => ToAction(await store.ScheduleAsync(bookingId, ct));

    /// <summary>The whole booking's money (Sprint 3.5).</summary>
    [Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
    [HttpGet("bookings/{bookingId:guid}/money")]
    public async Task<IActionResult> BookingMoney(Guid bookingId, CancellationToken ct) => ToAction(await store.BookingMoneyAsync(bookingId, ct));

    /// <summary>Whether the client sees a subtotal per part (Sprint 3.5).</summary>
    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [HttpPut("bookings/{bookingId:guid}")]
    public async Task<IActionResult> UpdateBooking(Guid bookingId, [FromBody] UpdateCateringBookingCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A booking setting is required.") : ToAction(await store.UpdateBookingAsync(bookingId, command, ct));

    /// <summary>History (Sprint 3.1): the job's revisions, newest first, with who saved each and what changed.</summary>
    [Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
    [HttpGet("jobs/{id:guid}/history")]
    public async Task<IActionResult> History(Guid id, CancellationToken ct) => ToAction(await store.HistoryAsync(id, ct));

    /// <summary>The capacity meter (Sprint 2.6): guests and jobs due on a location's local day, against its caps.</summary>
    [Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
    [HttpGet("capacity")]
    public async Task<IActionResult> Capacity([FromQuery] Guid locationId, [FromQuery] DateOnly date, CancellationToken ct) =>
        locationId == Guid.Empty ? BadRequest("A location is required.") : ToAction(await store.CapacityAsync(locationId, date, ct));

    /// <summary>"Reorder" (Sprint 2.6): the customer's most recent order and their order count; 404 when there is none.</summary>
    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [HttpGet("customers/{customerId}/last-order")]
    public async Task<IActionResult> LastOrder(string customerId, CancellationToken ct) =>
        System.Text.RegularExpressions.Regex.IsMatch(customerId, "^cus_[A-Za-z0-9_-]{1,80}$")
            ? ToAction(await store.LastOrderAsync(customerId, ct))
            : BadRequest("That is not a customer.");

    [Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
    [HttpGet("jobs/{id:guid}")]
    public async Task<IActionResult> GetJob(Guid id, CancellationToken ct)
    {
        var result = await store.GetJobAsync(id, ct);
        if (result.IsSuccess) SetEtag(result.Value!.Version);
        return ToAction(result);
    }

    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("JobChanged", JobIdFrom.Result, CateringLiveEvents.Today, CateringLiveEvents.Kitchen)]
    [HttpPost("jobs")]
    public async Task<IActionResult> CreateJob([FromBody] CateringEventCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A job is required.");
        // The customer lives in Geek-Accounting (P2.3): the one chosen, or a new one made there now.
        var customer = await customers.ResolveAsync(ChoiceOf(command), ct);
        if (!customer.IsSuccess) return ToAction(customer);
        var result = await store.CreatePhoneJobAsync(command with { CustomerId = customer.Value.CustomerId, ContactId = customer.Value.ContactId }, ct);
        if (!result.IsSuccess) return ToAction(result);
        SetEtag(result.Value!.Version);
        var missing = await IssueJob(result.Value.Id, ct);
        return missing ?? Created($"/api/catering/jobs/{result.Value.Id}", result.Value);
    }

    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("JobChanged", JobIdFrom.Route, CateringLiveEvents.Today, CateringLiveEvents.Kitchen, CateringLiveEvents.Drive)]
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
        var missing = await IssueJob(write.Job.Id, ct);
        return missing ?? Ok(write.Job);
    }

    /// <summary>Cancel with a reason (Sprint 3.2).</summary>
    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("JobChanged", JobIdFrom.Route, CateringLiveEvents.Today, CateringLiveEvents.Kitchen, CateringLiveEvents.Drive)]
    [HttpPost("jobs/{id:guid}/cancel")]
    public async Task<IActionResult> CancelJob(Guid id, [FromBody] CancelCateringJobCommand? command, CancellationToken ct)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.Reason))
            return BadRequest("Say why the job is cancelled.");
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the job version.");
        var before = await store.GetJobAsync(id, ct);
        var write = await store.CancelJobAsync(id, version, command.Reason, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Job is not null)
        {
            SetEtag(write.Job.Version);
            return Conflict(write.Job);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringJob>.Failure(write.Error ?? "The job was not cancelled.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        SetEtag(write.Job!.Version);
        // Track P4: an order cancelled before it was confirmed is one the business could not take; the guest is told why.
        if (mailer is not null && active?.BusinessId is Guid business && before.Value?.Status == CateringJobStatuses.Draft)
            await mailer.OrderDeclinedAsync(business, write.Job, command.Reason, ct);
        return Ok(write.Job);
    }

    [Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
    [PublishCateringChange("JobChanged", JobIdFrom.Route, CateringLiveEvents.Today, CateringLiveEvents.Kitchen, CateringLiveEvents.Drive)]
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
        // Track P4: confirmed is when the guest hears the order is on (once per job).
        if (mailer is not null && active?.BusinessId is Guid business && write.Job.Status == CateringJobStatuses.Confirmed)
            await mailer.OrderConfirmedAsync(business, write.Job, ct);
        return Ok(write.Job);
    }

    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [HttpGet("quotes")]
    public async Task<IActionResult> ListQuotes(CancellationToken ct) =>
        ToAction(await store.ListQuotesAsync(ct));

    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [HttpGet("quotes/{id:guid}")]
    public async Task<IActionResult> GetQuote(Guid id, CancellationToken ct)
    {
        var result = await store.GetQuoteAsync(id, ct);
        if (result.IsSuccess) SetEtag(result.Value!.Current.Version);
        return ToAction(result);
    }

    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("QuoteChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("quotes")]
    public async Task<IActionResult> CreateQuote([FromBody] CateringEventCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A quote is required.");
        // A quote for an existing customer names it now; a quote for someone new stays a lead until it is sent or confirmed.
        if (!string.IsNullOrWhiteSpace(command.CustomerId))
        {
            var customer = await customers.ResolveAsync(ChoiceOf(command), ct);
            if (!customer.IsSuccess) return ToAction(customer);
            command = command with { CustomerId = customer.Value.CustomerId, ContactId = customer.Value.ContactId };
        }
        var result = await store.CreateQuoteAsync(command, ct);
        if (!result.IsSuccess) return ToAction(result);
        SetEtag(result.Value!.Current.Version);
        var missing = await IssueProposal(result.Value.Id, "The quote is saved.", ct);
        return missing ?? Created($"/api/catering/quotes/{result.Value.Id}", result.Value);
    }

    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("QuoteChanged", JobIdFrom.None, CateringLiveEvents.Today)]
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
        var missing = await IssueProposal(id, "The quote is saved.", ct);
        return missing ?? Ok(write.Quote);
    }

    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("JobChanged", JobIdFrom.Result, CateringLiveEvents.Today, CateringLiveEvents.Kitchen)]
    [HttpPost("quotes/{id:guid}/confirm")]
    public async Task<IActionResult> ConfirmQuote(Guid id, CancellationToken ct)
    {
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the quote version.");
        var customer = await customers.EnsureQuoteCustomerAsync(id, ct);
        if (!customer.IsSuccess) return ToAction(customer);
        var write = await store.ConfirmQuoteAsync(id, version, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Quote is not null)
        {
            SetEtag(write.Quote.Current.Version);
            return Conflict(write.Quote);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringJob>.Failure(write.Error ?? "The quote confirmation failed.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        SetEtag(write.Job!.Version);
        var missing = await IssueJob(write.Job.Id, ct);
        return missing ?? Created($"/api/catering/jobs/{write.Job.Id}", write.Job);
    }

    /// <summary>
    /// Send version N, or two or three versions together (Sprint 6.5, 6.6, 6.10): the link, its last day and the day choices close; the
    /// client is emailed from the business, and the quote records where it went. Sending is when a lead becomes a customer in
    /// Geek-Accounting.
    /// </summary>
    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [PublishCateringChange("QuoteChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("quotes/{id:guid}/send")]
    public async Task<IActionResult> SendQuote(Guid id, [FromBody] CateringSendOfferCommand? offer, CancellationToken ct)
    {
        var customer = await customers.EnsureQuoteCustomerAsync(id, ct);
        if (!customer.IsSuccess) return ToAction(customer);
        var result = await store.SendProposalLinkAsync(id, offer, ct);
        if (!result.IsSuccess) return ToAction(result);
        var link = result.Value!;
        IActionResult? missing = null;
        foreach (var versionId in offer?.VersionIds is { Count: > 0 } ids ? ids : [link.ProposalVersionId])
        {
            var issued = await documents.IssueProposalVersionAsync(versionId, ct);
            if (!issued.IsSuccess) missing ??= StatusCode(StatusCodes.Status503ServiceUnavailable, $"The link was created. The proposal PDF was not stored. {issued.Error}");
        }
        string? emailedTo = null;
        if (mailer is not null && active?.BusinessId is Guid business)
        {
            emailedTo = await mailer.ProposalSentAsync(business, id, link, ct);
            if (emailedTo is not null && link.LinkId is Guid linkId) await store.MarkProposalEmailedAsync(linkId, emailedTo, ct);
        }
        return missing ?? Ok(new SentAnswer(link.Token, link.ProposalVersionId, link.VersionNumber, link.VersionNumbers ?? [link.VersionNumber], link.ExpiresAt, emailedTo));
    }

    public sealed record SentAnswer(string Token, Guid ProposalVersionId, int VersionNumber, IReadOnlyList<int> VersionNumbers, DateTime? ExpiresAt, string? EmailedTo);

    /// <summary>Sprint 6.7: the client's page for the draft, or for the versions to offer together, under "Preview — not sent".</summary>
    [Authorize(Policy = CateringAuthConstants.SalesPolicy)]
    [HttpGet("quotes/{id:guid}/preview")]
    public async Task<IActionResult> PreviewQuote(Guid id, [FromQuery] Guid[]? versions, CancellationToken ct) =>
        ToAction(await store.PreviewProposalAsync(id, versions, ct));

    private static CateringCustomerChoice ChoiceOf(CateringEventCommand command) => new(
        command.CustomerId, command.ContactId, command.AccountName, command.ContactName, command.ContactEmail, command.ContactPhone);

    private async Task<IActionResult?> IssueJob(Guid id, CancellationToken ct)
    {
        var issued = await documents.IssueFulfillmentAsync(id, ct);
        return issued.IsSuccess ? null : StatusCode(StatusCodes.Status503ServiceUnavailable, $"The job is saved. The PDF was not stored. {issued.Error}");
    }

    private async Task<IActionResult?> IssueProposal(Guid leadId, string saved, CancellationToken ct)
    {
        var issued = await documents.IssueProposalAsync(leadId, ct);
        return issued.IsSuccess ? null : StatusCode(StatusCodes.Status503ServiceUnavailable, $"{saved} The proposal PDF was not stored. {issued.Error}");
    }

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
            CateringFailureCodes.NotConnected => StatusCode(StatusCodes.Status412PreconditionFailed, message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}

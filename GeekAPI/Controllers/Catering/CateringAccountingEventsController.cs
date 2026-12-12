using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Where Geek-Accounting delivers a business's events (Track P2.2): one signed CloudEvent per request, per the Standard Webhooks spec.
/// No session: the signature, made with that business's own subscription secret, is the credential. The event must come from the
/// business's granted workspace. A duplicate is acknowledged and changes nothing; a new one updates the read copy and is pushed to the
/// business's open screens. Anything unsigned, stale or for another workspace answers 401, and Geek-Accounting keeps it for a retry.
/// </summary>
[ApiController]
[Route("api/catering/accounting/events")]
[AllowAnonymous]
public sealed class CateringAccountingEventsController(
    ICateringBusinessStore businesses,
    ICateringBooksEventStore books,
    CateringSecretProtector secrets,
    CateringLiveEvents live,
    CateringBusinessContext active,
    TimeProvider clock,
    ILogger<CateringAccountingEventsController> logger,
    GeekAPI.Services.Catering.CateringDeposits? deposits = null) : ControllerBase
{
    private const int MaxBody = 256 * 1024;

    /// <summary>
    /// P2.6: a rate change retires a tax and names the one that replaced it. When it was the business's default tax for invoices, the
    /// default moves to the replacement, so taxed jobs keep invoicing at the rate in force.
    /// </summary>
    private async Task FollowReplacedTaxAsync(Guid businessId, CateringBooksEvent booksEvent, CancellationToken ct)
    {
        var data = booksEvent.Data;
        if (data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("taxId", out var taxProp) || taxProp.GetString() is not { } taxId
            || !data.TryGetProperty("replacedByTaxId", out var nextProp) || nextProp.ValueKind != JsonValueKind.String || nextProp.GetString() is not { } replacement)
            return;
        var business = await businesses.GetAsync(businessId, ct);
        if (!business.IsSuccess || business.Value!.Accounting?.DefaultTaxId != taxId) return;
        var moved = await businesses.SetAccountingTaxAsync(businessId, replacement, ct);
        if (moved.IsSuccess)
            logger.LogInformation("Business {BusinessId} default tax moved from {Old} to {New} after a rate change.", businessId, taxId, replacement);
        else
            logger.LogWarning("Business {BusinessId} default tax {Old} was replaced by {New} and could not follow: {Error}", businessId, taxId, replacement, moved.Error);
    }

    [HttpPost("{businessId:guid}")]
    public async Task<IActionResult> Receive(Guid businessId, CancellationToken ct)
    {
        Request.EnableBuffering();
        string body;
        using (var reader = new StreamReader(Request.Body, leaveOpen: true))
        {
            var buffer = new char[MaxBody + 1];
            var read = await reader.ReadBlockAsync(buffer, ct);
            if (read > MaxBody) return StatusCode(StatusCodes.Status413PayloadTooLarge, "The event is too large.");
            body = new string(buffer, 0, read);
        }

        var business = await businesses.GetAsync(businessId, ct);
        if (!business.IsSuccess)
            return business.ErrorCode == CateringFailureCodes.NotFound ? Unauthorized() : StatusCode(StatusCodes.Status503ServiceUnavailable);
        var link = business.Value!.Accounting;
        var secret = link is null ? null : secrets.Open(businessId, link.SealedWebhookSecret);
        var id = Request.Headers["webhook-id"].ToString();
        if (secret is null || !CateringWebhookSignature.Verify(secret, id, Request.Headers["webhook-timestamp"], Request.Headers["webhook-signature"], body, clock.GetUtcNow()))
            return Unauthorized();

        CateringBooksEvent booksEvent;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var eventId = root.GetProperty("id").GetString();
            var source = root.GetProperty("source").GetString();
            var type = root.GetProperty("type").GetString();
            var sequence = root.GetProperty("sequence") is { ValueKind: JsonValueKind.Number } n ? n.GetInt64() : long.Parse(root.GetProperty("sequence").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            // The signed body must be the event the headers name, from this business's own granted workspace.
            if (eventId != id || source != $"geek-accounting/{link!.CompanyId}" || type is null)
                return Unauthorized();
            booksEvent = new CateringBooksEvent(eventId, sequence, type, root.TryGetProperty("data", out var data) ? data.Clone() : default);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return BadRequest("That is not a CloudEvent.");
        }

        // The events are this business's: every store call below runs with it active, under its row-level security.
        active.BusinessId = businessId;
        var applied = await books.ApplyAsync(booksEvent, ct);
        if (!applied.IsSuccess)
        {
            if (applied.ErrorCode == CateringFailureCodes.InvalidRequest)
            {
                // A kind catering does not use is acknowledged, so it does not hold up the events behind it.
                logger.LogWarning("Geek-Accounting event {EventId} ({Type}) for business {BusinessId} was not applied: {Error}", booksEvent.EventId, booksEvent.Type, businessId, applied.Error);
                return NoContent();
            }
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "The event was not recorded. Send it again.");
        }
        if (!applied.Value!.Duplicate && booksEvent.Type == CateringBooksEventTypes.TaxChanged)
            await FollowReplacedTaxAsync(businessId, booksEvent, ct);
        if (!applied.Value!.Duplicate)
        {
            if (applied.Value.JobIds.Count == 0) await live.PublishAsync(businessId, "BooksChanged", null, CateringLiveEvents.Today);
            foreach (var job in applied.Value.JobIds)
            {
                // P2.4: an invoice the job sent is issued or changed; deposits waiting as customer advances are applied to it now.
                if (deposits is not null && await deposits.ApplyAsync(job, ct) is { IsSuccess: false } apply)
                    logger.LogWarning("Deposits of job {JobId} were not applied after {Type}: {Error}", job, booksEvent.Type, apply.Error);
                await live.PublishAsync(businessId, "BooksChanged", job, CateringLiveEvents.Today);
            }
        }
        return NoContent();
    }
}

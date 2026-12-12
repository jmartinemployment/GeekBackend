using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Track P4, anonymous: a business's logo at a lasting address for its emails (a fresh signed link on each open), and Resend's delivery,
/// bounce and complaint webhooks, signed per Standard Webhooks (Svix) with CATERING_EMAIL_WEBHOOK_SECRET. The business comes from the
/// tag each message was sent with. A bounce or complaint means no business mails that address again.
/// </summary>
[ApiController]
[Route("api/catering")]
[AllowAnonymous]
public sealed class CateringEmailEventsController(
    CateringEmailSettings settings,
    ICateringBusinessStore businesses,
    ICateringEmailStore emails,
    CateringBusinessContext active,
    TimeProvider clock,
    ILogger<CateringEmailEventsController> logger,
    CateringFileStorage? storage = null) : ControllerBase
{
    private const int MaxBody = 128 * 1024;

    [HttpGet("public/logos/{businessId:guid}")]
    public async Task<IActionResult> Logo(Guid businessId, CancellationToken ct)
    {
        var business = await businesses.GetAsync(businessId, ct);
        if (!business.IsSuccess || business.Value!.LogoKey is not { } key || storage is not { IsConfigured: true }) return NotFound();
        var view = storage.View(businessId, key);
        if (view is null) return NotFound();
        Response.Headers.CacheControl = "public, max-age=300";
        return Redirect(view.Value.Url);
    }

    [HttpPost("email/events")]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        string body;
        using (var reader = new StreamReader(Request.Body))
        {
            var buffer = new char[MaxBody + 1];
            var read = await reader.ReadBlockAsync(buffer, ct);
            if (read > MaxBody) return StatusCode(StatusCodes.Status413PayloadTooLarge);
            body = new string(buffer, 0, read);
        }
        if (settings.WebhookSecret is null || !CateringWebhookSignature.Verify(settings.WebhookSecret, Request.Headers["svix-id"],
                Request.Headers["svix-timestamp"], Request.Headers["svix-signature"], body, clock.GetUtcNow()))
            return Unauthorized();

        string? type, providerId, address, business;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            type = root.GetProperty("type").GetString();
            var data = root.GetProperty("data");
            providerId = data.TryGetProperty("email_id", out var id) ? id.GetString() : null;
            address = data.TryGetProperty("to", out var to) && to.ValueKind == JsonValueKind.Array && to.GetArrayLength() > 0 ? to[0].GetString() : null;
            business = data.TryGetProperty("tags", out var tags) ? Tag(tags, "business") : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return BadRequest("That is not a Resend event.");
        }

        var status = type switch
        {
            "email.delivered" => CateringEmailStatuses.Delivered,
            "email.bounced" => CateringEmailStatuses.Bounced,
            "email.complained" => CateringEmailStatuses.Complained,
            _ => null,
        };
        if (status is null || providerId is null || !Guid.TryParseExact(business, "N", out var businessId)) return NoContent();
        active.BusinessId = businessId;
        var applied = await emails.ApplyProviderEventAsync(providerId, status, type, address, ct);
        if (!applied.IsSuccess)
        {
            logger.LogWarning("Resend event {Type} for {ProviderId} was not applied: {Error}", type, providerId, applied.Error);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Send it again.");
        }
        return NoContent();
    }

    /// <summary>Resend returns tags as an object ({"business": "..."}) or a list of {name, value}.</summary>
    private static string? Tag(JsonElement tags, string name)
    {
        if (tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty(name, out var v)) return v.GetString();
        if (tags.ValueKind == JsonValueKind.Array)
            foreach (var t in tags.EnumerateArray())
                if (t.TryGetProperty("name", out var n) && n.GetString() == name && t.TryGetProperty("value", out var value)) return value.GetString();
        return null;
    }
}

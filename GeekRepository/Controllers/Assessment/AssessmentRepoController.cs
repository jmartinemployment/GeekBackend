using GeekApplication.Interfaces.Assessment;
using GeekApplication.Models.Assessment;
using GeekApplication.Results;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Assessment;

/// <summary>
/// repo/assessment/* — internal geek_assessment store endpoints for GeekAPI only.
/// </summary>
[ApiController]
[Route("repo/assessment")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class AssessmentRepoController(IAssessmentStore store) : ControllerBase
{
    public sealed record TrackClickBody(string OfferSlug);
    public sealed record AttachEmailBody(string Email);
    public sealed record UnsubscribeBody(Guid UnsubscribeToken);

    [HttpPost("submissions")]
    public async Task<IActionResult> CreateSubmission(
        [FromBody] CreateAssessmentSubmissionCommand? command,
        CancellationToken ct) =>
        command is null
            ? BadRequest("A submission command is required.")
            : ToAction(await store.CreateSubmissionAsync(command, ct));

    [HttpGet("submissions/{id:guid}")]
    public async Task<IActionResult> GetSubmission(Guid id, CancellationToken ct) =>
        ToAction(await store.GetSubmissionAsync(id, ct));

    [HttpGet("offers")]
    public async Task<IActionResult> GetOffers(
        [FromQuery] MonetizationTrack track,
        [FromQuery] AssessmentDepartment department,
        [FromQuery] ReadinessTier tier,
        CancellationToken ct) =>
        ToAction(await store.GetOffersAsync(track, department, tier, ct));

    [HttpGet("offers/has-proprietary-saas")]
    public async Task<IActionResult> HasProprietarySaas(
        [FromQuery] AssessmentDepartment department,
        CancellationToken ct) =>
        ToAction(await store.HasActiveProprietarySaasAsync(department, ct));

    [HttpGet("prompts")]
    public async Task<IActionResult> GetPrompts(
        [FromQuery] AssessmentDepartment department,
        [FromQuery] ReadinessTier tier,
        [FromQuery] bool onScreenOnly = true,
        CancellationToken ct = default) =>
        ToAction(await store.GetPromptsAsync(department, tier, onScreenOnly, ct));

    [HttpPost("submissions/{id:guid}/track-click")]
    public async Task<IActionResult> TrackClick(
        Guid id,
        [FromBody] TrackClickBody? body,
        CancellationToken ct) =>
        body is null || string.IsNullOrWhiteSpace(body.OfferSlug)
            ? BadRequest("An offerSlug is required.")
            : ToAction(await store.TrackClickAsync(id, body.OfferSlug, ct));

    [HttpPatch("submissions/{id:guid}/email")]
    public async Task<IActionResult> AttachEmail(
        Guid id,
        [FromBody] AttachEmailBody? body,
        CancellationToken ct) =>
        body is null || string.IsNullOrWhiteSpace(body.Email)
            ? BadRequest("An email is required.")
            : ToAction(await store.AttachEmailAsync(id, body.Email, ct));

    [HttpGet("submissions/{id:guid}/email-deliveries")]
    public async Task<IActionResult> GetEmailDeliveries(Guid id, CancellationToken ct) =>
        ToAction(await store.GetEmailDeliveriesAsync(id, ct));

    [HttpPost("submissions/{id:guid}/email-deliveries")]
    public async Task<IActionResult> RecordEmailDelivery(
        Guid id,
        [FromBody] RecordEmailDeliveryCommand? command,
        CancellationToken ct) =>
        command is null
            ? BadRequest("An email delivery command is required.")
            : ToAction(await store.RecordEmailDeliveryAsync(command with { SubmissionId = id }, ct));

    [HttpPost("unsubscribe")]
    public async Task<IActionResult> Unsubscribe(
        [FromBody] UnsubscribeBody? body,
        CancellationToken ct) =>
        body is null || body.UnsubscribeToken == Guid.Empty
            ? BadRequest("An unsubscribeToken is required.")
            : ToAction(await store.UnsubscribeByTokenAsync(body.UnsubscribeToken, ct));

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        var message = string.IsNullOrWhiteSpace(result.Error) ? "The assessment store failed." : result.Error;
        if (result.Status == ResultStatus.NotFound) return NotFound(message);
        if (string.Equals(result.ErrorCode, "invalid_request", StringComparison.Ordinal)) return BadRequest(message);
        return StatusCode(StatusCodes.Status503ServiceUnavailable, message);
    }
}

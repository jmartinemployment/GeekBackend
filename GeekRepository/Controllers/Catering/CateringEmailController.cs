using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Catering;

/// <summary>repo/catering/email — the active business's sent messages, and suppressed addresses (Track P4).</summary>
[ApiController]
[Route("repo/catering/email")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class CateringEmailController(ICateringEmailStore store) : ControllerBase
{
    public sealed record ProviderEventBody(string? ProviderId, string? Status, string? Detail, string? Address);

    [HttpGet("suppressed")]
    public async Task<IActionResult> Suppressed([FromQuery] string? address, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(address) ? BadRequest("An address is required.") : ToAction(await store.IsSuppressedAsync(address, ct));

    [HttpPost("messages")]
    public async Task<IActionResult> Record([FromBody] RecordCateringEmailCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A message is required.") : ToAction(await store.RecordAsync(command, ct));

    [HttpPost("provider-events")]
    public async Task<IActionResult> ProviderEvent([FromBody] ProviderEventBody? body, CancellationToken ct) =>
        body?.ProviderId is not { Length: > 0 } id || body.Status is not { Length: > 0 } status
            ? BadRequest("A provider id and status are required.")
            : ToAction(await store.ApplyProviderEventAsync(id, status, body.Detail, body.Address, ct));

    [HttpGet("jobs/{id:guid}")]
    public async Task<IActionResult> ForJob(Guid id, CancellationToken ct) => ToAction(await store.ForJobAsync(id, ct));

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

using System.Security.Cryptography;
using System.Text;
using GeekAPI.Services.Catering;
using GeekApplication.Models.Catering;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Automated SaaS portal provisioning webhook called after a verified SaaS purchase (e.g. from Geek-POS).
/// Requires HMAC-SHA256 signature verification (CATERING_SAAS_WEBHOOK_SECRET) and an Idempotency-Key header.
/// </summary>
[ApiController]
[Route("api/catering/saas")]
[AllowAnonymous]
public sealed class CateringSaasController(
    CateringPortalProvisioner provisioner,
    IConfiguration config) : ControllerBase
{
    public const string SignatureHeader = "X-Geek-Saas-Signature";
    public const string IdempotencyHeader = "Idempotency-Key";

    public sealed record SaasProvisionRequest(
        string Name,
        string Slug,
        string LocationName,
        string TimeZone,
        string? OwnerUserId = null,
        string? OwnerEmail = null);

    [HttpPost("provision")]
    public async Task<IActionResult> Provision(CancellationToken ct)
    {
        var secret = (config["CATERING_SAAS_WEBHOOK_SECRET"] ?? Environment.GetEnvironmentVariable("CATERING_SAAS_WEBHOOK_SECRET") ?? "").Trim();
        if (string.IsNullOrEmpty(secret))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "SaaS provisioning webhook is not configured.");

        var idempotencyKey = Request.Headers[IdempotencyHeader].ToString().Trim();
        if (string.IsNullOrEmpty(idempotencyKey) || idempotencyKey.Length > 160)
            return BadRequest("An Idempotency-Key header is required.");

        string rawBody;
        using (var reader = new StreamReader(Request.Body, Encoding.UTF8))
            rawBody = await reader.ReadToEndAsync(ct);

        var signature = Request.Headers[SignatureHeader].ToString().Trim();
        if (!VerifySignature(secret, idempotencyKey, rawBody, signature))
            return Unauthorized("Invalid provisioning signature.");

        SaasProvisionRequest? body;
        try
        {
            body = System.Text.Json.JsonSerializer.Deserialize<SaasProvisionRequest>(rawBody,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (System.Text.Json.JsonException)
        {
            return BadRequest("Invalid provisioning payload.");
        }
        if (body is null) return BadRequest("A provisioning request is required.");
        if (string.IsNullOrWhiteSpace(body.OwnerUserId) && string.IsNullOrWhiteSpace(body.OwnerEmail))
            return BadRequest("An owner user id or owner email is required.");

        var result = await provisioner.ProvisionAsync(
            new ProvisionCateringBusinessCommand(body.Name, body.Slug, body.LocationName, body.TimeZone, body.OwnerEmail),
            body.OwnerUserId,
            body.OwnerEmail,
            idempotencyKey,
            actorUserId: "system:saas",
            ct);

        if (!result.IsSuccess)
        {
            return result.ErrorCode switch
            {
                CateringFailureCodes.InvalidRequest => BadRequest(result.Error),
                CateringFailureCodes.Conflict => Conflict(result.Error),
                _ => StatusCode(StatusCodes.Status503ServiceUnavailable, result.Error),
            };
        }

        var provisioned = result.Value!;
        return provisioned.AlreadyProvisioned
            ? Ok(provisioned)
            : Created($"/api/catering/businesses/{provisioned.Provisioned.Business.Id}", provisioned);
    }

    public static string ComputeSignature(string secret, string idempotencyKey, string rawBody)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{idempotencyKey}.{rawBody}"));
        return "v1=" + Convert.ToHexString(mac).ToLowerInvariant();
    }

    public static bool VerifySignature(string secret, string idempotencyKey, string rawBody, string provided)
    {
        if (string.IsNullOrWhiteSpace(provided)) return false;
        var expected = ComputeSignature(secret, idempotencyKey, rawBody);
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(provided.Trim()));
    }
}

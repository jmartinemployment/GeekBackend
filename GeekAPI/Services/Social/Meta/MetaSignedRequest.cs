using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Meta;

/// <summary>
/// Meta's <c>signed_request</c>: <c>base64url(signature).base64url(payload)</c>, signed with HMAC-SHA256 over the payload
/// text exactly as sent, keyed by the app secret. The signature is checked, in constant time, before the payload is read,
/// and a request that does not carry the algorithm Meta documents is refused. The person is named only by the payload's
/// <c>user_id</c>, the app-scoped id.
/// </summary>
public static class MetaSignedRequest
{
    public static Result<string> ReadUserId(string? signedRequest, string? appSecret)
    {
        if (string.IsNullOrWhiteSpace(appSecret))
            return Result<string>.Failure("The Meta app secret is not set, so a signed request cannot be checked.", SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(signedRequest))
            return Result<string>.Failure("signed_request is required.", SocialFailureCodes.InvalidRequest);

        var parts = signedRequest.Split('.');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
            return Result<string>.Failure("signed_request is not signature.payload.", SocialFailureCodes.InvalidRequest);

        byte[] signature;
        byte[] payloadBytes;
        try
        {
            signature = Decode(parts[0]);
            payloadBytes = Decode(parts[1]);
        }
        catch (FormatException)
        {
            return Result<string>.Failure("signed_request is not base64url.", SocialFailureCodes.InvalidRequest);
        }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), Encoding.UTF8.GetBytes(parts[1]));
        if (!CryptographicOperations.FixedTimeEquals(signature, expected))
            return Result<string>.Failure("signed_request does not match its signature.", SocialFailureCodes.Forbidden);

        try
        {
            using var document = JsonDocument.Parse(payloadBytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("algorithm", out var algorithm) || algorithm.ValueKind != JsonValueKind.String
                || !string.Equals(algorithm.GetString(), "HMAC-SHA256", StringComparison.OrdinalIgnoreCase))
                return Result<string>.Failure("signed_request does not use HMAC-SHA256.", SocialFailureCodes.InvalidRequest);

            var userId = root.TryGetProperty("user_id", out var id)
                ? id.ValueKind == JsonValueKind.String ? id.GetString() : id.ValueKind == JsonValueKind.Number ? id.GetRawText() : null
                : null;
            return string.IsNullOrWhiteSpace(userId)
                ? Result<string>.Failure("signed_request names no user_id.", SocialFailureCodes.InvalidRequest)
                : Result<string>.Success(userId.Trim());
        }
        catch (JsonException)
        {
            return Result<string>.Failure("signed_request's payload is not JSON.", SocialFailureCodes.InvalidRequest);
        }
    }

    private static byte[] Decode(string text)
    {
        var base64 = text.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + ((4 - base64.Length % 4) % 4), '=');
        return Convert.FromBase64String(base64);
    }
}

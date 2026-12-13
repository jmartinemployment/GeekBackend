using System.Security.Cryptography;
using System.Text;

namespace GeekAPI.Services.Video;

/// <summary>
/// Standard Webhooks HMAC-SHA256 signer and constant-time verifier matching <c>geek-accounting</c>'s
/// <c>GeekCaterWebhookSigner</c>: <c>v1,&lt;base64&gt;</c> over <c>{webhookId}.{timestamp}.{body}</c>,
/// keyed by the base64-decoded bytes following the <c>whsec_</c> secret prefix.
/// </summary>
public static class VideoWebhookSigner
{
    public const string SecretPrefix = "whsec_";
    public const string SignatureVersion = "v1";

    public static bool IsValidSecret(string? secret) => TryDecodeKey(secret, out _);

    public static string Sign(string secret, string webhookId, string timestamp, string body)
    {
        if (!TryDecodeKey(secret, out var key))
            throw new ArgumentException($"Webhook secret must start with '{SecretPrefix}' followed by valid base64 bytes.", nameof(secret));
        if (string.IsNullOrWhiteSpace(webhookId))
            throw new ArgumentException("webhookId is required.", nameof(webhookId));
        if (string.IsNullOrWhiteSpace(timestamp))
            throw new ArgumentException("timestamp is required.", nameof(timestamp));
        ArgumentNullException.ThrowIfNull(body);

        var payload = Encoding.UTF8.GetBytes($"{webhookId}.{timestamp}.{body}");
        var mac = HMACSHA256.HashData(key, payload);
        return $"{SignatureVersion},{Convert.ToBase64String(mac)}";
    }

    public static bool Verify(string secret, string webhookId, string timestamp, string body, string signatureHeader)
    {
        if (string.IsNullOrWhiteSpace(webhookId)
            || string.IsNullOrWhiteSpace(timestamp)
            || body is null
            || string.IsNullOrWhiteSpace(signatureHeader)
            || !TryDecodeKey(secret, out var key))
        {
            return false;
        }

        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{webhookId}.{timestamp}.{body}"));

        foreach (var token in signatureHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var comma = token.IndexOf(',', StringComparison.Ordinal);
            if (comma <= 0 || !string.Equals(token[..comma], SignatureVersion, StringComparison.Ordinal))
                continue;

            byte[] candidate;
            try
            {
                candidate = Convert.FromBase64String(token[(comma + 1)..]);
            }
            catch (FormatException)
            {
                continue;
            }

            if (candidate.Length == expected.Length && CryptographicOperations.FixedTimeEquals(candidate, expected))
                return true;
        }

        return false;
    }

    private static bool TryDecodeKey(string? secret, out byte[] key)
    {
        key = [];
        if (string.IsNullOrWhiteSpace(secret))
            return false;

        var trimmed = secret.Trim();
        if (!trimmed.StartsWith(SecretPrefix, StringComparison.Ordinal) || trimmed.Length <= SecretPrefix.Length)
            return false;

        try
        {
            var decoded = Convert.FromBase64String(trimmed[SecretPrefix.Length..]);
            if (decoded.Length == 0)
                return false;
            key = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

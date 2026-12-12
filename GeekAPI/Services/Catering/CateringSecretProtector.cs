using System.Security.Cryptography;
using System.Text;

namespace GeekAPI.Services.Catering;

/// <summary>
/// Seals the secrets Geek-Cater keeps for a business, such as its Geek-Accounting webhook signing secret (Track P2.2), with AES-256-GCM.
/// The key is only in GeekAPI (CATERING_SECRETS_KEY, 32 bytes base64), read once at start; GeekRepository holds ciphertext only. Each
/// ciphertext is bound to its business as associated data, so a secret moved to another business's row does not open. Format:
/// <c>v1.{base64url(nonce ‖ ciphertext ‖ tag)}</c>. Nothing here logs a secret or a key.
/// </summary>
public sealed class CateringSecretProtector
{
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const string Prefix = "v1.";
    private readonly byte[]? _key;

    public CateringSecretProtector(byte[]? key)
    {
        if (key is not null && key.Length != 32) throw new InvalidOperationException("CATERING_SECRETS_KEY must be 32 bytes, base64.");
        _key = key;
    }

    public static CateringSecretProtector FromEnvironment()
    {
        var raw = Environment.GetEnvironmentVariable("CATERING_SECRETS_KEY");
        if (string.IsNullOrWhiteSpace(raw)) return new CateringSecretProtector(null);
        try
        {
            return new CateringSecretProtector(Convert.FromBase64String(raw.Trim()));
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("CATERING_SECRETS_KEY must be 32 bytes, base64.");
        }
    }

    public bool IsConfigured => _key is not null;

    public string Seal(Guid businessId, string secret)
    {
        var key = _key ?? throw new InvalidOperationException("CATERING_SECRETS_KEY is not set, so the secret cannot be sealed.");
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var plain = Encoding.UTF8.GetBytes(secret);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagBytes];
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, plain, cipher, tag, Associated(businessId));
        return Prefix + Base64Url([.. nonce, .. cipher, .. tag]);
    }

    /// <summary>The secret, or null when the ciphertext is malformed, sealed for another business, or the key is missing or wrong.</summary>
    public string? Open(Guid businessId, string? sealedText)
    {
        if (_key is null || sealedText is null || !sealedText.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        byte[] bytes;
        try
        {
            bytes = FromBase64Url(sealedText[Prefix.Length..]);
        }
        catch (FormatException)
        {
            return null;
        }
        if (bytes.Length < NonceBytes + TagBytes) return null;
        var nonce = bytes.AsSpan(0, NonceBytes);
        var cipher = bytes.AsSpan(NonceBytes, bytes.Length - NonceBytes - TagBytes);
        var tag = bytes.AsSpan(bytes.Length - TagBytes);
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(_key, TagBytes);
            aes.Decrypt(nonce, cipher, tag, plain, Associated(businessId));
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static byte[] Associated(Guid businessId) => Encoding.UTF8.GetBytes($"geek-cater|{businessId:D}");

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
    }
}

/// <summary>
/// Verifies a webhook per the Standard Webhooks spec (Track P2.2): <c>webhook-signature</c> holds one or more <c>v1,{base64 HMAC-SHA256}</c>
/// over <c>{webhook-id}.{webhook-timestamp}.{body}</c>, keyed with the base64 bytes after <c>whsec_</c>. A timestamp more than five minutes
/// from now is refused, so a captured delivery cannot be replayed later; the comparison is constant-time.
/// </summary>
public static class CateringWebhookSignature
{
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    public static bool Verify(string secret, string? id, string? timestamp, string? signatures, string body, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(signatures) || !long.TryParse(timestamp, out var seconds)) return false;
        if ((now - DateTimeOffset.FromUnixTimeSeconds(seconds)).Duration() > Tolerance) return false;
        byte[] key;
        try
        {
            key = Convert.FromBase64String(secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret[6..] : secret);
        }
        catch (FormatException)
        {
            return false;
        }
        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}"));
        foreach (var part in signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var comma = part.IndexOf(',', StringComparison.Ordinal);
            if (comma <= 0 || part[..comma] != "v1") continue;
            byte[] given;
            try
            {
                given = Convert.FromBase64String(part[(comma + 1)..]);
            }
            catch (FormatException)
            {
                continue;
            }
            if (CryptographicOperations.FixedTimeEquals(given, expected)) return true;
        }
        return false;
    }

    /// <summary>The header value a sender computes; used by tests and by anything that signs the same way.</summary>
    public static string Sign(string secret, string id, string timestamp, string body)
    {
        var key = Convert.FromBase64String(secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret[6..] : secret);
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}")));
    }
}

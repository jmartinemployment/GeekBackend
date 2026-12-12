namespace GeekApplication.Storage;

/// <summary>
/// The Geek-Cater files bucket (P1.5): one S3-compatible bucket, a prefix per business. GeekAPI signs upload and view links with it;
/// GeekRepository signs the delete when a business's retention ends a file. Both read the same settings:
/// CATERING_STORAGE_BUCKET, CATERING_STORAGE_REGION, CATERING_STORAGE_ACCESS_KEY_ID, CATERING_STORAGE_SECRET_ACCESS_KEY, and optionally
/// CATERING_STORAGE_HOST for an S3-compatible service other than Amazon (path-style: host/bucket/key).
/// </summary>
public sealed record CateringStorageSettings(string Bucket, string Region, string AccessKeyId, string SecretAccessKey, string? Host)
{
    public const string SigningService = "s3";

    public static CateringStorageSettings? FromEnvironment()
    {
        static string? Get(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v.Trim() : null;
        var bucket = Get("CATERING_STORAGE_BUCKET");
        var region = Get("CATERING_STORAGE_REGION");
        var key = Get("CATERING_STORAGE_ACCESS_KEY_ID");
        var secret = Get("CATERING_STORAGE_SECRET_ACCESS_KEY");
        return bucket is null || region is null || key is null || secret is null ? null : new(bucket, region, key, secret, Get("CATERING_STORAGE_HOST"));
    }

    /// <summary>A presigned URL for one method on one object key, valid for <paramref name="lifetime"/>.</summary>
    public string PresignedUrl(string method, string key, DateTimeOffset now, TimeSpan lifetime)
    {
        var host = Host ?? $"{Bucket}.s3.{Region}.amazonaws.com";
        var path = Host is null ? $"/{key}" : $"/{Bucket}/{key}";
        return AwsSignatureV4.PresignedUrl(method, AccessKeyId, SecretAccessKey, Region, SigningService, host, path, now, lifetime);
    }
}

/// <summary>Object keys and what each kind of file is for. Shared by GeekAPI (signing) and GeekRepository (recording and expiring).</summary>
public static class CateringFileKeys
{
    /// <summary>Every purpose a key may name.</summary>
    public static readonly IReadOnlySet<string> Purposes = new HashSet<string>(StringComparer.Ordinal) { "proof", "signature", "menu", "logo" };

    /// <summary>
    /// The purposes a business's retention period applies to: operational proof only. Menu photos and logos are never deleted by
    /// retention; they go only when staff replace or delete them.
    /// </summary>
    public static readonly IReadOnlySet<string> Expiring = new HashSet<string>(StringComparer.Ordinal) { "proof", "signature" };

    /// <summary>The longest retention a business may set, in days (100 years), so the expiry date always exists.</summary>
    public const int MaxRetentionDays = 36500;

    /// <summary>Null keeps files forever; otherwise a whole number of days from 1 to <see cref="MaxRetentionDays"/>.</summary>
    public static bool IsValidRetention(int? days) => days is null or (>= 1 and <= MaxRetentionDays);

    /// <summary>True when the key is <c>{businessId:N}/{purpose}/{file}</c> for this business and a known purpose, with no path tricks.</summary>
    public static bool Owns(Guid businessId, string? key, out string purpose)
    {
        purpose = "";
        if (string.IsNullOrEmpty(key) || key.Contains("..", StringComparison.Ordinal) || key.Contains('\\') || key.StartsWith('/')) return false;
        var parts = key.Split('/');
        if (parts.Length != 3 || parts[0] != businessId.ToString("N") || parts[2].Length == 0) return false;
        if (!Purposes.Contains(parts[1])) return false;
        purpose = parts[1];
        return true;
    }
}

using GeekApplication.Storage;

namespace GeekAPI.Services.Catering;

/// <summary>What a file is for. Each decides who may upload it, which types it accepts, and how long a view link lasts.</summary>
public sealed record CateringFilePurpose(string Name, string[] ContentTypes, bool GuestVisible);

/// <summary>
/// Geek-Cater's files (P1.5): proof photos, signatures, menu photos and logos, in one S3-compatible bucket GeekAPI owns, built the way
/// S3CompatibleCallRecordStorage signs its writes. Every object lives under its business's prefix, <c>{businessId:N}/{purpose}/…</c>,
/// and is private. A phone or browser uploads straight to the bucket with a short-lived signed PUT URL; it views with a signed GET URL,
/// and a key outside the active business's prefix is never signed, so one business's URL can never read another's file. Menu photos
/// and logos, which guests see, get longer-lived view links. Settings: see <see cref="CateringStorageSettings"/>.
/// </summary>
public sealed class CateringFileStorage(CateringStorageSettings? settings, TimeProvider clock)
{
    public static readonly TimeSpan UploadLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan PrivateViewLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan GuestViewLifetime = TimeSpan.FromDays(1);

    private static readonly string[] Images = ["image/jpeg", "image/png", "image/webp"];

    public static readonly IReadOnlyDictionary<string, CateringFilePurpose> Purposes = new Dictionary<string, CateringFilePurpose>(StringComparer.Ordinal)
    {
        ["proof"] = new("proof", Images, GuestVisible: false),
        ["signature"] = new("signature", ["image/png", "image/svg+xml"], GuestVisible: false),
        ["menu"] = new("menu", Images, GuestVisible: true),
        ["logo"] = new("logo", [.. Images, "image/svg+xml"], GuestVisible: true),
    };

    public bool IsConfigured => settings is not null;

    public sealed record Upload(string Key, string UploadUrl, string ContentType, DateTimeOffset ExpiresAt);

    /// <summary>A new key under the business's prefix and a signed PUT for it. Null when storage is not configured.</summary>
    public Upload? StartUpload(Guid businessId, CateringFilePurpose purpose, string contentType)
    {
        if (settings is null) return null;
        var extension = contentType switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/svg+xml" => ".svg",
            _ => "",
        };
        var key = $"{businessId:N}/{purpose.Name}/{Guid.NewGuid():N}{extension}";
        var now = clock.GetUtcNow();
        return new Upload(key, settings.PresignedUrl("PUT", key, now, UploadLifetime), contentType, now + UploadLifetime);
    }

    /// <summary>
    /// A signed GET for <paramref name="key"/>, only when it lies under <paramref name="businessId"/>'s own prefix and names a known
    /// purpose; anything else is null, so no business is ever handed a link to another's file.
    /// </summary>
    public (string Url, DateTimeOffset ExpiresAt)? View(Guid businessId, string? key)
    {
        if (settings is null || !Owns(businessId, key, out var purpose)) return null;
        var lifetime = purpose.GuestVisible ? GuestViewLifetime : PrivateViewLifetime;
        var now = clock.GetUtcNow();
        return (settings.PresignedUrl("GET", key!, now, lifetime), now + lifetime);
    }

    /// <summary>True when the key is <c>{businessId:N}/{purpose}/{file}</c> for this business and a known purpose, with no path tricks.</summary>
    public static bool Owns(Guid businessId, string? key, out CateringFilePurpose purpose)
    {
        purpose = null!;
        if (!CateringFileKeys.Owns(businessId, key, out var name) || !Purposes.TryGetValue(name, out var found)) return false;
        purpose = found;
        return true;
    }
}

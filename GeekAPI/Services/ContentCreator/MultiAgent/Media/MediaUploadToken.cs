using GeekApplication.Security;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>
/// The upload token's contract with the media server (<c>geek-social-vps/media/token.js</c> reads the same names): ES256, issuer
/// <c>geek-api</c>, audience <c>geek-social-media</c>, valid for 15 minutes, for one file of one tenant. The server checks the signature
/// with the public half of <see cref="RepurposingMediaSettings.SigningKeyVariable"/>, and holds the upload to the content type, the
/// size and the quota written here.
/// </summary>
public static class MediaUploadToken
{
    public const string Issuer = GeekRepositoryToken.Issuer;
    public const string Audience = "geek-social-media";
    public const string Algorithm = GeekRepositoryToken.Algorithm;

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    /// <summary>The claim naming the workspace. Its name stays <c>tenant_id</c> until the media server is updated (plan Step 6).</summary>
    public const string WorkspaceClaim = "tenant_id";
    public const string MediaClaim = "media_id";
    public const string ContentTypeClaim = "content_type";
    public const string MaxBytesClaim = "max_bytes";
    public const string QuotaClaim = "quota_bytes";
    public const string NameClaim = "name";

    /// <summary>The largest file one upload may be: 10 GB, the limit Caddy puts on a request body in front of the server.</summary>
    public const long MaxUploadBytes = 10_000_000_000;

    /// <summary>The longest file name kept with an upload, after any folder in it is dropped.</summary>
    public const int MaxNameCharacters = 255;

    /// <summary>The kinds of file a video source may be. The server refuses any other.</summary>
    public static readonly IReadOnlySet<string> ContentTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "video/mp4",
        "video/quicktime",
        "video/webm",
    };
}

/// <summary>An upload token and when it stops working.</summary>
public sealed record SignedUploadToken(string Token, DateTimeOffset ExpiresAt);

/// <summary>
/// The fetch token's contract with the media server (<c>geek-social-vps/media/token.js</c>, <c>verifyFetchToken</c>): ES256, issuer
/// <c>geek-api</c>, audience <c>geek-social-media-fetch</c>, valid for an hour, for reading one file of one tenant at
/// <c>{media server}/m/{token}</c>. Meta fetches a Reel from that address while it prepares it. The audience is not the upload token's,
/// so neither token can be used as the other.
/// </summary>
public static class MediaFetchToken
{
    public const string Audience = "geek-social-media-fetch";
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);
}

/// <summary>The address a file can be read at, and when the address stops working.</summary>
public sealed record MediaFetchAddress(Uri Address, DateTimeOffset ExpiresAt);

/// <summary>
/// Signs upload and fetch tokens with GeekAPI's media key. The signer is built at every start; when the media server is not set up it
/// holds no key and refuses to sign, and the media routes answer not_configured before they reach it.
/// </summary>
public sealed class MediaUploadTokenSigner
{
    private readonly SigningCredentials? _credentials;
    private readonly Uri? _mediaServer;
    private readonly JsonWebTokenHandler _handler = new();
    private readonly TimeProvider _time;
    private readonly object _signLock = new();

    public MediaUploadTokenSigner(RepurposingMediaSettings settings, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _time = time;
        _credentials = settings.SigningKey is { } key ? new SigningCredentials(new ECDsaSecurityKey(key), MediaUploadToken.Algorithm) : null;
        _mediaServer = settings.BaseUrl;
    }

    /// <summary>The address one file of one tenant can be read at for an hour: <c>{media server}/m/{fetch token}</c>.</summary>
    public MediaFetchAddress CreateFetchAddress(Guid tenantId, Guid mediaId)
    {
        var credentials = _credentials ?? throw new InvalidOperationException(RepurposingMediaSettings.Unconfigured);
        var mediaServer = _mediaServer ?? throw new InvalidOperationException(RepurposingMediaSettings.Unconfigured);
        if (tenantId == Guid.Empty || mediaId == Guid.Empty) throw new ArgumentException("A fetch token names a tenant and a file.");

        var now = _time.GetUtcNow();
        var expires = now + MediaFetchToken.Lifetime;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = MediaUploadToken.Issuer,
            Audience = MediaFetchToken.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N"),
                [MediaUploadToken.WorkspaceClaim] = tenantId.ToString("D"),
                [MediaUploadToken.MediaClaim] = mediaId.ToString("D"),
            },
            SigningCredentials = credentials,
        };

        string token;
        lock (_signLock)
        {
            token = _handler.CreateToken(descriptor);
        }

        return new MediaFetchAddress(new Uri(mediaServer, $"m/{token}"), DateTimeOffset.FromUnixTimeSeconds(expires.ToUnixTimeSeconds()));
    }

    public SignedUploadToken Create(Guid tenantId, Guid mediaId, string contentType, long maxBytes, long quotaBytes, string name)
    {
        var credentials = _credentials ?? throw new InvalidOperationException(RepurposingMediaSettings.Unconfigured);
        if (tenantId == Guid.Empty || mediaId == Guid.Empty) throw new ArgumentException("An upload token names a tenant and a file.");
        if (!MediaUploadToken.ContentTypes.Contains(contentType)) throw new ArgumentException($"{contentType} is not a content type the media server takes.", nameof(contentType));
        if (maxBytes is <= 0 or > MediaUploadToken.MaxUploadBytes) throw new ArgumentOutOfRangeException(nameof(maxBytes), maxBytes, "Not a size one upload may be.");
        if (quotaBytes <= 0) throw new ArgumentOutOfRangeException(nameof(quotaBytes), quotaBytes, "A quota is more than nothing.");

        var now = _time.GetUtcNow();
        var expires = now + MediaUploadToken.Lifetime;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = MediaUploadToken.Issuer,
            Audience = MediaUploadToken.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N"),
                [MediaUploadToken.WorkspaceClaim] = tenantId.ToString("D"),
                [MediaUploadToken.MediaClaim] = mediaId.ToString("D"),
                [MediaUploadToken.ContentTypeClaim] = contentType,
                [MediaUploadToken.MaxBytesClaim] = maxBytes,
                [MediaUploadToken.QuotaClaim] = quotaBytes,
                [MediaUploadToken.NameClaim] = name,
            },
            SigningCredentials = credentials,
        };

        // One key is shared by every request, and a signature on it is not documented as safe to run concurrently.
        lock (_signLock)
        {
            // The token's own exp is whole seconds; the answer says the same instant.
            return new SignedUploadToken(_handler.CreateToken(descriptor), DateTimeOffset.FromUnixTimeSeconds(expires.ToUnixTimeSeconds()));
        }
    }
}

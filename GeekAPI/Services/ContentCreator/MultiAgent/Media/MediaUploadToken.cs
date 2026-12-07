using GeekApplication.Models.Workspaces;
using GeekApplication.Security;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>
/// The upload token's contract with the media server (<c>geek-social-vps/media/token.js</c> reads the same names): ES256, issuer
/// <c>geek-api</c>, audience <c>geek-social-media</c>, valid for 15 minutes, for one file of one workspace. The server checks the signature
/// with the public half of <see cref="RepurposingMediaSettings.SigningKeyVariable"/>, and holds the upload to the content type, the
/// size and the quota written here.
/// </summary>
public static class MediaUploadToken
{
    public const string Issuer = GeekRepositoryToken.Issuer;
    public const string Audience = "geek-social-media";
    public const string Algorithm = GeekRepositoryToken.Algorithm;

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    /// <summary>The claim naming the workspace whose folder the file goes in.</summary>
    public const string WorkspaceClaim = "workspace_id";
    public const string MediaClaim = "media_id";
    public const string ContentTypeClaim = "content_type";
    public const string MaxBytesClaim = "max_bytes";
    public const string QuotaClaim = "quota_bytes";
    public const string NameClaim = "name";

    /// <summary>
    /// The largest file one upload may be: 10 GB, the limit Caddy puts on a request body in front of the server, and the most a video
    /// may be.
    /// </summary>
    public const long MaxUploadBytes = 10_000_000_000;

    /// <summary>The most an image (an ad among them) may be.</summary>
    public const long MaxImageBytes = 50_000_000;

    /// <summary>The most a PDF may be.</summary>
    public const long MaxPdfBytes = 100_000_000;

    /// <summary>The longest file name kept with an upload, after any folder in it is dropped.</summary>
    public const int MaxNameCharacters = 255;

    /// <summary>
    /// Every kind of file staging takes, each with its kind: videos, images (an ad is a PNG or JPEG) and PDFs. The media server's
    /// <c>geek-social-vps/media/token.js</c> <c>CONTENT_TYPES</c> is this same list, and a test on each side holds it to these ten.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> KindByContentType = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["video/mp4"] = MediaFileKinds.Video,
        ["video/quicktime"] = MediaFileKinds.Video,
        ["video/webm"] = MediaFileKinds.Video,
        ["image/png"] = MediaFileKinds.Image,
        ["image/jpeg"] = MediaFileKinds.Image,
        ["image/webp"] = MediaFileKinds.Image,
        ["image/avif"] = MediaFileKinds.Image,
        ["image/gif"] = MediaFileKinds.Image,
        // A logo, kept in the Media Library's Logos folder (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2a, Phase D).
        ["image/svg+xml"] = MediaFileKinds.Image,
        ["application/pdf"] = MediaFileKinds.Pdf,
    };

    /// <summary>The content types the server takes. It refuses any other.</summary>
    public static readonly IReadOnlySet<string> ContentTypes = new HashSet<string>(KindByContentType.Keys, StringComparer.Ordinal);

    /// <summary>The kind of a content type staging takes, or null for one it does not.</summary>
    public static string? KindOf(string? contentType) =>
        contentType is not null && KindByContentType.TryGetValue(contentType, out var kind) ? kind : null;

    /// <summary>The most one upload of <paramref name="kind"/> may be.</summary>
    public static long MaxBytesFor(string kind) => kind switch
    {
        MediaFileKinds.Video => MaxUploadBytes,
        MediaFileKinds.Image => MaxImageBytes,
        MediaFileKinds.Pdf => MaxPdfBytes,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a kind of staged file."),
    };
}

/// <summary>An upload token and when it stops working.</summary>
public sealed record SignedUploadToken(string Token, DateTimeOffset ExpiresAt);

/// <summary>
/// The fetch token's contract with the media server (<c>geek-social-vps/media/token.js</c>, <c>verifyFetchToken</c>): ES256, issuer
/// <c>geek-api</c>, audience <c>geek-social-media-fetch</c>, valid for an hour, for reading one file of one workspace at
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

    /// <summary>The address one file of one workspace can be read at for an hour: <c>{media server}/m/{fetch token}</c>.</summary>
    public MediaFetchAddress CreateFetchAddress(Guid workspaceId, Guid mediaId)
    {
        var credentials = _credentials ?? throw new InvalidOperationException(RepurposingMediaSettings.Unconfigured);
        var mediaServer = _mediaServer ?? throw new InvalidOperationException(RepurposingMediaSettings.Unconfigured);
        if (workspaceId == Guid.Empty || mediaId == Guid.Empty) throw new ArgumentException("A fetch token names a workspace and a file.");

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
                [MediaUploadToken.WorkspaceClaim] = workspaceId.ToString("D"),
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

    public SignedUploadToken Create(Guid workspaceId, Guid mediaId, string contentType, long maxBytes, long quotaBytes, string name)
    {
        var credentials = _credentials ?? throw new InvalidOperationException(RepurposingMediaSettings.Unconfigured);
        if (workspaceId == Guid.Empty || mediaId == Guid.Empty) throw new ArgumentException("An upload token names a workspace and a file.");
        if (MediaUploadToken.KindOf(contentType) is not { } kind) throw new ArgumentException($"{contentType} is not a content type the media server takes.", nameof(contentType));
        if (maxBytes <= 0 || maxBytes > MediaUploadToken.MaxBytesFor(kind)) throw new ArgumentOutOfRangeException(nameof(maxBytes), maxBytes, "Not a size one upload of its kind may be.");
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
                [MediaUploadToken.WorkspaceClaim] = workspaceId.ToString("D"),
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

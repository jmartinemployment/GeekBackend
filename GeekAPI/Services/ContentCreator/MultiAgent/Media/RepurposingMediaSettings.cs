using System.Security.Cryptography;
using GeekAPI.Auth;
using GeekApplication.Security;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>
/// How GeekAPI reaches Geek-Social-v2's media server on the VPS, and the key it signs upload tokens with:
/// <list type="bullet">
/// <item><c>GEEK_SOCIAL_MEDIA_URL</c>: the media server's address (https, or http to a loopback address while developing);</item>
/// <item><c>GEEK_SOCIAL_MEDIA_API_KEY</c>: the key GeekAPI presents on the server's internal routes;</item>
/// <item><c>GEEK_API_MEDIA_SIGNING_KEY</c>: base64 PKCS#8, a P-256 private key. The server holds only its public half.</item>
/// </list>
/// All three unset is a GeekAPI without a media server: every media route answers not_configured and nothing else changes. Some set and
/// not others, an address that is not one, or a key that is not P-256 stops the service from starting, because a typo would otherwise
/// read as "not set up". So does a media server set up while <c>GEEK_API_CALLERS</c> does not list <see cref="Caller"/>: every report
/// the server sends back would be refused.
/// </summary>
public sealed class RepurposingMediaSettings
{
    public const string UrlVariable = "GEEK_SOCIAL_MEDIA_URL";
    public const string ApiKeyVariable = "GEEK_SOCIAL_MEDIA_API_KEY";
    public const string SigningKeyVariable = "GEEK_API_MEDIA_SIGNING_KEY";

    /// <summary>The media server's own caller name on GeekAPI's X-API-Key routes. Only this caller opens the internal media routes.</summary>
    public const string Caller = "geek-social-media";

    /// <summary>The server's address, ending in a slash so a relative route resolves under it. Null when no media server is set up.</summary>
    public Uri? BaseUrl { get; }

    public string? ApiKey { get; }

    public ECDsa? SigningKey { get; }

    public bool Configured => BaseUrl is not null;

    public static string Unconfigured =>
        $"The media server is not set up yet: GeekAPI needs {UrlVariable}, {ApiKeyVariable} and {SigningKeyVariable}.";

    private RepurposingMediaSettings(Uri? baseUrl, string? apiKey, ECDsa? signingKey)
    {
        BaseUrl = baseUrl;
        ApiKey = apiKey;
        SigningKey = signingKey;
    }

    public static RepurposingMediaSettings From(Func<string, string?> readEnvironment) =>
        From(readEnvironment, ApiCallerKeys.ListedCallers);

    internal static RepurposingMediaSettings From(Func<string, string?> readEnvironment, Func<IReadOnlyList<string>> listedCallers)
    {
        string? Read(string name)
        {
            var value = readEnvironment(name);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        var url = Read(UrlVariable);
        var apiKey = Read(ApiKeyVariable);
        var signingKey = Read(SigningKeyVariable);
        if (url is null && apiKey is null && signingKey is null) return new RepurposingMediaSettings(null, null, null);

        var missing = new[] { (UrlVariable, url), (ApiKeyVariable, apiKey), (SigningKeyVariable, signingKey) }
            .Where(setting => setting.Item2 is null)
            .Select(setting => setting.Item1)
            .ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"The media server is half set up: {string.Join(" and ", missing)} {(missing.Count == 1 ? "is" : "are")} not set. "
                + $"Set all of {UrlVariable}, {ApiKeyVariable} and {SigningKeyVariable}, or none.");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var address)
            || !(address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback))
            || address.Query.Length > 0
            || address.Fragment.Length > 0
            || address.UserInfo.Length > 0)
        {
            throw new InvalidOperationException(
                $"{UrlVariable} is not the media server's https address (http only to a loopback address), with no query, fragment or user.");
        }

        var baseUrl = address.AbsoluteUri.EndsWith('/') ? address : new Uri(address.AbsoluteUri + "/");

        ECDsa key;
        try
        {
            key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(signingKey!), out _);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            throw new InvalidOperationException($"{SigningKeyVariable} is not a base64 PKCS#8 private key ({ex.GetType().Name}).", ex);
        }

        if (!GeekRepositoryToken.IsP256(key))
        {
            key.Dispose();
            throw new InvalidOperationException($"{SigningKeyVariable} is not a key on the P-256 curve; upload tokens are ES256.");
        }

        if (!listedCallers().Contains(Caller, StringComparer.Ordinal))
        {
            key.Dispose();
            throw new InvalidOperationException(
                $"The media server is set up but {ApiCallerKeys.CallersVariable} does not list {Caller}, so every report it sends would be "
                + $"refused. List {Caller} and set {ApiCallerKeys.KeyVariableFor(Caller)}.");
        }

        return new RepurposingMediaSettings(baseUrl, apiKey, key);
    }
}

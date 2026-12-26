using System.Text.Json;
using System.Web;
using GeekApplication.Models.Publishing;

namespace GeekAPI.Services.Publishing;

/// <summary>
/// Deterministic UTM query-string parameters attached to an outgoing non-Instagram post link.
/// Pure code; zero LLM involvement.
/// </summary>
public sealed record UtmParams(
    string? Source = null,
    string? Medium = null,
    string? Campaign = null,
    string? Content = null,
    string? Term = null);

/// <summary>
/// Deterministically appends or merges UTM tracking parameters onto <c>link_url</c> while preserving
/// existing non-UTM query parameters and fragments. Never injects URLs into Instagram captions.
/// </summary>
public static class UtmLinkBuilder
{
    public const string DefaultMedium = "social";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Builds the outgoing URL for <paramref name="platform"/>.
    /// Returns <see langword="null"/> for Instagram (which does not support clickable caption URLs).
    /// When <paramref name="utmParamsJson"/> is null or undefined, returns the trimmed <paramref name="linkUrl"/> unchanged.
    /// </summary>
    public static string? Build(string? linkUrl, JsonElement? utmParamsJson, string platform, Guid? draftId = null)
    {
        if (string.IsNullOrWhiteSpace(linkUrl)) return null;
        if (string.Equals(platform, PostPlatforms.Instagram, StringComparison.OrdinalIgnoreCase))
            return null;

        var trimmed = linkUrl.Trim();
        if (utmParamsJson is not { ValueKind: JsonValueKind.Object } obj)
            return trimmed;

        var parsed = ParseParams(obj);
        return Build(trimmed, parsed, platform, draftId);
    }

    /// <summary>
    /// Builds the outgoing URL for <paramref name="platform"/> using explicit <paramref name="utm"/> values.
    /// Returns <see langword="null"/> for Instagram.
    /// </summary>
    public static string? Build(string? linkUrl, UtmParams? utm, string platform, Guid? draftId = null)
    {
        if (string.IsNullOrWhiteSpace(linkUrl)) return null;
        if (string.Equals(platform, PostPlatforms.Instagram, StringComparison.OrdinalIgnoreCase))
            return null;

        var trimmed = linkUrl.Trim();
        if (utm is null) return trimmed;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return trimmed;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return trimmed;

        var resolvedSource = CleanValue(utm.Source) ?? NormalizePlatformSource(platform);
        var resolvedMedium = CleanValue(utm.Medium) ?? DefaultMedium;
        var resolvedCampaign = CleanValue(utm.Campaign);
        var resolvedContent = CleanValue(utm.Content) ?? draftId?.ToString("D");
        var resolvedTerm = CleanValue(utm.Term);

        // Parse existing query parameters preserving original order and merging utm_* keys deterministically.
        var existing = ParseQueryPairs(uri.Query);
        var utmUpdates = new List<(string Key, string Value)>();
        if (resolvedSource is not null) utmUpdates.Add(("utm_source", resolvedSource));
        if (resolvedMedium is not null) utmUpdates.Add(("utm_medium", resolvedMedium));
        if (resolvedCampaign is not null) utmUpdates.Add(("utm_campaign", resolvedCampaign));
        if (resolvedContent is not null) utmUpdates.Add(("utm_content", resolvedContent));
        if (resolvedTerm is not null) utmUpdates.Add(("utm_term", resolvedTerm));

        var overrideKeys = new HashSet<string>(utmUpdates.Select(u => u.Key), StringComparer.OrdinalIgnoreCase);
        var merged = new List<(string Key, string Value)>();
        foreach (var pair in existing)
        {
            if (!overrideKeys.Contains(pair.Key))
                merged.Add(pair);
        }
        merged.AddRange(utmUpdates);

        var query = string.Join("&", merged.Select(p =>
            string.IsNullOrEmpty(p.Key)
                ? Uri.EscapeDataString(p.Value)
                : $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));

        var builder = new UriBuilder(uri)
        {
            Query = query,
            Fragment = uri.Fragment.TrimStart('#'),
        };

        // Omit default port 80/443 that UriBuilder adds explicitly.
        if ((builder.Scheme == "https" && builder.Port == 443) || (builder.Scheme == "http" && builder.Port == 80))
            builder.Port = -1;

        return builder.Uri.AbsoluteUri;
    }

    /// <summary>
    /// Produces a normalized JSON object suitable for storing in <c>geek_publishing.posts.utm_params_json</c>,
    /// or <see langword="null"/> when the platform is Instagram or no link URL is present.
    /// </summary>
    public static JsonElement? NormalizeForStorage(string? linkUrl, UtmParams? requested, string platform, Guid? draftId)
    {
        if (string.IsNullOrWhiteSpace(linkUrl)) return null;
        if (string.Equals(platform, PostPlatforms.Instagram, StringComparison.OrdinalIgnoreCase))
            return null;

        var source = CleanValue(requested?.Source) ?? NormalizePlatformSource(platform);
        var medium = CleanValue(requested?.Medium) ?? DefaultMedium;
        var campaign = CleanValue(requested?.Campaign);
        var content = CleanValue(requested?.Content) ?? draftId?.ToString("D");
        var term = CleanValue(requested?.Term);

        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (source is not null) dict["utm_source"] = source;
        if (medium is not null) dict["utm_medium"] = medium;
        if (campaign is not null) dict["utm_campaign"] = campaign;
        if (content is not null) dict["utm_content"] = content;
        if (term is not null) dict["utm_term"] = term;

        return dict.Count == 0 ? null : JsonSerializer.SerializeToElement(dict, Web);
    }

    public static UtmParams ParseParams(JsonElement obj)
    {
        string? Read(params string[] names)
        {
            foreach (var name in names)
            {
                if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    var val = CleanValue(prop.GetString());
                    if (val is not null) return val;
                }
            }
            return null;
        }

        return new UtmParams(
            Source: Read("utm_source", "source"),
            Medium: Read("utm_medium", "medium"),
            Campaign: Read("utm_campaign", "campaign"),
            Content: Read("utm_content", "content"),
            Term: Read("utm_term", "term"));
    }

    private static string? CleanValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Any(char.IsControl)) return null;
        var normalized = System.Text.RegularExpressions.Regex.Replace(trimmed, @"\s+", "-").ToLowerInvariant();
        return normalized.Length == 0 ? null : normalized;
    }

    private static string NormalizePlatformSource(string platform) => platform.Trim().ToLowerInvariant() switch
    {
        SocialAccountPlatforms.LinkedInOrganization or SocialAccountPlatforms.LinkedInMember => PostPlatforms.LinkedIn,
        var other => other,
    };

    private static List<(string Key, string Value)> ParseQueryPairs(string query)
    {
        var result = new List<(string Key, string Value)>();
        var trimmed = query.TrimStart('?');
        if (trimmed.Length == 0) return result;

        foreach (var segment in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = segment.IndexOf('=');
            if (idx < 0)
            {
                result.Add((HttpUtility.UrlDecode(segment), string.Empty));
            }
            else
            {
                var key = HttpUtility.UrlDecode(segment[..idx]);
                var value = HttpUtility.UrlDecode(segment[(idx + 1)..]);
                result.Add((key, value));
            }
        }
        return result;
    }
}

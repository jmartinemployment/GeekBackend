using System.Text.RegularExpressions;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>
/// A tool's short link on Jeff's site, printed on a campaign ad's foot in place of the bare site address (Jeff, 9 Dec 2026: "The Ads
/// seeking my approval do not contain the correct tool/product url"): geekatyourspot.com/&lt;tool&gt;, the last part of the tool page's
/// own address, which the site redirects to that page (geekatyourspot repo, next.config.ts, TOOL_SHORT_LINKS). A short link is printed
/// only when it is checked live and lands on the tool page itself, answered 200; otherwise the ad keeps the site's address, so it never
/// prints a link that goes nowhere or to another page.
/// </summary>
public sealed partial class ToolShortLinks(IHttpClientFactory http, ILogger<ToolShortLinks> logger)
{
    public const string ClientName = "tool-short-links";

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Slug();

    /// <summary>The short link a tool page would have: https://geekatyourspot.com/ and the page's last part; null for any other page.</summary>
    public static string? CandidateOf(string toolPageUrl)
    {
        if (!Uri.TryCreate(toolPageUrl, UriKind.Absolute, out var page) || page.Scheme != Uri.UriSchemeHttps
            || DailyPostWriter.HostOf(toolPageUrl) != DailyPostCopyRules.SiteAddress || !page.AbsolutePath.StartsWith("/tools/", StringComparison.Ordinal))
            return null;
        var last = page.AbsolutePath.TrimEnd('/').Split('/').Last().ToLowerInvariant();
        return Slug().IsMatch(last) ? $"https://{DailyPostCopyRules.SiteAddress}/{last}" : null;
    }

    /// <summary>A link as the ad prints it: plain text, no scheme, "geekatyourspot.com/gohighlevel".</summary>
    public static string Printed(string link) => link.StartsWith("https://", StringComparison.Ordinal) ? link["https://".Length..] : link;

    /// <summary>
    /// The short link of <paramref name="toolPageUrl"/> as the ad prints it, when it is live and lands on that page with 200; null
    /// otherwise (no short link for the page, it does not redirect there, or the site could not be reached), and the ad keeps the
    /// site's address.
    /// </summary>
    public async Task<string?> VerifiedAsync(string toolPageUrl, CancellationToken ct)
    {
        if (CandidateOf(toolPageUrl) is not { } candidate) return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, candidate);
            using var response = await http.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var landed = response.RequestMessage?.RequestUri?.AbsoluteUri ?? candidate;
            if ((int)response.StatusCode == 200 && CampaignDays.SameAddress(landed, toolPageUrl) && landed != candidate) return Printed(candidate);
            LogNotLanded(candidate, (int)response.StatusCode, landed);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LogNotReached(candidate, ex.GetType().Name);
        }

        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The short link {Link} answered {Status} at {Landed}, not the tool page, so the ad keeps the site's address.")]
    private partial void LogNotLanded(string link, int status, string landed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The short link {Link} could not be checked ({Error}), so the ad keeps the site's address.")]
    private partial void LogNotReached(string link, string error);
}

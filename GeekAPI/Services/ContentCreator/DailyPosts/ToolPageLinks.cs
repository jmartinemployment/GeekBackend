namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>
/// The tool's own page on Jeff's site, printed at a campaign ad's foot as plain text with no scheme (Jeff, 10 Dec 2026: the full tool page
/// address, geekatyourspot.com/tools/.../&lt;tool&gt;, not a short link). It is printed only when it is checked live and answers 200 at that
/// very address; otherwise the ad keeps the site's address, so it never prints a link that goes nowhere or somewhere else.
/// </summary>
public sealed partial class ToolPageLinks(IHttpClientFactory http, ILogger<ToolPageLinks> logger)
{
    public const string ClientName = "tool-page-links";

    /// <summary>A tool page as the ad prints it: no scheme, no trailing slash, "geekatyourspot.com/tools/.../gusto"; null for any other address.</summary>
    public static string? PrintedOf(string toolPageUrl)
    {
        if (!Uri.TryCreate(toolPageUrl, UriKind.Absolute, out var page) || page.Scheme != Uri.UriSchemeHttps || page.Query.Length > 0 || page.Fragment.Length > 0
            || DailyPostWriter.HostOf(toolPageUrl) != DailyPostCopyRules.SiteAddress || !page.AbsolutePath.StartsWith("/tools/", StringComparison.Ordinal))
            return null;
        return DailyPostCopyRules.SiteAddress + page.AbsolutePath.TrimEnd('/');
    }

    /// <summary>The tool page as the ad prints it, when it answers 200 at its own address; null otherwise, and the ad keeps the site's address.</summary>
    public async Task<string?> VerifiedAsync(string toolPageUrl, CancellationToken ct)
    {
        if (PrintedOf(toolPageUrl) is not { } printed) return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, toolPageUrl);
            using var response = await http.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var landed = response.RequestMessage?.RequestUri?.AbsoluteUri ?? toolPageUrl;
            if ((int)response.StatusCode == 200 && CampaignDays.SameAddress(landed, toolPageUrl)) return printed;
            LogNotLanded(toolPageUrl, (int)response.StatusCode, landed);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LogNotReached(toolPageUrl, ex.GetType().Name);
        }

        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The tool page {Page} answered {Status} at {Landed}, so the ad keeps the site's address.")]
    private partial void LogNotLanded(string page, int status, string landed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The tool page {Page} could not be checked ({Error}), so the ad keeps the site's address.")]
    private partial void LogNotReached(string page, string error);
}

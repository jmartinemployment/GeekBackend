using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.GeekCrawler;
using Microsoft.Extensions.Options;

namespace GeekAPI.Services.ContentCreator;

/// <summary>
/// Where one page of a project is published, as the crawl of the publisher's own site has it.
/// </summary>
/// <remarks>
/// <para>
/// The address GeekAPI works out for a page (<see cref="GccContentPath"/>) is where the page was meant to
/// go, and the site may hold it somewhere else: Cometly's tool page is published under
/// <c>/tools/marketing/ad-spend-optimization/ai-precision-lead-acquisition/cometly</c>. An address a
/// viewer is sent to must be one that is there, so it is read from the crawl and never worked out.
/// </para>
/// <para>
/// One answer or none. Two pages that could be the one are no answer, and the caller says the target is
/// not known; a guess would send a viewer to a page about something else.
/// </para>
/// </remarks>
public sealed class GccPublishedAddresses(IGccCrawlPageReader pages, IOptions<CompanyProfileOptions> company)
{
    private const int PageBatch = 50;

    private readonly CompanyProfileOptions _company = company.Value;

    /// <summary>The page's address, or null when the crawl holds no one page that is it.</summary>
    /// <param name="siteRunId">The crawl of the publisher's site the project is grounded on.</param>
    public async Task<string?> OfAsync(Guid siteRunId, GccRepurposeSource source, CancellationToken ct)
    {
        var isTool = GccGenerationCoordinator.WritesToolPages(source.Type);
        var baseUrl = isTool
            ? _company.ToolBaseUrl
            : GccGenerationCoordinator.LettersOf(source.Type) == "blog" ? _company.BlogBaseUrl : _company.ArticleBaseUrl;
        var folder = GccContentPath.PathOf(baseUrl) + "/";
        var slug = GccGenerateService.ToolSlug(isTool ? source.Name : source.Title);

        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var offset = 0; ; offset += PageBatch)
        {
            var batch = await pages.ListPageBlocksAsync(siteRunId, PageBatch, offset, ct);
            foreach (var page in batch)
            {
                var address = string.IsNullOrWhiteSpace(page.FinalUrl) ? page.Url : page.FinalUrl;
                if (page.StatusCode != 200 || page.FailureReason is not null
                    || !Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
                {
                    continue;
                }

                var path = GccContentPath.PathOf(url.AbsoluteUri);
                if (!path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) continue;

                var lastSegment = path[(path.LastIndexOf('/') + 1)..];
                // A tool page is one product's, and its directory is the product. A pillar's and a blog's
                // directory may be the keyword's, so its own heading says which page it is.
                var isThePage = string.Equals(lastSegment, slug, StringComparison.OrdinalIgnoreCase)
                    || (!isTool && string.Equals(FirstHeading(page.Blocks), source.Title.Trim(), StringComparison.OrdinalIgnoreCase));
                if (isThePage) found[path] = $"{url.GetLeftPart(UriPartial.Authority)}{path}";
            }

            if (batch.Count < PageBatch) break;
        }

        return found.Count == 1 ? found.Values.Single() : null;
    }

    /// <summary>The page's own title: its first heading at level one, as the corpus has it.</summary>
    internal static string? FirstHeading(JsonElement? blocks)
    {
        if (blocks is not { ValueKind: JsonValueKind.Array } array) return null;
        foreach (var block in array.EnumerateArray())
        {
            if (GccCorpusBlockMapper.ReadHeading(block) is { Level: 1 } heading) return heading.Text.Trim();
        }

        return null;
    }
}

using GeekAPI.Services.GeekCrawler;

namespace GeekAPI.Services.ContentCreator;

/// <summary>
/// The one rule for which indexed crawl answers each URL a project declares as a partner or a competitor: every declared URL has an
/// indexed run of its own, an empty answer is the index being unreachable, and two sites answered by one run is a fault. Lifted out of
/// <see cref="GccGroundingResolver"/> unchanged, so Content Creator's writer and Geek-Social-v2's agents find a project's runs by the
/// same rule and say the same refusals.
/// </summary>
public static class GccIndexedRuns
{
    /// <summary>The URLs the index answered with a run, or the refusal; never a partial list.</summary>
    public static async Task<(IReadOnlyList<GeekCrawlerRagHostIndex> Answered, string? Refusal)> CheckAsync(
        IGeekCrawlerRagClient rag, string projectName, IReadOnlyList<string> urls, string crawlType, CancellationToken ct)
    {
        var indexed = await rag.HostsIndexedAsync(urls, crawlType, ct);

        // An empty answer is the client's unreachable shape, not "nothing is indexed" -- the
        // declare-time check reads it the same way. Named as an outage so the operator is not
        // sent to re-crawl partners that are fine.
        if (indexed.Count == 0)
        {
            return ([], 
                $"The index could not be reached to check project '{projectName}'s "
                + $"{urls.Count} {crawlType} URL(s). Nothing was generated -- retry.");
        }

        // Every declared URL, not "at least one". This refused only when all of them were
        // unindexed, so one dropped partner crawl out of five was skipped without a word and
        // the draft was written about four partners while the prompt named five -- against
        // the comment above, which has always said a no here is a fault and it stops.
        //
        // A URL the index never answered for counts as unindexed: silence about a declared
        // URL is not evidence that it is crawled.
        var answered = indexed
            .Where(host => host.Indexed && Guid.TryParse(host.RunId, out var id) && id != Guid.Empty)
            .ToList();
        var unindexed = urls
            .Where(url => !answered.Any(host => string.Equals(host.Url, url, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (unindexed.Count > 0)
        {
            return ([], 
                $"{unindexed.Count} of project '{projectName}'s {urls.Count} {crawlType} URL(s) "
                + $"has no indexed crawl: {string.Join(", ", unindexed)}. Every declared URL is "
                + "index-checked before a project is saved, so this is a dropped crawl. "
                + "Re-crawl and index it, then retry.");
        }

        // One crawl is one site. Two declared URLs answered with the same run means one of them
        // has no crawl of its own and was answered another site's. Moosend's partner crawl of
        // 2026-10-25 saved a page that redirected to activecampaign.com, the index stamped that
        // point with the host it landed on, and on 2026-10-26 activecampaign.com and moosend.com
        // both resolved to Moosend's run. The run was searched once, under Moosend's name, every
        // page came back as Moosend's, and Activecampaign's tool page had none. A fault, and it
        // stops, naming both -- the index now resolves a host by a run's seed, and this is the
        // boundary for an index that answers otherwise.
        var sharedRuns = answered
            .GroupBy(host => Guid.Parse(host.RunId!))
            .Where(group => group
                .Select(host => GccRequiredToolMentions.HostKeyOf(host.Url))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count() > 1)
            .ToList();
        if (sharedRuns.Count > 0)
        {
            return ([], 
                string.Join(" ", sharedRuns.Select(group =>
                    $"{string.Join(" and ", group.Select(host => host.Url))} are answered by one indexed "
                    + $"{crawlType} crawl ({group.Key}), and one crawl is one site, so at least one of them "
                    + "has no crawl of its own."))
                + " Crawl and index it as its own URL, then retry.");
        }

        return (answered, null);
    }
}

using System.Text.Json;
using GeekAPI.HttpClients;

namespace GeekAPI.Services.Social.Content;

/// <summary>A crawl of the person's own site: the run, and when it was made (null when it could not be read).</summary>
public sealed record SiteCrawl(Guid RunId, DateTimeOffset? MadeAt);

/// <summary>
/// Which crawl of the person's own site a project's pages are found in (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2b).
/// Found 7 Dec 2026: each project was tied to the crawl made with it, so a page published since (Ad Spend Optimization, 20 Aug) was
/// never found, and Jeff was told to crawl again by hand, which "makes no sense". The newest crawl of the site is read instead,
/// whatever started it (Jeff, 8 Dec 2026: a crawl of his site is a crawl of his site, from Geek-Crawler or anywhere else).
/// </summary>
public interface ISiteCrawls
{
    /// <summary>
    /// The newest finished crawl of the site <paramref name="projectRunId"/> (the crawl the project was made with) crawled: run by the
    /// same person, or by <paramref name="viewerUserId"/>; of any type; complete, with its content ready; and of that site alone, every
    /// address it started from on the site's host. That crawl itself when none is newer.
    /// </summary>
    Task<SiteCrawl> NewestAsync(Guid projectRunId, Guid viewerUserId, CancellationToken ct);

    /// <summary>
    /// The finished crawls of that site, newest first, the project's own among them: the newest, then the one before it, and so on. The
    /// pages new since the crawl before are those of the newest that it did not hold (Jeff, 8 Dec 2026: not all 557 pages).
    /// </summary>
    async Task<IReadOnlyList<SiteCrawl>> NewestFirstAsync(Guid projectRunId, Guid viewerUserId, CancellationToken ct) =>
        [await NewestAsync(projectRunId, viewerUserId, ct).ConfigureAwait(false)];
}

/// <summary>Reads the crawls from GeekRepository's crawl store; a crawl that cannot be read throws, and the caller says so.</summary>
public sealed class SiteCrawls(HttpGeekCrawlerRepository crawls) : ISiteCrawls
{
    /// <summary>How many of a person's newest crawls are looked through.</summary>
    private const int Looked = 100;

    public async Task<SiteCrawl> NewestAsync(Guid projectRunId, Guid viewerUserId, CancellationToken ct) =>
        (await NewestFirstAsync(projectRunId, viewerUserId, ct).ConfigureAwait(false))[0];

    public async Task<IReadOnlyList<SiteCrawl>> NewestFirstAsync(Guid projectRunId, Guid viewerUserId, CancellationToken ct)
    {
        var tied = await crawls.GetRunAsync(projectRunId, ct).ConfigureAwait(false);
        if (tied is null) return [new SiteCrawl(projectRunId, null)];
        var found = new Dictionary<Guid, DateTimeOffset> { [tied.Id] = tied.CreatedAtUtc };
        var site = HostsOf(tied.SeedUrlsJson);
        if (site.Count > 0)
        {
            var people = new[] { tied.OwnerUserId, viewerUserId == Guid.Empty ? null : viewerUserId.ToString("D") }
                .Where(person => !string.IsNullOrWhiteSpace(person))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var person in people)
            {
                foreach (var run in await crawls.ListRunsForUserAsync(person!, null, Looked, ct).ConfigureAwait(false))
                {
                    if (run.Status != "complete" || run.ContentReadyAt is null) continue;
                    var hosts = HostsOf(run.SeedUrlsJson);
                    if (hosts.Count == 0 || !hosts.IsSubsetOf(site)) continue;
                    found[run.Id] = run.CreatedAtUtc;
                }
            }
        }

        return found.OrderByDescending(pair => pair.Value).Select(pair => new SiteCrawl(pair.Key, pair.Value)).ToList();
    }

    /// <summary>The hosts a crawl started from, without "www."; none when its seeds cannot be read.</summary>
    internal static HashSet<string> HostsOf(string? seedUrlsJson)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(seedUrlsJson)) return hosts;
        try
        {
            using var seeds = JsonDocument.Parse(seedUrlsJson);
            if (seeds.RootElement.ValueKind != JsonValueKind.Array) return hosts;
            foreach (var seed in seeds.RootElement.EnumerateArray())
            {
                if (seed.ValueKind != JsonValueKind.String || !Uri.TryCreate(seed.GetString(), UriKind.Absolute, out var url)) return [];
                var host = url.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? url.Host[4..] : url.Host;
                hosts.Add(host);
            }
        }
        catch (JsonException)
        {
            return [];
        }

        return hosts;
    }
}

/// <summary>For a caller with no crawl store to ask: the project's own crawl, as before Step 2b.</summary>
public sealed class ProjectCrawlOnly : ISiteCrawls
{
    public static readonly ProjectCrawlOnly Instance = new();

    public Task<SiteCrawl> NewestAsync(Guid projectRunId, Guid viewerUserId, CancellationToken ct) => Task.FromResult(new SiteCrawl(projectRunId, null));
}

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>
/// The newest verified AI news headlines for a News day, read from Geek-News-Aggregator's store through GeekRepository
/// (<c>GET repo/news/verified</c>, on the "GeekRepository" client with GeekAPI's signed token). An article's text is not stored, only
/// its headline, publisher and date, so a News post says only what its headline says. A store that cannot be read refuses the day.
/// </summary>
public sealed class DailyPostNews(IHttpClientFactory clients)
{
    /// <summary>The aggregator's topic of AI news.</summary>
    public const string Topic = "ai-news";

    /// <summary>How far back a headline may be, and how many the writer is shown.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);
    public const int Shown = 6;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<DailyPostHeadline>> RecentAsync(DateOnly day, CancellationToken ct)
    {
        var since = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) - Window;
        var http = clients.CreateClient("GeekRepository");
        List<Article>? articles;
        try
        {
            using var response = await http.GetAsync(
                $"repo/news/verified?topic={Uri.EscapeDataString(Topic)}&since={Uri.EscapeDataString(since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new DailyPostRefusal($"The AI news headlines could not be read ({(int)response.StatusCode}).");
            articles = await response.Content.ReadFromJsonAsync<List<Article>>(Web, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new DailyPostRefusal($"The AI news headlines could not be read: {ex.Message}", ex);
        }

        return (articles ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a.Metadata?.Headline))
            .Select(a => new DailyPostHeadline(a.Metadata!.Headline!.Trim(), a.Metadata.PublisherName?.Trim(), Published(a.Metadata.DatePublished)))
            .OrderByDescending(h => h.Published ?? DateTimeOffset.MinValue)
            .Take(Shown)
            .ToList();
    }

    private static DateTimeOffset? Published(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    private sealed record Article(string? ResolvedUrl, Metadata? Metadata);

    private sealed record Metadata(string? Headline, string? DatePublished, string? PublisherName);
}

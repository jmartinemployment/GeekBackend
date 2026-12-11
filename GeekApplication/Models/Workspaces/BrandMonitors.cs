using GeekApplication.Models.GeekCrawler;

namespace GeekApplication.Models.Workspaces;

public static class BrandMonitorKinds
{
    public const string BrandSite = "brand_site";
    public const string Competitor = "competitor";

    public static IReadOnlyList<string> All { get; } = [BrandSite, Competitor];

    /// <summary>Maps a workspace brand monitor kind to its Geek-Crawler-v2 crawlType.</summary>
    public static string ToCrawlType(string kind) =>
        string.Equals(kind, Competitor, StringComparison.Ordinal) ? CrawlTypes.Competitors : CrawlTypes.Partner;
}

public static class BrandMonitorCadences
{
    public const string Weekly = "weekly";
    public const string Biweekly = "biweekly";
    public const string Monthly = "monthly";

    public static IReadOnlyList<string> All { get; } = [Weekly, Biweekly, Monthly];

    public static TimeSpan IntervalOf(string cadence) => cadence switch
    {
        Biweekly => TimeSpan.FromDays(14),
        Monthly => TimeSpan.FromDays(30),
        _ => TimeSpan.FromDays(7),
    };
}

public sealed record BrandMonitor(
    Guid Id,
    Guid WorkspaceId,
    string Kind,
    string Label,
    string SeedUrl,
    string Cadence,
    bool IsActive,
    Guid? LastCrawlRunId,
    DateTimeOffset? LastCrawledAt,
    DateTimeOffset? NextDueAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreateBrandMonitorCommand(
    string Kind,
    string Label,
    string SeedUrl,
    string Cadence = BrandMonitorCadences.Weekly);

public sealed record MarkBrandMonitorCrawledCommand(
    Guid CrawlRunId,
    DateTimeOffset CrawledAtUtc);

/// <summary>Deterministic validation and SSRF admission rules for workspace brand/competitor monitors.</summary>
public static class BrandMonitorLimits
{
    public const int MaxActiveMonitorsPerWorkspace = 10;
    public const int MaxLabelChars = 120;
    public const int MaxSeedUrlChars = 1000;

    /// <summary>
    /// Validates a monitor create command and returns the normalized SSRF-admitted seed URL,
    /// or a human-readable refusal message when invalid or blocked by SSRF rules.
    /// </summary>
    public static (string? NormalizedSeedUrl, string? Problem) ValidateCreate(CreateBrandMonitorCommand? command)
    {
        if (command is null) return (null, "A brand monitor payload is required.");

        var kind = (command.Kind ?? string.Empty).Trim();
        if (!BrandMonitorKinds.All.Contains(kind, StringComparer.Ordinal))
            return (null, $"Kind must be one of: {string.Join(", ", BrandMonitorKinds.All)}.");

        var label = (command.Label ?? string.Empty).Trim();
        if (label.Length == 0)
            return (null, "A monitor label is required.");
        if (label.Length > MaxLabelChars)
            return (null, $"Monitor label is {label.Length} characters; at most {MaxLabelChars} are allowed.");

        var cadence = string.IsNullOrWhiteSpace(command.Cadence)
            ? BrandMonitorCadences.Weekly
            : command.Cadence.Trim();
        if (!BrandMonitorCadences.All.Contains(cadence, StringComparer.Ordinal))
            return (null, $"Cadence must be one of: {string.Join(", ", BrandMonitorCadences.All)}.");

        var rawUrl = (command.SeedUrl ?? string.Empty).Trim();
        if (rawUrl.Length == 0)
            return (null, "A seed URL is required.");
        if (rawUrl.Length > MaxSeedUrlChars)
            return (null, $"Seed URL is {rawUrl.Length} characters; at most {MaxSeedUrlChars} are allowed.");

        // Enforce deterministic SSRF + scheme + host admission via GeekCrawlerSeedNormalizer.
        var admission = GeekCrawlerSeedNormalizer.AdmitSeeds([rawUrl]);
        if (admission.Accepted.Count == 0)
        {
            var reason = admission.Rejected.FirstOrDefault()?.Reason ?? "Seed URL failed SSRF or URL validation.";
            return (null, $"Seed URL refused: {reason}");
        }

        return (admission.Accepted[0], null);
    }
}

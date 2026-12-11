using System.Globalization;
using System.Text;
using GeekAPI.Services.ContentCreator;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace GeekAPI.Services.Publishing.Strategy;

/// <summary>Input data assembled deterministically for <see cref="WhiteLabelReportPdfRenderer"/>.</summary>
public sealed record WhiteLabelReportInput(
    string ReportTitle,
    string BrandDisplayName,
    string WindowLabel,
    DateTimeOffset GeneratedAtUtc,
    BrandDesignTokens Tokens,
    AnalyticsOverview Overview,
    FormatAnalyticsReport Formats,
    LineageAnalyticsReport Lineage,
    StrategyReport? LatestStrategy,
    byte[]? WhiteLogoBytes = null,
    byte[]? BlackLogoBytes = null,
    string? CustomFooter = null,
    bool IncludeLogo = true);

/// <summary>
/// Deterministic White-Label Agency PDF Report renderer using QuestPDF, embedded Sora fonts
/// (initialized via <see cref="GccLinkedInDocumentPdfRenderer.Faces"/> so Railway containers never rely on OS fonts),
/// workspace <see cref="BrandDesignTokens"/>, and optional workspace logo.
/// </summary>
public static class WhiteLabelReportPdfRenderer
{
    public const string ContentType = "application/pdf";

    public static byte[] Render(WhiteLabelReportInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        // Ensures QuestPDF Community license, UseEnvironmentFonts = false, and embedded Sora fonts are registered.
        var (titleFace, textFace) = GccLinkedInDocumentPdfRenderer.Faces;

        var primaryHex = SafeHex(input.Tokens.PrimaryHex, "#0B162A");
        var accentHex = SafeHex(input.Tokens.AccentHex, "#C83803");
        var textHex = SafeHex(input.Tokens.TextHex, "#0B162A");
        var mutedHex = "#4A5568";
        var borderHex = "#D8DEE9";
        var lightBgHex = "#F7F8FA";

        var title = string.IsNullOrWhiteSpace(input.ReportTitle)
            ? $"{input.BrandDisplayName} Social Performance Report"
            : input.ReportTitle.Trim();
        var footerText = string.IsNullOrWhiteSpace(input.CustomFooter)
            ? $"{input.BrandDisplayName} | Generated {input.GeneratedAtUtc.UtcDateTime:yyyy-MM-dd HH:mm} UTC"
            : input.CustomFooter.Trim();

        // Use white logo on dark cover header when available; fall back to black logo if only that exists.
        var headerLogo = input.IncludeLogo
            ? (input.WhiteLogoBytes is { Length: > 0 } ? input.WhiteLogoBytes : input.BlackLogoBytes)
            : null;

        var doc = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.Letter);
                page.MarginHorizontal(36);
                page.MarginVertical(34);
                page.PageColor(Colors.White);
                page.DefaultTextStyle(s => s.FontFamily(textFace).FontSize(9.5f).FontColor(textHex));

                // Cover / brand header band
                page.Header().Column(col =>
                {
                    col.Item().Background(primaryHex).Padding(16).Row(row =>
                    {
                        row.RelativeItem().Column(left =>
                        {
                            left.Item().Text(title).FontFamily(titleFace).FontSize(17).Bold().FontColor(Colors.White);
                            left.Item().PaddingTop(4).Text($"{input.BrandDisplayName} | Window: {input.WindowLabel}")
                                .FontFamily(textFace).FontSize(9.5f).FontColor("#E2E8F0");
                        });

                        if (headerLogo is { Length: > 0 })
                        {
                            row.ConstantItem(96).AlignRight().AlignMiddle().MaxHeight(36).Image(headerLogo).FitArea();
                        }
                    });
                    col.Item().Height(3).Background(accentHex);
                    col.Item().Height(10);
                });

                page.Content().Column(col =>
                {
                    col.Spacing(14);

                    // 1. KPI Summary Table
                    col.Item().Text("Executive KPI Summary").FontFamily(titleFace).FontSize(12.5f).Bold().FontColor(primaryHex);
                    col.Item().Table(table =>
                    {
                        table.ColumnsDefinition(c =>
                        {
                            for (var i = 0; i < 6; i++) c.RelativeColumn();
                        });

                        var kpis = new (string Label, string Value)[]
                        {
                            ("Published Posts", FormatNum(input.Overview.PublishedPosts)),
                            ("Impressions", FormatNum(input.Overview.Impressions)),
                            ("Reach", FormatNum(input.Overview.Reach)),
                            ("Engagements", FormatNum(input.Overview.Engagements)),
                            ("Engagement Rate", FormatBps(input.Overview.WeightedEngagementRateBps)),
                            ("Clicks / Conv.", $"{FormatNum(input.Overview.Clicks)} / {FormatNum(input.Overview.Conversions)}"),
                        };

                        foreach (var (label, value) in kpis)
                        {
                            table.Cell().Border(1).BorderColor(borderHex).Background(lightBgHex).Padding(8).Column(cell =>
                            {
                                cell.Item().Text(label).FontSize(7.5f).FontColor(mutedHex);
                                cell.Item().PaddingTop(2).Text(value).FontFamily(titleFace).FontSize(12).Bold().FontColor(primaryHex);
                            });
                        }
                    });

                    // 2. Platform & Format Performance Table (explicitly flagging N < 5 cohorts)
                    col.Item().Text("Channel and Format Performance").FontFamily(titleFace).FontSize(12.5f).Bold().FontColor(primaryHex);
                    if (input.Formats.Formats.Count == 0)
                    {
                        col.Item().Border(1).BorderColor(borderHex).Padding(10)
                            .Text("No published posts recorded in this reporting window.").FontColor(mutedHex);
                    }
                    else
                    {
                        col.Item().Table(table =>
                        {
                            table.ColumnsDefinition(c =>
                            {
                                c.RelativeColumn(2.1f);
                                c.RelativeColumn(1.2f);
                                c.RelativeColumn(1.4f);
                                c.RelativeColumn(1.4f);
                                c.RelativeColumn(1.4f);
                                c.RelativeColumn(1.8f);
                            });

                            void HeaderCell(string label) =>
                                table.Cell().Background(primaryHex).Padding(6)
                                    .Text(label).FontFamily(titleFace).FontSize(8.5f).Bold().FontColor(Colors.White);

                            HeaderCell("Channel / Format");
                            HeaderCell("Posts (N)");
                            HeaderCell("Median ER");
                            HeaderCell("Total Reach");
                            HeaderCell("Clicks");
                            HeaderCell("Sample Confidence");

                            foreach (var cohort in input.Formats.Formats.Take(16))
                            {
                                var bg = cohort.InsufficientSample ? "#FFFBEB" : "#FFFFFF";
                                table.Cell().BorderBottom(1).BorderColor(borderHex).Background(bg).Padding(6)
                                    .Text($"{cohort.Platform} / {cohort.PostType}");
                                table.Cell().BorderBottom(1).BorderColor(borderHex).Background(bg).Padding(6)
                                    .Text(FormatNum(cohort.SampleSize));
                                table.Cell().BorderBottom(1).BorderColor(borderHex).Background(bg).Padding(6)
                                    .Text(FormatBps(cohort.MedianEngagementRateBps));
                                table.Cell().BorderBottom(1).BorderColor(borderHex).Background(bg).Padding(6)
                                    .Text(FormatNum(cohort.TotalReach));
                                table.Cell().BorderBottom(1).BorderColor(borderHex).Background(bg).Padding(6)
                                    .Text(FormatNum(cohort.TotalClicks));
                                table.Cell().BorderBottom(1).BorderColor(borderHex).Background(bg).Padding(6)
                                    .Text(cohort.InsufficientSample ? $"Low sample (N < {AnalyticsMath.MinSampleSize})" : "Qualifying (N >= 5)")
                                    .FontColor(cohort.InsufficientSample ? accentHex : "#1B5E20");
                            }
                        });
                    }

                    // 3. Top Repurposing Lineages
                    col.Item().Text("Top Repurposing Lineages").FontFamily(titleFace).FontSize(12.5f).Bold().FontColor(primaryHex);
                    if (input.Lineage.Assets.Count == 0)
                    {
                        col.Item().Border(1).BorderColor(borderHex).Padding(10)
                            .Text("No repurposing lineages published in this reporting window.").FontColor(mutedHex);
                    }
                    else
                    {
                        col.Item().Table(table =>
                        {
                            table.ColumnsDefinition(c =>
                            {
                                c.RelativeColumn(3.2f);
                                c.RelativeColumn(1.1f);
                                c.RelativeColumn(1.4f);
                                c.RelativeColumn(1.4f);
                                c.RelativeColumn(1.6f);
                            });

                            void HeaderCell(string label) =>
                                table.Cell().Background(primaryHex).Padding(6)
                                    .Text(label).FontFamily(titleFace).FontSize(8.5f).Bold().FontColor(Colors.White);

                            HeaderCell("Source Asset");
                            HeaderCell("Pieces");
                            HeaderCell("Combined Reach");
                            HeaderCell("Engagements");
                            HeaderCell("Best Format");

                            foreach (var asset in input.Lineage.Assets.Take(10))
                            {
                                table.Cell().BorderBottom(1).BorderColor(borderHex).Padding(6)
                                    .Text(asset.SourceTitle);
                                table.Cell().BorderBottom(1).BorderColor(borderHex).Padding(6)
                                    .Text(FormatNum(asset.DerivedPosts.Count));
                                table.Cell().BorderBottom(1).BorderColor(borderHex).Padding(6)
                                    .Text(FormatNum(asset.CombinedReach));
                                table.Cell().BorderBottom(1).BorderColor(borderHex).Padding(6)
                                    .Text(FormatNum(asset.CombinedEngagements));
                                table.Cell().BorderBottom(1).BorderColor(borderHex).Padding(6)
                                    .Text(asset.BestFormat ?? "Pending metrics");
                            }
                        });
                    }

                    // 4. Verified Strategy Recommendations
                    col.Item().Text("Verified Strategy Recommendations").FontFamily(titleFace).FontSize(12.5f).Bold().FontColor(primaryHex);
                    if (input.LatestStrategy is null)
                    {
                        col.Item().Border(1).BorderColor(borderHex).Padding(10)
                            .Text("No strategy report has been generated yet.").FontColor(mutedHex);
                    }
                    else if (input.LatestStrategy.Status != StrategyReportStatuses.Completed || input.LatestStrategy.Recommendations.Count == 0)
                    {
                        col.Item().Border(1).BorderColor(borderHex).Background("#FFFBEB").Padding(10)
                            .Text(input.LatestStrategy.StatusReason ?? $"Strategy report status: {input.LatestStrategy.Status}.");
                    }
                    else
                    {
                        foreach (var rec in input.LatestStrategy.Recommendations)
                        {
                            var deltaText = rec.SupportingMetricDeltaBps >= 0
                                ? $"+{rec.SupportingMetricDeltaBps / 100m:0.00}% vs workspace median"
                                : $"{rec.SupportingMetricDeltaBps / 100m:0.00}% vs workspace median";

                            col.Item().Border(1).BorderColor(borderHex).Background(lightBgHex).Padding(9).Column(card =>
                            {
                                card.Item().Row(r =>
                                {
                                    r.RelativeItem().Text(rec.Title).FontFamily(titleFace).FontSize(10.5f).Bold().FontColor(primaryHex);
                                    r.AutoItem().Text($"[{rec.Priority.ToUpperInvariant()}] {rec.SupportingCohortLabel} (N={rec.SampleSize}, {deltaText})")
                                        .FontSize(8f).FontColor(accentHex);
                                });
                                card.Item().PaddingTop(4).Text(rec.Action);
                                card.Item().PaddingTop(2).Text(rec.Rationale).FontSize(8.5f).FontColor(mutedHex);
                            });
                        }
                    }
                });

                page.Footer().BorderTop(1).BorderColor(borderHex).PaddingTop(6).Row(row =>
                {
                    row.RelativeItem().Text(footerText).FontSize(8f).FontColor(mutedHex);
                    row.AutoItem().Text(text =>
                    {
                        text.Span("Page ").FontSize(8f).FontColor(mutedHex);
                        text.CurrentPageNumber().FontSize(8f).FontColor(mutedHex);
                        text.Span(" of ").FontSize(8f).FontColor(mutedHex);
                        text.TotalPages().FontSize(8f).FontColor(mutedHex);
                    });
                });
            });
        });

        return doc.GeneratePdf();
    }

    public static string SafePdfFileName(string? title)
    {
        var sb = new StringBuilder();
        foreach (var ch in title ?? "")
        {
            if (char.IsLetterOrDigit(ch) || ch is ' ' or '-' or '_') sb.Append(ch);
        }
        var cleaned = string.Join('-', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (cleaned.Length > 80) cleaned = cleaned[..80];
        return (cleaned.Length == 0 ? "social-performance-report" : cleaned.ToLowerInvariant()) + ".pdf";
    }

    private static string SafeHex(string? candidate, string fallback) =>
        WcagContrast.TryParseHex(candidate ?? "", out _, out _, out _) ? candidate!.Trim().ToUpperInvariant() : fallback;

    private static string FormatNum(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string FormatBps(int? bps) =>
        bps.HasValue ? $"{bps.Value / 100m:0.00}%" : "N/A";
}

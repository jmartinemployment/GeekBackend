using GeekApplication.Models.Catering;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace GeekAPI.Services.Catering;

public sealed record CateringPdfDocument(
    string Kind,
    int Revision,
    string Heading,
    int GuestCount,
    string ServiceStyle,
    string Venue,
    string? DietaryNotes,
    DateTime KitchenReadyAt,
    DateTime DriverPickupAt,
    DateTime DeliverByAt,
    DateTime ServeEndAt,
    IReadOnlyList<CateringLine> Lines,
    int SubtotalCents,
    int AppliedCents,
    int BalanceDueCents,
    string? TaxNote,
    CateringProposalMoney? ProposalMoney = null,
    string? Terms = null);

/// <summary>The catering document of record. QuestPDF draws it. The browser does not.</summary>
public static class CateringPdf
{
    static CateringPdf()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    public static byte[] Render(CateringPdfDocument document)
    {
        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.Letter);
                page.Margin(36);
                page.DefaultTextStyle(style => style.FontSize(11));
                page.Header().Text($"{document.Heading} · revision {document.Revision}").SemiBold().FontSize(16);
                page.Content().Column(column =>
                {
                    column.Spacing(8);
                    column.Item().Text($"Kind {document.Kind}");
                    column.Item().Text($"{document.GuestCount} guests · {document.ServiceStyle}");
                    column.Item().Text(document.Venue);
                    column.Item().Text($"Kitchen ready {Stamp(document.KitchenReadyAt)}");
                    column.Item().Text($"Driver pickup {Stamp(document.DriverPickupAt)}");
                    column.Item().Text($"Deliver by {Stamp(document.DeliverByAt)}");
                    column.Item().Text($"Serve end {Stamp(document.ServeEndAt)}");
                    if (!string.IsNullOrWhiteSpace(document.DietaryNotes))
                        column.Item().Text(document.DietaryNotes);
                    if (document.ProposalMoney is { } money)
                    {
                        // 1.6: what the client accepts, from the snapshot frozen at Send.
                        foreach (var section in document.Lines.GroupBy(line => line.Section))
                        {
                            if (section.Key is { Length: > 0 } heading) column.Item().PaddingTop(6).Text(heading).SemiBold();
                            foreach (var line in section)
                            {
                                var optional = line.Status == CateringLineStatuses.Optional ? "Optional · " : "";
                                column.Item().Text($"{optional}{line.Name} · {line.Quantity} × {Money(line.UnitPriceCents)} · {Money(line.Quantity * line.UnitPriceCents)}");
                                if (!string.IsNullOrWhiteSpace(line.ClientNote)) column.Item().Text(line.ClientNote).Italic();
                            }
                        }
                        column.Item().Text($"Food {Money(money.SubtotalCents)}");
                        column.Item().Text($"Delivery {Money(money.DeliveryFeeCents)}");
                        column.Item().Text(money.TaxRatePpm is int ppm ? $"Tax {CateringBalances.FormatTaxPercent(ppm)} {Money(money.TaxCents)}" : "No tax");
                        column.Item().Text($"Total {Money(money.TotalCents)}").SemiBold();
                        column.Item().Text($"Per guest {Money(money.PerGuestCents)}");
                        if (!string.IsNullOrWhiteSpace(document.Terms))
                        {
                            column.Item().PaddingTop(12).Text("Terms and cancellation policy").SemiBold();
                            column.Item().Text(document.Terms);
                        }
                    }
                    else
                    {
                        foreach (var line in document.Lines)
                            column.Item().Text($"{line.Quantity} × {line.Name} · {Money(line.UnitPriceCents)}");
                    }
                    if (document.Kind == CateringDocumentKinds.Invoice)
                    {
                        column.Item().Text($"Subtotal {Money(document.SubtotalCents)}");
                        column.Item().Text($"Applied payments {Money(document.AppliedCents)}");
                        column.Item().Text($"Balance due {Money(document.BalanceDueCents)}");
                        if (!string.IsNullOrWhiteSpace(document.TaxNote))
                            column.Item().Text(document.TaxNote);
                    }
                });
            });
        }).GeneratePdf();
    }

    public static byte[] RenderLabels(
        int revision,
        string venue,
        DateTime deliverBy,
        string? dietaryNotes,
        IReadOnlyList<CateringKitchenTask> tasks)
    {
        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.Letter);
                page.Margin(36);
                page.DefaultTextStyle(style => style.FontSize(11));
                page.Header().Text($"Labels · revision {revision}").SemiBold().FontSize(16);
                page.Content().Column(column =>
                {
                    column.Spacing(8);
                    column.Item().Text(venue);
                    column.Item().Text($"Deliver by {Stamp(deliverBy)}");
                    if (!string.IsNullOrWhiteSpace(dietaryNotes))
                        column.Item().Text(dietaryNotes);
                    foreach (var task in tasks)
                        column.Item().Text($"{task.StationName} · {task.Quantity} {task.Unit} · {task.Name}");
                });
            });
        }).GeneratePdf();
    }

    private static string Stamp(DateTime value) => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'");

    private static string Money(int cents) => $"${cents / 100m:0.00}";
}

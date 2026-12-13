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
    /// <summary>The notes this paper prints, from <see cref="CateringEventNotes.ForPaper"/> (Sprint 2.5).</summary>
    IReadOnlyList<string> Notes,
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
    string? Terms = null,
    /// <summary>Sprint 6.3: on the acceptance copy, who accepted, when, from where, and the version and booking row version.</summary>
    CateringAcceptanceView? Acceptance = null);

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
                    foreach (var note in document.Notes)
                        column.Item().Text(note);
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
                                // Sprint 5.3: the picks under the line, "Sides: Arroz chaufa, Yuca frita".
                                foreach (var choice in line.Choices ?? []) column.Item().Text($"  {choice.Text}");
                                if (!string.IsNullOrWhiteSpace(line.ClientNote)) column.Item().Text(line.ClientNote).Italic();
                            }
                        }
                        column.Item().Text($"Food {Money(money.SubtotalCents)}");
                        column.Item().Text($"Delivery {Money(money.DeliveryFeeCents)}");
                        column.Item().Text(money.TaxCents > 0 ? $"Tax {Money(money.TaxCents)}" : "No tax");
                        column.Item().Text($"Total {Money(money.TotalCents)}").SemiBold();
                        column.Item().Text($"Per guest {Money(money.PerGuestCents)}");
                        if (!string.IsNullOrWhiteSpace(document.Terms))
                        {
                            column.Item().PaddingTop(12).Text("Terms and cancellation policy").SemiBold();
                            column.Item().Text(document.Terms);
                        }
                        if (document.Acceptance is { } accepted)
                        {
                            // Sprint 6.3 (settled 2026-12-13): the typed name and the box ticked for this version, stamped on the copy.
                            column.Item().PaddingTop(16).BorderTop(1).PaddingTop(8).Text("Acceptance").SemiBold();
                            column.Item().Text($"Accepted by {accepted.SignerName}, who typed their name and ticked \"{CateringProposalPage.Statement(accepted.VersionNumber)}\".");
                            column.Item().Text($"Accepted at {accepted.AcceptedAt.ToUniversalTime():yyyy-MM-dd HH:mm:ss} UTC");
                            column.Item().Text($"IP address {accepted.IpAddress ?? "not recorded"}");
                            column.Item().Text(accepted.ChosenByClient
                                ? $"Version accepted {accepted.VersionNumber}, with the client's choices recorded as version {accepted.AcceptedVersionNumber} ({accepted.AcceptedVersionId})"
                                : $"Version accepted {accepted.VersionNumber} ({accepted.AcceptedVersionId})");
                            column.Item().Text($"Booking row version {accepted.BookingRowVersion}");
                        }
                    }
                    else
                    {
                        var staffPaper = document.Kind != CateringDocumentKinds.Invoice;
                        foreach (var line in document.Lines)
                        {
                            var status = staffPaper && line.Status == CateringLineStatuses.Internal ? " · internal" : "";
                            column.Item().Text($"{line.Quantity} × {line.Name} · {Money(line.UnitPriceCents)}{status}");
                            foreach (var choice in line.Choices ?? [])
                                column.Item().Text(staffPaper && !choice.Complete ? $"  {choice.Text} ({choice.Progress})" : $"  {choice.Text}");
                            // A line's kitchen note prints on the kitchen sheet; its client note on the invoice (Sprint 2.4).
                            if (document.Kind == CateringDocumentKinds.BeoKitchen && !string.IsNullOrWhiteSpace(line.KitchenNote))
                                column.Item().Text($"  Kitchen: {line.KitchenNote}").Italic();
                            if (!staffPaper && !string.IsNullOrWhiteSpace(line.ClientNote))
                                column.Item().Text($"  {line.ClientNote}").Italic();
                        }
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
        IReadOnlyList<string> notes,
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
                    foreach (var note in notes)
                        column.Item().Text(note);
                    foreach (var task in tasks)
                        column.Item().Text($"{task.StationName} · {task.Quantity} {task.Unit} · {task.Name}");
                });
            });
        }).GeneratePdf();
    }

    private static string Stamp(DateTime value) => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'");

    private static string Money(int cents) => $"${cents / 100m:0.00}";
}

using System.Globalization;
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
    CateringAcceptanceView? Acceptance = null,
    /// <summary>Sprint 8: the location's time zone, so every time prints as the location's clock. Null prints UTC (older callers).</summary>
    TimeZoneInfo? Zone = null,
    /// <summary>Sprint 8.8: "Changed since revision 4: …" at the top of a kitchen or driver sheet.</summary>
    string? ChangeHeading = null,
    /// <summary>Sprint 8: who the job is for and the party room it holds, on the staff sheets.</summary>
    string? Client = null,
    string? RoomName = null,
    /// <summary>Sprint 9.4: "ALLERGENS 2 guests nut-free", in a red band under the heading.</summary>
    string? AllergenBand = null);

/// <summary>Sprint 8.5: a job's pack list.</summary>
public sealed record CateringPackPaper(
    int Revision,
    string Client,
    string Venue,
    string ServiceStyle,
    int GuestCount,
    DateTime DeliverByAt,
    TimeZoneInfo? Zone,
    IReadOnlyList<CateringPackLine> Lines);

/// <summary>A dish on buffet cards and dish labels (Sprint 8.6): the item, its picks, its allergens and dietary tags in words.</summary>
public sealed record CateringDish(string Name, int Quantity, IReadOnlyList<string> Picks, IReadOnlyList<string> Allergens, IReadOnlyList<string> DietaryTags);

/// <summary>Sprint 8.6: a job's buffet cards (<see cref="CateringDocumentKinds.BuffetCards"/>) or dish labels (<see cref="CateringDocumentKinds.DishLabels"/>).</summary>
public sealed record CateringDishPaper(
    string Kind,
    int Revision,
    string Client,
    DateTime DeliverByAt,
    TimeZoneInfo? Zone,
    IReadOnlyList<CateringDish> Dishes);

/// <summary>Sprint 8.7: the prep labels of one job, as one part of a day's PDF.</summary>
public sealed record CateringLabelPaper(
    int Revision,
    string Venue,
    DateTime DeliverByAt,
    IReadOnlyList<string> Notes,
    IReadOnlyList<CateringKitchenTask> Tasks,
    TimeZoneInfo? Zone);

/// <summary>The catering document of record. QuestPDF draws it. The browser does not.</summary>
public static class CateringPdf
{
    static CateringPdf()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    public static byte[] Render(CateringPdfDocument document) => Document.Create(container => Compose(container, document)).GeneratePdf();

    public static byte[] RenderPack(CateringPackPaper paper) => Document.Create(container => Compose(container, paper)).GeneratePdf();

    public static byte[] RenderDishes(CateringDishPaper paper) => Document.Create(container => Compose(container, paper)).GeneratePdf();

    public static byte[] RenderLabels(
        int revision,
        string venue,
        DateTime deliverBy,
        IReadOnlyList<string> notes,
        IReadOnlyList<CateringKitchenTask> tasks,
        TimeZoneInfo? zone = null) =>
        Document.Create(container => Compose(container, new CateringLabelPaper(revision, venue, deliverBy, notes, tasks, zone))).GeneratePdf();

    /// <summary>
    /// Sprint 8.7: one PDF of many papers, each starting on its own page: a day's kitchen sheets, or the selected jobs' pack lists.
    /// Each part is a <see cref="CateringPdfDocument"/>, <see cref="CateringPackPaper"/>, <see cref="CateringDishPaper"/> or
    /// <see cref="CateringLabelPaper"/>.
    /// </summary>
    public static byte[] RenderMany(IReadOnlyList<object> papers, string emptyHeading) => Document.Create(container =>
    {
        if (papers.Count == 0)
        {
            container.Page(page =>
            {
                Setup(page);
                page.Header().Text(emptyHeading).SemiBold().FontSize(16);
                page.Content().PaddingTop(8).Text("Nothing to print.");
            });
            return;
        }
        foreach (var paper in papers)
        {
            switch (paper)
            {
                case CateringPdfDocument d: Compose(container, d); break;
                case CateringPackPaper p: Compose(container, p); break;
                case CateringDishPaper p: Compose(container, p); break;
                case CateringLabelPaper p: Compose(container, p); break;
                default: throw new ArgumentException($"{paper.GetType().Name} is not a catering paper.", nameof(papers));
            }
        }
    }).GeneratePdf();

    /// <summary>
    /// Sprint 8.8: "Superseded by revision N" across the top of every page of a stored paper whose job has a later revision. The stored
    /// paper stays as it was printed; this copy carries the mark.
    /// </summary>
    public static byte[] MarkSuperseded(byte[] pdf, string mark)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"catering-paper-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var original = Path.Combine(folder, "paper.pdf");
            var stamp = Path.Combine(folder, "stamp.pdf");
            var marked = Path.Combine(folder, "marked.pdf");
            File.WriteAllBytes(original, pdf);
            Document.Create(container => container.Page(page =>
            {
                page.Size(PageSizes.Letter);
                page.Margin(10);
                page.Content().AlignTop().AlignRight().Background(Colors.White).Border(2).BorderColor(Colors.Red.Darken2)
                    .PaddingVertical(4).PaddingHorizontal(12).Text(mark).Bold().FontSize(14).FontColor(Colors.Red.Darken2);
            })).GeneratePdf(stamp);
            DocumentOperation.LoadFile(original)
                .OverlayFile(new DocumentOperation.LayerConfiguration { FilePath = stamp, RepeatSourcePages = "1" })
                .Save(marked);
            return File.ReadAllBytes(marked);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void Setup(PageDescriptor page)
    {
        page.Size(PageSizes.Letter);
        page.Margin(36);
        page.DefaultTextStyle(style => style.FontSize(11));
    }

    private static void Compose(IDocumentContainer container, CateringPdfDocument document)
    {
        container.Page(page =>
        {
            Setup(page);
            page.Header().Column(header =>
            {
                header.Item().Text(document.Client is { Length: > 0 } client
                    ? $"{document.Heading} · {client} · revision {document.Revision}"
                    : $"{document.Heading} · revision {document.Revision}").SemiBold().FontSize(16);
                // Sprint 8.8: the kitchen and the driver read what changed first.
                if (document.ChangeHeading is { Length: > 0 } changed)
                    header.Item().PaddingTop(4).Background(Colors.Yellow.Lighten3).Padding(6).Text(changed).SemiBold();
                if (document.AllergenBand is { Length: > 0 } band)
                    header.Item().PaddingTop(4).Background(Colors.Red.Darken2).Padding(6).Text(band).Bold().FontColor(Colors.White);
            });
            page.Content().PaddingTop(8).Column(column =>
            {
                column.Spacing(8);
                column.Item().Text($"{document.GuestCount} guests · {CateringServiceStyleWords.Of(document.ServiceStyle)}");
                column.Item().Text(document.Venue);
                if (document.RoomName is { Length: > 0 } room) column.Item().Text($"Room: {room}");
                column.Item().Text($"Kitchen ready {Clock(document.KitchenReadyAt, document.Zone)}");
                column.Item().Text($"Driver pickup {Clock(document.DriverPickupAt, document.Zone)}");
                column.Item().Text($"Deliver by {Clock(document.DeliverByAt, document.Zone)}");
                column.Item().Text($"Serve end {Clock(document.ServeEndAt, document.Zone)}");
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
    }

    private static void Compose(IDocumentContainer container, CateringPackPaper paper)
    {
        container.Page(page =>
        {
            Setup(page);
            page.Header().Text($"Pack list · {paper.Client} · revision {paper.Revision}").SemiBold().FontSize(16);
            page.Content().PaddingTop(8).Column(column =>
            {
                column.Spacing(6);
                column.Item().Text($"{paper.GuestCount} guests · {CateringServiceStyleWords.Of(paper.ServiceStyle)} · deliver by {Clock(paper.DeliverByAt, paper.Zone)}");
                column.Item().Text(paper.Venue);
                if (paper.Lines.Count == 0)
                {
                    column.Item().PaddingTop(8).Text("Nothing to pack: this service style has no pack defaults and the items name no equipment.");
                    return;
                }
                column.Item().PaddingTop(8).Table(table =>
                {
                    table.ColumnsDefinition(columns =>
                    {
                        columns.ConstantColumn(28);
                        columns.ConstantColumn(56);
                        columns.RelativeColumn(3);
                        columns.RelativeColumn(4);
                    });
                    table.Header(header =>
                    {
                        header.Cell().Text("Done").SemiBold();
                        header.Cell().Text("Count").SemiBold();
                        header.Cell().Text("What").SemiBold();
                        header.Cell().Text("For").SemiBold();
                    });
                    foreach (var line in paper.Lines)
                    {
                        table.Cell().BorderBottom(0.5f).PaddingVertical(4).Width(12).Height(12).Border(1);
                        table.Cell().BorderBottom(0.5f).PaddingVertical(4).Text(line.Quantity.ToString(CultureInfo.InvariantCulture));
                        table.Cell().BorderBottom(0.5f).PaddingVertical(4).Text(line.Name);
                        table.Cell().BorderBottom(0.5f).PaddingVertical(4).Text(string.Join(", ", line.For));
                    }
                });
            });
        });
    }

    private static void Compose(IDocumentContainer container, CateringDishPaper paper)
    {
        var cards = paper.Kind == CateringDocumentKinds.BuffetCards;
        container.Page(page =>
        {
            Setup(page);
            page.Header().Text($"{(cards ? "Buffet cards" : "Dish labels")} · {paper.Client} · revision {paper.Revision}").SemiBold().FontSize(12);
            page.Content().PaddingTop(8).Column(column =>
            {
                if (paper.Dishes.Count == 0)
                {
                    column.Item().Text("No dishes on this job.");
                    return;
                }
                if (cards)
                {
                    // One card per dish, two to a page, each big enough to read from across a buffet table.
                    for (var i = 0; i < paper.Dishes.Count; i++)
                    {
                        if (i > 0 && i % 2 == 0) column.Item().PageBreak();
                        var dish = paper.Dishes[i];
                        column.Item().PaddingBottom(18).Height(310).Border(1).Padding(24).AlignMiddle().Column(card =>
                        {
                            card.Spacing(10);
                            card.Item().AlignCenter().Text(dish.Name).Bold().FontSize(30);
                            foreach (var pick in dish.Picks) card.Item().AlignCenter().Text(pick).FontSize(16);
                            if (dish.DietaryTags.Count > 0) card.Item().AlignCenter().Text(string.Join(" · ", dish.DietaryTags)).FontSize(16).SemiBold();
                            card.Item().AlignCenter().Text(dish.Allergens.Count > 0 ? $"Contains: {string.Join(", ", dish.Allergens)}" : "No listed allergens")
                                .FontSize(15);
                        });
                    }
                    return;
                }
                column.Item().Table(table =>
                {
                    table.ColumnsDefinition(columns =>
                    {
                        columns.RelativeColumn();
                        columns.RelativeColumn();
                    });
                    foreach (var dish in paper.Dishes)
                    {
                        table.Cell().Padding(4).Border(1).Padding(8).Column(label =>
                        {
                            label.Spacing(3);
                            label.Item().Text($"{dish.Quantity} × {dish.Name}").Bold().FontSize(13);
                            foreach (var pick in dish.Picks) label.Item().Text(pick).FontSize(10);
                            label.Item().Text(dish.Allergens.Count > 0 ? $"Allergens: {string.Join(", ", dish.Allergens)}" : "Allergens: none listed").FontSize(10).SemiBold();
                            if (dish.DietaryTags.Count > 0) label.Item().Text(string.Join(" · ", dish.DietaryTags)).FontSize(10);
                            label.Item().Text($"{paper.Client} · deliver by {Clock(paper.DeliverByAt, paper.Zone)}").FontSize(9);
                        });
                    }
                });
            });
        });
    }

    private static void Compose(IDocumentContainer container, CateringLabelPaper paper)
    {
        container.Page(page =>
        {
            Setup(page);
            page.Header().Text($"Labels · revision {paper.Revision}").SemiBold().FontSize(16);
            page.Content().Column(column =>
            {
                column.Spacing(8);
                column.Item().Text(paper.Venue);
                column.Item().Text($"Deliver by {Clock(paper.DeliverByAt, paper.Zone)}");
                foreach (var note in paper.Notes)
                    column.Item().Text(note);
                foreach (var task in paper.Tasks)
                    column.Item().Text($"{task.StationName} · {task.Quantity} {task.Unit} · {task.Name}");
            });
        });
    }

    /// <summary>"Fri Dec 18 11:30 am" in the location's time; UTC only for a paper with no zone.</summary>
    public static string Clock(DateTime value, TimeZoneInfo? zone)
    {
        var utc = value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        if (zone is null) return utc.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
        return $"{local.ToString("ddd MMM d", CultureInfo.InvariantCulture)} {CateringSlots.Clock(TimeOnly.FromDateTime(local))}";
    }

    private static string Money(int cents) => $"${cents / 100m:0.00}";
}

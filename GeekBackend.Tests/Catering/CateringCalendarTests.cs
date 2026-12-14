using GeekAPI.Services.Catering;
using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// Sprint 8: the calendar's days, holds and local dates; blocked days that close online ordering or only warn staff; party rooms that
/// cannot be double-booked without a reason naming the other job; pack lists from the style's defaults and each item's equipment; buffet
/// cards and dish labels; one PDF for a day; and the change list and "superseded" mark on revised papers.
/// </summary>
public class CateringCalendarTests
{
    private static readonly TimeZoneInfo Miami = CateringTime.Zone("America/New_York");

    // ---- the rules ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void An_8_pm_Miami_job_on_Dec_18_is_on_Dec_18()
    {
        var at = new DateTime(2026, 12, 19, 1, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new DateOnly(2026, 12, 18), CateringTime.LocalDate(at, Miami));
        Assert.Equal("Fri Dec 18 8:00 pm", CateringPdf.Clock(at, Miami));
    }

    [Fact]
    public void The_calendar_needs_a_location_and_at_most_six_weeks()
    {
        var day = new DateOnly(2026, 12, 14);
        Assert.Equal("Choose a location.", CateringCalendarRange.Check(Guid.Empty, day, day));
        Assert.Equal("The calendar ends before it starts.", CateringCalendarRange.Check(Guid.NewGuid(), day, day.AddDays(-1)));
        Assert.Equal("The calendar shows at most 42 days.", CateringCalendarRange.Check(Guid.NewGuid(), day, day.AddDays(42)));
        Assert.Null(CateringCalendarRange.Check(Guid.NewGuid(), day, day.AddDays(41)));
        Assert.True(CateringCalendarRange.Holds(CateringQuoteStages.Sent));
        Assert.False(CateringCalendarRange.Holds(CateringQuoteStages.Lost));
        Assert.False(CateringCalendarRange.Holds(CateringQuoteStages.Confirmed));
    }

    [Fact]
    public void A_blocked_day_closes_the_storefront_only_when_it_says_so_and_always_warns_staff()
    {
        var day = new DateOnly(2026, 12, 25);
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var closing = new CateringOrderingSettings(BlockedDays: [new CateringBlockedDay(day, "Christmas Day")]);
        var staffOnly = new CateringOrderingSettings(BlockedDays: [new CateringBlockedDay(day, "Staff party", CloseOnline: false)]);
        Assert.Equal("Closed: Christmas Day", CateringSlots.For(Guid.NewGuid(), closing, day, Miami, now, false, []).Closed);
        Assert.Null(CateringSlots.For(Guid.NewGuid(), staffOnly, day, Miami, now, false, []).Closed);

        var capacity = new CateringCapacity(Guid.NewGuid(), day, 0, null, 0, null, null, "Staff party");
        var warnings = CateringOrderWarnings.For(now, new DateTime(2026, 12, 25, 17, 0, 0, DateTimeKind.Utc), [], capacity, 10,
            CateringServiceStyles.Pickup, false, 0, null);
        Assert.Contains(warnings, w => w.Code == CateringOrderWarnings.BlockedDay && w.Message == "A blocked day (Closed: Staff party).");
    }

    [Fact]
    public void A_room_clash_names_the_other_job_and_its_time()
    {
        var patio = new CateringRoom(Guid.NewGuid(), Guid.NewGuid(), "Patio", 40, true);
        var start = new DateTime(2026, 12, 18, 23, 0, 0, DateTimeKind.Utc);
        var others = new[]
        {
            new CateringRoomUse(Guid.NewGuid(), "Rivera birthday", start.AddHours(-1), start.AddHours(2), Held: true),
            new CateringRoomUse(Guid.NewGuid(), "Acme Corp", start.AddHours(1), start.AddHours(4), Held: false),
        };
        var warnings = CateringRooms.Warnings(patio, 55, start, start.AddHours(3), others, Miami);
        Assert.Equal(2, warnings.Count);
        Assert.Equal("Patio is taken by Acme Corp, Fri Dec 18 7:00 pm to 10:00 pm.", warnings[0].Message);
        Assert.Equal("Patio seats 40; this job has 55 guests.", warnings[1].Message);
        Assert.Empty(CateringRooms.Warnings(patio, 40, start.AddHours(4), start.AddHours(6), others, Miami));
        Assert.Equal((start, start.AddHours(1)), CateringRooms.Window(start, start));
        Assert.True(CateringRooms.OnlyHolds(CateringJobStatuses.Draft, false, null));
        Assert.False(CateringRooms.OnlyHolds(CateringJobStatuses.Confirmed, false, null));
        Assert.Equal("A room seats from 1 to 10000 guests.", CateringRooms.Check(new SaveCateringRoomCommand(Guid.NewGuid(), "Patio", 0)));
        Assert.Equal("A room needs a name.", CateringRooms.Check(new SaveCateringRoomCommand(Guid.NewGuid(), " ", 10)));
    }

    [Fact]
    public void A_buffet_pack_list_has_the_buffet_defaults_and_each_items_equipment_scaled()
    {
        var tray = new CateringLine(Guid.NewGuid(), Guid.NewGuid(), "Lomo saltado", "fixed", null, 5, 9000);
        var internalLine = new CateringLine(Guid.NewGuid(), Guid.NewGuid(), "Staff meal", "fixed", null, 1, 0, Status: CateringLineStatuses.Optional);
        IReadOnlyList<CateringEquipment> trayGear = [new("Chafing dish", 1, 2), new("Tongs", 1, 1)];
        var list = CateringPackList.For(CateringServiceStyles.Buffet, 40, [(tray, trayGear), (internalLine, trayGear)], CateringPackList.Default);
        var chafers = list.Single(l => l.Name == "Chafing dish");
        Assert.Equal(2 + 3, chafers.Quantity);
        Assert.Equal(["Buffet", "Lomo saltado"], chafers.For);
        Assert.Equal(4, list.Single(l => l.Name == "Sterno").Quantity);
        Assert.Equal(5, list.Single(l => l.Name == "Tongs").Quantity);
        Assert.Equal(80, list.Single(l => l.Name == "Napkins").Quantity);
        Assert.Empty(CateringPackList.For(CateringServiceStyles.Pickup, 40, [], CateringPackList.Default));
    }

    [Fact]
    public void Pack_defaults_never_saved_are_the_defaults_and_a_cleared_style_stays_cleared()
    {
        Assert.Same(CateringPackList.Default, CateringPackList.DefaultsFromJson("{}"));
        var cleared = new CateringPackDefaults(new Dictionary<string, IReadOnlyList<CateringPackDefault>> { [CateringServiceStyles.Buffet] = [] });
        var read = CateringPackList.DefaultsFromJson(CateringPackList.DefaultsToJson(cleared));
        Assert.Empty(read.Styles[CateringServiceStyles.Buffet]);
        Assert.Empty(read.Styles[CateringServiceStyles.DropOff]);
        Assert.Equal("Each thing to pack needs a name.", CateringPackList.CheckEquipment([new(" ", 1, 1)]));
        Assert.Equal("Tongs: the count is from 1 to 1000.", CateringPackList.CheckEquipment([new("Tongs", 0, 1)]));
        Assert.Equal("That service style is unknown.", CateringPackList.CheckDefaults(new(new Dictionary<string, IReadOnlyList<CateringPackDefault>> { ["picnic"] = [] })));
    }

    [Fact]
    public void A_revision_5_kitchen_sheet_opens_with_what_changed_since_revision_4()
    {
        IReadOnlyList<CateringFieldChange> changes =
        [
            new("guestCount", "Guest count", "40", "55"),
            new(CateringFieldChanges.Override, "Continued anyway", "Over the cap.", "Client asked"),
            new("internalNote", "Internal note", null, "x"),
        ];
        Assert.Equal("Changed since revision 4: Guest count 40 → 55.", CateringPaperChanges.Heading(5, changes));
        Assert.Null(CateringPaperChanges.Heading(1, changes));
        Assert.Null(CateringPaperChanges.Heading(3, [new("internalNote", "Internal note", null, "x")]));
        Assert.Equal("Superseded by revision 6", CateringPaperChanges.Superseded(5, 6));
        Assert.Null(CateringPaperChanges.Superseded(6, 6));
    }

    [Fact]
    public void Buffet_cards_come_only_where_dishes_stand_on_a_table()
    {
        Assert.Contains(CateringDocumentKinds.BuffetCards, CateringDocumentKinds.ForJob(CateringServiceStyles.Buffet));
        Assert.Contains(CateringDocumentKinds.PackList, CateringDocumentKinds.ForJob(CateringServiceStyles.DropOff));
        Assert.DoesNotContain(CateringDocumentKinds.BuffetCards, CateringDocumentKinds.ForJob(CateringServiceStyles.DropOff));
        Assert.True(CateringDocumentKinds.IsStaff(CateringDocumentKinds.DishLabels));
        Assert.False(CateringDocumentKinds.IsStaff(CateringDocumentKinds.Invoice));
    }

    // ---- the papers -----------------------------------------------------------------------------------------------------------------

    private static readonly DateTime Friday = new(2026, 12, 18, 16, 30, 0, DateTimeKind.Utc);

    private static CateringPdfDocument Kitchen(int revision, string? changed) => new(
        CateringDocumentKinds.BeoKitchen, revision, "Kitchen", 55, CateringServiceStyles.Buffet, "1200 Brickell Ave", [],
        Friday.AddHours(-1), Friday.AddMinutes(-30), Friday, Friday.AddHours(2),
        [new CateringLine(Guid.NewGuid(), Guid.NewGuid(), "Lomo saltado", "fixed", null, 5, 9000)], 0, 0, 0, null,
        Zone: Miami, ChangeHeading: changed, Client: "Acme Corp");

    private static bool IsPdf(byte[] bytes) => System.Text.Encoding.ASCII.GetString(bytes[..5]) == "%PDF-";

    [Fact]
    public void A_day_prints_as_one_pdf_with_every_jobs_paper()
    {
        var dish = new CateringDish("Lomo saltado", 5, ["Sides: Arroz chaufa"], ["Soybeans", "Wheat"], ["Gluten-free"]);
        var papers = new object[]
        {
            Kitchen(5, "Changed since revision 4: Guest count 40 → 55."),
            Kitchen(1, null),
            new CateringPackPaper(1, "Acme Corp", "Hall", CateringServiceStyles.Buffet, 40, Friday, Miami,
                CateringPackList.For(CateringServiceStyles.Buffet, 40, [], CateringPackList.Default)),
            new CateringDishPaper(CateringDocumentKinds.BuffetCards, 1, "Acme Corp", Friday, Miami, [dish, dish, dish]),
            new CateringDishPaper(CateringDocumentKinds.DishLabels, 1, "Acme Corp", Friday, Miami, [dish]),
            new CateringLabelPaper(1, "Hall", Friday, [], [new CateringKitchenTask("Cold", 1, "Salsa", 2m, "qt", true)], Miami),
        };
        Assert.True(IsPdf(CateringPdf.RenderMany(papers, "Kitchen sheet · Fri Dec 18")));
        Assert.True(IsPdf(CateringPdf.RenderMany([], "Kitchen sheet · Fri Dec 18")));
        Assert.Throws<ArgumentException>(() => CateringPdf.RenderMany(["not a paper"], "x"));
    }

    [Fact]
    public void An_older_revisions_paper_downloads_marked_superseded()
    {
        var original = CateringPdf.Render(Kitchen(4, null));
        var marked = CateringPdf.MarkSuperseded(original, "Superseded by revision 5");
        Assert.True(IsPdf(marked));
        Assert.NotEqual(original, marked);
    }

    // ---- the repository, in memory --------------------------------------------------------------------------------------------------

    private sealed record World(CateringDbContext Db, CateringJobRepository Jobs, Guid Location);

    private static World Seeded()
    {
        var business = Guid.NewGuid();
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            CateringTenant.For(business));
        db.Businesses.Add(new CateringBusinessRow { Id = business, Name = "Sabor", Slug = "sabor" });
        var location = new CateringLocationRow
        {
            Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York", DailyGuestCap = 250, DailyJobCap = 12,
            Ordering = """{"blockedDays":[{"date":"2026-12-19","reason":"Holiday party","closeOnline":true}]}""",
        };
        db.Locations.Add(location);
        db.SaveChanges();
        return new(db, new CateringJobRepository(db), location.Id);
    }

    private static Guid Job(World w, string venue, DateTime deliverBy, int guests = 30, string style = CateringServiceStyles.PartyRoom,
        string status = CateringJobStatuses.Confirmed)
    {
        var row = new CateringFulfillmentRow
        {
            Id = Guid.NewGuid(), LocationId = w.Location, Channel = CateringChannels.Phone, ServiceStyle = style, GuestCount = guests, Venue = venue,
            KitchenReadyAt = deliverBy.AddHours(-1), DriverPickupAt = deliverBy.AddMinutes(-30), DeliverByAt = deliverBy, ServeEndAt = deliverBy.AddHours(3),
            Status = status, Revision = 1, CreatedAt = DateTime.UtcNow,
        };
        w.Db.Fulfillments.Add(row);
        w.Db.SaveChanges();
        return row.Id;
    }

    [Fact]
    public async Task Two_party_room_jobs_cannot_hold_the_same_room_at_once_without_a_warning_naming_the_other_job()
    {
        var w = Seeded();
        var patio = (await w.Jobs.SaveRoomAsync(null, new SaveCateringRoomCommand(w.Location, "Patio", 40))).Value!;
        Assert.False((await w.Jobs.SaveRoomAsync(null, new SaveCateringRoomCommand(w.Location, "patio ", 20))).IsSuccess);
        var friday = new DateTime(2026, 12, 18, 23, 0, 0, DateTimeKind.Utc);
        var first = Job(w, "Rivera birthday", friday);
        var second = Job(w, "Acme holiday lunch", friday.AddHours(1));

        var held = await w.Jobs.SetJobRoomAsync(first, (await w.Jobs.GetJobAsync(first)).Value!.Version, new SetCateringJobRoomCommand(patio.Id));
        Assert.True(held.IsSuccess, held.Error);
        Assert.Equal("Patio", held.Job!.RoomName);
        Assert.Equal(2, held.Job.Revision);

        var choices = (await w.Jobs.RoomChoicesAsync(second)).Value!;
        Assert.Equal(CateringRooms.Taken, choices.Single().State);
        Assert.Equal("Rivera birthday", choices.Single().OtherJob);

        var version = (await w.Jobs.GetJobAsync(second)).Value!.Version;
        var refused = await w.Jobs.SetJobRoomAsync(second, version, new SetCateringJobRoomCommand(patio.Id));
        Assert.False(refused.IsSuccess);
        Assert.Contains("Patio is taken by Rivera birthday, Fri Dec 18 6:00 pm to 9:00 pm.", refused.Error, StringComparison.Ordinal);

        var continued = await w.Jobs.SetJobRoomAsync(second, version, new SetCateringJobRoomCommand(patio.Id, "Client agreed to share"));
        Assert.True(continued.IsSuccess, continued.Error);
        var history = (await w.Jobs.HistoryAsync(second)).Value!;
        Assert.Contains(history[0].Changes, c => c.Field == CateringFieldChanges.Override && c.To == "Client agreed to share");

        // Not a party room: no room.
        var dropOff = Job(w, "Office", friday, style: CateringServiceStyles.DropOff);
        Assert.False((await w.Jobs.SetJobRoomAsync(dropOff, (await w.Jobs.GetJobAsync(dropOff)).Value!.Version, new SetCateringJobRoomCommand(patio.Id))).IsSuccess);
    }

    [Fact]
    public async Task The_calendar_counts_each_local_day_and_never_counts_a_cancelled_job()
    {
        var w = Seeded();
        Job(w, "Late dinner", new DateTime(2026, 12, 19, 1, 0, 0, DateTimeKind.Utc), guests: 40, style: CateringServiceStyles.DropOff);
        Job(w, "Cancelled lunch", new DateTime(2026, 12, 18, 17, 0, 0, DateTimeKind.Utc), guests: 99, style: CateringServiceStyles.DropOff,
            status: CateringJobStatuses.Cancelled);
        var calendar = (await w.Jobs.CalendarAsync(w.Location, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20))).Value!;
        Assert.Equal(7, calendar.Days.Count);
        var friday = calendar.Days.Single(d => d.Date == new DateOnly(2026, 12, 18));
        Assert.Equal(1, friday.Jobs);
        Assert.Equal(40, friday.Guests);
        Assert.Equal(250, friday.GuestCap);
        Assert.Equal(2, calendar.Jobs.Count);
        var saturday = calendar.Days.Single(d => d.Date == new DateOnly(2026, 12, 19));
        Assert.Equal("Holiday party", saturday.BlockedReason);
        Assert.True(saturday.BlockedCloseOnline);
        Assert.False((await w.Jobs.CalendarAsync(w.Location, new DateOnly(2026, 12, 1), new DateOnly(2027, 1, 31))).IsSuccess);
    }

    [Fact]
    public async Task Pack_defaults_and_equipment_save_and_reach_the_papers()
    {
        var w = Seeded();
        var item = new CateringItemRow { Id = Guid.NewGuid(), LocationId = w.Location, Name = "Lomo tray", PricingMode = "fixed", UnitPriceCents = 9000, Allergens = ["soybeans"] };
        w.Db.Items.Add(item);
        w.Db.SaveChanges();
        var saved = await w.Jobs.SaveItemEquipmentAsync(item.Id, new SaveCateringEquipmentCommand([new("Tongs", 1, 1)]));
        Assert.True(saved.IsSuccess, saved.Error);
        Assert.False((await w.Jobs.SaveItemEquipmentAsync(item.Id, new SaveCateringEquipmentCommand(null))).IsSuccess);

        var buffet = (await w.Jobs.PackDefaultsAsync()).Value!.Styles[CateringServiceStyles.Buffet];
        Assert.Contains(buffet, d => d.Name == "Chafing dish");
        var cleared = await w.Jobs.UpdatePackDefaultsAsync(new(new Dictionary<string, IReadOnlyList<CateringPackDefault>>
        {
            [CateringServiceStyles.Buffet] = [new("Chafing dish", 1, 20)],
        }));
        Assert.True(cleared.IsSuccess, cleared.Error);
        Assert.Empty(cleared.Value!.Styles[CateringServiceStyles.DropOff]);

        var job = Job(w, "Hall", Friday, style: CateringServiceStyles.Buffet);
        w.Db.FulfillmentLines.Add(new CateringFulfillmentLineRow
        {
            Id = Guid.NewGuid(), FulfillmentId = job, CateringItemId = item.Id, Name = item.Name, PricingMode = "fixed", Quantity = 3, UnitPriceCents = 9000,
            Status = CateringLineStatuses.Included,
        });
        w.Db.SaveChanges();
        var facts = (await w.Jobs.PaperFactsAsync(job)).Value!;
        Assert.Equal("America/New_York", facts.TimeZone);
        Assert.Equal(["Soybeans"], facts.Items.Single().Allergens.Select(CateringPaperWords.Allergen));
        Assert.Equal("Tongs", facts.Items.Single().Equipment.Single().Name);
    }
}

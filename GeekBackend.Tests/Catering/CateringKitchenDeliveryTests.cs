using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// Sprint 9: "Changed since printed" until the kitchen sheet is reprinted, prep checks that a revision clears only where it changed a
/// quantity, the station view's totals, the allergen band, drivers and the order of their stops, On my way and Arrived at the phone's
/// time, a delivery proof with a photo and temperatures recorded at the time it happened, and Today's kitchen and drive rows.
/// </summary>
public class CateringKitchenDeliveryTests
{
    // ---- the rules ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_allergen_band_names_each_need_in_words()
    {
        Assert.Equal("ALLERGENS 2 guests nut-free · 1 guest gluten-free",
            CateringKitchenWords.AllergenBand([new(2, "nut-free", "tree_nuts"), new(1, "gluten-free")]));
        Assert.Null(CateringKitchenWords.AllergenBand([]));
    }

    [Fact]
    public void Changed_since_printed_lists_every_change_after_the_printed_revision()
    {
        var item = Guid.NewGuid();
        CateringRevisionEntry Rev(int n, params CateringFieldChange[] changes) => new(n, "", DateTime.UtcNow, null, null, changes);
        var revisions = new[]
        {
            Rev(4, new CateringFieldChange("venue", "Venue", "A", "B")),
            Rev(5, new CateringFieldChange("guestCount", "Guest count", "40", "55")),
            Rev(6, new CateringFieldChange($"{CateringFieldChanges.LinePrefix}{item}", "Lomo Saltado tray", null, "1"),
                new CateringFieldChange("internalNote", "Internal note", null, "x")),
        };
        Assert.Equal("Changed since printed: Guest count 40 → 55; Lomo Saltado tray added (1)", CateringKitchenWords.ChangedSincePrinted(4, revisions));
        Assert.Null(CateringKitchenWords.ChangedSincePrinted(6, revisions));
        Assert.Null(CateringKitchenWords.ChangedSincePrinted(null, revisions));
    }

    [Fact]
    public void A_check_stays_when_its_quantity_stays_and_reads_changed_when_it_moves()
    {
        Assert.Equal(CateringPrepChecks.Checked, CateringPrepChecks.StateOf(18m, 18m));
        Assert.Equal(CateringPrepChecks.Changed, CateringPrepChecks.StateOf(24m, 18m));
        Assert.Null(CateringPrepChecks.StateOf(18m, null));
        var item = Guid.NewGuid();
        Assert.Equal($"{item:N}/Beef", CateringPrepChecks.KeyOf(item, "Beef"));
    }

    [Fact]
    public void A_stop_step_takes_the_phones_time_unlocks_in_order_and_refuses_an_unbelievable_clock()
    {
        var now = new DateTime(2026, 12, 18, 16, 0, 0, DateTimeKind.Utc);
        Assert.Null(CateringStopSteps.Happened(now.AddHours(-3), now, out var earlier));
        Assert.Equal(now.AddHours(-3), earlier);
        Assert.NotNull(CateringStopSteps.Happened(now.AddHours(1), now, out _));
        Assert.NotNull(CateringStopSteps.Happened(now.AddDays(-8), now, out _));
        Assert.Equal("Tap On my way before Arrived.", CateringStopSteps.Refusal(CateringStopSteps.Arrived, CateringJobStatuses.OutForDelivery, CateringServiceStyles.DropOff, null));
        Assert.NotNull(CateringStopSteps.Refusal(CateringStopSteps.OnMyWay, CateringJobStatuses.InProduction, CateringServiceStyles.DropOff, null));
        Assert.Null(CateringStopSteps.Refusal(CateringStopSteps.OnMyWay, CateringJobStatuses.OutForDelivery, CateringServiceStyles.DropOff, null));
    }

    [Fact]
    public void Unsafe_food_temperatures_need_a_note()
    {
        Assert.Null(CateringFoodSafety.Refusal(38m, 150m, null));
        Assert.NotNull(CateringFoodSafety.Refusal(45m, 150m, null));
        Assert.NotNull(CateringFoodSafety.Refusal(38m, 120m, " "));
        Assert.Null(CateringFoodSafety.Refusal(45m, 150m, "Reheated and served at once."));
        Assert.Null(CateringFoodSafety.Refusal(null, null, null));
    }

    // ---- the repository, in memory --------------------------------------------------------------------------------------------------

    private sealed class NoScheduler : ICateringScheduler
    {
        public Task ScheduleAsync(string kind, object payload, DateTimeOffset runAt, string? dedupeKey, CancellationToken ct) => Task.CompletedTask;
        public Task CancelAsync(string kind, string dedupeKey, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed record World(CateringDbContext Db, CateringProductionRepository Production, CateringJobRepository Jobs, Guid Business, Guid Location,
        Guid Beef, Guid Causa);

    private static World Seeded()
    {
        var business = Guid.NewGuid();
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            CateringTenant.For(business));
        db.Businesses.Add(new CateringBusinessRow { Id = business, Name = "Sabor", Slug = "sabor" });
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York" };
        var beef = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Lomo saltado tray", PricingMode = "fixed", UnitPriceCents = 9000 };
        var causa = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Causa tray", PricingMode = "fixed", UnitPriceCents = 6000 };
        db.Locations.Add(location);
        db.Items.AddRange(beef, causa);
        var grill = new CateringStationRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Grill", SortOrder = 1 };
        db.Stations.Add(grill);
        var recipe = new CateringRecipeRow { Id = Guid.NewGuid(), LocationId = location.Id, CateringItemId = beef.Id, Name = "Lomo saltado" };
        db.Recipes.Add(recipe);
        db.PrepItems.Add(new CateringPrepItemRow { Id = Guid.NewGuid(), RecipeId = recipe.Id, StationId = grill.Id, Name = "Lomo saltado beef", QuantityPerUnit = 3.6m, Unit = "lb" });
        db.People.Add(new CateringPersonRow { UserId = "user-luis", Name = "Luis", LastSeenAt = DateTime.UtcNow });
        db.SaveChanges();
        return new(db, new CateringProductionRepository(db, TimeProvider.System, new NoScheduler()), new CateringJobRepository(db), business, location.Id, beef.Id, causa.Id);
    }

    private static readonly DateTime Soon = DateTime.UtcNow.AddHours(6);

    private static Guid Job(World w, string venue, DateTime deliverBy, int beef = 5, int causa = 4, string status = CateringJobStatuses.Confirmed,
        string style = CateringServiceStyles.DropOff)
    {
        var job = new CateringFulfillmentRow
        {
            Id = Guid.NewGuid(), LocationId = w.Location, Channel = CateringChannels.Phone, ServiceStyle = style, GuestCount = 55, Venue = venue,
            KitchenReadyAt = deliverBy.AddHours(-1), DriverPickupAt = deliverBy.AddMinutes(-30), DeliverByAt = deliverBy, ServeEndAt = deliverBy.AddHours(2),
            Status = status, Revision = 1, CreatedAt = DateTime.UtcNow,
            DietaryNeeds = """[{"guests":2,"need":"nut-free","allergen":"tree_nuts"}]""",
        };
        w.Db.Fulfillments.Add(job);
        w.Db.FulfillmentLines.AddRange(
            new CateringFulfillmentLineRow { Id = Guid.NewGuid(), FulfillmentId = job.Id, CateringItemId = w.Beef, Name = "Lomo saltado tray", PricingMode = "fixed", Quantity = beef, UnitPriceCents = 9000, SortOrder = 0 },
            new CateringFulfillmentLineRow { Id = Guid.NewGuid(), FulfillmentId = job.Id, CateringItemId = w.Causa, Name = "Causa tray", PricingMode = "fixed", Quantity = causa, UnitPriceCents = 6000, SortOrder = 1 });
        w.Db.SaveChanges();
        return job.Id;
    }

    /// <summary>A revision that changes one line's quantity, as a job save would record it.</summary>
    private static void Revise(World w, Guid jobId, Guid itemId, int quantity)
    {
        var job = w.Db.Fulfillments.Single(x => x.Id == jobId);
        var line = w.Db.FulfillmentLines.Single(x => x.FulfillmentId == jobId && x.CateringItemId == itemId);
        var was = line.Quantity;
        line.Quantity = quantity;
        job.Revision += 1;
        w.Db.FulfillmentRevisions.Add(new CateringFulfillmentRevisionRow
        {
            Id = Guid.NewGuid(), FulfillmentId = jobId, Revision = job.Revision, Summary = "", CreatedAt = DateTime.UtcNow,
            Changes = CateringFieldChanges.ToJson([new CateringFieldChange($"{CateringFieldChanges.LinePrefix}{itemId}", line.Name, $"{was}", $"{quantity}")]),
        });
        w.Db.SaveChanges();
        w.Db.ChangeTracker.Clear();
    }

    private static DateOnly LocalDay(DateTime utc) => CateringTime.LocalDate(utc, CateringTime.Zone("America/New_York"));

    [Fact]
    public async Task A_revision_that_changes_one_item_clears_only_that_items_check()
    {
        var w = Seeded();
        var job = Job(w, "Acme", Soon);
        var beefKey = CateringPrepChecks.KeyOf(w.Beef, "Lomo saltado beef");
        var causaKey = CateringPrepChecks.KeyOf(w.Causa, null);
        Assert.True((await w.Production.CheckPrepAsync(job, new(beefKey, true, "user-ana"))).IsSuccess);
        Assert.True((await w.Production.CheckPrepAsync(job, new(causaKey, true, "user-ana"))).IsSuccess);
        Assert.False((await w.Production.CheckPrepAsync(job, new("nothing", true))).IsSuccess);

        Revise(w, job, w.Causa, 6);
        var stop = (await w.Production.KitchenDayAsync(LocalDay(Soon.AddHours(-1)))).Value!.Single();
        Assert.Equal(CateringPrepChecks.Checked, stop.Checks!.Single(c => c.Key == beefKey).State);
        Assert.Equal(CateringPrepChecks.Changed, stop.Checks!.Single(c => c.Key == causaKey).State);
        Assert.Equal(18m, stop.Tasks.Single(t => t.Key == beefKey).Quantity);
        Assert.Equal("ALLERGENS 2 guests nut-free", stop.AllergenBand);
    }

    [Fact]
    public async Task The_kitchen_card_and_Today_say_what_changed_since_printed_until_a_reprint()
    {
        var w = Seeded();
        var job = Job(w, "Acme", Soon);
        Assert.True((await w.Production.RecordPrintsAsync(new(CateringDocumentKinds.BeoKitchen, [new(job, 1)], "user-ana"))).IsSuccess);
        Revise(w, job, w.Causa, 6);

        var stop = (await w.Production.KitchenDayAsync(LocalDay(Soon.AddHours(-1)))).Value!.Single();
        Assert.Equal(1, stop.PrintedRevision);
        Assert.Equal("Changed since printed: Causa tray 4 → 6", stop.ChangedSincePrinted);
        var queue = (await w.Jobs.ActionQueueAsync(w.Location, null)).Value!;
        Assert.Contains(queue, r => r.Kind == CateringActionKinds.Reprint && r.JobId == job && r.Note == "Changed since printed: Causa tray 4 → 6");

        // An older revision never moves the print back; the current one clears the band and the row.
        Assert.True((await w.Production.RecordPrintsAsync(new(CateringDocumentKinds.BeoKitchen, [new(job, 2)], "user-ana"))).IsSuccess);
        Assert.True((await w.Production.RecordPrintsAsync(new(CateringDocumentKinds.BeoKitchen, [new(job, 1)], "user-ana"))).IsSuccess);
        stop = (await w.Production.KitchenDayAsync(LocalDay(Soon.AddHours(-1)))).Value!.Single();
        Assert.Null(stop.ChangedSincePrinted);
        Assert.DoesNotContain((await w.Jobs.ActionQueueAsync(w.Location, null)).Value!, r => r.Kind == CateringActionKinds.Reprint);
    }

    [Fact]
    public async Task Assigning_a_driver_removes_the_no_driver_row_and_reordering_changes_the_drivers_list()
    {
        var w = Seeded();
        var first = Job(w, "Acme", Soon);
        var second = Job(w, "Delta Dental", Soon.AddMinutes(30));
        var queue = (await w.Jobs.ActionQueueAsync(w.Location, null)).Value!;
        Assert.Equal(2, queue.Count(r => r.Kind == CateringActionKinds.NoDriver));
        Assert.Contains(queue, r => r.Kind == CateringActionKinds.NoLabels && r.Note == "No labels for revision 1");

        Assert.False((await w.Production.AssignDriverAsync(first, new("user-nobody", null))).IsSuccess);
        var assigned = await w.Production.AssignDriverAsync(first, new("user-luis", "Van 2"));
        Assert.True(assigned.IsSuccess, assigned.Error);
        Assert.Equal("Luis", assigned.Value!.DriverName);
        Assert.True((await w.Production.AssignDriverAsync(second, new("user-luis", "Van 2"))).IsSuccess);
        Assert.DoesNotContain((await w.Jobs.ActionQueueAsync(w.Location, null)).Value!, r => r.Kind == CateringActionKinds.NoDriver);

        var day = LocalDay(Soon);
        Assert.Equal([first, second], (await w.Production.DriverDayAsync(day, "user-luis")).Value!.Select(s => s.Id));
        Assert.True((await w.Production.OrderStopsAsync(new([second, first]))).IsSuccess);
        var mine = (await w.Production.DriverDayAsync(day, "user-luis")).Value!;
        Assert.Equal([second, first], mine.Select(s => s.Id));
        Assert.Equal(1, mine[0].StopOrder);
        Assert.Empty((await w.Production.DriverDayAsync(day, "user-other")).Value!);
    }

    [Fact]
    public async Task A_stop_runs_on_my_way_arrived_delivered_with_a_photo_and_temperatures_at_the_phones_times()
    {
        var w = Seeded();
        var job = Job(w, "Acme", Soon, status: CateringJobStatuses.OutForDelivery);
        var left = DateTime.UtcNow.AddMinutes(-40);
        Assert.False((await w.Production.StopStepAsync(job, new(CateringStopSteps.Arrived, left))).IsSuccess);
        var onTheWay = await w.Production.StopStepAsync(job, new(CateringStopSteps.OnMyWay, left));
        Assert.True(onTheWay.IsSuccess, onTheWay.Error);
        // Sent again from the phone's queue: the first time stands.
        Assert.Equal(left, (await w.Production.StopStepAsync(job, new(CateringStopSteps.OnMyWay, DateTime.UtcNow))).Value!.OnMyWayAt);
        Assert.True((await w.Production.StopStepAsync(job, new(CateringStopSteps.Arrived, left.AddMinutes(20)))).IsSuccess);

        var photo = $"{w.Business:N}/proof/{Guid.NewGuid():N}.jpg";
        var unsafeFood = await w.Production.RecordProofAsync(job, new("Dana", null, left.AddMinutes(25), photo, null, 45m, 150m));
        Assert.False(unsafeFood.IsSuccess);
        var foreign = await w.Production.RecordProofAsync(job, new("Dana", null, left.AddMinutes(25), $"{Guid.NewGuid():N}/proof/x.jpg", null, 38m, 150m));
        Assert.Equal("That photo was not uploaded for this business.", foreign.Error);

        // Saved on the phone offline at 25 minutes, sent later: it is recorded with the time it happened.
        var delivered = await w.Production.RecordProofAsync(job, new("Dana", null, left.AddMinutes(25), photo, null, 38m, 150m, null, "user-luis"));
        Assert.True(delivered.IsSuccess, delivered.Error);
        Assert.Equal(left.AddMinutes(25), delivered.Value!.DeliveredAt);
        Assert.Equal(photo, delivered.Value.PhotoKey);
        Assert.Equal(CateringJobStatuses.Delivered, w.Db.Fulfillments.AsNoTracking().Single(x => x.Id == job).Status);
        var stop = (await w.Production.DriverDayAsync(LocalDay(Soon))).Value!.Single();
        Assert.Equal(left, stop.OnMyWayAt);
        Assert.Equal(38m, stop.Proof!.ColdTempF);
    }
}

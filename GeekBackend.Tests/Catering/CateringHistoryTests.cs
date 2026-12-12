using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 3.1: a revision records who saved it and each field it changed.</summary>
public class CateringHistoryTests
{
    [Fact]
    public async Task Guests_40_to_55_is_stored_with_the_person_and_the_time()
    {
        var tenant = new CateringTenant { BusinessId = Guid.NewGuid(), AuthorId = "user-dana", AuthorName = "Dana Ruiz" };
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, tenant);
        var at = new DateTime(2026, 12, 18, 16, 30, 0, DateTimeKind.Utc);
        var job = new CateringFulfillmentRow
        {
            Id = Guid.NewGuid(), LocationId = Guid.NewGuid(), Channel = CateringChannels.Phone, ServiceStyle = CateringServiceStyles.DropOff,
            GuestCount = 40, Venue = "Hall", Status = CateringJobStatuses.Confirmed, Revision = 4,
            KitchenReadyAt = at, DriverPickupAt = at, DeliverByAt = at, ServeEndAt = at,
        };
        db.Fulfillments.Add(job);
        db.FulfillmentLines.Add(new CateringFulfillmentLineRow
        {
            Id = Guid.NewGuid(), FulfillmentId = job.Id, CateringItemId = Guid.NewGuid(), Name = "Tray", PricingMode = "per_person", Servings = 10,
            Quantity = 4, UnitPriceCents = 8500, FollowsGuests = true,
        });
        db.SaveChanges();
        var store = new CateringJobRepository(db);

        var before = DateTime.UtcNow;
        var saved = await store.UpdateJobAsync(job.Id, job.Version, new UpdateCateringJobCommand(
            55, CateringServiceStyles.DropOff, "Hall", null, at, at, at, at, CateringJobStatuses.Confirmed));
        Assert.True(saved.IsSuccess, saved.Error);
        Assert.Equal(5, saved.Job!.Revision);
        Assert.Equal(6, saved.Job.Lines[0].Quantity);

        var latest = (await store.HistoryAsync(job.Id)).Value![0];
        Assert.Equal(5, latest.Revision);
        Assert.Equal("user-dana", latest.AuthorId);
        Assert.Equal("Dana Ruiz", latest.AuthorName);
        Assert.True(latest.CreatedAt >= before);
        Assert.Equal(new CateringFieldChange("guestCount", "Guest count", "40", "55"), Assert.Single(latest.Changes));
        Assert.StartsWith("Guest count 40 → 55.", latest.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Clocks_and_notes_read_as_changed_and_an_override_reads_its_reason()
    {
        Assert.Equal("Kitchen ready changed.", CateringFieldChanges.Text(new("kitchenReadyAt", "Kitchen ready", "a", "b")));
        Assert.Equal("Client note changed.", CateringFieldChanges.Text(new("clientNote", "Client note", null, "x")));
        Assert.Equal("Continued anyway: Chef approved.", CateringFieldChanges.Text(new(CateringFieldChanges.Override, "Continued anyway", "Inside the 24-hour lead time.", "Chef approved.")));
    }
}

public class CateringCancelTests
{
    [Fact]
    public void A_pickup_goes_from_production_to_picked_up_and_the_stepper_knows_the_next_step()
    {
        Assert.Null(CateringProduction.Move("in_production", "delivered", CateringServiceStyles.Pickup));
        Assert.NotNull(CateringProduction.Move("in_production", "out_for_delivery", CateringServiceStyles.Pickup));
        Assert.Equal("out_for_delivery", CateringProduction.NextStep("in_production", CateringServiceStyles.DropOff));
        Assert.Equal("delivered", CateringProduction.NextStep("in_production", CateringServiceStyles.Pickup));
        Assert.Null(CateringProduction.NextStep("completed", CateringServiceStyles.DropOff));
    }

    [Fact]
    public async Task Cancel_cannot_be_saved_without_a_reason_and_keeps_it()
    {
        var tenant = new CateringTenant { BusinessId = Guid.NewGuid(), AuthorId = "user-dana", AuthorName = "Dana Ruiz" };
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, tenant);
        var at = DateTime.UtcNow.AddDays(3);
        var job = new CateringFulfillmentRow
        {
            Id = Guid.NewGuid(), LocationId = Guid.NewGuid(), Channel = CateringChannels.Phone, ServiceStyle = CateringServiceStyles.DropOff,
            GuestCount = 40, Venue = "Hall", Status = CateringJobStatuses.Confirmed, Revision = 2,
            KitchenReadyAt = at, DriverPickupAt = at, DeliverByAt = at, ServeEndAt = at,
        };
        db.Fulfillments.Add(job);
        db.SaveChanges();
        var store = new CateringJobRepository(db);

        var refused = await store.CancelJobAsync(job.Id, job.Version, "  ");
        Assert.False(refused.IsSuccess);
        Assert.Equal("Say why the job is cancelled.", refused.Error);

        var cancelled = await store.CancelJobAsync(job.Id, job.Version, "Client moved the event.");
        Assert.True(cancelled.IsSuccess, cancelled.Error);
        Assert.Equal(CateringJobStatuses.Cancelled, cancelled.Job!.Status);
        Assert.Equal(3, cancelled.Job.Revision);
        var latest = (await store.HistoryAsync(job.Id)).Value![0];
        Assert.Contains(new CateringFieldChange("cancelReason", "Cancel reason", null, "Client moved the event."), latest.Changes);
        Assert.Equal("Dana Ruiz", latest.AuthorName);
    }
}

public class CateringRevisionRuleTests
{
    private static (CateringJobRepository Store, CateringDbContext Db, CateringFulfillmentRow Job, CateringItemRow Item, CateringItemRow Extra, DateTime At) Seeded()
    {
        var tenant = new CateringTenant { BusinessId = Guid.NewGuid(), AuthorId = "user-dana", AuthorName = "Dana Ruiz" };
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, tenant);
        var at = new DateTime(2026, 12, 18, 16, 30, 0, DateTimeKind.Utc);
        var location = Guid.NewGuid();
        var item = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location, Name = "Tray", PricingMode = "per_person", Servings = 10, UnitPriceCents = 8500 };
        var extra = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location, Name = "Alfajores", PricingMode = "fixed", UnitPriceCents = 1800 };
        db.Items.AddRange(item, extra);
        var job = new CateringFulfillmentRow
        {
            Id = Guid.NewGuid(), LocationId = location, Channel = CateringChannels.Phone, ServiceStyle = CateringServiceStyles.DropOff,
            GuestCount = 40, Venue = "Hall", Status = CateringJobStatuses.Confirmed, Revision = 4,
            KitchenReadyAt = at, DriverPickupAt = at, DeliverByAt = at, ServeEndAt = at,
        };
        db.Fulfillments.Add(job);
        db.FulfillmentLines.Add(new CateringFulfillmentLineRow
        {
            Id = Guid.NewGuid(), FulfillmentId = job.Id, CateringItemId = item.Id, Name = "Tray", PricingMode = "per_person", Servings = 10,
            Quantity = 4, UnitPriceCents = 8000, FollowsGuests = true,
        });
        db.SaveChanges();
        return (new CateringJobRepository(db), db, job, item, extra, at);
    }

    [Fact]
    public async Task An_internal_note_alone_keeps_the_revision()
    {
        var (store, _, job, _, _, at) = Seeded();
        var saved = await store.UpdateJobAsync(job.Id, job.Version, new UpdateCateringJobCommand(
            40, CateringServiceStyles.DropOff, "Hall", null, at, at, at, at, CateringJobStatuses.Confirmed,
            new CateringEventNotes(null, null, "Owner's cousin.", [])));
        Assert.True(saved.IsSuccess, saved.Error);
        Assert.Equal(4, saved.Job!.Revision);
        Assert.Equal("Owner's cousin.", saved.Job.EventNotes!.Internal);
        Assert.Empty((await store.HistoryAsync(job.Id)).Value!);
    }

    [Fact]
    public async Task The_menu_tab_adds_a_line_and_keeps_the_saved_price()
    {
        var (store, _, job, item, extra, at) = Seeded();
        var saved = await store.UpdateJobAsync(job.Id, job.Version, new UpdateCateringJobCommand(
            40, CateringServiceStyles.DropOff, "Hall", null, at, at, at, at, CateringJobStatuses.Confirmed, null,
            [new CateringLineInput(item.Id, null), new CateringLineInput(extra.Id, 3)]));
        Assert.True(saved.IsSuccess, saved.Error);
        Assert.Equal(5, saved.Job!.Revision);
        Assert.Equal(8000, saved.Job.Lines.Single(l => l.CateringItemId == item.Id).UnitPriceCents);
        var change = Assert.Single((await store.HistoryAsync(job.Id)).Value![0].Changes);
        Assert.Equal("Alfajores added (3 × $18.00).", CateringFieldChanges.Text(change));
    }
}

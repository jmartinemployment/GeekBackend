using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 3.7: Today's "Needs action" queue.</summary>
public class CateringActionQueueTests
{
    [Fact]
    public async Task The_queue_lists_drafts_overdue_and_unpaid_delivered_jobs_by_due_time_and_confirming_removes_the_row()
    {
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            new CateringTenant { BusinessId = Guid.NewGuid() });
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York" };
        db.Locations.Add(location);
        CateringFulfillmentRow Job(string status, DateTime at) => new()
        {
            Id = Guid.NewGuid(), LocationId = location.Id, BookingId = Guid.NewGuid(), Channel = CateringChannels.Phone, ServiceStyle = CateringServiceStyles.DropOff,
            GuestCount = 10, Venue = "Hall", Status = status, Revision = 1, KitchenReadyAt = at, DriverPickupAt = at, DeliverByAt = at, ServeEndAt = at,
        };
        var now = DateTime.UtcNow;
        var draft = Job(CateringJobStatuses.Draft, now.AddDays(2));
        var overdue = Job(CateringJobStatuses.InProduction, now.AddHours(-3));
        var unpaid = Job(CateringJobStatuses.Delivered, now.AddDays(-1));
        var paid = Job(CateringJobStatuses.Delivered, now.AddDays(-2));
        var onTime = Job(CateringJobStatuses.Confirmed, now.AddDays(1));
        db.Fulfillments.AddRange(draft, overdue, unpaid, paid, onTime);
        db.FulfillmentLines.Add(new CateringFulfillmentLineRow { Id = Guid.NewGuid(), FulfillmentId = unpaid.Id, CateringItemId = Guid.NewGuid(), Name = "Tray", PricingMode = "fixed", Quantity = 1, UnitPriceCents = 5000 });
        db.SaveChanges();
        var store = new CateringJobRepository(db);

        // Sprint 9's kitchen and drive rows (no driver, no labels) have their own tests.
        var queue = (await store.ActionQueueAsync(location.Id, "user-dana")).Value!
            .Where(r => r.Kind is not (CateringActionKinds.NoDriver or CateringActionKinds.NoLabels or CateringActionKinds.Reprint)).ToList();
        Assert.Equal([(CateringActionKinds.Collect, unpaid.Id), (CateringActionKinds.Overdue, overdue.Id), (CateringActionKinds.Confirm, draft.Id)],
            queue.Select(r => (r.Kind, r.JobId)));
        Assert.Equal(5000, queue[0].BalanceCents);

        var confirmed = await store.MoveJobAsync(draft.Id, queue[2].Version, CateringJobStatuses.Confirmed);
        Assert.True(confirmed.IsSuccess, confirmed.Error);
        // Confirmed, it needs no Confirm; as a delivery in the next 48 hours it may still need a driver and labels (Sprint 9.7).
        Assert.DoesNotContain((await store.ActionQueueAsync(location.Id, null)).Value!,
            r => r.JobId == draft.Id && r.Kind is not (CateringActionKinds.NoDriver or CateringActionKinds.NoLabels));
    }
}

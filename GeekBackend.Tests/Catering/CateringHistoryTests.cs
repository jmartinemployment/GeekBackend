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

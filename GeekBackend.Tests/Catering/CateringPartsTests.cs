using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 3.5: a booking with a breakfast part and a lunch part.</summary>
public class CateringPartsTests
{
    private static readonly DateTime Breakfast = new(2026, 12, 18, 12, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime Lunch = new(2026, 12, 18, 16, 30, 0, DateTimeKind.Utc);

    private static async Task<(CateringJobRepository Store, CateringDbContext Db, CateringJob Breakfast, CateringJob Lunch, CateringItemRow Item)> BookingAsync()
    {
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            new CateringTenant { BusinessId = Guid.NewGuid() });
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York" };
        var item = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Box lunch", PricingMode = "fixed", UnitPriceCents = 10_000 };
        var booking = new CateringBookingRow { Id = Guid.NewGuid(), LocationId = location.Id, AccountGoCustomerId = "cus_acme" };
        var breakfast = new CateringFulfillmentRow
        {
            Id = Guid.NewGuid(), LocationId = location.Id, BookingId = booking.Id, AccountGoCustomerId = "cus_acme", Channel = CateringChannels.Phone,
            ServiceStyle = CateringServiceStyles.DropOff, GuestCount = 40, Venue = "Hall", Status = CateringJobStatuses.Confirmed, Revision = 2,
            KitchenReadyAt = Breakfast, DriverPickupAt = Breakfast, DeliverByAt = Breakfast, ServeEndAt = Breakfast,
        };
        db.AddRange(location, item, booking, breakfast);
        db.FulfillmentLines.Add(new CateringFulfillmentLineRow
        {
            Id = Guid.NewGuid(), FulfillmentId = breakfast.Id, CateringItemId = item.Id, Name = "Box lunch", PricingMode = "fixed", Quantity = 3, UnitPriceCents = 10_000,
        });
        db.Payments.Add(new CateringPaymentRow { Id = Guid.NewGuid(), BookingId = booking.Id, FulfillmentId = breakfast.Id, AmountCents = 20_000, Purpose = "deposit" });
        db.SaveChanges();
        var store = new CateringJobRepository(db);
        var lunch = await store.AddPartAsync(breakfast.Id, new AddCateringPartCommand("Lunch", "Breakfast", Lunch, Lunch, Lunch, Lunch));
        Assert.True(lunch.IsSuccess, lunch.Error);
        var withLines = await store.UpdateJobAsync(lunch.Value!.Id, lunch.Value.Version, new UpdateCateringJobCommand(
            40, CateringServiceStyles.DropOff, "Hall", null, Lunch, Lunch, Lunch, Lunch, CateringJobStatuses.Confirmed, null,
            [new CateringLineInput(item.Id, 2)]));
        Assert.True(withLines.IsSuccess, withLines.Error);
        return (store, db, (await store.GetJobAsync(breakfast.Id)).Value!, withLines.Job!, item);
    }

    [Fact]
    public async Task Adding_lunch_makes_two_named_parts_and_editing_lunch_bumps_only_lunch()
    {
        var (store, _, breakfast, lunch, _) = await BookingAsync();
        Assert.Equal("Breakfast", breakfast.PartName);
        Assert.Equal(["Breakfast", "Lunch"], breakfast.Parts!.Select(p => p.PartName));
        Assert.Equal(2, breakfast.Revision);
        Assert.Equal(2, lunch.Revision);

        var edited = await store.UpdateJobAsync(lunch.Id, lunch.Version, new UpdateCateringJobCommand(
            55, CateringServiceStyles.DropOff, "Hall", null, Lunch, Lunch, Lunch, Lunch, CateringJobStatuses.Confirmed));
        Assert.True(edited.IsSuccess, edited.Error);
        Assert.Equal(3, edited.Job!.Revision);
        Assert.Equal(2, (await store.GetJobAsync(breakfast.Id)).Value!.Revision);
    }

    [Fact]
    public async Task Cancelling_lunch_after_the_deposit_leaves_the_deposit_and_lowers_the_balance()
    {
        var (store, _, breakfast, lunch, _) = await BookingAsync();
        var before = (await store.BookingMoneyAsync(breakfast.BookingId!.Value)).Value!;
        Assert.Equal(50_000, before.TotalCents);
        Assert.Equal(20_000, before.AppliedCents);
        Assert.Equal(30_000, before.BalanceCents);

        var cancelled = await store.CancelJobAsync(lunch.Id, lunch.Version, "Lunch moved in-house.");
        Assert.True(cancelled.IsSuccess, cancelled.Error);
        var after = (await store.BookingMoneyAsync(breakfast.BookingId!.Value)).Value!;
        Assert.Equal(20_000, after.AppliedCents);
        Assert.Equal(30_000, after.TotalCents);
        Assert.Equal(10_000, after.BalanceCents);
    }
}

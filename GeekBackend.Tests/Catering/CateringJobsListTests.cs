using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 2.7: /jobs search, and each job's total and balance on the list.</summary>
public class CateringJobsListTests
{
    [Fact]
    public async Task Search_and_status_return_acmes_confirmed_jobs_with_their_money()
    {
        var db = new CateringDbContext(
            new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            CateringTenant.For(Guid.NewGuid()));
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York", TaxRatePpm = 70_000 };
        db.Locations.Add(location);
        db.BooksCustomers.Add(new CateringBooksCustomerRow { CustomerId = "cus_acme", Name = "Acme Corp" });
        db.BooksCustomers.Add(new CateringBooksCustomerRow { CustomerId = "cus_other", Name = "Globex" });
        CateringFulfillmentRow Job(string customer, string status, DateTime deliverBy) => new()
        {
            Id = Guid.NewGuid(), LocationId = location.Id, BookingId = Guid.NewGuid(), AccountGoCustomerId = customer, Channel = CateringChannels.Phone,
            ServiceStyle = CateringServiceStyles.DropOff, GuestCount = 10, Venue = "Hall", Status = status, Revision = 1,
            KitchenReadyAt = deliverBy, DriverPickupAt = deliverBy, DeliverByAt = deliverBy, ServeEndAt = deliverBy, DeliveryFeeCents = 2500,
        };
        var acmePast = Job("cus_acme", CateringJobStatuses.Confirmed, DateTime.UtcNow.AddDays(-1));
        var acmeDraft = Job("cus_acme", CateringJobStatuses.Draft, DateTime.UtcNow.AddDays(3));
        var other = Job("cus_other", CateringJobStatuses.Confirmed, DateTime.UtcNow.AddDays(3));
        db.Fulfillments.AddRange(acmePast, acmeDraft, other);
        db.FulfillmentLines.Add(new CateringFulfillmentLineRow
        {
            Id = Guid.NewGuid(), FulfillmentId = acmePast.Id, CateringItemId = Guid.NewGuid(), Name = "Trays", PricingMode = "fixed", Quantity = 2, UnitPriceCents = 5000,
            AccountGoTaxId = "tax_fl", TaxRate = 7m,
        });
        db.FulfillmentLines.Add(new CateringFulfillmentLineRow
        {
            Id = Guid.NewGuid(), FulfillmentId = acmePast.Id, CateringItemId = Guid.NewGuid(), Name = "Dessert", PricingMode = "fixed", Quantity = 1, UnitPriceCents = 9000,
            Status = CateringLineStatuses.Optional,
        });
        db.Payments.Add(new CateringPaymentRow { Id = Guid.NewGuid(), BookingId = acmePast.BookingId ?? Guid.Empty, FulfillmentId = acmePast.Id, AmountCents = 3000, Purpose = "deposit" });
        db.SaveChanges();

        var found = await new CateringJobRepository(db).ListJobsAsync(CateringJobStatuses.Confirmed, null, "acme");
        var job = Assert.Single(found.Value!);
        Assert.Equal(acmePast.Id, job.Id);
        // 10,000 included + 7% tax 700 + delivery 2,500 = 13,200; less 3,000 paid. The deliver-by has passed, so it is past due.
        Assert.Equal(13_200, job.TotalCents);
        Assert.Equal(10_200, job.BalanceCents);
        Assert.True(job.PastDue);
    }
}

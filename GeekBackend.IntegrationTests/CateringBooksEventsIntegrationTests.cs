extern alias GeekRepo;

using System.Data;
using System.Text.Json;
using GeekApplication.Models.Catering;
using GeekRepo::GeekRepository.Data;
using GeekRepo::GeekRepository.Data.Entities.Catering;
using GeekRepo::GeekRepository.Infrastructure.Catering;
using GeekRepo::GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace GeekBackend.IntegrationTests;

/// <summary>
/// Track P2.2 against a real Postgres, as geek_catering_app inside the business: an event is applied once by its id, an older event never
/// overwrites a newer one, and an invoice event names the job that sent that invoice. Runs only with TEST_DATABASE_URL set.
/// </summary>
public sealed class CateringBooksEventsIntegrationTests
{
    private static async Task<Guid> BusinessAsync()
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO geek_catering.businesses (id, name, slug) VALUES (@id, 'E', @slug)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", "e-" + id.ToString("N")[..12]);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task<T> InBusinessAsync<T>(Guid business, Func<CateringDbContext, CateringBooksEventRepository, Task<T>> work)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => CateringTenant.For(business));
        services.AddScoped<ICateringTenant>(sp => sp.GetRequiredService<CateringTenant>());
        services.AddDbContext<CateringDbContext>(o => o.UseNpgsql(IntegrationTestConfig.DatabaseUrl!));
        services.AddScoped<CateringBooksEventRepository>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CateringDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await db.UseBusinessAsync(business, default);
        var result = await work(db, scope.ServiceProvider.GetRequiredService<CateringBooksEventRepository>());
        await transaction.CommitAsync();
        return result;
    }

    private static CateringBooksEvent Event(string id, long sequence, string type, object data) =>
        new(id, sequence, type, JsonSerializer.SerializeToElement(data));

    private static async Task<string?> CustomerNameAsync(Guid business, string customerId)
    {
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT name FROM geek_catering.books_customers WHERE business_id = @b AND customer_id = @c", conn);
        cmd.Parameters.AddWithValue("b", business);
        cmd.Parameters.AddWithValue("c", customerId);
        return (string?)await cmd.ExecuteScalarAsync();
    }

    [Fact]
    public async Task An_event_applies_once_and_an_older_one_never_overwrites_a_newer_one()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();

        var first = await InBusinessAsync(business, (_, store) => store.ApplyAsync(Event("evt_2", 2, "customer.changed", new { customerId = "cus_1", name = "Acme Corp" })));
        Assert.False(first.Value!.Duplicate);
        var replay = await InBusinessAsync(business, (_, store) => store.ApplyAsync(Event("evt_2", 2, "customer.changed", new { customerId = "cus_1", name = "Acme Corp" })));
        Assert.True(replay.Value!.Duplicate);
        await InBusinessAsync(business, (_, store) => store.ApplyAsync(Event("evt_1", 1, "customer.changed", new { customerId = "cus_1", name = "Acme" })));
        Assert.Equal("Acme Corp", await CustomerNameAsync(business, "cus_1"));
        await InBusinessAsync(business, (_, store) => store.ApplyAsync(Event("evt_3", 3, "customer.changed", new { customerId = "cus_1", name = "Acme Inc" })));
        Assert.Equal("Acme Inc", await CustomerNameAsync(business, "cus_1"));
    }

    [Fact]
    public async Task An_invoice_event_names_the_job_that_sent_it_and_keeps_its_balance()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var job = Guid.NewGuid();
        await InBusinessAsync(business, async (db, _) =>
        {
            var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", CreatedAt = DateTime.UtcNow };
            db.Locations.Add(location);
            await db.SaveChangesAsync();
            var at = DateTime.UtcNow;
            db.Fulfillments.Add(new CateringFulfillmentRow
            {
                Id = job, LocationId = location.Id, Channel = "phone", ServiceStyle = "drop_off", GuestCount = 10, Venue = "Office",
                KitchenReadyAt = at, DriverPickupAt = at, DeliverByAt = at, ServeEndAt = at, Status = "confirmed", Revision = 1, CreatedAt = at,
            });
            await db.SaveChangesAsync();
            db.AccountGoDocuments.Add(new CateringAccountGoDocumentRow { Id = Guid.NewGuid(), FulfillmentId = job, Revision = 1, Kind = "invoice", AccountGoId = "inv_1", CreatedAt = at });
            await db.SaveChangesAsync();
            return 0;
        });

        var issued = await InBusinessAsync(business, (_, store) => store.ApplyAsync(Event("evt_10", 10, "invoice.issued", new { invoiceId = "inv_1", number = "INV-0001", total = 388.80m, balanceDue = 388.80m })));
        Assert.Equal([job], issued.Value!.JobIds);
        await InBusinessAsync(business, (_, store) => store.ApplyAsync(Event("evt_11", 11, "invoice.paid", new { invoiceId = "inv_1", number = "INV-0001", status = "paid", total = 388.80m, balanceDue = 0m })));

        var invoices = await InBusinessAsync(business, (_, store) => store.JobInvoicesAsync(job));
        var invoice = Assert.Single(invoices.Value!);
        Assert.Equal(("paid", 38880L, 0L), (invoice.Status, invoice.TotalCents, invoice.BalanceCents));
    }

    [Fact]
    public async Task A_payment_reversed_in_Geek_Accounting_is_reversed_here_with_its_reason()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var job = Guid.NewGuid();
        var booking = Guid.NewGuid();
        await InBusinessAsync(business, async (db, _) =>
        {
            var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", CreatedAt = DateTime.UtcNow };
            db.Locations.Add(location);
            await db.SaveChangesAsync();
            var at = DateTime.UtcNow;
            db.Bookings.Add(new CateringBookingRow { Id = booking, LocationId = location.Id, CreatedAt = at });
            await db.SaveChangesAsync();
            db.Fulfillments.Add(new CateringFulfillmentRow
            {
                Id = job, BookingId = booking, LocationId = location.Id, Channel = "phone", ServiceStyle = "drop_off", GuestCount = 10, Venue = "Office",
                KitchenReadyAt = at, DriverPickupAt = at, DeliverByAt = at, ServeEndAt = at, Status = "confirmed", Revision = 1, CreatedAt = at,
            });
            await db.SaveChangesAsync();
            db.AccountGoDocuments.Add(new CateringAccountGoDocumentRow { Id = Guid.NewGuid(), FulfillmentId = job, Revision = 1, Kind = "invoice", AccountGoId = "inv_9", CreatedAt = at });
            await db.SaveChangesAsync();
            return 0;
        });

        // A check recorded and applied in Geek-Accounting becomes the booking's payment.
        var applied = await InBusinessAsync(business, (_, store) => store.ApplyAsync(Event("evt_20", 20, "allocation.created",
            new { allocationId = "alloc_1", receiptId = "rcpt_9", invoiceId = "inv_9", amount = 100m })));
        Assert.Equal([job], applied.Value!.JobIds);

        var reversed = await InBusinessAsync(business, (_, store) => store.ApplyAsync(Event("evt_21", 21, "receipt.reversed", new
        {
            receiptId = "rcpt_9", customerId = "cus_9", amount = 100m, date = "2026-12-12", reversalDate = "2026-12-14", reason = "Check bounced",
            allocations = new[] { new { allocationId = "alloc_1", invoiceId = "inv_9", amount = 100m } },
        })));
        Assert.Equal([job], reversed.Value!.JobIds);

        var payment = await InBusinessAsync(business, async (db, _) => await db.Payments.AsNoTracking().SingleAsync(x => x.AccountGoReceiptId == "rcpt_9"));
        Assert.NotNull(payment.VoidedAt);
        Assert.Equal("in Geek-Accounting on Dec 14, 2026: Check bounced", payment.VoidReason);

        // A replay changes nothing.
        var replay = await InBusinessAsync(business, (_, store) => store.ApplyAsync(Event("evt_21", 21, "receipt.reversed", new { receiptId = "rcpt_9" })));
        Assert.True(replay.Value!.Duplicate);
    }

    [Fact]
    public async Task Geek_POS_events_mark_payments_ready_and_put_an_open_dispute_on_Today_until_it_closes()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var merchant = Guid.NewGuid();
        var job = Guid.NewGuid();
        await InBusinessAsync(business, async (db, _) =>
        {
            var row = await db.Businesses.FirstAsync(x => x.Id == business);
            row.PosMerchantId = merchant;
            row.PosStatus = "pending";
            var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", CreatedAt = DateTime.UtcNow };
            db.Locations.Add(location);
            await db.SaveChangesAsync();
            var at = DateTime.UtcNow.AddDays(3);
            db.Fulfillments.Add(new CateringFulfillmentRow
            {
                Id = job, LocationId = location.Id, Channel = "phone", ServiceStyle = "drop_off", GuestCount = 40, Venue = "Office",
                KitchenReadyAt = at, DriverPickupAt = at, DeliverByAt = at, ServeEndAt = at, Status = "confirmed", Revision = 1, CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            return 0;
        });

        var onboarded = await InBusinessAsync(business, (_, store) => store.ApplyPosEventAsync(new CateringPosEvent("pos-1", "merchant.onboarded",
            JsonSerializer.SerializeToElement(new { merchantId = merchant, provider = "paypal", environment = "sandbox", businessRef = business.ToString() }))));
        Assert.False(onboarded.Value!.Duplicate);
        Assert.Equal("onboarded", await InBusinessAsync(business, async (db, _) => (await db.Businesses.AsNoTracking().FirstAsync(x => x.Id == business)).PosStatus));

        var disputeId = Guid.NewGuid();
        object Dispute(string status) => new
        {
            merchantId = merchant, disputeId, reference = $"job:{job}", reason = "MERCHANDISE_OR_SERVICE_NOT_RECEIVED", amountMinor = 82724, currency = "USD",
            status, respondBy = "2026-12-30T00:00:00Z", businessRef = business.ToString(),
        };
        var opened = await InBusinessAsync(business, (_, store) => store.ApplyPosEventAsync(new CateringPosEvent("pos-2", "dispute.opened", JsonSerializer.SerializeToElement(Dispute("open")))));
        Assert.Equal([job], opened.Value!.JobIds);
        var replay = await InBusinessAsync(business, (_, store) => store.ApplyPosEventAsync(new CateringPosEvent("pos-2", "dispute.opened", JsonSerializer.SerializeToElement(Dispute("open")))));
        Assert.True(replay.Value!.Duplicate);

        var today = await InBusinessAsync(business, (db, _) => new CateringJobRepository(db).ActionQueueAsync(null, null));
        var row = Assert.Single(today.Value!, r => r.Kind == CateringActionKinds.Dispute);
        Assert.Equal((job, 82724, "MERCHANDISE_OR_SERVICE_NOT_RECEIVED"), (row.JobId, row.BalanceCents, row.Note));

        await InBusinessAsync(business, (_, store) => store.ApplyPosEventAsync(new CateringPosEvent("pos-3", "dispute.closed", JsonSerializer.SerializeToElement(Dispute("closed")))));
        var after = await InBusinessAsync(business, (db, _) => new CateringJobRepository(db).ActionQueueAsync(null, null));
        Assert.DoesNotContain(after.Value!, r => r.Kind == CateringActionKinds.Dispute);
    }

    [Fact]
    public async Task A_Geek_POS_payment_is_paid_settling_then_settled_in_books_and_a_refund_moves_the_balance()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var job = Guid.NewGuid();
        var booking = Guid.NewGuid();
        await InBusinessAsync(business, async (db, _) =>
        {
            var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", CreatedAt = DateTime.UtcNow };
            db.Locations.Add(location);
            await db.SaveChangesAsync();
            db.Bookings.Add(new CateringBookingRow { Id = booking, LocationId = location.Id, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            var at = DateTime.UtcNow.AddDays(5);
            db.Fulfillments.Add(new CateringFulfillmentRow
            {
                // A proposal accepted with its deposit: paying confirms it. A storefront draft is settled by its checkout instead (Sprint 5.6).
                Id = job, BookingId = booking, LocationId = location.Id, Channel = "proposal", ServiceStyle = "drop_off", GuestCount = 40, Venue = "Office",
                KitchenReadyAt = at, DriverPickupAt = at, DeliverByAt = at, ServeEndAt = at, Status = "draft", Revision = 1, CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            return 0;
        });

        var paymentId = Guid.NewGuid();
        var captured = await InBusinessAsync(business, (_, store) => store.ApplyPosEventAsync(new CateringPosEvent("pos-c", "payment.captured", JsonSerializer.SerializeToElement(new
        {
            paymentId, reference = $"job:{job}", amountMinor = 82724, currency = "USD", feeMinor = 2936, refundedMinor = 0, methodSummary = "Visa •••• 4242",
        }))));
        Assert.Equal([job], captured.Value!.JobIds);
        var (payment, status) = await InBusinessAsync(business, async (db, _) =>
            (await db.Payments.AsNoTracking().SingleAsync(x => x.PosPaymentId == paymentId), (await db.Fulfillments.AsNoTracking().SingleAsync(x => x.Id == job)).Status));
        Assert.Equal((82724, "Visa •••• 4242", (string?)null, "confirmed"), (payment.AmountCents, payment.MethodSummary, payment.AccountGoReceiptId, status));

        // Geek-Accounting recorded Geek-POS's receipt: Settled in books.
        await InBusinessAsync(business, (_, store) => store.ApplyAsync(Event("evt_40", 40, "receipt.recorded",
            new { receiptId = "rcpt_9", customerId = "cus_1", amount = 827.24m, date = "2026-12-12", referenceNo = $"pos:{paymentId:N}" })));
        Assert.Equal("rcpt_9", await InBusinessAsync(business, async (db, _) => (await db.Payments.AsNoTracking().SingleAsync(x => x.PosPaymentId == paymentId)).AccountGoReceiptId));

        // A partial refund after a guest-count drop: the payment counts for less.
        await InBusinessAsync(business, (_, store) => store.ApplyPosEventAsync(new CateringPosEvent("pos-r", "payment.refunded", JsonSerializer.SerializeToElement(new
        {
            paymentId, reference = $"job:{job}", amountMinor = 82724, refundedMinor = 20000, refund = new { amountMinor = 20000, reason = "Guest count dropped" },
        }))));
        var schedule = await InBusinessAsync(business, (db, _) => new CateringJobRepository(db).ScheduleAsync(booking));
        Assert.Equal(62724, schedule.Value!.PaidCents);
    }
}

using GeekApplication.Models.Catering;
using GeekRepository.Data.Entities.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// Track P2.4: a payment is a receipt in Geek-Accounting credited to the customer's advances, applied to the job's invoice once that
/// invoice is issued, and never voided only in catering once it is there.
/// </summary>
public partial class CateringCustomersTests
{
    private static async Task<(Guid Job, Guid Payment)> JobWithPaymentAsync(World world, int cents, string purpose = CateringPaymentPurposes.Deposit)
    {
        var customer = (await world.Customers.ResolveAsync(new CateringCustomerChoice(null, null, "Acme Corp", "Ana Ruiz", null, null))).Value;
        var booking = new CateringBookingRow { Id = Guid.NewGuid(), LocationId = world.LocationId, AccountGoCustomerId = customer.CustomerId };
        var at = new DateTime(2027, 3, 4, 16, 0, 0, DateTimeKind.Utc);
        var job = new CateringFulfillmentRow
        {
            Id = Guid.NewGuid(), LocationId = world.LocationId, BookingId = booking.Id, AccountGoCustomerId = customer.CustomerId,
            AccountGoContactId = customer.ContactId, Channel = "phone", ServiceStyle = "drop_off", GuestCount = 10, Venue = "Office",
            KitchenReadyAt = at, DriverPickupAt = at, DeliverByAt = at, ServeEndAt = at, Status = "confirmed", Revision = 1,
        };
        world.Db.Bookings.Add(booking);
        world.Db.Fulfillments.Add(job);
        await world.Db.SaveChangesAsync();
        var payment = await world.Ledger.RecordPaymentAsync(job.Id, new RecordCateringPaymentCommand(cents, purpose));
        Assert.True(payment.IsSuccess, payment.Error);
        return (job.Id, payment.Value!.Id);
    }

    private static void Issue(World world, Guid job, string invoiceId, decimal balance)
    {
        world.Books.InvoiceBalances[invoiceId] = balance;
        world.BooksCopy.Invoices[job] = [new CateringBooksInvoice(invoiceId, "INV-0001", "open", (long)(balance * 100), (long)(balance * 100), DateTime.UtcNow)];
    }

    [Fact]
    public async Task A_deposit_waits_as_a_customer_advance_until_the_invoice_is_issued_then_is_applied()
    {
        var world = new World();
        var (job, paymentId) = await JobWithPaymentAsync(world, 10_000);

        var sent = await world.Deposits.SendAsync(job, paymentId, skipWhenNotConnected: true);
        Assert.True(sent.IsSuccess, sent.Error);
        Assert.Equal("rcpt_1", sent.Value!.AccountGoReceiptId);
        Assert.Equal(10_000, sent.Value.AccountGoUnappliedCents);
        Assert.Contains("receipt rcpt_1: cus_1 100.00", world.Books.Calls);

        // Geek-Accounting says the job's invoice is issued.
        Issue(world, job, "inv_1", 388.80m);
        var applied = await world.Deposits.ApplyAsync(job);
        Assert.Equal(1, applied.Value);
        Assert.Contains("apply rcpt_1 to inv_1: 100.00", world.Books.Calls);
        var payment = (await world.Ledger.JobMoneyAsync(job)).Value!.Payments.Single();
        Assert.Equal(0, payment.AccountGoUnappliedCents);

        // Applying again, or sending again, makes nothing new.
        Assert.Equal(0, (await world.Deposits.ApplyAsync(job)).Value);
        await world.Deposits.SendAsync(job, paymentId, skipWhenNotConnected: true);
        Assert.Single(world.Books.Calls, c => c.StartsWith("receipt ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_deposit_larger_than_the_invoice_keeps_the_rest_as_an_advance()
    {
        var world = new World();
        var (job, paymentId) = await JobWithPaymentAsync(world, 50_000);
        Issue(world, job, "inv_1", 388.80m);
        var sent = await world.Deposits.SendAsync(job, paymentId, skipWhenNotConnected: true);
        Assert.Equal(11_120, sent.Value!.AccountGoUnappliedCents);
    }

    [Fact]
    public async Task Without_Geek_Accounting_a_payment_stays_in_catering_and_sending_it_says_to_connect()
    {
        var world = new World(connected: false);
        var (job, paymentId) = await JobWithPaymentAsync(world, 10_000);
        world.Books.Calls.Clear();

        var quiet = await world.Deposits.SendAsync(job, paymentId, skipWhenNotConnected: true);
        Assert.True(quiet.IsSuccess);
        Assert.Null(quiet.Value!.AccountGoReceiptId);
        var asked = await world.Deposits.SendAsync(job, paymentId, skipWhenNotConnected: false);
        Assert.Equal(CateringFailureCodes.NotConnected, asked.ErrorCode);
        Assert.Empty(world.Books.Calls);
    }

    [Fact]
    public async Task A_payment_in_Geek_Accounting_is_reversed_there_never_voided_only_here()
    {
        var world = new World();
        var (job, paymentId) = await JobWithPaymentAsync(world, 10_000);
        await world.Deposits.SendAsync(job, paymentId, skipWhenNotConnected: true);

        var voided = await world.Ledger.VoidPaymentAsync(paymentId, new VoidCateringPaymentCommand("Duplicate"));
        Assert.Equal(CateringFailureCodes.Conflict, voided.ErrorCode);
        Assert.Contains("rcpt_1", voided.Error, StringComparison.Ordinal);
        Assert.Equal(CateringFailureCodes.Conflict,
            (await world.Ledger.SetPaymentBooksAsync(paymentId, new SetCateringPaymentBooksCommand("rcpt_9", 0))).ErrorCode);
    }
}

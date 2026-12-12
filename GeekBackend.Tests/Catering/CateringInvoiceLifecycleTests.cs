using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 4.7: one invoice per booking, kept in step with its revisions.</summary>
public class CateringInvoiceLifecycleTests
{
    /// <summary>Geek-Accounting as the lifecycle sees it: invoices with a status, a total and what was paid; posted credit notes.</summary>
    private sealed class Books(int consent) : IAccountGoBooks
    {
        public sealed class Invoice { public string Status = "Draft"; public decimal Total; public decimal Paid; public decimal Credited; public string? No; }
        public Dictionary<string, Invoice> Invoices { get; } = [];
        public List<(string Source, decimal Amount)> Credits { get; } = [];
        public bool IsConfigured => true;

        private static decimal TotalOf(AccountGoInvoiceDraft draft) => draft.Lines.Sum(l => l.Quantity * l.UnitAmount * (1 - l.DiscountPercent / 100m));

        public Task<Result<AccountGoInvoiceRef>> CreateDraftInvoiceAsync(AccountGoInvoiceDraft invoice, CancellationToken ct = default)
        {
            var id = $"inv_{Invoices.Count + 1}";
            Invoices[id] = new Invoice { Total = TotalOf(invoice), No = $"INV-{1000 + Invoices.Count}" };
            return Task.FromResult(Result<AccountGoInvoiceRef>.Success(new AccountGoInvoiceRef(id, Invoices[id].No)));
        }

        public Task<Result<AccountGoInvoiceRef>> ReplaceDraftInvoiceAsync(string invoiceId, AccountGoInvoiceDraft invoice, CancellationToken ct = default)
        {
            Assert.Equal("Draft", Invoices[invoiceId].Status);
            Invoices[invoiceId].Total = TotalOf(invoice);
            return Task.FromResult(Result<AccountGoInvoiceRef>.Success(new AccountGoInvoiceRef(invoiceId, Invoices[invoiceId].No)));
        }

        public Task<Result<AccountGoGrantState>> GrantAsync(CancellationToken ct = default) =>
            Task.FromResult(Result<AccountGoGrantState>.Success(new AccountGoGrantState(consent, 2, consent >= 2)));

        public Task<Result<AccountGoInvoiceState>> GetInvoiceAsync(string invoiceId, CancellationToken ct = default)
        {
            var i = Invoices[invoiceId];
            return Task.FromResult(Result<AccountGoInvoiceState>.Success(new AccountGoInvoiceState(invoiceId, i.No, i.Status, i.Total, i.Paid, i.Credited, i.Total - i.Paid - i.Credited)));
        }

        public Task<Result<AccountGoInvoiceRef>> IssueInvoiceAsync(string invoiceId, CancellationToken ct = default)
        {
            Invoices[invoiceId].Status = "Open";
            return Task.FromResult(Result<AccountGoInvoiceRef>.Success(new AccountGoInvoiceRef(invoiceId, Invoices[invoiceId].No)));
        }

        public Task<Result<bool>> VoidInvoiceAsync(string invoiceId, DateOnly date, CancellationToken ct = default)
        {
            Invoices[invoiceId].Status = "Void";
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<string>> PostCreditNoteAsync(AccountGoCreditDraft credit, decimal applyAmount, CancellationToken ct = default)
        {
            Credits.Add((credit.SourceInvoiceId, credit.Lines.Sum(l => l.Amount)));
            Invoices[credit.SourceInvoiceId].Credited += applyAmount;
            return Task.FromResult(Result<string>.Success($"cn_{Credits.Count}"));
        }

        /// <summary>Open invoices less credit notes, in cents.</summary>
        public int Carried => (int)((Invoices.Values.Where(i => i.Status != "Void").Sum(i => i.Total) - Credits.Sum(c => c.Amount)) * 100);
        public int OpenIssued => Invoices.Values.Count(i => i.Status == "Open");

        public Task<Result<IReadOnlyList<AccountGoTax>>> ListTaxesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<SeedBooksCustomerCommand>> SaveCustomerAsync(SaveCateringCustomerCommand customer, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<SeedBooksCustomerCommand>> SaveContactAsync(string customerId, SaveCateringContactCommand contact, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<SeedBooksCustomerCommand>> LinkContactAsync(string customerId, LinkCateringContactCommand link, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<SeedBooksCustomerCommand>> RemoveContactAsync(string customerId, string contactId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<string>> SaveReceiptAsync(AccountGoReceiptDraft receipt, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AccountGoAllocation>> ApplyReceiptAsync(string customerId, string receiptId, string invoiceId, DateOnly date, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed record World(CateringDbContext Db, CateringJobRepository Jobs, CateringBooksService Service, Books Books, CateringJob Job, Guid Item);

    private static async Task<World> SeededAsync(int consent)
    {
        var business = Guid.NewGuid();
        var tenant = CateringTenant.For(business);
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, tenant);
        db.Businesses.Add(new CateringBusinessRow { Id = business, Name = "Sabor", Slug = "sabor" });
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York" };
        var item = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Tray", PricingMode = "fixed", UnitPriceCents = 10_000 };
        db.AddRange(location, item);
        db.SaveChanges();
        var jobs = new CateringJobRepository(db);
        var ledger = new CateringLedgerRepository(db, TimeProvider.System);
        var books = new Books(consent);
        var service = new CateringBooksService(jobs, ledger, books, new CateringBusinessRepository(db, tenant),
            new CateringBusinessContext { BusinessId = business }, new CateringBooksEventRepository(db, tenant), TimeProvider.System,
            NullLogger<CateringBooksService>.Instance);
        var at = DateTime.UtcNow.AddDays(10);
        var job = (await jobs.CreatePhoneJobAsync(new CateringEventCommand(location.Id, null, "Ana", null, null, null, null, CateringServiceStyles.Pickup, 10,
            "Counter", null, at, at, at, at, [new CateringLineInput(item.Id, 2)], null, "cus_acme"))).Value!;
        return new World(db, jobs, service, books, job, item.Id);
    }

    private static async Task ReviseAsync(World w, int quantity)
    {
        var job = (await w.Jobs.GetJobAsync(w.Job.Id)).Value!;
        var saved = await w.Jobs.UpdateJobAsync(job.Id, job.Version, new UpdateCateringJobCommand(job.GuestCount, job.ServiceStyle, job.Venue, null,
            job.KitchenReadyAt, job.DriverPickupAt, job.DeliverByAt, job.ServeEndAt, job.Status, null, [new CateringLineInput(w.Item, quantity)]));
        Assert.True(saved.IsSuccess, saved.Error);
    }

    [Fact]
    public async Task A_draft_takes_the_new_revision_in_place()
    {
        var w = await SeededAsync(consent: 2);
        Assert.True((await w.Service.SendInvoiceAsync(w.Job.Id)).IsSuccess);
        await ReviseAsync(w, 3);
        var sent = await w.Service.SendInvoiceAsync(w.Job.Id);
        Assert.True(sent.IsSuccess, sent.Error);
        Assert.Single(w.Books.Invoices);
        Assert.Equal(30_000, w.Books.Carried);
    }

    [Fact]
    public async Task Revising_after_the_invoice_is_issued_never_leaves_two_open_invoices()
    {
        var w = await SeededAsync(consent: 2);
        await w.Service.SendInvoiceAsync(w.Job.Id);
        Assert.True((await w.Service.IssueInvoiceAsync(w.Job.Id)).IsSuccess);
        await ReviseAsync(w, 3);
        var sent = await w.Service.SendInvoiceAsync(w.Job.Id);
        Assert.True(sent.IsSuccess, sent.Error);
        Assert.Equal(1, w.Books.OpenIssued);
        Assert.Equal("Void", w.Books.Invoices["inv_1"].Status);
        Assert.Equal(30_000, w.Books.Carried);
    }

    [Fact]
    public async Task After_a_payment_an_increase_is_a_delta_invoice_and_a_decrease_a_credit_note()
    {
        var w = await SeededAsync(consent: 2);
        await w.Service.SendInvoiceAsync(w.Job.Id);
        await w.Service.IssueInvoiceAsync(w.Job.Id);
        w.Books.Invoices["inv_1"].Paid = 50m;

        await ReviseAsync(w, 3);
        Assert.True((await w.Service.SendInvoiceAsync(w.Job.Id)).IsSuccess);
        Assert.Equal(2, w.Books.OpenIssued);           // the invoice and its delta
        Assert.Equal(30_000, w.Books.Carried);

        await ReviseAsync(w, 1);
        var credited = await w.Service.SendInvoiceAsync(w.Job.Id);
        Assert.True(credited.IsSuccess, credited.Error);
        Assert.Single(w.Books.Credits);
        Assert.Equal(10_000, w.Books.Carried);         // open invoices less credit notes equal the job's total
    }

    [Fact]
    public async Task Without_the_newer_consent_an_issued_invoice_is_left_for_staff()
    {
        var w = await SeededAsync(consent: 1);
        await w.Service.SendInvoiceAsync(w.Job.Id);
        w.Books.Invoices["inv_1"].Status = "Open";      // issued in Geek-Accounting by staff
        await ReviseAsync(w, 3);
        var refused = await w.Service.SendInvoiceAsync(w.Job.Id);
        Assert.False(refused.IsSuccess);
        Assert.Contains("Approve the newer Geek-Accounting access", refused.Error, StringComparison.Ordinal);
        Assert.Single(w.Books.Invoices);
    }
}

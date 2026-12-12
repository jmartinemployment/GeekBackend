using System.Reflection;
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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// Track P2.3: customers and contacts live in Geek-Accounting. A job or a sent quote names a Geek-Accounting customer; a quote request is a
/// lead that keeps only what the guest typed until then; nothing works for a business that has not connected Geek-Accounting.
/// </summary>
public partial class CateringCustomersTests
{
    [Fact]
    public async Task Without_Geek_Accounting_connected_nothing_is_created_and_staff_are_told_to_connect()
    {
        var world = new World(connected: false);
        var resolved = await world.Customers.ResolveAsync(new CateringCustomerChoice(null, null, null, "Ana Ruiz", "ana@example.com", null));
        Assert.Equal(CateringFailureCodes.NotConnected, resolved.ErrorCode);
        Assert.Equal("Connect Geek-Accounting in Settings first.", resolved.Error);
        Assert.Empty(world.Books.Calls);
    }

    [Fact]
    public async Task A_new_person_becomes_a_customer_whose_primary_contact_is_them()
    {
        var world = new World();
        var resolved = await world.Customers.ResolveAsync(new CateringCustomerChoice(null, null, null, "Ana Ruiz", "ana@example.com", "305-555-0100"));

        Assert.True(resolved.IsSuccess, resolved.Error);
        Assert.Equal("cus_1", resolved.Value.CustomerId);
        Assert.Equal("cont_1", resolved.Value.ContactId);
        Assert.Equal(["customer: Ana Ruiz", "contact cont_1: Ana Ruiz 305-555-0100 primary"], world.Books.Calls);
        var customer = (await world.Ledger.GetCustomerAsync("cus_1")).Value!;
        Assert.Equal("Ana Ruiz", customer.Name);
        Assert.Equal("305-555-0100", Assert.Single(customer.Contacts).Phone);
    }

    [Fact]
    public async Task A_company_order_names_the_company_as_customer_and_the_caller_as_its_contact()
    {
        var world = new World();
        var resolved = await world.Customers.ResolveAsync(new CateringCustomerChoice(null, null, "Acme Corp", "Ana Ruiz", null, null));
        Assert.True(resolved.IsSuccess, resolved.Error);
        var customer = (await world.Ledger.GetCustomerAsync(resolved.Value.CustomerId)).Value!;
        Assert.Equal("Acme Corp", customer.Name);
        Assert.Equal("Ana Ruiz", Assert.Single(customer.Contacts).Name);
    }

    [Fact]
    public async Task An_existing_customer_takes_a_new_contact_or_uses_its_primary()
    {
        var world = new World();
        var first = (await world.Customers.ResolveAsync(new CateringCustomerChoice(null, null, "Acme Corp", "Ana Ruiz", null, null))).Value;

        var primary = await world.Customers.ResolveAsync(new CateringCustomerChoice(first.CustomerId, null, null, null, null, null));
        Assert.Equal(first.ContactId, primary.Value.ContactId);

        var added = await world.Customers.ResolveAsync(new CateringCustomerChoice(first.CustomerId, null, null, "Ben Ito", "ben@acme.test", null));
        Assert.True(added.IsSuccess, added.Error);
        Assert.NotEqual(first.ContactId, added.Value.ContactId);
        Assert.Equal(2, (await world.Ledger.GetCustomerAsync(first.CustomerId)).Value!.Contacts.Count);

        var stranger = await world.Customers.ResolveAsync(new CateringCustomerChoice(first.CustomerId, "cont_999", null, null, null, null));
        Assert.Equal(CateringFailureCodes.InvalidRequest, stranger.ErrorCode);
    }

    [Fact]
    public async Task A_quote_request_is_a_lead_until_it_is_sent_then_its_customer_lives_in_Geek_Accounting()
    {
        var world = new World();
        var lead = (await world.Jobs.RequestQuoteAsync(new CateringQuoteRequestCommand(
            world.LocationId, "Ana Ruiz", "ana@example.com", null, "Acme Corp", new DateOnly(2027, 3, 4), 60, "not_sure", null, null))).Value!;

        Assert.Null(lead.CustomerId);
        Assert.Equal(new CateringRequester("Ana Ruiz", "ana@example.com", null, "Acme Corp"), lead.Requester);
        Assert.Empty(world.Books.Calls);

        var attached = await world.Customers.EnsureQuoteCustomerAsync(lead.Id);
        Assert.True(attached.IsSuccess, attached.Error);
        Assert.Equal("cus_1", attached.Value!.CustomerId);
        Assert.Null(attached.Value.Requester);
        Assert.Equal("Acme Corp", attached.Value.AccountName);
        Assert.Equal("Ana Ruiz", attached.Value.ContactName);

        // Sending again does not make a second customer.
        await world.Customers.EnsureQuoteCustomerAsync(lead.Id);
        Assert.Single(world.Books.Calls, c => c.StartsWith("customer:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_order_needs_a_customer()
    {
        var world = new World();
        var refused = await world.Jobs.CreatePhoneJobAsync(Event(world.LocationId, customerId: null));
        Assert.Equal(CateringFailureCodes.InvalidRequest, refused.ErrorCode);
        Assert.Equal("Choose the customer, or enter a new one.", refused.Error);
    }

    [Fact]
    public async Task Earlier_accounts_and_contacts_become_Geek_Accounting_customers_and_leave_catering()
    {
        var world = new World();
        var account = new CateringAccountRow
        {
            Id = Guid.NewGuid(), LocationId = world.LocationId, Name = "Acme Corp", BillingEmail = "ap@acme.test",
            TaxExempt = true, TaxCertificate = "FL-123", TaxCertificateExpiresOn = new DateOnly(2028, 1, 1),
        };
        var ana = new CateringContactRow { Id = Guid.NewGuid(), Name = "Ana Ruiz", Phone = "305-555-0100" };
        var loose = new CateringContactRow { Id = Guid.NewGuid(), Name = "Walk In" };
        var acmeJob = new CateringFulfillmentRow { Id = Guid.NewGuid(), LocationId = world.LocationId, AccountId = account.Id, ContactId = ana.Id };
        var walkInJob = new CateringFulfillmentRow { Id = Guid.NewGuid(), LocationId = world.LocationId, ContactId = loose.Id };
        world.Db.Accounts.Add(account);
        world.Db.Contacts.AddRange(ana, loose);
        world.Db.AccountContacts.Add(new CateringAccountContactRow { AccountId = account.Id, ContactId = ana.Id });
        world.Db.Fulfillments.AddRange(acmeJob, walkInJob);
        await world.Db.SaveChangesAsync();
        world.Db.ChangeTracker.Clear();

        var imported = await world.Customers.ImportEarlierCustomersAsync();
        Assert.True(imported.IsSuccess, imported.Error);
        Assert.Equal(2, imported.Value);

        world.Db.ChangeTracker.Clear();
        var acme = await world.Db.Fulfillments.AsNoTracking().SingleAsync(x => x.Id == acmeJob.Id);
        Assert.Equal("cus_1", acme.AccountGoCustomerId);
        Assert.Equal("cont_1", acme.AccountGoContactId);
        Assert.Null(acme.AccountId);
        var walkIn = await world.Db.Fulfillments.AsNoTracking().SingleAsync(x => x.Id == walkInJob.Id);
        Assert.Equal("cus_2", walkIn.AccountGoCustomerId);
        Assert.Empty(world.Db.Accounts);
        Assert.Empty(world.Db.Contacts);
        Assert.Empty(world.Db.AccountContacts);

        var settings = (await world.Ledger.GetCustomerAsync("cus_1")).Value!.Settings;
        Assert.True(settings.TaxExempt);
        Assert.Equal("FL-123", settings.TaxCertificate);
        var people = (await world.Ledger.ListLegacyPeopleAsync()).Value!;
        Assert.Empty(people.Accounts);
        Assert.Empty(people.LooseContacts);
    }

    [Fact]
    public async Task A_tax_exempt_customer_needs_its_certificate()
    {
        var world = new World();
        var id = (await world.Customers.ResolveAsync(new CateringCustomerChoice(null, null, "Acme Corp", null, null, null))).Value.CustomerId;
        var refused = await world.Ledger.SaveCustomerSettingsAsync(id, CateringCustomerSettings.None with { TaxExempt = true });
        Assert.Equal(CateringFailureCodes.InvalidRequest, refused.ErrorCode);
        var saved = await world.Ledger.SaveCustomerSettingsAsync(id, CateringCustomerSettings.None with { TaxExempt = true, TaxCertificate = "FL-1", PayLater = true });
        Assert.True(saved.Value!.Settings.PayLater);
    }

    [Fact]
    public async Task One_contact_linked_to_two_customers_appears_on_both_and_leaves_only_the_one_it_is_removed_from()
    {
        var world = new World();
        var acme = (await world.Customers.ResolveAsync(new CateringCustomerChoice(null, null, "Acme Corp", "Dana Ruiz", null, "305-555-0100"))).Value;
        var beta = (await world.Customers.ResolveAsync(new CateringCustomerChoice(null, null, "Beta Bank", "Ben Ito", null, null))).Value;

        var linked = await world.Customers.LinkContactAsync(beta.CustomerId, new LinkCateringContactCommand(acme.ContactId!, "Board member"));
        Assert.True(linked.IsSuccess, linked.Error);
        var onBeta = linked.Value!.Contacts.Single(c => c.Id == acme.ContactId);
        Assert.Equal(("Dana Ruiz", "Board member"), (onBeta.Name, onBeta.Role));
        Assert.Contains((await world.Ledger.GetCustomerAsync(acme.CustomerId)).Value!.Contacts, c => c.Id == acme.ContactId);

        var removed = await world.Customers.RemoveContactAsync(beta.CustomerId, acme.ContactId!);
        Assert.DoesNotContain(removed.Value!.Contacts, c => c.Id == acme.ContactId);
        Assert.Contains((await world.Ledger.GetCustomerAsync(acme.CustomerId)).Value!.Contacts, c => c.Id == acme.ContactId);
    }

    private static CateringEventCommand Event(Guid location, string? customerId) => new(
        location, null, null, null, null, null, null, "drop_off", 20, "1 Main St", null,
        new DateTime(2027, 3, 4, 15, 0, 0, DateTimeKind.Utc), new DateTime(2027, 3, 4, 15, 30, 0, DateTimeKind.Utc),
        new DateTime(2027, 3, 4, 16, 0, 0, DateTimeKind.Utc), new DateTime(2027, 3, 4, 18, 0, 0, DateTimeKind.Utc), [], null, customerId);

    private sealed class World
    {
        public CateringDbContext Db { get; }
        public Guid LocationId { get; }
        public FakeBooks Books { get; } = new();
        public CateringLedgerRepository Ledger { get; }
        public CateringJobRepository Jobs { get; }
        public CateringCustomers Customers { get; }
        public Copy BooksCopy { get; }
        public CateringDeposits Deposits { get; }

        public World(bool connected = true)
        {
            var businessId = Guid.NewGuid();
            Db = new CateringDbContext(
                new DbContextOptionsBuilder<CateringDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString())
                    .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                    .Options,
                CateringTenant.For(businessId));
            var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York" };
            Db.Locations.Add(location);
            Db.SaveChanges();
            LocationId = location.Id;
            Ledger = new CateringLedgerRepository(Db, TimeProvider.System);
            Jobs = new CateringJobRepository(Db);
            var business = new CateringBusiness(businessId, "Brickell Table Catering", "brickell", null, null, "{}", DateTime.UtcNow,
                Accounting: connected ? new CateringAccountingLink("ws_1", "brickell", "Brickell", DateTime.UtcNow, "admin") : null);
            var businesses = Fake<ICateringBusinessStore>.With(nameof(ICateringBusinessStore.GetAsync), _ => Result<CateringBusiness>.Success(business));
            BooksCopy = new Copy(Db);
            Customers = new CateringCustomers(Books, businesses, new CateringBusinessContext { BusinessId = businessId }, Ledger, Jobs, BooksCopy,
                NullLogger<CateringCustomers>.Instance);
            Deposits = new CateringDeposits(Books, Jobs, Ledger, BooksCopy, Customers, TimeProvider.System, NullLogger<CateringDeposits>.Instance);
        }
    }

    /// <summary>Geek-Accounting: numbers customers and contacts in order and answers each save with the customer and its contacts.</summary>
    private sealed class FakeBooks : IAccountGoBooks
    {
        private readonly Dictionary<string, SeedBooksCustomerCommand> customers = [];
        /// <summary>Receipts: what is left to apply. Invoices: their balance. Both in dollars, as Geek-Accounting keeps them.</summary>
        public Dictionary<string, decimal> Receipts { get; } = [];
        public Dictionary<string, decimal> InvoiceBalances { get; } = [];

        public Task<Result<string>> SaveReceiptAsync(AccountGoReceiptDraft receipt, CancellationToken ct = default)
        {
            var id = $"rcpt_{Receipts.Count + 1}";
            Calls.Add($"receipt {id}: {receipt.CustomerId} {receipt.Amount:0.00}");
            Receipts[id] = receipt.Amount;
            return Task.FromResult(Result<string>.Success(id));
        }

        public Task<Result<AccountGoAllocation>> ApplyReceiptAsync(string customerId, string receiptId, string invoiceId, DateOnly date, CancellationToken ct = default)
        {
            var applied = Math.Min(Receipts[receiptId], InvoiceBalances.GetValueOrDefault(invoiceId));
            Receipts[receiptId] -= applied;
            InvoiceBalances[invoiceId] -= applied;
            Calls.Add($"apply {receiptId} to {invoiceId}: {applied:0.00}");
            return Task.FromResult(Result<AccountGoAllocation>.Success(new AccountGoAllocation(applied, Receipts[receiptId])));
        }
        private int nextContact;
        public List<string> Calls { get; } = [];
        public bool IsConfigured => true;

        public Task<Result<SeedBooksCustomerCommand>> SaveCustomerAsync(SaveCateringCustomerCommand customer, CancellationToken ct = default)
        {
            Calls.Add($"customer: {customer.Name}");
            var id = customer.Id ?? $"cus_{customers.Count + 1}";
            var contacts = customers.TryGetValue(id, out var existing)
                ? existing.Contacts
                : [new CateringCustomerContact($"cont_{++nextContact}", customer.Name!, customer.Email, null, true, false)];
            customers[id] = new SeedBooksCustomerCommand(id, customer.Name!, customer.Email, customer.Phone, contacts);
            return Task.FromResult(Result<SeedBooksCustomerCommand>.Success(customers[id]));
        }

        public Task<Result<SeedBooksCustomerCommand>> SaveContactAsync(string customerId, SaveCateringContactCommand contact, CancellationToken ct = default)
        {
            Calls.Add($"contact {contact.Id ?? "new"}: {contact.Name}{(contact.Phone is null ? "" : " " + contact.Phone)}{(contact.IsPrimary ? " primary" : "")}");
            var customer = customers[customerId];
            var id = contact.Id ?? $"cont_{++nextContact}";
            var saved = new CateringCustomerContact(id, contact.Name!, contact.Email, contact.Phone, contact.IsPrimary, contact.IsBillTo);
            var contacts = customer.Contacts.Where(c => c.Id != id).Append(saved).ToList();
            customers[customerId] = customer with { Contacts = contacts };
            return Task.FromResult(Result<SeedBooksCustomerCommand>.Success(customers[customerId]));
        }

        public Task<Result<SeedBooksCustomerCommand>> LinkContactAsync(string customerId, LinkCateringContactCommand link, CancellationToken ct = default)
        {
            Calls.Add($"link {link.ContactId} to {customerId} as {link.Role}");
            var person = customers.Values.SelectMany(c => c.Contacts).First(c => c.Id == link.ContactId);
            var customer = customers[customerId];
            customers[customerId] = customer with
            {
                Contacts = customer.Contacts.Where(c => c.Id != person.Id).Append(person with { IsPrimary = false, IsBillTo = false, Role = link.Role }).ToList(),
                ContactsComplete = true,
            };
            return Task.FromResult(Result<SeedBooksCustomerCommand>.Success(customers[customerId]));
        }

        public Task<Result<SeedBooksCustomerCommand>> RemoveContactAsync(string customerId, string contactId, CancellationToken ct = default)
        {
            Calls.Add($"remove {contactId} from {customerId}");
            var customer = customers[customerId];
            customers[customerId] = customer with { Contacts = customer.Contacts.Where(c => c.Id != contactId).ToList(), ContactsComplete = true };
            return Task.FromResult(Result<SeedBooksCustomerCommand>.Success(customers[customerId]));
        }

        public Task<Result<IReadOnlyList<AccountGoTax>>> ListTaxesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AccountGoInvoiceRef>> CreateDraftInvoiceAsync(AccountGoInvoiceDraft invoice, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>The event-fed copy, written through EF (the repository's raw SQL needs Postgres).</summary>
    private sealed class Copy(CateringDbContext db) : ICateringBooksEventStore
    {
        public Dictionary<Guid, List<CateringBooksInvoice>> Invoices { get; } = [];

        public async Task<Result<bool>> SeedCustomerAsync(SeedBooksCustomerCommand command, CancellationToken ct = default)
        {
            var row = await db.BooksCustomers.FirstOrDefaultAsync(x => x.CustomerId == command.CustomerId, ct);
            if (row is null) db.BooksCustomers.Add(row = new CateringBooksCustomerRow { CustomerId = command.CustomerId });
            row.Name = command.Name;
            row.Email = command.Email;
            row.Phone = command.Phone;
            foreach (var contact in command.Contacts)
            {
                var c = await db.BooksContacts.FirstOrDefaultAsync(x => x.ContactId == contact.Id && x.CustomerId == command.CustomerId, ct);
                if (c is null) db.BooksContacts.Add(c = new CateringBooksContactRow { ContactId = contact.Id, CustomerId = command.CustomerId });
                c.Deleted = false;
                c.Role = contact.Role;
                c.Name = contact.Name;
                c.Email = contact.Email;
                c.Phone = contact.Phone;
                c.IsPrimary = contact.IsPrimary;
                c.IsBillTo = contact.IsBillTo;
            }
            if (command.ContactsComplete)
            {
                var kept = command.Contacts.Select(c => c.Id).ToHashSet();
                foreach (var gone in await db.BooksContacts.Where(x => x.CustomerId == command.CustomerId).ToListAsync(ct))
                    if (!kept.Contains(gone.ContactId)) gone.Deleted = true;
            }
            await db.SaveChangesAsync(ct);
            return Result<bool>.Success(true);
        }

        public Task<Result<CateringBooksEventResult>> ApplyAsync(CateringBooksEvent booksEvent, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<CateringBooksInvoice>>> JobInvoicesAsync(Guid fulfillmentId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<CateringBooksInvoice>>.Success(Invoices.GetValueOrDefault(fulfillmentId) ?? []));
    }

    /// <summary>An interface whose named async method answers the given result; any other call fails the test.</summary>
    public class Fake<T> : DispatchProxy where T : class
    {
        private string method = "";
        private Func<object?[]?, object> answer = _ => throw new NotSupportedException();

        public static T With<TResult>(string name, Func<object?[]?, TResult> result)
        {
            var proxy = Create<T, Fake<T>>();
            var fake = (Fake<T>)(object)proxy;
            fake.method = name;
            fake.answer = args => Task.FromResult(result(args));
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == method ? answer(args) : throw new NotSupportedException(targetMethod?.Name);
    }
}

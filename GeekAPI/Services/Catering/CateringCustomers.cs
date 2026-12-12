using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.Services.Catering;

/// <summary>
/// Customers and contacts live in the business's Geek-Accounting workspace (Track P2.3). This finds or creates them there for a job
/// or a quote, sends edits through SaveClient and ClientContact, and puts what Geek-Accounting answered into the event-fed copy at once
/// so screens show it before the event arrives. Nothing here works until the business has connected Geek-Accounting.
/// </summary>
public sealed class CateringCustomers(
    IAccountGoBooks books,
    ICateringBusinessStore businesses,
    GeekAPI.Auth.ICateringBusinessContext active,
    ICateringLedgerStore ledger,
    ICateringJobStore jobs,
    ICateringBooksEventStore copy,
    ILogger<CateringCustomers> logger)
{
    /// <summary>What staff see when the business has not connected Geek-Accounting yet.</summary>
    public const string ConnectFirst = "Connect Geek-Accounting in Settings first.";

    /// <summary>What a guest sees instead. A guest screen never names Geek-Accounting.</summary>
    public const string OrderingClosed = "Online ordering isn't open yet. Call us or request a quote.";

    public async Task<Result<bool>> RequireConnectedAsync(CancellationToken ct = default)
    {
        if (!books.IsConfigured || active.BusinessId is not { } businessId)
            return Result<bool>.Failure(ConnectFirst, CateringFailureCodes.NotConnected);
        var business = await businesses.GetAsync(businessId, ct);
        if (!business.IsSuccess)
            return Result<bool>.Failure(business.Error ?? "The business could not be read.", business.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        return business.Value!.Accounting is null
            ? Result<bool>.Failure(ConnectFirst, CateringFailureCodes.NotConnected)
            : Result<bool>.Success(true);
    }

    /// <summary>
    /// The Geek-Accounting customer and contact for a job or quote: the ones named by id, or new ones created from the words given.
    /// A contact named alongside an existing customer is added to it; with no contact named, the customer's primary contact is used.
    /// </summary>
    public async Task<Result<(string CustomerId, string? ContactId)>> ResolveAsync(CateringCustomerChoice choice, CancellationToken ct = default)
    {
        var connected = await RequireConnectedAsync(ct);
        if (!connected.IsSuccess) return Fail<(string, string?)>(connected.Error, connected.ErrorCode);

        var contactName = Blank(choice.ContactName);
        if (Blank(choice.CustomerId) is { } customerId)
        {
            var customer = await ledger.GetCustomerAsync(customerId, ct);
            if (!customer.IsSuccess) return Fail<(string, string?)>(customer.Error, customer.ErrorCode);
            if (Blank(choice.ContactId) is { } contactId)
            {
                return customer.Value!.Contacts.Any(c => c.Id == contactId)
                    ? Ok(customerId, contactId)
                    : Result<(string, string?)>.Failure("That contact is not one of the customer's.", CateringFailureCodes.InvalidRequest);
            }
            if (contactName is null)
                return Ok(customerId, customer.Value!.Contacts.FirstOrDefault(c => c.IsPrimary)?.Id ?? customer.Value.Contacts.FirstOrDefault()?.Id);

            var before = customer.Value!.Contacts.Select(c => c.Id).ToHashSet();
            var added = await SaveAndCopyAsync(books.SaveContactAsync(customerId,
                new SaveCateringContactCommand(null, contactName, choice.ContactEmail, choice.ContactPhone, false, false), ct), ct);
            if (!added.IsSuccess) return Fail<(string, string?)>(added.Error, added.ErrorCode);
            return Ok(customerId, added.Value!.Contacts.FirstOrDefault(c => !before.Contains(c.Id))?.Id);
        }

        var name = Blank(choice.CustomerName) ?? contactName;
        if (name is null)
            return Result<(string, string?)>.Failure("Choose the customer, or enter a new one.", CateringFailureCodes.InvalidRequest);
        var created = await SaveAndCopyAsync(books.SaveCustomerAsync(new SaveCateringCustomerCommand(null, name, choice.ContactEmail, choice.ContactPhone), ct), ct);
        if (!created.IsSuccess) return Fail<(string, string?)>(created.Error, created.ErrorCode);
        var primary = created.Value!.Contacts.FirstOrDefault(c => c.IsPrimary) ?? created.Value.Contacts.FirstOrDefault();
        if (primary is null) return Ok(created.Value.CustomerId, null);

        // Geek-Accounting names a new customer's primary contact after the customer; make it the person who is ordering.
        if (contactName is not null || Blank(choice.ContactPhone) is not null)
        {
            var person = await SaveAndCopyAsync(books.SaveContactAsync(created.Value.CustomerId,
                new SaveCateringContactCommand(primary.Id, contactName ?? name, choice.ContactEmail, choice.ContactPhone, true, primary.IsBillTo), ct), ct);
            if (!person.IsSuccess)
                logger.LogWarning("Geek-Accounting customer {CustomerId} was created; its contact was not updated: {Error}", created.Value.CustomerId, person.Error);
        }
        return Ok(created.Value.CustomerId, primary.Id);
    }

    /// <summary>A quote that is still a lead gets its customer from what the guest gave, before it is sent or confirmed.</summary>
    public async Task<Result<CateringQuote>> EnsureQuoteCustomerAsync(Guid leadId, CancellationToken ct = default)
    {
        var connected = await RequireConnectedAsync(ct);
        if (!connected.IsSuccess) return Fail<CateringQuote>(connected.Error, connected.ErrorCode);
        var quote = await jobs.GetQuoteAsync(leadId, ct);
        if (!quote.IsSuccess || quote.Value!.CustomerId is not null) return quote;
        if (quote.Value.Requester is not { } requester)
            return Result<CateringQuote>.Failure("This quote has no customer yet. Add one first.", CateringFailureCodes.InvalidRequest);
        var resolved = await ResolveAsync(new CateringCustomerChoice(null, null, requester.Company, requester.Name, requester.Email, requester.Phone), ct);
        if (!resolved.IsSuccess) return Fail<CateringQuote>(resolved.Error, resolved.ErrorCode);
        return await jobs.AttachCustomerAsync(leadId, new AttachCateringCustomerCommand(resolved.Value.CustomerId, resolved.Value.ContactId), ct);
    }

    public async Task<Result<CateringCustomer>> SaveCustomerAsync(SaveCateringCustomerCommand command, CancellationToken ct = default)
    {
        var connected = await RequireConnectedAsync(ct);
        if (!connected.IsSuccess) return Fail<CateringCustomer>(connected.Error, connected.ErrorCode);
        if (Blank(command.Name) is null)
            return Result<CateringCustomer>.Failure("Enter the customer's name.", CateringFailureCodes.InvalidRequest);
        var saved = await SaveAndCopyAsync(books.SaveCustomerAsync(command, ct), ct);
        return saved.IsSuccess ? await ledger.GetCustomerAsync(saved.Value!.CustomerId, ct) : Fail<CateringCustomer>(saved.Error, saved.ErrorCode);
    }

    public async Task<Result<CateringCustomer>> SaveContactAsync(string customerId, SaveCateringContactCommand command, CancellationToken ct = default)
    {
        var connected = await RequireConnectedAsync(ct);
        if (!connected.IsSuccess) return Fail<CateringCustomer>(connected.Error, connected.ErrorCode);
        if (Blank(command.Name) is null)
            return Result<CateringCustomer>.Failure("Enter the contact's name.", CateringFailureCodes.InvalidRequest);
        var saved = await SaveAndCopyAsync(books.SaveContactAsync(customerId, command, ct), ct);
        return saved.IsSuccess ? await ledger.GetCustomerAsync(customerId, ct) : Fail<CateringCustomer>(saved.Error, saved.ErrorCode);
    }

    public async Task<Result<CateringCustomer>> LinkContactAsync(string customerId, LinkCateringContactCommand command, CancellationToken ct = default)
    {
        var connected = await RequireConnectedAsync(ct);
        if (!connected.IsSuccess) return Fail<CateringCustomer>(connected.Error, connected.ErrorCode);
        if (Blank(command.ContactId) is null)
            return Result<CateringCustomer>.Failure("Choose the contact to add.", CateringFailureCodes.InvalidRequest);
        var saved = await SaveAndCopyAsync(books.LinkContactAsync(customerId, command, ct), ct);
        return saved.IsSuccess ? await ledger.GetCustomerAsync(customerId, ct) : Fail<CateringCustomer>(saved.Error, saved.ErrorCode);
    }

    public async Task<Result<CateringCustomer>> RemoveContactAsync(string customerId, string contactId, CancellationToken ct = default)
    {
        var connected = await RequireConnectedAsync(ct);
        if (!connected.IsSuccess) return Fail<CateringCustomer>(connected.Error, connected.ErrorCode);
        var saved = await SaveAndCopyAsync(books.RemoveContactAsync(customerId, contactId, ct), ct);
        return saved.IsSuccess ? await ledger.GetCustomerAsync(customerId, ct) : Fail<CateringCustomer>(saved.Error, saved.ErrorCode);
    }

    /// <summary>
    /// Creates the business's earlier accounts and contacts (from before P2.3) in its Geek-Accounting workspace and points their jobs
    /// at them. Each account is linked as soon as it is created, so a later run picks up where an interrupted one stopped.
    /// </summary>
    public async Task<Result<int>> ImportEarlierCustomersAsync(CancellationToken ct = default)
    {
        var connected = await RequireConnectedAsync(ct);
        if (!connected.IsSuccess) return Fail<int>(connected.Error, connected.ErrorCode);
        var people = await ledger.ListLegacyPeopleAsync(ct);
        if (!people.IsSuccess) return Fail<int>(people.Error, people.ErrorCode);

        var imported = 0;
        foreach (var account in people.Value!.Accounts)
        {
            var created = await SaveAndCopyAsync(books.SaveCustomerAsync(new SaveCateringCustomerCommand(null, account.Name, account.BillingEmail, null), ct), ct);
            if (!created.IsSuccess) return Partial(imported, created);
            var links = new List<CateringLegacyContactLink>();
            var primary = created.Value!.Contacts.FirstOrDefault(c => c.IsPrimary);
            foreach (var (contact, index) in account.Contacts.Select((c, i) => (c, i)))
            {
                // The first contact becomes the primary contact Geek-Accounting made with the customer; the rest are added.
                var reuse = index == 0 ? primary?.Id : null;
                var before = created.Value.Contacts.Select(c => c.Id).ToHashSet();
                var saved = await SaveAndCopyAsync(books.SaveContactAsync(created.Value.CustomerId,
                    new SaveCateringContactCommand(reuse, contact.Name, contact.Email, contact.Phone, index == 0, false), ct), ct);
                if (!saved.IsSuccess) return Partial(imported, saved);
                var id = reuse ?? saved.Value!.Contacts.FirstOrDefault(c => !before.Contains(c.Id))?.Id;
                if (id is not null) links.Add(new CateringLegacyContactLink(contact.Id, id));
            }
            var linked = await ledger.LinkLegacyAsync(new LinkCateringLegacyCommand(account.Id, null, created.Value.CustomerId, links), ct);
            if (!linked.IsSuccess) return Partial(imported, linked);
            imported++;
        }

        foreach (var contact in people.Value.LooseContacts)
        {
            var resolved = await ResolveAsync(new CateringCustomerChoice(null, null, null, contact.Name, contact.Email, contact.Phone), ct);
            if (!resolved.IsSuccess) return Partial(imported, resolved);
            var links = resolved.Value.ContactId is { } contactId ? new List<CateringLegacyContactLink> { new(contact.Id, contactId) } : [];
            var linked = await ledger.LinkLegacyAsync(new LinkCateringLegacyCommand(null, contact.Id, resolved.Value.CustomerId, links), ct);
            if (!linked.IsSuccess) return Partial(imported, linked);
            imported++;
        }
        return Result<int>.Success(imported);
    }

    private Result<int> Partial<T>(int imported, Result<T> failed)
    {
        logger.LogWarning("Importing earlier customers stopped after {Count}: {Error}", imported, failed.Error);
        return Fail<int>(failed.Error, failed.ErrorCode);
    }

    /// <summary>Waits for Geek-Accounting's answer and, when it saved, writes it into the event-fed copy. A copy failure is logged, never fatal.</summary>
    private async Task<Result<SeedBooksCustomerCommand>> SaveAndCopyAsync(Task<Result<SeedBooksCustomerCommand>> save, CancellationToken ct)
    {
        var saved = await save;
        if (!saved.IsSuccess) return saved;
        var seeded = await copy.SeedCustomerAsync(saved.Value!, ct);
        if (!seeded.IsSuccess)
            logger.LogWarning("Geek-Accounting customer {CustomerId} saved; the copy waits for its event: {Error}", saved.Value!.CustomerId, seeded.Error);
        return saved;
    }

    private static Result<(string, string?)> Ok(string customerId, string? contactId) => Result<(string, string?)>.Success((customerId, contactId));

    private static Result<T> Fail<T>(string? error, string? code) =>
        Result<T>.Failure(error ?? "Geek-Accounting failed.", code ?? CateringFailureCodes.StoreUnavailable);

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

public sealed class CateringLedgerRepository(CateringDbContext db, TimeProvider clock) : ICateringLedgerStore
{
    public async Task<Result<IReadOnlyList<CateringCustomer>>> ListCustomersAsync(string? search, CancellationToken ct = default)
    {
        var query = db.BooksCustomers.AsNoTracking().Where(x => !x.Archived);
        var term = Blank(search);
        if (term is not null)
        {
            var pattern = "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(x => EF.Functions.ILike(x.Name, pattern)
                || (x.Email != null && EF.Functions.ILike(x.Email, pattern))
                || (x.Phone != null && EF.Functions.ILike(x.Phone, pattern))
                || db.BooksContacts.Any(c => c.CustomerId == x.CustomerId && !c.Deleted
                    && (EF.Functions.ILike(c.Name, pattern) || (c.Email != null && EF.Functions.ILike(c.Email, pattern))
                        || (c.Phone != null && EF.Functions.ILike(c.Phone, pattern)))));
        }
        var rows = await query.OrderBy(x => x.Name).Take(term is null ? 500 : 25).ToListAsync(ct);
        return Result<IReadOnlyList<CateringCustomer>>.Success(await MapCustomersAsync(rows, ct));
    }

    public async Task<Result<CateringCustomer>> GetCustomerAsync(string customerId, CancellationToken ct = default)
    {
        var row = await db.BooksCustomers.AsNoTracking().FirstOrDefaultAsync(x => x.CustomerId == customerId, ct);
        return row is null
            ? Result<CateringCustomer>.Failure("That customer is not in Geek-Accounting.", CateringFailureCodes.NotFound)
            : Result<CateringCustomer>.Success((await MapCustomersAsync([row], ct))[0]);
    }

    public async Task<Result<CateringCustomer>> SaveCustomerSettingsAsync(string customerId, CateringCustomerSettings settings, CancellationToken ct = default)
    {
        var certificate = Blank(settings.TaxCertificate);
        if (settings.TaxExempt && certificate is null)
            return Result<CateringCustomer>.Failure("A tax-exempt customer needs its certificate.", CateringFailureCodes.InvalidRequest);
        var notes = Blank(settings.DefaultDeliveryNotes);
        if (notes is { Length: > 2000 })
            return Result<CateringCustomer>.Failure("Delivery notes are at most 2,000 characters.", CateringFailureCodes.InvalidRequest);
        if (!await db.BooksCustomers.AsNoTracking().AnyAsync(x => x.CustomerId == customerId, ct))
            return Result<CateringCustomer>.Failure("That customer is not in Geek-Accounting.", CateringFailureCodes.NotFound);

        var row = await db.CustomerSettings.FirstOrDefaultAsync(x => x.AccountGoCustomerId == customerId, ct);
        if (row is null)
        {
            row = new CateringCustomerSettingsRow { AccountGoCustomerId = customerId };
            db.CustomerSettings.Add(row);
        }
        row.TaxExempt = settings.TaxExempt;
        row.TaxCertificate = certificate;
        row.TaxCertificateExpiresOn = settings.TaxCertificateExpiresOn;
        row.PoRequired = settings.PoRequired;
        row.CostCenterRequired = settings.CostCenterRequired;
        row.PayLater = settings.PayLater;
        row.DefaultDeliveryNotes = notes;
        row.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return await GetCustomerAsync(customerId, ct);
    }

    public async Task<Result<CateringLegacyPeople>> ListLegacyPeopleAsync(CancellationToken ct = default)
    {
        var accounts = await db.Accounts.AsNoTracking().OrderBy(x => x.CreatedAt).ToListAsync(ct);
        var links = await db.AccountContacts.AsNoTracking().ToListAsync(ct);
        var contacts = await db.Contacts.AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        // Contacts a job names alongside its account belong with that account too.
        var used = await db.Fulfillments.AsNoTracking()
            .Where(x => x.ContactId != null)
            .Select(x => new { x.AccountId, ContactId = x.ContactId!.Value })
            .Union(db.Bookings.AsNoTracking().Where(x => x.ContactId != null).Select(x => new { x.AccountId, ContactId = x.ContactId!.Value }))
            .ToListAsync(ct);

        var byAccount = accounts.ToDictionary(a => a.Id, _ => new HashSet<Guid>());
        foreach (var link in links)
            if (byAccount.TryGetValue(link.AccountId, out var set)) set.Add(link.ContactId);
        var loose = new HashSet<Guid>();
        foreach (var pair in used)
        {
            if (pair.AccountId is Guid accountId && byAccount.TryGetValue(accountId, out var set)) set.Add(pair.ContactId);
            else loose.Add(pair.ContactId);
        }
        loose.ExceptWith(byAccount.Values.SelectMany(x => x));

        CateringLegacyContact Contact(Guid id) => contacts.TryGetValue(id, out var c)
            ? new CateringLegacyContact(c.Id, c.Name, c.Email, c.Phone)
            : new CateringLegacyContact(id, "Contact", null, null);
        var people = new CateringLegacyPeople(
            accounts.Select(a => new CateringLegacyAccount(a.Id, a.Name, a.BillingEmail, a.TaxExempt, a.TaxCertificate, a.TaxCertificateExpiresOn,
                byAccount[a.Id].Where(contacts.ContainsKey).Select(Contact).OrderBy(c => c.Name).ToList())).ToList(),
            loose.Where(contacts.ContainsKey).Select(Contact).OrderBy(c => c.Name).ToList());
        return Result<CateringLegacyPeople>.Success(people);
    }

    public async Task<Result<bool>> LinkLegacyAsync(LinkCateringLegacyCommand command, CancellationToken ct = default)
    {
        var customerId = Blank(command.CustomerId);
        if (customerId is null || (command.AccountId is null) == (command.LooseContactId is null))
            return Result<bool>.Failure("Link one earlier account or one loose contact to a Geek-Accounting customer.", CateringFailureCodes.InvalidRequest);
        var contactIds = command.Contacts.ToDictionary(x => x.ContactId, x => x.AccountGoContactId);

        // One request, one transaction (CateringTenantMiddleware): the jobs move and the old rows go together, or not at all.
        CateringAccountRow? account = null;
        if (command.AccountId is Guid accountId)
        {
            account = await db.Accounts.FirstOrDefaultAsync(x => x.Id == accountId, ct);
            if (account is null)
                return Result<bool>.Failure("That earlier account was already imported.", CateringFailureCodes.Conflict);
        }

        var bookings = await db.Bookings
            .Where(x => (command.AccountId != null && x.AccountId == command.AccountId)
                || (command.LooseContactId != null && x.AccountId == null && x.ContactId == command.LooseContactId))
            .ToListAsync(ct);
        foreach (var booking in bookings)
        {
            booking.AccountGoCustomerId = customerId;
            booking.AccountGoContactId = booking.ContactId is Guid c && contactIds.TryGetValue(c, out var cont) ? cont : null;
            booking.AccountId = null;
            booking.ContactId = null;
        }
        var fulfillments = await db.Fulfillments
            .Where(x => (command.AccountId != null && x.AccountId == command.AccountId)
                || (command.LooseContactId != null && x.AccountId == null && x.ContactId == command.LooseContactId))
            .ToListAsync(ct);
        foreach (var job in fulfillments)
        {
            job.AccountGoCustomerId = customerId;
            job.AccountGoContactId = job.ContactId is Guid c && contactIds.TryGetValue(c, out var cont) ? cont : null;
            job.AccountId = null;
            job.ContactId = null;
        }

        if (account is not null && (account.TaxExempt || account.TaxCertificate is not null)
            && !await db.CustomerSettings.AnyAsync(x => x.AccountGoCustomerId == customerId, ct))
        {
            db.CustomerSettings.Add(new CateringCustomerSettingsRow
            {
                AccountGoCustomerId = customerId,
                TaxExempt = account.TaxExempt && account.TaxCertificate is not null,
                TaxCertificate = account.TaxCertificate,
                TaxCertificateExpiresOn = account.TaxCertificateExpiresOn,
                UpdatedAt = clock.GetUtcNow().UtcDateTime,
            });
        }
        await db.SaveChangesAsync(ct);

        // The old rows go once nothing points at them.
        var doneContacts = contactIds.Keys.ToList();
        if (command.LooseContactId is Guid looseId) doneContacts.Add(looseId);
        if (account is not null)
            db.AccountContacts.RemoveRange(await db.AccountContacts.Where(x => x.AccountId == account.Id).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
        foreach (var contactId in doneContacts.Distinct())
        {
            var stillUsed = await db.Bookings.AnyAsync(x => x.ContactId == contactId, ct)
                || await db.Fulfillments.AnyAsync(x => x.ContactId == contactId, ct)
                || await db.AccountContacts.AnyAsync(x => x.ContactId == contactId, ct);
            if (!stillUsed && await db.Contacts.FirstOrDefaultAsync(x => x.Id == contactId, ct) is { } contact)
                db.Contacts.Remove(contact);
        }
        if (account is not null) db.Accounts.Remove(account);
        await db.SaveChangesAsync(ct);
        return Result<bool>.Success(true);
    }

    private async Task<IReadOnlyList<CateringCustomer>> MapCustomersAsync(IReadOnlyList<CateringBooksCustomerRow> rows, CancellationToken ct)
    {
        var ids = rows.Select(x => x.CustomerId).ToArray();
        var settings = await db.CustomerSettings.AsNoTracking().Where(x => ids.Contains(x.AccountGoCustomerId)).ToDictionaryAsync(x => x.AccountGoCustomerId, ct);
        var contacts = (await db.BooksContacts.AsNoTracking().Where(x => ids.Contains(x.CustomerId) && !x.Deleted).ToListAsync(ct))
            .GroupBy(x => x.CustomerId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<CateringCustomerContact>)g
                .OrderByDescending(c => c.IsPrimary).ThenBy(c => c.Name)
                .Select(c => new CateringCustomerContact(c.ContactId, c.Name, c.Email, c.Phone, c.IsPrimary, c.IsBillTo, c.Role))
                .ToList());
        return rows.Select(row => new CateringCustomer(
            row.CustomerId,
            row.Name,
            row.Email,
            row.Phone,
            row.Terms,
            row.CreditLimitCents,
            row.Archived,
            settings.TryGetValue(row.CustomerId, out var s) ? MapSettings(s) : CateringCustomerSettings.None,
            contacts.TryGetValue(row.CustomerId, out var list) ? list : [])).ToList();
    }

    private static CateringCustomerSettings MapSettings(CateringCustomerSettingsRow row) => new(
        row.TaxExempt, row.TaxCertificate, row.TaxCertificateExpiresOn, row.PoRequired, row.CostCenterRequired, row.PayLater, row.DefaultDeliveryNotes);

    public async Task<Result<CateringJobMoney>> JobMoneyAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var job = await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == fulfillmentId, ct);
        if (job is null)
            return Result<CateringJobMoney>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        var lines = await db.FulfillmentLines.AsNoTracking().Where(x => x.FulfillmentId == fulfillmentId).ToListAsync(ct);
        var payments = await db.Payments.AsNoTracking().Where(x => x.FulfillmentId == fulfillmentId).OrderBy(x => x.CreatedAt).ToListAsync(ct);
        var account = job.AccountGoCustomerId is { } customerId
            ? await db.CustomerSettings.AsNoTracking().FirstOrDefaultAsync(x => x.AccountGoCustomerId == customerId, ct)
            : null;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var applies = account is not null && CateringBalances.CertificateApplies(account.TaxExempt, account.TaxCertificateExpiresOn, today);
        var location = await db.Locations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == job.LocationId, ct);
        string? note = null;
        if (account is { TaxExempt: true, TaxCertificateExpiresOn: { } expiry } && expiry < today)
            note = $"The tax-exempt certificate expired on {expiry:yyyy-MM-dd}.";
        else if (applies)
            note = "Tax-exempt certificate on the customer.";
        var mappedLines = lines.Select(CateringJobRepository.ToLine).ToList();
        var mappedPayments = payments.Select(MapPayment).ToList();
        var applied = CateringBalances.Applied(mappedPayments);
        // Sprint 4.1: the money rules (charges, discount, line-by-line tax as Geek-Accounting computes it).
        // Sprint 4.2: each line and charge carries the Geek-Accounting tax it was saved with; catering keeps no rate of its own.
        var money = CateringMoney.Of(mappedLines, CateringCharges.Of(job.Charges), job.DeliveryFeeCents, CateringChargeTaxes.Of(job.ChargeTaxes), applies);
        if (!applies && note is null)
            note = money.TaxCents > 0 ? "Tax from Geek-Accounting, at the rates the lines were saved with." : "No Geek-Accounting tax applies to these lines.";
        return Result<CateringJobMoney>.Success(new CateringJobMoney(
            money.FoodCents,
            applied,
            CateringBalances.Due(money.TotalCents, applied),
            applies,
            note,
            mappedPayments,
            money.TaxCents,
            job.DeliveryFeeCents,
            money,
            CateringMargin.Of(mappedLines, money)));
    }

    public async Task<Result<CateringPayment>> RecordPaymentAsync(Guid fulfillmentId, RecordCateringPaymentCommand command, CancellationToken ct = default)
    {
        if (command.AmountCents <= 0)
            return Result<CateringPayment>.Failure("A payment amount has to be greater than zero.", CateringFailureCodes.InvalidRequest);
        if (command.Purpose is not (CateringPaymentPurposes.Deposit or CateringPaymentPurposes.Balance))
            return Result<CateringPayment>.Failure("A payment is a deposit or a balance.", CateringFailureCodes.InvalidRequest);
        var job = await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == fulfillmentId, ct);
        if (job is null)
            return Result<CateringPayment>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        if (job.BookingId is not Guid bookingId)
            return Result<CateringPayment>.Failure("That job has no booking to take a payment.", CateringFailureCodes.InvalidRequest);
        var row = new CateringPaymentRow
        {
            Id = Guid.NewGuid(),
            BookingId = bookingId,
            FulfillmentId = job.Id,
            AmountCents = command.AmountCents,
            Purpose = command.Purpose,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.Payments.Add(row);
        await db.SaveChangesAsync(ct);
        // Sprint 4.3: a payment fills installments in due order; the schedule follows.
        await new CateringJobRepository(db).RecalculateScheduleAsync(row.BookingId, ct);
        // 1.3: a delivered job whose completion step already found a balance completes when a payment clears it.
        if (job.Status == CateringJobStatuses.Delivered)
        {
            try
            {
                await CateringJobCompletion.TryCompleteAsync(db, clock, job.Id, ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // The job changed at the same moment; the payment stands and the job keeps the status it has.
                db.ChangeTracker.Clear();
            }
        }
        return Result<CateringPayment>.Success(MapPayment(row));
    }

    public async Task<Result<CateringPayment>> VoidPaymentAsync(Guid paymentId, VoidCateringPaymentCommand command, CancellationToken ct = default)
    {
        var reason = Blank(command.Reason);
        if (reason is null)
            return Result<CateringPayment>.Failure("A void needs a reason.", CateringFailureCodes.InvalidRequest);
        var row = await db.Payments.FirstOrDefaultAsync(x => x.Id == paymentId, ct);
        if (row is null)
            return Result<CateringPayment>.Failure("That payment does not exist.", CateringFailureCodes.NotFound);
        if (row.VoidedAt is not null)
            return Result<CateringPayment>.Failure("That payment is already void.", CateringFailureCodes.InvalidRequest);
        // P2.4: the money is in the books; it is reversed there, never only here.
        if (row.AccountGoReceiptId is not null)
            return Result<CateringPayment>.Failure(
                $"This payment is receipt {row.AccountGoReceiptId} in Geek-Accounting. Reverse it there.", CateringFailureCodes.Conflict);
        row.VoidedAt = clock.GetUtcNow().UtcDateTime;
        row.VoidReason = reason;
        await db.SaveChangesAsync(ct);
        await new CateringJobRepository(db).RecalculateScheduleAsync(row.BookingId, ct);
        return Result<CateringPayment>.Success(MapPayment(row));
    }

    public async Task<Result<IReadOnlyList<CateringUnsentPayment>>> UnsentPaymentsAsync(CancellationToken ct = default)
    {
        IReadOnlyList<CateringUnsentPayment> rows = await db.Payments.AsNoTracking()
            .Where(x => x.VoidedAt == null && x.AccountGoReceiptId == null && x.FulfillmentId != null)
            .OrderBy(x => x.CreatedAt)
            .Select(x => new CateringUnsentPayment(x.FulfillmentId!.Value, x.Id))
            .ToListAsync(ct);
        return Result<IReadOnlyList<CateringUnsentPayment>>.Success(rows);
    }

    public async Task<Result<CateringPayment>> SetPaymentBooksAsync(Guid paymentId, SetCateringPaymentBooksCommand command, CancellationToken ct = default)
    {
        var receiptId = Blank(command.ReceiptId);
        if (receiptId is null)
            return Result<CateringPayment>.Failure("A Geek-Accounting receipt id is required.", CateringFailureCodes.InvalidRequest);
        var row = await db.Payments.FirstOrDefaultAsync(x => x.Id == paymentId, ct);
        if (row is null)
            return Result<CateringPayment>.Failure("That payment does not exist.", CateringFailureCodes.NotFound);
        if (command.UnappliedCents < 0 || command.UnappliedCents > row.AmountCents)
            return Result<CateringPayment>.Failure("The unapplied amount is not part of this payment.", CateringFailureCodes.InvalidRequest);
        if (row.AccountGoReceiptId is { } existing && existing != receiptId)
            return Result<CateringPayment>.Failure($"This payment is already receipt {existing} in Geek-Accounting.", CateringFailureCodes.Conflict);
        if (row.AccountGoUnappliedCents is int before && command.UnappliedCents > before)
            return Result<CateringPayment>.Failure("An applied amount is never un-applied here.", CateringFailureCodes.Conflict);
        row.AccountGoReceiptId = receiptId;
        row.AccountGoUnappliedCents = command.UnappliedCents;
        await db.SaveChangesAsync(ct);
        return Result<CateringPayment>.Success(MapPayment(row));
    }

    public async Task<Result<IReadOnlyList<CateringDocumentInfo>>> ListFulfillmentDocumentsAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var rows = await db.Documents.AsNoTracking()
            .Where(x => x.FulfillmentId == fulfillmentId)
            .OrderByDescending(x => x.Revision)
            .ThenBy(x => x.Kind)
            .ToListAsync(ct);
        return Result<IReadOnlyList<CateringDocumentInfo>>.Success(rows.Select(MapDocument).ToList());
    }

    public async Task<Result<IReadOnlyList<CateringDocumentInfo>>> ListProposalDocumentsAsync(Guid proposalVersionId, CancellationToken ct = default)
    {
        var rows = await db.Documents.AsNoTracking()
            .Where(x => x.ProposalVersionId == proposalVersionId)
            .OrderBy(x => x.Kind)
            .ToListAsync(ct);
        return Result<IReadOnlyList<CateringDocumentInfo>>.Success(rows.Select(MapDocument).ToList());
    }

    public async Task<Result<CateringDocumentInfo>> SaveDocumentAsync(SaveCateringDocumentCommand command, CancellationToken ct = default)
    {
        if (!CateringDocumentKinds.IsKnown(command.Kind))
            return Result<CateringDocumentInfo>.Failure("That document kind is not one this store keeps.", CateringFailureCodes.InvalidRequest);
        if (command.Revision < 1)
            return Result<CateringDocumentInfo>.Failure("A document needs a revision.", CateringFailureCodes.InvalidRequest);
        if (command.Pdf is not { Length: > 0 })
            return Result<CateringDocumentInfo>.Failure("A document needs its PDF.", CateringFailureCodes.InvalidRequest);
        var fulfillment = command.FulfillmentId is not null;
        var proposal = command.ProposalVersionId is not null;
        if (fulfillment == proposal)
            return Result<CateringDocumentInfo>.Failure("A document belongs to one job revision or one proposal version.", CateringFailureCodes.InvalidRequest);
        if (command.Kind == CateringDocumentKinds.Proposal && fulfillment)
            return Result<CateringDocumentInfo>.Failure("A proposal PDF belongs to a proposal version.", CateringFailureCodes.InvalidRequest);
        if (command.Kind != CateringDocumentKinds.Proposal && proposal)
            return Result<CateringDocumentInfo>.Failure("A kitchen, floor, driver, invoice, or label PDF belongs to a job revision.", CateringFailureCodes.InvalidRequest);

        var existing = await db.Documents.AsNoTracking().FirstOrDefaultAsync(x =>
            x.VoidedAt == null
            && x.Kind == command.Kind
            && x.Revision == command.Revision
            && x.FulfillmentId == command.FulfillmentId
            && x.ProposalVersionId == command.ProposalVersionId, ct);
        if (existing is not null)
            return Result<CateringDocumentInfo>.Success(MapDocument(existing));

        var row = new CateringDocumentRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = command.FulfillmentId,
            ProposalVersionId = command.ProposalVersionId,
            Revision = command.Revision,
            Kind = command.Kind,
            Pdf = command.Pdf,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.Documents.Add(row);
        await db.SaveChangesAsync(ct);
        return Result<CateringDocumentInfo>.Success(MapDocument(row));
    }

    public async Task<Result<CateringDocumentFile>> GetDocumentAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.Documents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return row is null
            ? Result<CateringDocumentFile>.Failure("That document does not exist.", CateringFailureCodes.NotFound)
            : Result<CateringDocumentFile>.Success(new CateringDocumentFile(row.Pdf, row.Kind, row.Revision, row.FulfillmentId));
    }

    public async Task<Result<IReadOnlyList<CateringBooksDocument>>> ListBooksDocumentsAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var rows = await db.AccountGoDocuments.AsNoTracking()
            .Where(x => x.FulfillmentId == fulfillmentId)
            .OrderByDescending(x => x.Revision)
            .ThenBy(x => x.Kind)
            .ToListAsync(ct);
        return Result<IReadOnlyList<CateringBooksDocument>>.Success(rows.Select(MapBooksDocument).ToList());
    }

    public async Task<Result<CateringBooksDocument>> SaveBooksDocumentAsync(SaveCateringBooksDocumentCommand command, CancellationToken ct = default)
    {
        if (command.Kind != CateringBooksKinds.Invoice)
            return Result<CateringBooksDocument>.Failure("Only an invoice is sent to Geek-Accounting.", CateringFailureCodes.InvalidRequest);
        if (command.Revision < 1)
            return Result<CateringBooksDocument>.Failure("A Geek-Accounting record needs the job revision it was sent for.", CateringFailureCodes.InvalidRequest);
        var accountGoId = Blank(command.AccountGoId);
        if (accountGoId is null)
            return Result<CateringBooksDocument>.Failure("A Geek-Accounting record needs its AccountGo id.", CateringFailureCodes.InvalidRequest);
        if (!await db.Fulfillments.AsNoTracking().AnyAsync(x => x.Id == command.FulfillmentId, ct))
            return Result<CateringBooksDocument>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        var existing = await db.AccountGoDocuments.AsNoTracking().FirstOrDefaultAsync(x =>
            x.FulfillmentId == command.FulfillmentId && x.Kind == command.Kind && x.Revision == command.Revision, ct);
        if (existing is not null)
            return Result<CateringBooksDocument>.Failure(
                $"Revision {command.Revision} of this job was already sent to Geek-Accounting as {existing.AccountGoNumber ?? existing.AccountGoId}.",
                CateringFailureCodes.Conflict);
        var row = new CateringAccountGoDocumentRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = command.FulfillmentId,
            Revision = command.Revision,
            Kind = command.Kind,
            AccountGoId = accountGoId,
            AccountGoNumber = Blank(command.AccountGoNumber),
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.AccountGoDocuments.Add(row);
        await db.SaveChangesAsync(ct);
        return Result<CateringBooksDocument>.Success(MapBooksDocument(row));
    }

    public async Task<Result<IReadOnlyList<CateringBookingInvoice>>> BookingInvoicesAsync(Guid bookingId, CancellationToken ct = default)
    {
        var rows = await db.BookingInvoices.AsNoTracking().Where(x => x.BookingId == bookingId).OrderBy(x => x.CreatedAt).ToListAsync(ct);
        IReadOnlyList<CateringBookingInvoice> list = rows.Select(MapBookingInvoice).ToList();
        return Result<IReadOnlyList<CateringBookingInvoice>>.Success(list);
    }

    public async Task<Result<CateringBookingInvoice>> RecordBookingInvoiceAsync(RecordCateringBookingInvoiceCommand command, CancellationToken ct = default)
    {
        var accountGoId = Blank(command.AccountGoId);
        if (accountGoId is null)
            return Result<CateringBookingInvoice>.Failure("A Geek-Accounting record needs its id.", CateringFailureCodes.InvalidRequest);
        if (command.Kind is not (CateringInvoiceKinds.Invoice or CateringInvoiceKinds.Delta or CateringInvoiceKinds.Credit))
            return Result<CateringBookingInvoice>.Failure("A booking document is an invoice, a delta invoice or a credit note.", CateringFailureCodes.InvalidRequest);
        var now = clock.GetUtcNow().UtcDateTime;
        var row = new CateringBookingInvoiceRow
        {
            Id = Guid.NewGuid(), BookingId = command.BookingId, AccountGoId = accountGoId, Number = Blank(command.Number), Kind = command.Kind,
            CoveredCents = command.CoveredCents, Groups = CateringInvoiceLifecycle.GroupsJson(command.Groups), Revisions = command.Revisions, CreatedAt = now,
        };
        db.BookingInvoices.Add(row);
        // Events name Geek-Accounting documents, not bookings: the part it was sent from maps them back (receipts, balances).
        if (!await db.AccountGoDocuments.AnyAsync(x => x.AccountGoId == accountGoId, ct))
        {
            db.AccountGoDocuments.Add(new CateringAccountGoDocumentRow
            {
                Id = Guid.NewGuid(), FulfillmentId = command.FulfillmentId, Revision = Math.Max(1, command.Revision), Kind = command.Kind,
                AccountGoId = accountGoId, AccountGoNumber = Blank(command.Number), CreatedAt = now,
            });
        }
        await db.SaveChangesAsync(ct);
        return Result<CateringBookingInvoice>.Success(MapBookingInvoice(row));
    }

    public async Task<Result<CateringBookingInvoice>> UpdateBookingInvoiceAsync(Guid id, UpdateCateringBookingInvoiceCommand command, CancellationToken ct = default)
    {
        var row = await db.BookingInvoices.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return Result<CateringBookingInvoice>.Failure("That booking document does not exist.", CateringFailureCodes.NotFound);
        if (command.CoveredCents is int covered) row.CoveredCents = covered;
        if (command.Groups is { } groups) row.Groups = CateringInvoiceLifecycle.GroupsJson(groups);
        if (command.Revisions is { } revisions) row.Revisions = revisions;
        if (command.Voided && row.VoidedAt is null) row.VoidedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return Result<CateringBookingInvoice>.Success(MapBookingInvoice(row));
    }

    private static CateringBookingInvoice MapBookingInvoice(CateringBookingInvoiceRow row) => new(
        row.Id, row.BookingId, row.AccountGoId, row.Number, row.Kind, row.CoveredCents, CateringInvoiceLifecycle.GroupsOf(row.Groups), row.Revisions,
        row.CreatedAt, row.VoidedAt);

    private static CateringBooksDocument MapBooksDocument(CateringAccountGoDocumentRow row) => new(
        row.Id,
        row.FulfillmentId,
        row.Revision,
        row.Kind,
        row.AccountGoId,
        row.AccountGoNumber,
        row.CreatedAt);

    private static CateringPayment MapPayment(CateringPaymentRow row) => new(
        row.Id,
        row.BookingId,
        row.FulfillmentId,
        row.AmountCents,
        row.Purpose,
        row.VoidedAt,
        row.VoidReason,
        row.CreatedAt,
        row.AccountGoReceiptId,
        row.AccountGoUnappliedCents,
        row.PosPaymentId,
        row.MethodSummary,
        row.RefundedCents);

    private static CateringDocumentInfo MapDocument(CateringDocumentRow row) => new(
        row.Id,
        row.FulfillmentId,
        row.ProposalVersionId,
        row.Revision,
        row.Kind,
        row.VoidedAt,
        row.CreatedAt);

    private static string? Blank(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}

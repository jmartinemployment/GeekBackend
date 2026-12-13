using System.Globalization;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

/// <summary>
/// The active business's event-fed copy of its Geek-Accounting records (0163, Track P2.2). An event is recorded once by its id, in the
/// request's transaction, so a replay changes nothing; each copied row keeps the sequence of the event that wrote it, so an older event
/// arriving late never overwrites a newer one. The copy is never the truth.
/// </summary>
public sealed class CateringBooksEventRepository(CateringDbContext db, ICateringTenant tenant) : ICateringBooksEventStore
{
    /// <summary>
    /// Track P3.4: a Geek-POS event, once. merchant.onboarded marks the business's payment account ready (the setup checklist step
    /// turns done); a dispute opened or closed is kept for Today. Payment events are recorded here; Track P3.5 settles them.
    /// </summary>
    public async Task<Result<CateringBooksEventResult>> ApplyPosEventAsync(CateringPosEvent e, CancellationToken ct = default)
    {
        if (tenant.BusinessId is not { } business)
            return Result<CateringBooksEventResult>.Failure("No business is active.", CateringFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(e.EventId) || string.IsNullOrWhiteSpace(e.Type))
            return Result<CateringBooksEventResult>.Failure("That is not a Geek-POS event.", CateringFailureCodes.InvalidRequest);
        var recorded = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO geek_catering.pos_event_receipts (business_id, event_id, type, received_at)
            VALUES ({business}, {e.EventId}, {e.Type}, now())
            ON CONFLICT (business_id, event_id) DO NOTHING
            """, ct);
        if (recorded == 0) return Result<CateringBooksEventResult>.Success(new(true, []));
        var data = e.Data;
        try
        {
            switch (e.Type)
            {
                case CateringPosEventTypes.MerchantOnboarded:
                {
                    var merchant = Guid.Parse(Text(data, "merchantId", required: true)!);
                    var row = await db.Businesses.FirstOrDefaultAsync(x => x.Id == business, ct);
                    if (row is null || row.PosMerchantId != merchant) return Result<CateringBooksEventResult>.Success(new(false, []));
                    row.PosStatus = CateringPaymentsLink.Onboarded;
                    row.PosStatusDetail = null;
                    await db.SaveChangesAsync(ct);
                    return Result<CateringBooksEventResult>.Success(new(false, []));
                }
                case CateringPosEventTypes.DisputeOpened or CateringPosEventTypes.DisputeClosed:
                {
                    var posDispute = Guid.Parse(Text(data, "disputeId", required: true)!);
                    var dispute = await db.PosDisputes.FirstOrDefaultAsync(x => x.PosDisputeId == posDispute, ct);
                    var reference = Text(data, "reference");
                    var job = CateringPosEventTypes.JobOf(reference);
                    if (job is Guid j && !await db.Fulfillments.AsNoTracking().AnyAsync(x => x.Id == j, ct)) job = null;
                    if (dispute is null)
                    {
                        dispute = new GeekRepository.Data.Entities.Catering.CateringPosDisputeRow
                        {
                            BusinessId = business, Id = Guid.NewGuid(), PosDisputeId = posDispute, OpenedAt = DateTime.UtcNow,
                        };
                        db.PosDisputes.Add(dispute);
                    }
                    dispute.FulfillmentId = job ?? dispute.FulfillmentId;
                    dispute.Reference = reference ?? dispute.Reference;
                    dispute.Reason = Text(data, "reason") ?? dispute.Reason;
                    dispute.AmountCents = checked((int)(data.TryGetProperty("amountMinor", out var amount) && amount.TryGetInt64(out var minor) ? minor : dispute.AmountCents));
                    dispute.Currency = Text(data, "currency") ?? dispute.Currency;
                    if (data.TryGetProperty("respondBy", out var respond) && respond.ValueKind == JsonValueKind.String && respond.TryGetDateTime(out var by))
                        dispute.RespondBy = DateTime.SpecifyKind(by.ToUniversalTime(), DateTimeKind.Utc);
                    if (e.Type == CateringPosEventTypes.DisputeClosed)
                    {
                        dispute.Status = "closed";
                        dispute.ClosedAt = DateTime.UtcNow;
                        dispute.Outcome = Text(data, "outcome");
                    }
                    await db.SaveChangesAsync(ct);
                    return Result<CateringBooksEventResult>.Success(new(false, dispute.FulfillmentId is Guid f ? [f] : []));
                }
                case CateringPosEventTypes.PaymentCaptured:
                    return Result<CateringBooksEventResult>.Success(new(false, await CapturedAsync(data, ct)));
                case CateringPosEventTypes.PaymentRefunded:
                    return Result<CateringBooksEventResult>.Success(new(false, await RefundedAsync(data, ct)));
                default:
                    // payment.failed changes nothing here: no money was taken.
                    return Result<CateringBooksEventResult>.Success(new(false, []));
            }
        }
        catch (FormatException ex)
        {
            return Result<CateringBooksEventResult>.Failure(ex.Message, CateringFailureCodes.InvalidRequest);
        }
    }

    public async Task<Result<CateringBooksEventResult>> ApplyAsync(CateringBooksEvent e, CancellationToken ct = default)
    {
        if (tenant.BusinessId is not { } business)
            return Result<CateringBooksEventResult>.Failure("No business is active.", CateringFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(e.EventId) || e.Sequence < 0 || !CateringBooksEventTypes.All.Contains(e.Type))
            return Result<CateringBooksEventResult>.Failure("That is not a Geek-Accounting event catering knows.", CateringFailureCodes.InvalidRequest);

        var recorded = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO geek_catering.books_events (business_id, event_id, sequence, type)
            VALUES ({business}, {e.EventId}, {e.Sequence}, {e.Type})
            ON CONFLICT (business_id, event_id) DO NOTHING
            """, ct);
        if (recorded == 0) return Result<CateringBooksEventResult>.Success(new(true, []));

        var data = e.Data;
        try
        {
            switch (e.Type)
            {
                case CateringBooksEventTypes.CustomerChanged:
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO geek_catering.books_customers (business_id, customer_id, name, email, phone, terms, credit_limit_cents, archived, sequence)
                        VALUES ({business}, {Text(data, "customerId", required: true)}, {Text(data, "name") ?? ""}, {Text(data, "email")}, {Text(data, "phone")},
                                {Text(data, "terms")}, {Cents(data, "creditLimit")}, {Flag(data, "archived")}, {e.Sequence})
                        ON CONFLICT (business_id, customer_id) DO UPDATE SET
                            name = EXCLUDED.name, email = EXCLUDED.email, phone = EXCLUDED.phone, terms = EXCLUDED.terms,
                            credit_limit_cents = EXCLUDED.credit_limit_cents, archived = EXCLUDED.archived,
                            sequence = EXCLUDED.sequence, updated_at = now()
                        WHERE geek_catering.books_customers.sequence < EXCLUDED.sequence
                        """, ct);
                    return Result<CateringBooksEventResult>.Success(new(false, []));

                case CateringBooksEventTypes.ContactChanged:
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO geek_catering.books_contacts (business_id, contact_id, customer_id, name, email, phone, role, is_primary, is_bill_to, deleted, sequence)
                        VALUES ({business}, {Text(data, "contactId", required: true)}, {Text(data, "customerId", required: true)}, {Text(data, "name") ?? ""},
                                {Text(data, "email")}, {Text(data, "phone")}, {Text(data, "role")}, {Flag(data, "isPrimary")}, {Flag(data, "isBillTo")},
                                {Flag(data, "deleted")}, {e.Sequence})
                        ON CONFLICT (business_id, contact_id, customer_id) DO UPDATE SET
                            name = EXCLUDED.name, email = EXCLUDED.email, phone = EXCLUDED.phone, role = EXCLUDED.role,
                            is_primary = EXCLUDED.is_primary, is_bill_to = EXCLUDED.is_bill_to, deleted = EXCLUDED.deleted,
                            sequence = EXCLUDED.sequence, updated_at = now()
                        WHERE geek_catering.books_contacts.sequence < EXCLUDED.sequence
                        """, ct);
                    return Result<CateringBooksEventResult>.Success(new(false, []));

                case var invoice when CateringBooksEventTypes.IsInvoice(invoice):
                    var invoiceId = Text(data, "invoiceId", required: true)!;
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO geek_catering.books_invoices (business_id, invoice_id, customer_id, number, status, total_cents, balance_cents, reference, sequence)
                        VALUES ({business}, {invoiceId}, {Text(data, "customerId")}, {Text(data, "number")}, {Text(data, "status") ?? StatusOf(e.Type)},
                                {Cents(data, "total") ?? 0}, {Cents(data, "balanceDue") ?? 0}, {Text(data, "referenceNo")}, {e.Sequence})
                        ON CONFLICT (business_id, invoice_id) DO UPDATE SET
                            customer_id = EXCLUDED.customer_id, number = EXCLUDED.number, status = EXCLUDED.status,
                            total_cents = EXCLUDED.total_cents, balance_cents = EXCLUDED.balance_cents, reference = EXCLUDED.reference,
                            sequence = EXCLUDED.sequence, updated_at = now()
                        WHERE geek_catering.books_invoices.sequence < EXCLUDED.sequence
                        """, ct);
                    var jobs = await db.AccountGoDocuments.AsNoTracking()
                        .Where(x => x.AccountGoId == invoiceId)
                        .Select(x => x.FulfillmentId)
                        .Distinct()
                        .ToListAsync(ct);
                    return Result<CateringBooksEventResult>.Success(new(false, jobs));

                case CateringBooksEventTypes.TaxChanged:
                    // Sprint 4.2: the tax copy. A deleted tax arrives inactive; its rows stay, since saved lines may name it.
                    var taxId = Text(data, "taxId", required: true)!;
                    var rate = data.TryGetProperty("rate", out var rateProp) && rateProp.TryGetDecimal(out var r) ? r : 0m;
                    var active = !data.TryGetProperty("isActive", out var activeProp) || activeProp.ValueKind != JsonValueKind.False;
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO geek_catering.books_taxes (business_id, tax_id, name, rate, is_active, effective_from, retired_from, replaced_by_tax_id, sequence)
                        VALUES ({business}, {taxId}, {Text(data, "name") ?? taxId}, {rate}, {active}, {Day(data, "effectiveFrom")}, {Day(data, "retiredFrom")},
                                {Text(data, "replacedByTaxId")}, {e.Sequence})
                        ON CONFLICT (business_id, tax_id) DO UPDATE SET
                            name = EXCLUDED.name, rate = EXCLUDED.rate, is_active = EXCLUDED.is_active, effective_from = EXCLUDED.effective_from,
                            retired_from = EXCLUDED.retired_from, replaced_by_tax_id = EXCLUDED.replaced_by_tax_id,
                            sequence = EXCLUDED.sequence, updated_at = now()
                        WHERE geek_catering.books_taxes.sequence < EXCLUDED.sequence
                        """, ct);
                    return Result<CateringBooksEventResult>.Success(new(false, []));

                case CateringBooksEventTypes.AllocationCreated:
                    return Result<CateringBooksEventResult>.Success(new(false, await MirrorAllocationAsync(data, ct)));

                case CateringBooksEventTypes.ReceiptReversed:
                    return Result<CateringBooksEventResult>.Success(new(false, await ReverseReceiptAsync(data, ct)));

                case CateringBooksEventTypes.ReceiptRecorded:
                    // A receipt Geek-POS posted settles its payment; any other receipt counts once an allocation puts it on a job's invoice.
                    return Result<CateringBooksEventResult>.Success(new(false, await SettledAsync(data, ct)));

                default:
                    return Result<CateringBooksEventResult>.Success(new(false, []));
            }
        }
        catch (FormatException ex)
        {
            return Result<CateringBooksEventResult>.Failure(ex.Message, CateringFailureCodes.InvalidRequest);
        }
    }

    public async Task<Result<IReadOnlyList<CateringBooksInvoice>>> JobInvoicesAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var ids = await db.AccountGoDocuments.AsNoTracking()
            .Where(x => x.FulfillmentId == fulfillmentId)
            .OrderByDescending(x => x.Revision)
            .Select(x => x.AccountGoId)
            .ToListAsync(ct);
        if (ids.Count == 0) return Result<IReadOnlyList<CateringBooksInvoice>>.Success([]);
        var rows = await db.Database.SqlQuery<InvoiceRow>($"""
            SELECT invoice_id AS "InvoiceId", number AS "Number", status AS "Status", total_cents AS "TotalCents",
                   balance_cents AS "BalanceCents", updated_at AS "UpdatedAt"
            FROM geek_catering.books_invoices WHERE invoice_id = ANY({ids.ToArray()})
            """).ToListAsync(ct);
        IReadOnlyList<CateringBooksInvoice> ordered = ids
            .Select(id => rows.FirstOrDefault(r => r.InvoiceId == id))
            .OfType<InvoiceRow>()
            .Select(r => new CateringBooksInvoice(r.InvoiceId, r.Number, r.Status, r.TotalCents, r.BalanceCents, r.UpdatedAt))
            .ToList();
        return Result<IReadOnlyList<CateringBooksInvoice>>.Success(ordered);
    }

    public async Task<Result<bool>> SeedCustomerAsync(SeedBooksCustomerCommand command, CancellationToken ct = default)
    {
        if (tenant.BusinessId is not { } business)
            return Result<bool>.Failure("No business is active.", CateringFailureCodes.InvalidRequest);
        var customerId = command.CustomerId?.Trim();
        if (string.IsNullOrEmpty(customerId) || string.IsNullOrWhiteSpace(command.Name))
            return Result<bool>.Failure("A customer needs its Geek-Accounting id and name.", CateringFailureCodes.InvalidRequest);

        // Sequence 0 on a new row, and the row's own sequence kept on a changed one: the next event from Geek-Accounting always wins.
        // The request's own transaction (CateringTenantMiddleware) makes the customer and its contacts one write.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO geek_catering.books_customers (business_id, customer_id, name, email, phone, sequence)
            VALUES ({business}, {customerId}, {command.Name.Trim()}, {command.Email}, {command.Phone}, 0)
            ON CONFLICT (business_id, customer_id) DO UPDATE SET
                name = EXCLUDED.name, email = EXCLUDED.email, phone = EXCLUDED.phone, updated_at = now()
            """, ct);
        foreach (var contact in command.Contacts)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO geek_catering.books_contacts (business_id, contact_id, customer_id, name, email, phone, role, is_primary, is_bill_to, sequence)
                VALUES ({business}, {contact.Id}, {customerId}, {contact.Name}, {contact.Email}, {contact.Phone}, {contact.Role}, {contact.IsPrimary}, {contact.IsBillTo}, 0)
                ON CONFLICT (business_id, contact_id, customer_id) DO UPDATE SET
                    name = EXCLUDED.name, email = EXCLUDED.email, phone = EXCLUDED.phone, role = EXCLUDED.role,
                    is_primary = EXCLUDED.is_primary, is_bill_to = EXCLUDED.is_bill_to, deleted = false, updated_at = now()
                """, ct);
        }
        // Geek-Accounting answered every contact the customer has: one it no longer lists was removed from this customer only.
        if (command.ContactsComplete)
        {
            var kept = command.Contacts.Select(c => c.Id).ToArray();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE geek_catering.books_contacts SET deleted = true, is_primary = false, is_bill_to = false, updated_at = now()
                WHERE business_id = {business} AND customer_id = {customerId} AND NOT (contact_id = ANY({kept}))
                """, ct);
        }
        return Result<bool>.Success(true);
    }

    private sealed record InvoiceRow(string InvoiceId, string? Number, string Status, long TotalCents, long BalanceCents, DateTime UpdatedAt);

    private static string StatusOf(string type) => type switch
    {
        CateringBooksEventTypes.InvoiceVoided => "void",
        CateringBooksEventTypes.InvoicePaid => "paid",
        _ => "issued",
    };

    /// <summary>
    /// Sprint 4.3 and 4.8: a receipt recorded in Geek-Accounting (cash, check, ACH) and allocated to a job's invoice is a payment of that
    /// booking here too, so its schedule and Today follow without a reload. A receipt catering itself sent is already its payment.
    /// Returns the job whose screens change.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> MirrorAllocationAsync(JsonElement data, CancellationToken ct)
    {
        var receiptId = Text(data, "receiptId");
        var invoiceId = Text(data, "invoiceId");
        var amount = Cents(data, "amount") ?? 0;
        if (receiptId is null || invoiceId is null || amount <= 0) return [];
        if (await db.Payments.AsNoTracking().AnyAsync(x => x.AccountGoReceiptId == receiptId, ct)) return [];
        var job = await db.AccountGoDocuments.AsNoTracking().Where(x => x.AccountGoId == invoiceId)
            .Select(x => (Guid?)x.FulfillmentId).FirstOrDefaultAsync(ct);
        if (job is not Guid fulfillmentId) return [];
        var booking = await db.Fulfillments.AsNoTracking().Where(x => x.Id == fulfillmentId).Select(x => x.BookingId).FirstOrDefaultAsync(ct);
        if (booking is not Guid bookingId) return [];
        db.Payments.Add(new GeekRepository.Data.Entities.Catering.CateringPaymentRow
        {
            Id = Guid.NewGuid(), BookingId = bookingId, FulfillmentId = fulfillmentId, AmountCents = checked((int)amount),
            Purpose = CateringPaymentPurposes.Balance, CreatedAt = DateTime.UtcNow, AccountGoReceiptId = receiptId, AccountGoUnappliedCents = 0,
        });
        await db.SaveChangesAsync(ct);
        await new CateringJobRepository(db).RecalculateScheduleAsync(bookingId, ct);
        return [fulfillmentId];
    }

    /// <summary>
    /// A payment reversed in Geek-Accounting (Story 4.4): every payment here that receipt made is reversed with the reason, so it shows
    /// struck through, stops counting toward the booking's balance, and the schedule is recalculated. Returns the jobs whose screens change.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> ReverseReceiptAsync(JsonElement data, CancellationToken ct)
    {
        var receiptId = Text(data, "receiptId", required: true)!;
        var payments = await db.Payments.Where(x => x.AccountGoReceiptId == receiptId && x.VoidedAt == null).ToListAsync(ct);
        if (payments.Count == 0) return [];
        var reason = Text(data, "reason");
        var on = Day(data, "reversalDate");
        var note = $"in Geek-Accounting{(on is { } d ? $" on {d.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}" : "")}{(string.IsNullOrWhiteSpace(reason) ? "" : $": {reason.Trim()}")}";
        foreach (var payment in payments)
        {
            payment.VoidedAt = DateTime.UtcNow;
            payment.VoidReason = note.Length > 500 ? note[..500] : note;
        }
        await db.SaveChangesAsync(ct);
        var repository = new CateringJobRepository(db);
        foreach (var booking in payments.Select(p => p.BookingId).Distinct())
            await repository.RecalculateScheduleAsync(booking, ct);
        var jobs = payments.Where(p => p.FulfillmentId is not null).Select(p => p.FulfillmentId!.Value).Distinct().ToList();
        // A payment taken for the whole booking names no part: every part of that booking changes.
        foreach (var booking in payments.Where(p => p.FulfillmentId is null).Select(p => p.BookingId).Distinct())
            jobs.AddRange(await db.Fulfillments.AsNoTracking().Where(x => x.BookingId == booking).Select(x => x.Id).ToListAsync(ct));
        return jobs.Distinct().ToList();
    }

    /// <summary>
    /// Track P3.5: money Geek-POS captured for a job is the booking's payment at once, Paid (settling): the schedule counts it, and a
    /// draft job is confirmed. It is Settled in books when Geek-Accounting's receipt for it arrives. Answers the job whose screens change.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> CapturedAsync(JsonElement data, CancellationToken ct)
    {
        var paymentId = Guid.Parse(Text(data, "paymentId", required: true)!);
        if (await db.Payments.AsNoTracking().AnyAsync(x => x.PosPaymentId == paymentId, ct)) return [];
        if (CateringPosEventTypes.JobOf(Text(data, "reference")) is not Guid jobId) return [];
        var job = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == jobId, ct);
        if (job?.BookingId is not Guid bookingId) return [];
        var amount = checked((int)(data.TryGetProperty("amountMinor", out var a) && a.TryGetInt64(out var minor) ? minor : 0));
        if (amount <= 0) return [];
        var earlier = await db.Payments.AsNoTracking().AnyAsync(x => x.BookingId == bookingId && x.VoidedAt == null, ct);
        var hasDeposit = await db.Installments.AsNoTracking().AnyAsync(x => x.BookingId == bookingId && x.Kind == CateringInstallmentKinds.Deposit, ct);
        db.Payments.Add(new GeekRepository.Data.Entities.Catering.CateringPaymentRow
        {
            Id = Guid.NewGuid(), BookingId = bookingId, FulfillmentId = jobId, AmountCents = amount,
            Purpose = !earlier && hasDeposit ? CateringPaymentPurposes.Deposit : CateringPaymentPurposes.Balance,
            CreatedAt = DateTime.UtcNow, PosPaymentId = paymentId, MethodSummary = Text(data, "methodSummary"),
        });
        // Paying confirms a booking still waiting as a draft (a quote accepted with its deposit). A storefront order is settled by its checkout instead (Sprint 5.6): it is confirmed, waits for staff, or is refunded when its slot
        // filled while it was released.
        if (job.Status == CateringJobStatuses.Draft && job.Channel != CateringChannels.Storefront) job.Status = CateringJobStatuses.Confirmed;
        await db.SaveChangesAsync(ct);
        await new CateringJobRepository(db).RecalculateScheduleAsync(bookingId, ct);
        return [jobId];
    }

    /// <summary>Track P3.6: a refund through Geek-POS; the payment counts for less from now on (refundedMinor is the total so far).</summary>
    private async Task<IReadOnlyList<Guid>> RefundedAsync(JsonElement data, CancellationToken ct)
    {
        var paymentId = Guid.Parse(Text(data, "paymentId", required: true)!);
        var payment = await db.Payments.FirstOrDefaultAsync(x => x.PosPaymentId == paymentId, ct);
        if (payment is null) return [];
        var refunded = checked((int)(data.TryGetProperty("refundedMinor", out var r) && r.TryGetInt64(out var minor) ? minor : 0));
        payment.RefundedCents = Math.Clamp(Math.Max(payment.RefundedCents, refunded), 0, payment.AmountCents);
        await db.SaveChangesAsync(ct);
        await new CateringJobRepository(db).RecalculateScheduleAsync(payment.BookingId, ct);
        return payment.FulfillmentId is Guid f ? [f] : [];
    }

    /// <summary>
    /// Track P3.5: Geek-Accounting recorded the receipt Geek-POS posted for a payment (its reference is "pos:{payment id}"): the payment
    /// is Settled in books. Geek-POS already applied it to the invoice when there was one.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> SettledAsync(JsonElement data, CancellationToken ct)
    {
        var reference = Text(data, "referenceNo");
        var receiptId = Text(data, "receiptId");
        if (receiptId is null || reference is not { Length: > 4 } || !reference.StartsWith("pos:", StringComparison.Ordinal)
            || !Guid.TryParse(reference[4..], out var paymentId)) return [];
        var payment = await db.Payments.FirstOrDefaultAsync(x => x.PosPaymentId == paymentId, ct);
        if (payment is null || payment.AccountGoReceiptId is not null) return [];
        payment.AccountGoReceiptId = receiptId;
        payment.AccountGoUnappliedCents = 0;
        await db.SaveChangesAsync(ct);
        await new CateringJobRepository(db).RecalculateScheduleAsync(payment.BookingId, ct);
        return payment.FulfillmentId is Guid f ? [f] : [];
    }

    private static DateOnly? Day(JsonElement data, string name) =>
        Text(data, name) is { Length: >= 10 } text
            && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    public async Task<Result<int>> SeedTaxesAsync(IReadOnlyList<CateringBooksTax> taxes, CancellationToken ct = default)
    {
        if (tenant.BusinessId is not { } business)
            return Result<int>.Failure("No business is active.", CateringFailureCodes.InvalidRequest);
        foreach (var tax in taxes)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO geek_catering.books_taxes (business_id, tax_id, name, rate, is_active, effective_from, retired_from, replaced_by_tax_id, sequence)
                VALUES ({business}, {tax.Id}, {tax.Name}, {tax.Rate}, {tax.IsActive}, {tax.EffectiveFrom}, {tax.RetiredFrom}, {tax.ReplacedByTaxId}, 0)
                ON CONFLICT (business_id, tax_id) DO UPDATE SET
                    name = EXCLUDED.name, rate = EXCLUDED.rate, is_active = EXCLUDED.is_active, effective_from = EXCLUDED.effective_from,
                    retired_from = EXCLUDED.retired_from, replaced_by_tax_id = EXCLUDED.replaced_by_tax_id, updated_at = now()
                WHERE geek_catering.books_taxes.sequence = 0
                """, ct);
        }
        return Result<int>.Success(taxes.Count);
    }

    public async Task<Result<CateringTaxSettings>> TaxSettingsAsync(CancellationToken ct = default)
    {
        var mapping = await db.TaxCategories.AsNoTracking().ToDictionaryAsync(x => x.Category, x => x.AccountGoTaxId, ct);
        var itemCategories = await db.Items.AsNoTracking()
            .Where(x => x.TaxCategory != null && x.TaxCategory != "")
            .Select(x => x.TaxCategory!)
            .Distinct()
            .ToListAsync(ct);
        var fixedKeys = CateringTaxResolver.Fixed.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var categories = CateringTaxResolver.Fixed.Select(f => (f.Key, f.Label))
            .Concat(itemCategories.Concat(mapping.Keys).Where(c => !fixedKeys.Contains(c)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(c => (Key: c, Label: c)))
            .Select(c => new CateringTaxCategory(c.Key, c.Label, mapping.ContainsKey(c.Key), mapping.GetValueOrDefault(c.Key)))
            .ToList();
        var taxes = await db.BooksTaxes.AsNoTracking().OrderBy(x => x.Name).ThenBy(x => x.EffectiveFrom)
            .Select(x => new CateringBooksTax(x.TaxId, x.Name, x.Rate, x.IsActive, x.EffectiveFrom, x.RetiredFrom, x.ReplacedByTaxId))
            .ToListAsync(ct);
        return Result<CateringTaxSettings>.Success(new CateringTaxSettings(categories, taxes));
    }

    public async Task<Result<CateringTaxSettings>> SetTaxCategoryAsync(SetCateringTaxCategoryCommand command, CancellationToken ct = default)
    {
        var category = command.Category?.Trim();
        if (string.IsNullOrEmpty(category) || category.Length > 50)
            return Result<CateringTaxSettings>.Failure("Name the tax category (at most 50 characters).", CateringFailureCodes.InvalidRequest);
        var taxId = string.IsNullOrWhiteSpace(command.TaxId) ? null : command.TaxId.Trim();
        if (taxId is not null && !await db.BooksTaxes.AsNoTracking().AnyAsync(x => x.TaxId == taxId && x.IsActive, ct))
            return Result<CateringTaxSettings>.Failure("That is not an active tax of this business's Geek-Accounting workspace.", CateringFailureCodes.InvalidRequest);
        var row = await db.TaxCategories.FirstOrDefaultAsync(x => x.Category == category, ct);
        if (row is null) db.TaxCategories.Add(new() { Category = category, AccountGoTaxId = taxId, UpdatedAt = DateTime.UtcNow });
        else
        {
            row.AccountGoTaxId = taxId;
            row.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        return await TaxSettingsAsync(ct);
    }

    private static string? Text(JsonElement data, string name, bool required = false)
    {
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            var text = value.ToString().Trim();
            if (text.Length > 0) return text;
        }
        return required ? throw new FormatException($"The event is missing {name}.") : null;
    }

    private static bool Flag(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>A money amount in dollars (Geek-Accounting's unit) as whole cents, rounded half away from zero.</summary>
    private static long? Cents(JsonElement data, string name)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(name, out var value)) return null;
        decimal amount;
        if (value.ValueKind == JsonValueKind.Number) amount = value.GetDecimal();
        else if (value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)) amount = parsed;
        else return null;
        return (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);
    }
}

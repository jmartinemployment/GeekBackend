using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.Services.Catering;

/// <summary>
/// Sends catering's invoices to Geek-Accounting and keeps the ids it answers. A job bills its own Geek-Accounting customer (P2.3);
/// a job revision becomes at most one draft invoice.
/// </summary>
public sealed class CateringBooksService(
    ICateringJobStore jobs,
    ICateringLedgerStore ledger,
    IAccountGoBooks books,
    ICateringBusinessStore businesses,
    GeekAPI.Auth.ICateringBusinessContext active,
    ICateringBooksEventStore copy,
    TimeProvider clock,
    ILogger<CateringBooksService> logger)
{
    private const string NotConnected = "Geek-Accounting is not set up on GeekAPI (GEEK_ACCOUNTING_URL and CLIENT_SECRET_GEEKCATER).";

    public async Task<Result<CateringJobBooks>> ForJobAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var job = await jobs.GetJobAsync(fulfillmentId, ct);
        if (!job.IsSuccess || job.Value is null)
            return Result<CateringJobBooks>.Failure(job.Error ?? "That job does not exist.", job.ErrorCode ?? CateringFailureCodes.NotFound);
        var customerId = job.Value.CustomerId;
        var documents = await ledger.ListBooksDocumentsAsync(fulfillmentId, ct);
        if (!documents.IsSuccess || documents.Value is null)
            return Result<CateringJobBooks>.Failure(documents.Error ?? "The job's Geek-Accounting records could not be read.", documents.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        // The event-fed copy (P2.2); when it cannot be read the job still shows what catering sent.
        var invoices = await copy.JobInvoicesAsync(fulfillmentId, ct);
        return Result<CateringJobBooks>.Success(new CateringJobBooks(books.IsConfigured, customerId, documents.Value, invoices.IsSuccess ? invoices.Value : []));
    }

    /// <summary>
    /// The invoice lifecycle (Sprint 4.7): one Geek-Accounting invoice per booking, kept in step with its parts' revisions.
    /// - No invoice yet: a draft is created.
    /// - The invoice is a draft: its lines are replaced.
    /// - Issued, nothing allocated: it is voided and the replacement issued (Geek-Accounting's own rule: issued invoices can't be edited).
    /// - Anything allocated: an increase goes on a delta invoice and a decrease on a credit note, by tax.
    /// Issuing, voiding and credit notes need the owner's newer consent; without it catering changes nothing issued and says what staff do
    /// in Geek-Accounting. Revising never leaves two open invoices for the same work.
    /// </summary>
    public async Task<Result<CateringInvoiceOutcome>> SendInvoiceAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var prepared = await PrepareAsync(fulfillmentId, ct);
        if (!prepared.IsSuccess) return Result<CateringInvoiceOutcome>.Failure(prepared.Error!, prepared.ErrorCode!);
        var (job, bookingId, customerId, draft, target, total, revisions, live, states, grant) = prepared.Value!;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var openInvoices = live.Where(d => d.Kind != CateringInvoiceKinds.Credit).ToList();
        var credits = live.Where(d => d.Kind == CateringInvoiceKinds.Credit).ToList();

        // Nothing yet: a draft.
        if (openInvoices.Count == 0 && credits.Count == 0)
        {
            var created = await books.CreateDraftInvoiceAsync(draft, ct);
            if (!created.IsSuccess) return Fail(created.Error, created.ErrorCode);
            var recorded = await RecordAsync(bookingId, job, created.Value!, CateringInvoiceKinds.Invoice, total, target, revisions, ct);
            return recorded.IsSuccess
                ? Done($"Draft invoice {created.Value!.Number ?? created.Value.Id} is in Geek-Accounting.", recorded.Value!)
                : Result<CateringInvoiceOutcome>.Failure(recorded.Error!, recorded.ErrorCode!);
        }

        // The invoice is still a draft: replace its lines.
        if (openInvoices.Count == 1 && credits.Count == 0 && states[openInvoices[0].AccountGoId].IsDraft)
        {
            var doc = openInvoices[0];
            var replaced = await books.ReplaceDraftInvoiceAsync(doc.AccountGoId, draft, ct);
            if (!replaced.IsSuccess) return Fail(replaced.Error, replaced.ErrorCode);
            var updated = await ledger.UpdateBookingInvoiceAsync(doc.Id, new UpdateCateringBookingInvoiceCommand(total, target, revisions, false), ct);
            return updated.IsSuccess
                ? Done($"Draft invoice {doc.Number ?? doc.AccountGoId} now carries {revisions}.", updated.Value!)
                : Result<CateringInvoiceOutcome>.Failure(updated.Error!, updated.ErrorCode!);
        }

        var allocated = credits.Count > 0 || openInvoices.Any(d => states[d.AccountGoId].Allocated);
        if (!allocated)
        {
            // Issued and nothing allocated: void it and issue the replacement.
            if (!grant.CanRunInvoiceLifecycle)
                return Result<CateringInvoiceOutcome>.Failure(
                    $"Invoice {string.Join(", ", openInvoices.Select(d => d.Number ?? d.AccountGoId))} is issued. Approve the newer Geek-Accounting access in " +
                    "Settings › Geek-Accounting so catering can void it and issue the replacement, or void it in Geek-Accounting and send again.",
                    CateringFailureCodes.Conflict);
            foreach (var doc in openInvoices.Where(d => !states[d.AccountGoId].IsDraft))
            {
                var voided = await books.VoidInvoiceAsync(doc.AccountGoId, today, ct);
                if (!voided.IsSuccess) return Fail(voided.Error, voided.ErrorCode);
                await ledger.UpdateBookingInvoiceAsync(doc.Id, new UpdateCateringBookingInvoiceCommand(null, null, null, true), ct);
            }
            var replacementDraft = openInvoices.FirstOrDefault(d => states[d.AccountGoId].IsDraft);
            AccountGoInvoiceRef replacement;
            if (replacementDraft is not null)
            {
                var replaced = await books.ReplaceDraftInvoiceAsync(replacementDraft.AccountGoId, draft, ct);
                if (!replaced.IsSuccess) return Fail(replaced.Error, replaced.ErrorCode);
                await ledger.UpdateBookingInvoiceAsync(replacementDraft.Id, new UpdateCateringBookingInvoiceCommand(null, null, null, true), ct);
                replacement = replaced.Value!;
            }
            else
            {
                var created = await books.CreateDraftInvoiceAsync(draft, ct);
                if (!created.IsSuccess) return Fail(created.Error, created.ErrorCode);
                replacement = created.Value!;
            }
            var issued = await books.IssueInvoiceAsync(replacement.Id, ct);
            if (!issued.IsSuccess) return Fail(issued.Error, issued.ErrorCode);
            var recorded = await RecordAsync(bookingId, job, issued.Value!, CateringInvoiceKinds.Invoice, total, target, revisions, ct);
            return recorded.IsSuccess
                ? Done($"Voided {string.Join(", ", openInvoices.Select(d => d.Number ?? d.AccountGoId))} and issued {issued.Value!.Number ?? issued.Value.Id} for {revisions}.", recorded.Value!)
                : Result<CateringInvoiceOutcome>.Failure(recorded.Error!, recorded.ErrorCode!);
        }

        // Something is allocated: a delta invoice for an increase, a credit note for a decrease, by tax.
        var difference = CateringInvoiceLifecycle.Difference(target, live);
        if (difference.Count == 0)
            return Result<CateringInvoiceOutcome>.Success(new CateringInvoiceOutcome("Geek-Accounting already carries this booking's total.", []));
        if (!grant.CanRunInvoiceLifecycle)
            return Result<CateringInvoiceOutcome>.Failure(
                "Payments are already applied to this booking's invoice, so the change needs a delta invoice or a credit note. Approve the newer " +
                "Geek-Accounting access in Settings › Geek-Accounting, or make it in Geek-Accounting.",
                CateringFailureCodes.Conflict);
        var documents = new List<CateringBookingInvoice>();
        var messages = new List<string>();
        var more = difference.Where(g => g.SubtotalCents > 0).ToList();
        if (more.Count > 0)
        {
            var lines = more.Select(g => new AccountGoInvoiceLineDraft(g.IsGratuity ? "Gratuity, changes" : $"Changes for {revisions}", 1,
                g.SubtotalCents / 100m, g.TaxId, g.IsGratuity)).ToList();
            var created = await books.CreateDraftInvoiceAsync(draft with { Lines = lines, ReferenceNo = $"{draft.ReferenceNo} changes" }, ct);
            if (!created.IsSuccess) return Fail(created.Error, created.ErrorCode);
            var issued = await books.IssueInvoiceAsync(created.Value!.Id, ct);
            if (!issued.IsSuccess) return Fail(issued.Error, issued.ErrorCode);
            var recorded = await RecordAsync(bookingId, job, issued.Value!, CateringInvoiceKinds.Delta, more.Sum(g => g.SubtotalCents), more, revisions, ct);
            if (!recorded.IsSuccess) return Result<CateringInvoiceOutcome>.Failure(recorded.Error!, recorded.ErrorCode!);
            documents.Add(recorded.Value!);
            messages.Add($"Issued delta invoice {issued.Value!.Number ?? issued.Value.Id}.");
        }
        var less = difference.Where(g => g.SubtotalCents < 0).ToList();
        if (less.Count > 0)
        {
            var source = openInvoices.LastOrDefault(d => !states[d.AccountGoId].IsDraft) ?? openInvoices.Last();
            var amount = less.Sum(g => -g.SubtotalCents) / 100m;
            var credit = new AccountGoCreditDraft(customerId, source.AccountGoId, today, $"Catering booking change: {revisions}",
                less.Select(g => new AccountGoCreditLine(g.IsGratuity ? "Gratuity, changes" : $"Changes for {revisions}", -g.SubtotalCents / 100m, g.TaxId)).ToList());
            var posted = await books.PostCreditNoteAsync(credit, Math.Min(amount, states[source.AccountGoId].Balance), ct);
            if (!posted.IsSuccess) return Fail(posted.Error, posted.ErrorCode);
            var recorded = await RecordAsync(bookingId, job, new AccountGoInvoiceRef(posted.Value!, null), CateringInvoiceKinds.Credit,
                less.Sum(g => g.SubtotalCents), less.Select(g => g with { SubtotalCents = -g.SubtotalCents }).ToList(), revisions, ct);
            if (!recorded.IsSuccess) return Result<CateringInvoiceOutcome>.Failure(recorded.Error!, recorded.ErrorCode!);
            documents.Add(recorded.Value!);
            messages.Add($"Posted credit note {posted.Value} against {source.Number ?? source.AccountGoId}.");
        }
        return Result<CateringInvoiceOutcome>.Success(new CateringInvoiceOutcome(string.Join(" ", messages), documents));
    }

    /// <summary>The booking's documents (Sprint 4.7), and the consent the business's Geek-Accounting owner gave.</summary>
    public async Task<Result<CateringBookingBooks>> BookingAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var job = await jobs.GetJobAsync(fulfillmentId, ct);
        if (!job.IsSuccess || job.Value is null)
            return Result<CateringBookingBooks>.Failure(job.Error ?? "That job does not exist.", job.ErrorCode ?? CateringFailureCodes.NotFound);
        if (job.Value.BookingId is not Guid bookingId) return Result<CateringBookingBooks>.Success(new CateringBookingBooks([], null));
        var docs = await ledger.BookingInvoicesAsync(bookingId, ct);
        if (!docs.IsSuccess) return Result<CateringBookingBooks>.Failure(docs.Error!, docs.ErrorCode!);
        var grant = books.IsConfigured ? await books.GrantAsync(ct) : null;
        return Result<CateringBookingBooks>.Success(new CateringBookingBooks(docs.Value!, grant is { IsSuccess: true } ? grant.Value : null));
    }

    /// <summary>Issues the booking's draft invoice (Sprint 4.7); needs the newer consent.</summary>
    public async Task<Result<CateringInvoiceOutcome>> IssueInvoiceAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var prepared = await PrepareAsync(fulfillmentId, ct);
        if (!prepared.IsSuccess) return Result<CateringInvoiceOutcome>.Failure(prepared.Error!, prepared.ErrorCode!);
        var (_, _, _, _, _, _, _, live, states, grant) = prepared.Value!;
        var draftDoc = live.FirstOrDefault(d => d.Kind != CateringInvoiceKinds.Credit && states[d.AccountGoId].IsDraft);
        if (draftDoc is null) return Result<CateringInvoiceOutcome>.Failure("This booking has no draft invoice to issue. Send it first.", CateringFailureCodes.InvalidRequest);
        if (!grant.CanRunInvoiceLifecycle)
            return Result<CateringInvoiceOutcome>.Failure(
                "Approve the newer Geek-Accounting access in Settings › Geek-Accounting to issue from catering, or issue it in Geek-Accounting.",
                CateringFailureCodes.Conflict);
        var issued = await books.IssueInvoiceAsync(draftDoc.AccountGoId, ct);
        if (!issued.IsSuccess) return Fail(issued.Error, issued.ErrorCode);
        return Done($"Invoice {issued.Value!.Number ?? draftDoc.Number ?? draftDoc.AccountGoId} is issued in Geek-Accounting.", draftDoc);
    }

    private sealed record Prepared(
        CateringJob Job, Guid BookingId, string CustomerId, AccountGoInvoiceDraft Draft, IReadOnlyList<CateringInvoiceGroup> Target, int Total,
        string Revisions, IReadOnlyList<CateringBookingInvoice> Live, IReadOnlyDictionary<string, AccountGoInvoiceState> States, AccountGoGrantState Grant);

    private async Task<Result<Prepared>> PrepareAsync(Guid fulfillmentId, CancellationToken ct)
    {
        if (!books.IsConfigured) return Result<Prepared>.Failure(NotConnected, CateringFailureCodes.StoreUnavailable);
        var job = await jobs.GetJobAsync(fulfillmentId, ct);
        if (!job.IsSuccess || job.Value is null)
            return Result<Prepared>.Failure(job.Error ?? "That job does not exist.", job.ErrorCode ?? CateringFailureCodes.NotFound);
        if (job.Value.CustomerId is not { } customerId)
            return Result<Prepared>.Failure("This job has no customer to bill.", CateringFailureCodes.InvalidRequest);
        if (job.Value.BookingId is not Guid bookingId)
            return Result<Prepared>.Failure("This job has no booking.", CateringFailureCodes.InvalidRequest);

        var parts = new List<(CateringJob Job, CateringJobMoney Money)>();
        foreach (var part in (job.Value.Parts ?? []).Where(p => p.Status != CateringJobStatuses.Cancelled))
        {
            var partJob = part.Id == job.Value.Id ? job : await jobs.GetJobAsync(part.Id, ct);
            var money = await ledger.JobMoneyAsync(part.Id, ct);
            if (!partJob.IsSuccess || !money.IsSuccess)
                return Result<Prepared>.Failure(partJob.Error ?? money.Error ?? "A part could not be read.", partJob.ErrorCode ?? money.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
            parts.Add((partJob.Value!, money.Value!));
        }
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var draft = CateringBooksInvoices.BuildBooking(parts, customerId, today);
        if (!draft.IsSuccess) return Result<Prepared>.Failure(draft.Error!, draft.ErrorCode!);
        var target = CateringInvoiceLifecycle.GroupsOf(parts.SelectMany(p => p.Money.Breakdown?.Lines ?? []));
        var total = parts.Sum(p => p.Money.Breakdown?.SubtotalCents ?? 0);
        var revisions = string.Join(", ", parts.Select(p => $"{p.Job.PartName ?? "revision"} {p.Job.Revision}".Trim()));

        var docs = await ledger.BookingInvoicesAsync(bookingId, ct);
        if (!docs.IsSuccess) return Result<Prepared>.Failure(docs.Error!, docs.ErrorCode!);
        var live = new List<CateringBookingInvoice>();
        var states = new Dictionary<string, AccountGoInvoiceState>();
        foreach (var doc in docs.Value!.Where(d => d.VoidedAt is null))
        {
            if (doc.Kind == CateringInvoiceKinds.Credit) { live.Add(doc); continue; }
            var state = await books.GetInvoiceAsync(doc.AccountGoId, ct);
            if (!state.IsSuccess) return Result<Prepared>.Failure(state.Error!, state.ErrorCode!);
            if (state.Value!.IsVoid)
            {
                // Voided in Geek-Accounting by someone: it no longer carries any of the booking.
                await ledger.UpdateBookingInvoiceAsync(doc.Id, new UpdateCateringBookingInvoiceCommand(null, null, null, true), ct);
                continue;
            }
            states[doc.AccountGoId] = state.Value;
            live.Add(doc);
        }
        var grant = await books.GrantAsync(ct);
        var consent = grant.IsSuccess ? grant.Value! : new AccountGoGrantState(1, 2, false);
        return Result<Prepared>.Success(new Prepared(job.Value, bookingId, customerId, draft.Value!, target, total, revisions, live, states, consent));
    }

    private async Task<Result<CateringBookingInvoice>> RecordAsync(Guid bookingId, CateringJob job, AccountGoInvoiceRef reference, string kind, int covered,
        IReadOnlyList<CateringInvoiceGroup> groups, string revisions, CancellationToken ct)
    {
        var recorded = await ledger.RecordBookingInvoiceAsync(new RecordCateringBookingInvoiceCommand(
            bookingId, job.Id, job.Revision, reference.Id, reference.Number, kind, covered, groups, revisions), ct);
        if (!recorded.IsSuccess)
            logger.LogError("Geek-Accounting {Kind} {Id} was made for booking {BookingId} and not recorded: {Error}", kind, reference.Id, bookingId, recorded.Error);
        return recorded;
    }

    private static Result<CateringInvoiceOutcome> Done(string message, CateringBookingInvoice document) =>
        Result<CateringInvoiceOutcome>.Success(new CateringInvoiceOutcome(message, [document]));

    private static Result<CateringInvoiceOutcome> Fail(string? error, string? code) =>
        Result<CateringInvoiceOutcome>.Failure(error ?? "Geek-Accounting refused the change.", code ?? CateringFailureCodes.StoreUnavailable);
}

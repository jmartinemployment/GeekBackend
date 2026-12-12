using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.Services.Catering;

/// <summary>
/// Deposits as customer advances (Track P2.4). A payment catering records for a connected business becomes a receipt in its
/// Geek-Accounting workspace, credited to the job customer's advances; it is applied to the job's invoice once Geek-Accounting says that
/// invoice is issued. Woken by the payment itself and by the invoice's events, never by a timer.
/// </summary>
public sealed class CateringDeposits(
    IAccountGoBooks books,
    ICateringJobStore jobs,
    ICateringLedgerStore ledger,
    ICateringBooksEventStore copy,
    CateringCustomers customers,
    TimeProvider clock,
    ILogger<CateringDeposits> logger)
{
    /// <summary>
    /// Sends the payment to Geek-Accounting if it is not there yet, then applies what the job's payments have unapplied. With
    /// <paramref name="skipWhenNotConnected"/>, a business that has not connected Geek-Accounting keeps the payment in catering only.
    /// </summary>
    /// <summary>
    /// Sends every payment catering holds that is not a receipt in Geek-Accounting yet (Sprint 4.3): deposits taken before the business
    /// connected move into Geek-Accounting as receipts, credited to the customer's advances. Catering keeps no ledger of its own after.
    /// Returns how many were sent; a failure leaves the rest for the next try.
    /// </summary>
    public async Task<Result<int>> SendEarlierAsync(CancellationToken ct = default)
    {
        var unsent = await ledger.UnsentPaymentsAsync(ct);
        if (!unsent.IsSuccess) return Result<int>.Failure(unsent.Error!, unsent.ErrorCode!);
        var sent = 0;
        foreach (var payment in unsent.Value!)
        {
            var result = await SendAsync(payment.FulfillmentId, payment.PaymentId, skipWhenNotConnected: false, ct);
            if (!result.IsSuccess)
            {
                logger.LogWarning("Payment {PaymentId} of job {JobId} did not move to Geek-Accounting: {Error}", payment.PaymentId, payment.FulfillmentId, result.Error);
                return sent == 0 ? Result<int>.Failure(result.Error!, result.ErrorCode!) : Result<int>.Success(sent);
            }
            sent++;
        }
        return Result<int>.Success(sent);
    }

    public async Task<Result<CateringPayment>> SendAsync(Guid fulfillmentId, Guid paymentId, bool skipWhenNotConnected, CancellationToken ct = default)
    {
        var payment = await PaymentAsync(fulfillmentId, paymentId, ct);
        if (!payment.IsSuccess) return payment;
        var connected = await customers.RequireConnectedAsync(ct);
        if (!connected.IsSuccess)
        {
            return skipWhenNotConnected && connected.ErrorCode == CateringFailureCodes.NotConnected
                ? payment
                : Result<CateringPayment>.Failure(connected.Error!, connected.ErrorCode!);
        }
        var row = payment.Value!;
        if (row.VoidedAt is not null)
            return Result<CateringPayment>.Failure("A void payment is not sent to Geek-Accounting.", CateringFailureCodes.InvalidRequest);

        if (row.AccountGoReceiptId is null)
        {
            var job = await jobs.GetJobAsync(fulfillmentId, ct);
            if (!job.IsSuccess) return Result<CateringPayment>.Failure(job.Error!, job.ErrorCode!);
            if (job.Value!.CustomerId is not { } customerId)
                return Result<CateringPayment>.Failure("This job has no customer in Geek-Accounting.", CateringFailureCodes.InvalidRequest);
            var receipt = await books.SaveReceiptAsync(new AccountGoReceiptDraft(
                customerId,
                DateOnly.FromDateTime(row.CreatedAt),
                row.AmountCents / 100m,
                $"Geek-Cater {row.Purpose} {fulfillmentId.ToString("N")[..8]}",
                $"Catering {row.Purpose} for job {fulfillmentId}, payment {row.Id}"), ct);
            if (!receipt.IsSuccess) return Result<CateringPayment>.Failure(receipt.Error!, receipt.ErrorCode!);
            var saved = await ledger.SetPaymentBooksAsync(row.Id, new SetCateringPaymentBooksCommand(receipt.Value!, row.AmountCents), ct);
            if (!saved.IsSuccess)
            {
                logger.LogError("Geek-Accounting receipt {ReceiptId} was made for payment {PaymentId} and not recorded: {Error}", receipt.Value, row.Id, saved.Error);
                return saved;
            }
        }

        var applied = await ApplyAsync(fulfillmentId, ct);
        if (!applied.IsSuccess)
            logger.LogWarning("Payments of job {JobId} are in Geek-Accounting and not yet applied: {Error}", fulfillmentId, applied.Error);
        return await PaymentAsync(fulfillmentId, paymentId, ct);
    }

    /// <summary>
    /// Applies the job's receipts that still have money unapplied to its issued invoices, newest revision first. Nothing happens while no
    /// invoice is issued; the invoice's own event calls this again.
    /// </summary>
    public async Task<Result<int>> ApplyAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var money = await ledger.JobMoneyAsync(fulfillmentId, ct);
        if (!money.IsSuccess) return Result<int>.Failure(money.Error!, money.ErrorCode!);
        var waiting = money.Value!.Payments
            .Where(p => p.VoidedAt is null && p.AccountGoReceiptId is not null && p.AccountGoUnappliedCents > 0)
            .OrderBy(p => p.CreatedAt)
            .ToList();
        if (waiting.Count == 0) return Result<int>.Success(0);

        var invoices = await copy.JobInvoicesAsync(fulfillmentId, ct);
        if (!invoices.IsSuccess) return Result<int>.Failure(invoices.Error!, invoices.ErrorCode!);
        var open = invoices.Value!.Where(i => i.Status is not ("void" or "draft") && i.BalanceCents > 0).ToList();
        if (open.Count == 0) return Result<int>.Success(0);

        var job = await jobs.GetJobAsync(fulfillmentId, ct);
        if (!job.IsSuccess || job.Value!.CustomerId is not { } customerId)
            return Result<int>.Failure(job.Error ?? "This job has no customer in Geek-Accounting.", job.ErrorCode ?? CateringFailureCodes.InvalidRequest);

        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var appliedCount = 0;
        foreach (var payment in waiting)
        {
            var unapplied = payment.AccountGoUnappliedCents!.Value;
            foreach (var invoice in open)
            {
                if (unapplied == 0) break;
                var allocation = await books.ApplyReceiptAsync(customerId, payment.AccountGoReceiptId!, invoice.InvoiceId, today, ct);
                if (!allocation.IsSuccess) return Result<int>.Failure(allocation.Error!, allocation.ErrorCode!);
                if (allocation.Value!.Applied <= 0m) continue;
                unapplied = (int)Math.Round(allocation.Value.Unallocated * 100m, MidpointRounding.AwayFromZero);
                var saved = await ledger.SetPaymentBooksAsync(payment.Id, new SetCateringPaymentBooksCommand(payment.AccountGoReceiptId!, Math.Clamp(unapplied, 0, payment.AmountCents)), ct);
                if (!saved.IsSuccess) return Result<int>.Failure(saved.Error!, saved.ErrorCode!);
                appliedCount++;
            }
        }
        return Result<int>.Success(appliedCount);
    }

    private async Task<Result<CateringPayment>> PaymentAsync(Guid fulfillmentId, Guid paymentId, CancellationToken ct)
    {
        var money = await ledger.JobMoneyAsync(fulfillmentId, ct);
        if (!money.IsSuccess) return Result<CateringPayment>.Failure(money.Error!, money.ErrorCode!);
        return money.Value!.Payments.FirstOrDefault(p => p.Id == paymentId) is { } payment
            ? Result<CateringPayment>.Success(payment)
            : Result<CateringPayment>.Failure("That payment is not on this job.", CateringFailureCodes.NotFound);
    }
}

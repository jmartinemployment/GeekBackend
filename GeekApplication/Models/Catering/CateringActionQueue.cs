namespace GeekApplication.Models.Catering;

/// <summary>
/// One row of Today's "Needs action" queue (Sprint 3.7): what kind it is, the job, who it is for, when it is due, and what its one
/// button needs (the job's version for Confirm, the balance for Open billing). Later sprints add kinds.
/// </summary>
public sealed record CateringActionRow(
    string Kind,
    Guid JobId,
    Guid LocationId,
    string? ClientName,
    int GuestCount,
    DateTime DueAt,
    string Status,
    uint Version,
    int BalanceCents,
    /// <summary>Sprint 4.8: the installment's label ("Deposit", "Balance") on an installment row.</summary>
    string? Installment = null,
    /// <summary>Track P3.4: a dispute's reason, in the provider's words.</summary>
    string? Note = null);

public static class CateringActionKinds
{
    /// <summary>A draft job waiting to be confirmed → Confirm.</summary>
    public const string Confirm = "confirm";

    /// <summary>Past deliver-by and not delivered → Open job.</summary>
    public const string Overdue = "overdue";

    /// <summary>Delivered with a balance → Open billing.</summary>
    public const string Collect = "collect";

    /// <summary>Sprint 4.8: an installment falls due today → Open billing.</summary>
    public const string InstallmentDue = "installment_due";

    /// <summary>Sprint 4.8: an installment's due date passed unpaid → Open billing.</summary>
    public const string InstallmentPastDue = "installment_past_due";

    /// <summary>Sprint 5.7: a storefront order over the auto-accept limit → Accept or Decline (with a reason the guest is told).</summary>
    public const string AcceptOrder = "accept_order";

    /// <summary>Track P3.4: a buyer opened a dispute of a payment at the provider → Open billing. BalanceCents is the disputed amount.</summary>
    public const string Dispute = "dispute";
}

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
    /// <summary>Sprint 9.1: the kitchen sheet was printed and the job changed since → Reprint. Note says what changed.</summary>
    public const string Reprint = "reprint";

    /// <summary>Sprint 9.7: a delivery in the next 48 hours with no driver → Open job (Drive).</summary>
    public const string NoDriver = "no_driver";

    /// <summary>Sprint 9.7: a job in the next 48 hours with no labels for its revision → Open job. Note names the revision.</summary>
    public const string NoLabels = "no_labels";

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

    /// <summary>
    /// Sprint 6.8: a client accepted a proposal and the booking is not confirmed yet (no deposit was due, or it was not paid) → Confirm
    /// into a job. Note is "Deposit not paid" when the client's payment failed.
    /// </summary>
    public const string ProposalAccepted = "proposal_accepted";

    /// <summary>Sprint 6.4: a client asked for a change → Open quote. JobId is the quote's id; Note is what they asked.</summary>
    public const string ChangeRequested = "change_requested";

    /// <summary>
    /// Sprint 7.7: a quote's follow-up day came → Follow up. JobId is the quote's id; Note says why ("Quote not opened for 4 days",
    /// "Opened, not answered for 2 days", or "Follow-up due" for one staff set by hand).
    /// </summary>
    public const string FollowUp = "follow_up";
}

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
    int BalanceCents);

public static class CateringActionKinds
{
    /// <summary>A draft job waiting to be confirmed → Confirm.</summary>
    public const string Confirm = "confirm";

    /// <summary>Past deliver-by and not delivered → Open job.</summary>
    public const string Overdue = "overdue";

    /// <summary>Delivered with a balance → Open billing.</summary>
    public const string Collect = "collect";
}

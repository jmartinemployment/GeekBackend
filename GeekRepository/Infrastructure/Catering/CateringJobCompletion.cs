using System.Text.Json;
using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Infrastructure.Catering;

/// <summary>
/// Completing a delivered job (blueprint 1.3). Recording a proof schedules one <see cref="JobKind"/> step per job for the start of the
/// next local day at the job's location. That step completes the job if nothing is owed and otherwise leaves it Delivered; a payment
/// recorded after that time completes it once the balance reaches zero. Nothing sweeps for delivered jobs. "Nothing owed" is the job's
/// balance as the ledger keeps it today. Completing does not change the revision.
/// </summary>
public static class CateringJobCompletion
{
    public const string JobKind = "job.complete";

    public sealed record Payload(Guid FulfillmentId);

    /// <summary>The dedupe key of a job's one pending completion step.</summary>
    public static string DedupeKey(Guid fulfillmentId) => fulfillmentId.ToString("D");

    /// <summary>When a job delivered at <paramref name="deliveredAtUtc"/> completes, or null when its location has no time zone.</summary>
    public static DateTime? CompletesAt(string? timeZone, DateTime deliveredAtUtc) =>
        CateringTime.IsValidZone(timeZone) ? CateringTime.NextLocalDayStart(deliveredAtUtc, CateringTime.Zone(timeZone!)) : null;

    /// <summary>Moves the job to Completed when <see cref="CateringProduction.Completes"/> says so. Returns whether it did.</summary>
    public static async Task<bool> TryCompleteAsync(CateringDbContext db, TimeProvider clock, Guid fulfillmentId, CancellationToken ct)
    {
        var job = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == fulfillmentId, ct);
        if (job is null || job.Status != CateringJobStatuses.Delivered) return false;
        var proof = await db.DeliveryProofs.AsNoTracking()
            .Where(x => x.FulfillmentId == fulfillmentId && x.VoidedAt == null)
            .OrderByDescending(x => x.DeliveredAt)
            .FirstOrDefaultAsync(ct);
        if (proof is null) return false;
        var zone = await db.Locations.AsNoTracking().Where(x => x.Id == job.LocationId).Select(x => x.TimeZone).FirstOrDefaultAsync(ct);
        if (CompletesAt(zone, proof.DeliveredAt) is not { } completesAt) return false;
        // A part completes when its booking owes nothing (Sprint 3.5); a single job, when it does.
        if (await new CateringJobRepository(db).CompletionBalanceAsync(fulfillmentId, ct) is not int owed) return false;
        if (!CateringProduction.Completes(job.Status, clock.GetUtcNow().UtcDateTime, completesAt, owed)) return false;
        job.Status = CateringJobStatuses.Completed;
        await db.SaveChangesAsync(ct);
        return true;
    }
}

/// <summary>The step scheduled by a recorded proof. The worker has already made the job's business active.</summary>
public sealed class CateringJobCompletionHandler(CateringDbContext db, TimeProvider clock) : ICateringScheduledJobHandler
{
    public string Kind => CateringJobCompletion.JobKind;

    public async Task HandleAsync(CateringScheduledJob job, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<CateringJobCompletion.Payload>(job.Payload)
            ?? throw new InvalidOperationException("A completion step needs its job.");
        await CateringJobCompletion.TryCompleteAsync(db, clock, payload.FulfillmentId, ct);
    }
}

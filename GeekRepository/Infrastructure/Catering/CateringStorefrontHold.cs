using System.Text.Json;
using GeekRepository.Data;
using GeekRepository.Repositories.Catering;

namespace GeekRepository.Infrastructure.Catering;

/// <summary>
/// A storefront slot hold's end (blueprint Sprint 5.6). Placing an order paid by card holds its slot as a draft job and schedules one
/// <see cref="JobKind"/> step at the hold's end; capturing the payment removes the step. When the step runs and the order is still
/// unpaid, the order is cancelled and its slot is free again. Nothing sweeps for expired holds.
/// </summary>
public static class CateringStorefrontHold
{
    public const string JobKind = "storefront.hold";

    public sealed record Payload(Guid FulfillmentId);

    public static string DedupeKey(Guid fulfillmentId) => fulfillmentId.ToString("D");
}

public sealed class CateringStorefrontHoldHandler(CateringDbContext db, TimeProvider clock) : ICateringScheduledJobHandler
{
    public string Kind => CateringStorefrontHold.JobKind;

    public async Task HandleAsync(CateringScheduledJob job, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<CateringStorefrontHold.Payload>(job.Payload)
            ?? throw new InvalidOperationException("A hold step needs its order.");
        await new CateringJobRepository(db).ReleaseHoldAsync(payload.FulfillmentId, clock.GetUtcNow().UtcDateTime, ct);
    }
}

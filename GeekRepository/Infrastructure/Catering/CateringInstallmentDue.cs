using System.Net.Http.Json;
using System.Text.Json;

namespace GeekRepository.Infrastructure.Catering;

/// <summary>
/// An installment's due moment (blueprint Sprint 4.8). Recalculating a booking's schedule schedules one <see cref="JobKind"/> step per
/// unpaid installment at its due time (and removes it once the installment is paid). At that moment the step asks GeekAPI to push a
/// Today refresh, so "Balance past due" appears on every open Today without anyone reloading. Nothing polls.
/// </summary>
public static class CateringInstallmentDue
{
    public const string JobKind = "installment.due";

    public sealed record Payload(Guid BookingId, Guid InstallmentId);

    public static string DedupeKey(Guid installmentId) => installmentId.ToString("D");
}

/// <summary>
/// Pushes the Today refresh through GeekAPI (POST api/catering/live with this service's own X-API-Key: GEEK_API_URL and
/// GEEK_API_KEY). Without them the step does nothing: the row still shows the next time Today loads.
/// </summary>
public sealed class CateringInstallmentDueHandler(
    IHttpClientFactory http,
    IConfiguration config,
    ILogger<CateringInstallmentDueHandler> logger) : ICateringScheduledJobHandler
{
    public string Kind => CateringInstallmentDue.JobKind;

    public async Task HandleAsync(CateringScheduledJob job, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<CateringInstallmentDue.Payload>(job.Payload)
            ?? throw new InvalidOperationException("An installment step needs its installment.");
        var url = config["GEEK_API_URL"]?.TrimEnd('/');
        var key = config["GEEK_API_KEY"];
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key))
        {
            logger.LogInformation("Installment {InstallmentId} is due; GEEK_API_URL or GEEK_API_KEY is not set, so Today refreshes on its next load.",
                payload.InstallmentId);
            return;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/catering/live")
        {
            Content = JsonContent.Create(new { businessId = job.BusinessId, name = "InstallmentDue", channels = new[] { "today" } }),
        };
        request.Headers.TryAddWithoutValidation("X-API-Key", key);
        using var response = await http.CreateClient(nameof(CateringInstallmentDueHandler)).SendAsync(request, ct);
        // A failure is retried by the scheduler with backoff (CateringSchedulePolicy).
        response.EnsureSuccessStatusCode();
    }
}

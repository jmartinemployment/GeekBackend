using System.Net.Http.Json;
using System.Text.Json;

namespace GeekRepository.Infrastructure.Catering;

/// <summary>
/// Event-driven automated reminder steps stored in geek_catering.scheduled_jobs (0150/0195).
/// Zero timer polling: scheduled directly at the reminder timestamp and woken by pg_notify.
/// </summary>
public static class CateringReminders
{
    public const string HeadcountKind = "reminder.headcount";
    public const string DepositKind = "reminder.deposit";
    public const string EventEveKind = "reminder.event_eve";
    public const string PostEventKind = "reminder.post_event";

    public static readonly string[] AllKinds = [HeadcountKind, DepositKind, EventEveKind, PostEventKind];

    public sealed record Payload(Guid FulfillmentId, string Kind, string Venue, DateTime DeliverByAt);

    public static string DedupeKey(Guid fulfillmentId, string kind) => $"{fulfillmentId:D}:{kind}";

    public static IReadOnlyList<(string Kind, DateTime RunAt)> ComputeSchedule(
        DateTime deliverByUtc,
        DateTime serveEndUtc,
        int headcountHoursBefore,
        int depositDaysBefore,
        int eventEveHoursBefore,
        int postEventHoursAfter,
        DateTime nowUtc)
    {
        var items = new List<(string Kind, DateTime RunAt)>(4);
        var headcountAt = deliverByUtc.AddHours(-headcountHoursBefore);
        if (headcountAt > nowUtc) items.Add((HeadcountKind, headcountAt));

        var depositAt = deliverByUtc.AddDays(-depositDaysBefore);
        if (depositAt > nowUtc) items.Add((DepositKind, depositAt));

        var eventEveAt = deliverByUtc.AddHours(-eventEveHoursBefore);
        if (eventEveAt > nowUtc) items.Add((EventEveKind, eventEveAt));

        var postEventAt = serveEndUtc.AddHours(postEventHoursAfter);
        if (postEventAt > nowUtc) items.Add((PostEventKind, postEventAt));

        return items;
    }
}

public sealed class CateringReminderHandler(
    string kind,
    IHttpClientFactory http,
    IConfiguration config,
    ILogger<CateringReminderHandler> logger) : ICateringScheduledJobHandler
{
    public string Kind { get; } = kind;

    public async Task HandleAsync(CateringScheduledJob job, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<CateringReminders.Payload>(job.Payload)
            ?? throw new InvalidOperationException("A reminder step requires its payload.");
        var url = config["GEEK_API_URL"]?.TrimEnd('/');
        var key = config["GEEK_API_KEY"];
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key))
        {
            logger.LogInformation("Reminder {Kind} due for job {JobId}; GEEK_API_URL/GEEK_API_KEY unset.", Kind, payload.FulfillmentId);
            return;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/catering/live")
        {
            Content = JsonContent.Create(new
            {
                businessId = job.BusinessId,
                name = "ReminderDue",
                jobId = payload.FulfillmentId,
                channels = new[] { "today" },
            }),
        };
        request.Headers.TryAddWithoutValidation("X-API-Key", key);
        using var response = await http.CreateClient(nameof(CateringReminderHandler)).SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }
}

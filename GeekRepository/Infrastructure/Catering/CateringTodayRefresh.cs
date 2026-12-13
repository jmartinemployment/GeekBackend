using System.Net.Http.Json;

namespace GeekRepository.Infrastructure.Catering;

/// <summary>
/// The moments a Today row appears by itself (blueprint Sprint 7.5, 7.7): a quote's follow-up day and a task's due day each schedule one
/// step at the start of that day in the location's time. At that moment the step asks GeekAPI to push a Today refresh, so the row shows
/// on every open Today without anyone reloading. Nothing polls or sweeps.
/// </summary>
public static partial class CateringTodayRefresh
{
    private static readonly string[] TodayChannel = ["today"];

    public const string FollowUpKind = "quote.follow_up";
    public const string TaskKind = "task.due";

    public sealed record Payload(Guid Id);

    public static string FollowUpKey(Guid leadId) => leadId.ToString("D");

    public static string TaskKey(Guid taskId) => taskId.ToString("D");

    /// <summary>
    /// POST api/catering/live with this service's own X-API-Key (GEEK_API_URL and GEEK_API_KEY). Without them the step does nothing:
    /// the row still shows the next time Today loads. A failure throws, and the scheduler retries with backoff.
    /// </summary>
    public static async Task PushAsync(IHttpClientFactory http, IConfiguration config, ILogger logger, string client, Guid businessId, string name,
        Guid id, CancellationToken ct)
    {
        var url = config["GEEK_API_URL"]?.TrimEnd('/');
        var key = config["GEEK_API_KEY"];
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key))
        {
            NotConfigured(logger, name, id);
            return;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/catering/live")
        {
            Content = JsonContent.Create(new { businessId, name, channels = TodayChannel }),
        };
        request.Headers.TryAddWithoutValidation("X-API-Key", key);
        using var response = await http.CreateClient(client).SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Name} {Id} is due; GEEK_API_URL or GEEK_API_KEY is not set, so Today refreshes on its next load.")]
    private static partial void NotConfigured(ILogger logger, string name, Guid id);
}

/// <summary>A quote's follow-up day came (7.7).</summary>
public sealed class CateringFollowUpDueHandler(
    IHttpClientFactory http,
    IConfiguration config,
    ILogger<CateringFollowUpDueHandler> logger) : ICateringScheduledJobHandler
{
    public string Kind => CateringTodayRefresh.FollowUpKind;

    public Task HandleAsync(CateringScheduledJob job, CancellationToken ct)
    {
        var payload = System.Text.Json.JsonSerializer.Deserialize<CateringTodayRefresh.Payload>(job.Payload)
            ?? throw new InvalidOperationException("A follow-up step needs its quote.");
        return CateringTodayRefresh.PushAsync(http, config, logger, nameof(CateringFollowUpDueHandler), job.BusinessId, "FollowUpDue", payload.Id, ct);
    }
}

/// <summary>A task's due day came (7.5).</summary>
public sealed class CateringTaskDueHandler(
    IHttpClientFactory http,
    IConfiguration config,
    ILogger<CateringTaskDueHandler> logger) : ICateringScheduledJobHandler
{
    public string Kind => CateringTodayRefresh.TaskKind;

    public Task HandleAsync(CateringScheduledJob job, CancellationToken ct)
    {
        var payload = System.Text.Json.JsonSerializer.Deserialize<CateringTodayRefresh.Payload>(job.Payload)
            ?? throw new InvalidOperationException("A task step needs its task.");
        return CateringTodayRefresh.PushAsync(http, config, logger, nameof(CateringTaskDueHandler), job.BusinessId, "TaskDue", payload.Id, ct);
    }
}

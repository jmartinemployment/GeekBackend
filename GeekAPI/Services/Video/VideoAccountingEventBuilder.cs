using System.Text.Json;
using GeekApplication.Models.Video;

namespace GeekAPI.Services.Video;

/// <summary>
/// Builds CloudEvents 1.0 payloads for completed video render jobs delivered to <c>geek-accounting</c>.
/// Uses the render job ID as the deterministic CloudEvent <c>id</c> so outbox writes and downstream
/// ledger ingestion remain strictly idempotent.
/// </summary>
public static class VideoAccountingEventBuilder
{
    public const string SpecVersion = "1.0";
    public const string Source = "https://geek-video.geekatyourspot.com";
    public const string RenderCompletedEventType = "geek.video.render.completed.v1";
    public const string DataContentType = "application/json";
    public const string CloudEventsMediaType = "application/cloudevents+json";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public sealed record RenderCompletedData(
        Guid WorkspaceId,
        Guid RenderJobId,
        Guid VideoProjectId,
        Guid? VideoShortId,
        string JobType,
        int DurationMs,
        int BillableSeconds,
        Guid? OutputMediaId,
        DateTimeOffset CompletedAt);

    public sealed record CloudEventEnvelope(
        string Specversion,
        string Id,
        string Source,
        string Type,
        string Subject,
        DateTimeOffset Time,
        string Datacontenttype,
        RenderCompletedData Data);

    public static EnqueueBillingOutboxEventCommand BuildRenderCompleted(
        RenderJobDto job,
        int? durationMs,
        DateTimeOffset completedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(job);

        var effectiveDurationMs = Math.Max(0, durationMs ?? 0);
        var billableSeconds = Math.Max(1, (int)Math.Ceiling(effectiveDurationMs / 1000.0));
        var utcCompleted = completedAtUtc.ToUniversalTime();
        var subject = $"workspace/{job.WorkspaceId:D}/render-job/{job.Id:D}";

        var envelope = new CloudEventEnvelope(
            Specversion: SpecVersion,
            Id: job.Id.ToString("D"),
            Source: Source,
            Type: RenderCompletedEventType,
            Subject: subject,
            Time: utcCompleted,
            Datacontenttype: DataContentType,
            Data: new RenderCompletedData(
                WorkspaceId: job.WorkspaceId,
                RenderJobId: job.Id,
                VideoProjectId: job.VideoProjectId,
                VideoShortId: job.VideoShortId,
                JobType: job.JobType,
                DurationMs: effectiveDurationMs,
                BillableSeconds: billableSeconds,
                OutputMediaId: job.OutputMediaId,
                CompletedAt: utcCompleted));

        var payloadJson = JsonSerializer.Serialize(envelope, JsonOpts);
        return new EnqueueBillingOutboxEventCommand(
            WorkspaceId: job.WorkspaceId,
            RenderJobId: job.Id,
            EventType: RenderCompletedEventType,
            Subject: subject,
            PayloadJson: payloadJson,
            EventId: job.Id);
    }
}

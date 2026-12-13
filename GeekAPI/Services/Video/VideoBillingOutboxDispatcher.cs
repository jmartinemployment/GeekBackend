using System.Globalization;
using System.Text;
using System.Threading.Channels;
using GeekApplication.Interfaces.Video;
using GeekApplication.Models.Video;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GeekAPI.Services.Video;

/// <summary>
/// Singleton wake signal for <see cref="VideoBillingOutboxDispatcher"/> backed by a bounded
/// capacity-1 channel (<see cref="BoundedChannelFullMode.DropWrite"/>) so completed renders trigger
/// immediate delivery with zero memory growth and zero idle polling.
/// </summary>
public sealed class VideoBillingOutboxSignal
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = false,
        SingleWriter = false,
    });

    public void Notify() => _channel.Writer.TryWrite(true);

    public async Task WaitAsync(TimeSpan? timeout, CancellationToken ct)
    {
        if (timeout is null)
        {
            await _channel.Reader.ReadAsync(ct).ConfigureAwait(false);
            return;
        }

        if (timeout.Value <= TimeSpan.Zero)
        {
            _channel.Reader.TryRead(out _);
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout.Value);
        try
        {
            await _channel.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Backoff retry deadline elapsed.
        }
    }
}

public sealed record BillingOutboxBatchResult(
    int ProcessedCount,
    int DeliveredCount,
    int FailedCount,
    int DeadLetteredCount,
    TimeSpan? NextRetryDelay)
{
    public static BillingOutboxBatchResult Idle { get; } = new(0, 0, 0, 0, null);
}

/// <summary>
/// Event-driven background dispatcher that delivers persisted <c>geek_video.billing_outbox_events</c>
/// as Standard Webhooks-signed CloudEvents 1.0 HTTP POST requests to <c>geek-accounting</c>.
/// Blocks on <see cref="VideoBillingOutboxSignal"/> when idle (zero polling) and schedules capped
/// exponential backoff retries only when undelivered events exist.
/// </summary>
public sealed class VideoBillingOutboxDispatcher(
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    VideoAccountingWebhookOptions options,
    VideoBillingOutboxSignal signal,
    TimeProvider? clock = null,
    ILogger<VideoBillingOutboxDispatcher>? logger = null) : BackgroundService
{
    public const string HttpClientName = "GeekVideoAccountingWebhook";

    private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);
    private static readonly TimeSpan StoreErrorBackoff = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public static TimeSpan ComputeBackoffDelay(int attemptCount)
    {
        var exponent = Math.Clamp(attemptCount - 1, 0, 10);
        var seconds = InitialBackoff.TotalSeconds * Math.Pow(2, exponent);
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxBackoff.TotalSeconds));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.IsConfigured)
        {
            logger?.LogInformation("Video accounting webhook is not configured; billing outbox dispatcher is idle.");
            return;
        }

        logger?.LogInformation("Video billing outbox dispatcher started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            BillingOutboxBatchResult batch;
            try
            {
                batch = await ProcessPendingOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Unexpected error while processing video billing outbox batch.");
                batch = new BillingOutboxBatchResult(0, 0, 0, 0, StoreErrorBackoff);
            }

            if (batch.ProcessedCount >= options.BatchSize)
                continue;

            try
            {
                await signal.WaitAsync(batch.NextRetryDelay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task<BillingOutboxBatchResult> ProcessPendingOnceAsync(CancellationToken ct = default)
    {
        if (!options.IsConfigured)
            return BillingOutboxBatchResult.Idle;

        await using var scope = scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IVideoRepositoryClient>();

        var claimed = await repo.ClaimPendingBillingOutboxEventsAsync(
            new ClaimPendingBillingOutboxCommand(options.BatchSize, options.ClaimLeaseSeconds),
            ct).ConfigureAwait(false);

        if (!claimed.IsSuccess)
        {
            if (claimed.ErrorCode != VideoFailureCodes.NotConfigured)
            {
                logger?.LogWarning(
                    "Could not claim pending video billing outbox events: {Code} {Error}",
                    claimed.ErrorCode,
                    claimed.Error);
                return new BillingOutboxBatchResult(0, 0, 0, 0, StoreErrorBackoff);
            }

            return BillingOutboxBatchResult.Idle;
        }

        var events = claimed.Value!;
        var client = events.Count > 0 ? httpClientFactory.CreateClient(HttpClientName) : null;
        var delivered = 0;
        var failed = 0;
        var deadLettered = 0;
        TimeSpan? earliestRetryDelay = null;

        foreach (var ev in events)
        {
            ct.ThrowIfCancellationRequested();

            var (succeeded, errorMessage) = await TryDeliverEventAsync(client!, ev, ct).ConfigureAwait(false);
            if (succeeded)
            {
                var marked = await repo.MarkBillingOutboxDeliveredAsync(ev.Id, ct).ConfigureAwait(false);
                if (!marked.IsSuccess)
                {
                    logger?.LogWarning(
                        "Delivered billing outbox event {EventId} but could not persist delivered status: {Code} {Error}",
                        ev.Id,
                        marked.ErrorCode,
                        marked.Error);
                }
                delivered++;
                continue;
            }

            var nextAttemptCount = ev.Attempts + 1;
            var isDeadLetter = nextAttemptCount >= options.MaxAttempts;
            var backoff = ComputeBackoffDelay(nextAttemptCount);
            var nextAttemptAt = _clock.GetUtcNow().Add(backoff);

            var failedResult = await repo.MarkBillingOutboxFailedAsync(
                ev.Id,
                new MarkBillingOutboxFailedCommand(
                    errorMessage ?? "Accounting webhook delivery failed.",
                    nextAttemptAt,
                    isDeadLetter),
                ct).ConfigureAwait(false);

            if (!failedResult.IsSuccess)
            {
                logger?.LogWarning(
                    "Could not persist failure for billing outbox event {EventId}: {Code} {Error}",
                    ev.Id,
                    failedResult.ErrorCode,
                    failedResult.Error);
            }

            if (isDeadLetter)
            {
                deadLettered++;
                logger?.LogError(
                    "Video billing outbox event {EventId} for render job {RenderJobId} moved to dead_letter after {Attempts} attempts: {Error}",
                    ev.Id,
                    ev.RenderJobId,
                    nextAttemptCount,
                    errorMessage);
            }
            else
            {
                failed++;
                if (earliestRetryDelay is null || backoff < earliestRetryDelay.Value)
                    earliestRetryDelay = backoff;
            }
        }

        var nextDelay = await ResolveNextRetryDelayAsync(repo, earliestRetryDelay, ct).ConfigureAwait(false);

        return new BillingOutboxBatchResult(
            ProcessedCount: events.Count,
            DeliveredCount: delivered,
            FailedCount: failed,
            DeadLetteredCount: deadLettered,
            NextRetryDelay: nextDelay);
    }

    private async Task<TimeSpan?> ResolveNextRetryDelayAsync(
        IVideoRepositoryClient repo,
        TimeSpan? localRetryDelay,
        CancellationToken ct)
    {
        var nextAttemptResult = await repo.GetNextBillingOutboxAttemptAtAsync(ct).ConfigureAwait(false);
        if (!nextAttemptResult.IsSuccess)
        {
            if (nextAttemptResult.ErrorCode != VideoFailureCodes.NotConfigured)
            {
                logger?.LogWarning(
                    "Could not resolve next pending billing outbox attempt: {Code} {Error}",
                    nextAttemptResult.ErrorCode,
                    nextAttemptResult.Error);
                return localRetryDelay ?? InitialBackoff;
            }

            return localRetryDelay;
        }

        if (nextAttemptResult.Value is not { } nextAt)
            return localRetryDelay;

        var now = _clock.GetUtcNow();
        var persistedDelay = nextAt <= now ? TimeSpan.Zero : nextAt - now;
        return localRetryDelay is { } local && local < persistedDelay
            ? local
            : persistedDelay;
    }

    private async Task<(bool Succeeded, string? ErrorMessage)> TryDeliverEventAsync(
        HttpClient client,
        VideoBillingOutboxEventDto ev,
        CancellationToken ct)
    {
        var webhookId = ev.Id.ToString("D");
        var timestamp = _clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = VideoWebhookSigner.Sign(options.WebhookSecret!, webhookId, timestamp, ev.PayloadJson);

        using var request = new HttpRequestMessage(HttpMethod.Post, options.WebhookUrl!);
        request.Content = new StringContent(
            ev.PayloadJson,
            Encoding.UTF8,
            VideoAccountingEventBuilder.CloudEventsMediaType);
        request.Headers.TryAddWithoutValidation("webhook-id", webhookId);
        request.Headers.TryAddWithoutValidation("webhook-timestamp", timestamp);
        request.Headers.TryAddWithoutValidation("webhook-signature", signature);

        try
        {
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return (true, null);

            return (false, $"Accounting webhook returned HTTP {(int)response.StatusCode}.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"Accounting webhook request failed ({ex.GetType().Name}): {ex.Message}");
        }
    }
}

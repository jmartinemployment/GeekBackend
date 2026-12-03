using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>
/// Tells the media server, once, that GeekAPI has started (<see cref="IVpsMediaClient.AnnounceReadyAsync"/>). The server keeps the
/// reports GeekAPI could not take in an outbox on its disk; this is what makes it send them, instead of either side asking on a timer.
/// <list type="bullet">
/// <item>It waits for <see cref="IHostApplicationLifetime.ApplicationStarted"/>, so GeekAPI is listening when the reports come back.</item>
/// <item>It is said once. A media server that is down then sends what it holds at its own start, and with its next report.</item>
/// <item>Nothing here stops or delays GeekAPI's start: a failure is logged as an error and the service ends.</item>
/// </list>
/// </summary>
public sealed class MediaServerReadyAnnouncement(
    IHostApplicationLifetime lifetime,
    RepurposingMediaSettings settings,
    IVpsMediaClient media,
    ILogger<MediaServerReadyAnnouncement> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Configured)
        {
            logger.LogInformation("No media server is set up, so none is told that GeekAPI started.");
            return;
        }

        await WhenStartedAsync(lifetime.ApplicationStarted, stoppingToken).ConfigureAwait(false);

        Result<bool> told;
        try
        {
            told = await media.AnnounceReadyAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The media server could not be told that GeekAPI started. The reports it holds wait for its next report or its own start.");
            return;
        }

        if (told.IsSuccess)
        {
            logger.LogInformation("The media server was told that GeekAPI started; it sends the reports it held.");
            return;
        }

        logger.LogError(
            "The media server was not told that GeekAPI started ({Code}): {Error} The reports it holds wait for its next report or its own start.",
            told.ErrorCode, told.Error);
    }

    /// <summary>Completes when the host says it has started; raises when GeekAPI stops first.</summary>
    internal static async Task WhenStartedAsync(CancellationToken started, CancellationToken stopping)
    {
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var onStarted = started.Register(() => heard.TrySetResult());
        await using var onStopping = stopping.Register(() => heard.TrySetCanceled(stopping));
        await heard.Task.ConfigureAwait(false);
    }
}

using GeekApplication.Interfaces.Workspaces;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>
/// The staging rule's one pass at GeekAPI's start (<see cref="IMediaStaging"/>): every file that is stored, saved in the Media Library
/// and still on the media server is put to the rule once, so a file whose delete failed before (the media server could not be reached)
/// is cleared without waiting for another event. Built as <see cref="MediaServerReadyAnnouncement"/> is:
/// <list type="bullet">
/// <item>it waits for <see cref="IHostApplicationLifetime.ApplicationStarted"/>, and runs once;</item>
/// <item>nothing here stops or delays GeekAPI's start: a failure is logged as an error and the service ends, and each file is tried
/// again at its next event.</item>
/// </list>
/// </summary>
public sealed class MediaStagingStartPass(
    IHostApplicationLifetime lifetime,
    RepurposingMediaSettings settings,
    IServiceScopeFactory scopes,
    ILogger<MediaStagingStartPass> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Configured)
        {
            logger.LogInformation("No media server is set up, so nothing is cleared from staging at GeekAPI's start.");
            return;
        }

        try
        {
            await MediaServerReadyAnnouncement.WhenStartedAsync(lifetime.ApplicationStarted, stoppingToken).ConfigureAwait(false);

            await using var scope = scopes.CreateAsyncScope();
            var staged = scope.ServiceProvider.GetRequiredService<IStagedMediaStore>();
            var staging = scope.ServiceProvider.GetRequiredService<IMediaStaging>();

            var listed = await staged.ListSavedOnStagingAsync(stoppingToken).ConfigureAwait(false);
            if (!listed.IsSuccess)
            {
                logger.LogError(
                    "The files saved in the Media Library and still on the media server could not be read at GeekAPI's start ({Code}): {Error} Each is cleared at its next event.",
                    listed.ErrorCode, listed.Error);
                return;
            }

            var outcomes = new Dictionary<MediaStagingOutcome, int>();
            foreach (var file in listed.Value!)
            {
                var outcome = await staging.ClearIfDoneAsync(file.WorkspaceId, file.Id, stoppingToken).ConfigureAwait(false);
                outcomes[outcome] = outcomes.GetValueOrDefault(outcome) + 1;
            }

            logger.LogInformation(
                "The staging rule ran at GeekAPI's start for {Count} files saved in the Media Library: {Deleted} deleted from staging, {Kept} still needed, {Failed} failed and logged.",
                listed.Value!.Count, outcomes.GetValueOrDefault(MediaStagingOutcome.Deleted), outcomes.GetValueOrDefault(MediaStagingOutcome.Kept),
                outcomes.GetValueOrDefault(MediaStagingOutcome.Failed));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("GeekAPI stopped before the staging rule's start pass finished; each file left is cleared at its next event.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The staging rule's pass at GeekAPI's start failed. Each file it did not reach is cleared at its next event.");
        }
    }
}

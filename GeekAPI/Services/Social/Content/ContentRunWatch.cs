using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.Social.Realtime;

namespace GeekAPI.Services.Social.Content;

/// <summary>
/// Tells a tenant's screen when a run it started has ended, so no screen asks again and again. The run itself is
/// Content Creator's, kept in this process while it goes and in GeekRepository when it ends; this waits for the
/// end of the one in this process and asks nothing. A restart that ends the run ends the watch too, and the screen reads the run's end
/// when it reconnects.
/// </summary>
public sealed class ContentRunWatch(
    GccJobStore jobs, ISocialRealtime realtime, TimeProvider clock, ILogger<ContentRunWatch> logger)
{
    /// <summary>Longer than any run. A run still going after it is not watched any more.</summary>
    internal static readonly TimeSpan Longest = TimeSpan.FromMinutes(30);

    /// <summary>Watches one run and answers when it has told the screen, or has stopped watching.</summary>
    public async Task WatchAsync(Guid tenantId, Guid projectId, Guid pageId, Guid jobId)
    {
        try
        {
            await jobs.WhenEndedAsync(jobId).WaitAsync(Longest, clock).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogError("Run {JobId} was still going after {Minutes} minutes; the screen is not told when it ends.", jobId, Longest.TotalMinutes);
            return;
        }

        await realtime.ContentChangedAsync(tenantId, projectId, pageId).ConfigureAwait(false);
    }
}

namespace GeekAPI.Services.Scheduling;

/// <summary>What GeekAPI does when GeekRepository answers a call its timed work depends on with an error, or does not answer.</summary>
public interface IStopGeekApi
{
    /// <summary>Says what could not be done and GeekRepository's answer, and stops GeekAPI.</summary>
    void Stop(string what, string error);
}

/// <summary>
/// Stops GeekAPI with exit code 1 when GeekRepository answers with an error, or does not answer, a call that GeekAPI's timed work
/// depends on: loading it at the start, or claiming an item at its time. Railway's restart policy (on failure, Railway's default for this
/// service) starts GeekAPI again, and that start loads every item again, the one that could not be claimed included: it runs then, or,
/// past its work's limit, is finished as late. There is no retry timer: the answer to the call decides.
/// </summary>
public sealed class StopGeekApi(IHostApplicationLifetime lifetime, ILogger<StopGeekApi> logger) : IStopGeekApi
{
    public void Stop(string what, string error)
    {
        logger.LogCritical("GeekAPI stops. {What}: {Error}", what, error);
        Environment.ExitCode = 1;
        lifetime.StopApplication();
    }
}

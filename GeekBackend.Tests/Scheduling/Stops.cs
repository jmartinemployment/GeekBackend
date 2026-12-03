using GeekAPI.Services.Scheduling;

namespace GeekBackend.Tests.Scheduling;

/// <summary>A stop that records each stop instead of stopping the test host; <see cref="First"/> completes at the first.</summary>
public sealed class Stops : IStopGeekApi
{
    private readonly object _gate = new();
    private readonly List<(string What, string Error)> _stopped = [];
    private readonly TaskCompletionSource<(string What, string Error)> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<(string What, string Error)> Stopped
    {
        get { lock (_gate) return _stopped.ToList(); }
    }

    public Task<(string What, string Error)> First => _first.Task;

    public void Stop(string what, string error)
    {
        lock (_gate) _stopped.Add((what, error));
        _first.TrySetResult((what, error));
    }
}

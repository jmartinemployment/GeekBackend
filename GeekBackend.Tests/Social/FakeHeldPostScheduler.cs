using GeekAPI.Services.Social.Scheduling;

namespace GeekBackend.Tests.Social;

/// <summary>A scheduler that arms nothing and keeps what it was asked, so a test can read back which timers an action armed or stopped.</summary>
internal sealed class FakeHeldPostScheduler : IHeldPostScheduler
{
    public bool Hydrated { get; set; } = true;

    /// <summary>Every post armed, in order, with the time it was armed for.</summary>
    public List<(Guid HeldPostId, DateTime PublishAtUtc)> Registered { get; } = new();

    /// <summary>Every post whose timer was stopped, in order.</summary>
    public List<Guid> Disarmed { get; } = new();

    public Task RegisterAsync(Guid heldPostId, DateTime publishAtUtc, CancellationToken ct)
    {
        Registered.Add((heldPostId, publishAtUtc));
        return Task.CompletedTask;
    }

    public bool Disarm(Guid heldPostId)
    {
        Disarmed.Add(heldPostId);
        return true;
    }
}

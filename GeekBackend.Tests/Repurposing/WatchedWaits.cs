using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;

namespace GeekBackend.Tests.Repurposing;

/// <summary>The waits the handoff gave the watchdog, in order.</summary>
internal sealed class WatchedWaits : IVpsWaitWatch
{
    private readonly List<VpsWait> _waits = [];

    public IReadOnlyList<VpsWait> Waits
    {
        get { lock (_waits) return _waits.ToList(); }
    }

    public void Watch(VpsWait wait)
    {
        lock (_waits) _waits.Add(wait);
    }
}

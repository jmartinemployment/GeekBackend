using System.Threading.Channels;

namespace GeekAPI.Services.Repurposing;

/// <summary>
/// How the worker is woken: a created workflow, or one the media server reports on, is written here by id, and the worker reads it
/// at once. Nothing polls. The queue holds ids only; the workflow's row in GeekRepository is the truth, so a wake that is lost (a
/// restart between the write and the read) is recovered by the worker's one sweep at start, not by a timer.
/// </summary>
public sealed class RepurposeWorkQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });

    /// <summary>Wakes the worker for a workflow. False only after the queue is completed at shutdown.</summary>
    public bool Wake(Guid workflowId) => workflowId != Guid.Empty && _channel.Writer.TryWrite(workflowId);

    public ChannelReader<Guid> Reader => _channel.Reader;

    /// <summary>Called once at shutdown, so the worker's read ends.</summary>
    public void Complete() => _channel.Writer.TryComplete();
}

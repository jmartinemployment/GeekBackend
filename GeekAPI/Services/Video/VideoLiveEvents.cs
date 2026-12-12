using System.Collections.Concurrent;
using GeekAPI.Controllers.Video.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace GeekAPI.Services.Video;

/// <summary>One sequenced live event delivered to a workspace's SignalR connections (IDs and states only, never copy text).</summary>
public sealed record VideoLiveEvent(
    long Seq,
    string Name,
    Guid WorkspaceId,
    Guid? ProjectId = null,
    Guid? ShortId = null,
    Guid? JobId = null,
    string? Status = null,
    int? ProgressPct = null,
    Guid? OutputMediaId = null,
    string? LocalProjectPath = null,
    string? ErrorMessage = null,
    string? JobType = null);

/// <summary>Payload pushed to <see cref="VideoLiveEvents.WorkersGroup"/> when a render job is queued.</summary>
public sealed record RenderJobQueuedEvent(
    Guid JobId,
    Guid WorkspaceId,
    Guid VideoProjectId,
    string JobType);

/// <summary>
/// Workspace-isolated SignalR broadcaster and bounded sequence ring buffer for <see cref="VideoHub"/>.
/// Browser connections receive per-workspace events with <c>lastSeq</c> reconnect catch-up (or <c>Resync</c> if
/// the buffer wrapped), and authenticated render workers receive <c>RenderJobQueued</c> in <c>workers:video</c>.
/// </summary>
public sealed class VideoLiveEvents(IHubContext<VideoHub> hub, ILogger<VideoLiveEvents>? logger = null)
{
    public const string WorkersGroup = "workers:video";
    public const int Kept = 500;

    private readonly ConcurrentDictionary<Guid, Buffer> _buffers = new();

    private sealed class Buffer
    {
        public long Seq;
        public readonly LinkedList<VideoLiveEvent> Events = new();
    }

    public static string WorkspaceGroup(Guid workspaceId) => $"workspace:{workspaceId:D}";

    public async Task PublishWorkspaceEventAsync(
        Guid workspaceId,
        string name,
        Guid? projectId = null,
        Guid? shortId = null,
        Guid? jobId = null,
        string? status = null,
        int? progressPct = null,
        Guid? outputMediaId = null,
        string? localProjectPath = null,
        string? errorMessage = null,
        string? jobType = null,
        CancellationToken ct = default)
    {
        var buffer = _buffers.GetOrAdd(workspaceId, _ => new Buffer());
        VideoLiveEvent evt;
        lock (buffer)
        {
            evt = new VideoLiveEvent(
                ++buffer.Seq,
                name,
                workspaceId,
                projectId,
                shortId,
                jobId,
                status,
                progressPct,
                outputMediaId,
                localProjectPath,
                errorMessage,
                jobType);
            buffer.Events.AddLast(evt);
            if (buffer.Events.Count > Kept)
                buffer.Events.RemoveFirst();
        }

        try
        {
            await hub.Clients.Group(WorkspaceGroup(workspaceId)).SendAsync(evt.Name, evt, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogError(ex, "Failed publishing {EventName} to workspace {WorkspaceId}.", evt.Name, workspaceId);
        }
    }

    public async Task PublishRenderJobQueuedAsync(
        Guid jobId,
        Guid workspaceId,
        Guid videoProjectId,
        string jobType,
        CancellationToken ct = default)
    {
        var payload = new RenderJobQueuedEvent(jobId, workspaceId, videoProjectId, jobType);
        try
        {
            await hub.Clients.Group(WorkersGroup).SendAsync("RenderJobQueued", payload, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogError(ex, "Failed publishing RenderJobQueued for job {JobId}.", jobId);
        }
    }

    /// <summary>
    /// Events missed by a reconnecting workspace client after <paramref name="lastSeq"/>,
    /// or <c>null</c> when the ring buffer no longer retains that point and the client must resync.
    /// </summary>
    public IReadOnlyList<VideoLiveEvent>? Since(Guid workspaceId, long lastSeq)
    {
        if (!_buffers.TryGetValue(workspaceId, out var buffer))
            return lastSeq == 0 ? [] : null;

        lock (buffer)
        {
            if (lastSeq > buffer.Seq)
                return null;
            var first = buffer.Events.First?.Value.Seq ?? buffer.Seq + 1;
            if (lastSeq > 0 && lastSeq < first - 1)
                return null;
            return buffer.Events.Where(e => e.Seq > lastSeq).ToList();
        }
    }
}

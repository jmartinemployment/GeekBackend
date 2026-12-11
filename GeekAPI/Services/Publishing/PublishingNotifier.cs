using GeekAPI.Controllers.Publishing.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace GeekAPI.Services.Publishing;

/// <summary>What the app hears on <see cref="PublishingHub"/>: ids and a state only; the app reads the rest through GeekAPI's routes.</summary>
public interface IPublishingNotifier
{
    /// <summary>A post was written or changed: made by a run, edited, scheduled, unscheduled, sent, failed, or returned to draft.</summary>
    Task PostUpdatedAsync(Guid workspaceId, Guid postId, string status, CancellationToken ct);

    /// <summary>A post was deleted.</summary>
    Task PostRemovedAsync(Guid workspaceId, Guid postId, CancellationToken ct);

    /// <summary>A post's normalized metric snapshot was recorded.</summary>
    Task MetricsUpdatedAsync(Guid workspaceId, Guid postId, string checkpoint, CancellationToken ct) => Task.CompletedTask;

    /// <summary>A connected social account's status changed (for example, marked <c>needs_reconnect</c>).</summary>
    Task AccountUpdatedAsync(Guid workspaceId, Guid accountId, string status, CancellationToken ct) => Task.CompletedTask;

    /// <summary>A social inbox thread received a new message, assignment, status change, or reply.</summary>
    Task InboxThreadUpdatedAsync(Guid workspaceId, Guid threadId, string status, CancellationToken ct) => Task.CompletedTask;

    /// <summary>A social inbox thread's collision lock was acquired, renewed, or released.</summary>
    Task InboxLockChangedAsync(Guid workspaceId, Guid threadId, Guid? lockedByUserId, DateTimeOffset? lockedUntil, CancellationToken ct) => Task.CompletedTask;

    /// <summary>A social inbox thread breached its SLA deadline.</summary>
    Task InboxSlaBreachedAsync(Guid workspaceId, Guid threadId, DateTimeOffset breachedAt, CancellationToken ct) => Task.CompletedTask;

    /// <summary>An inbox thread's AI triage verdict or grounded reply drafts were updated.</summary>
    Task InboxTriageUpdatedAsync(Guid workspaceId, Guid threadId, string status, CancellationToken ct) => Task.CompletedTask;

    /// <summary>The workspace's Trend & Social Listening content ideas queue or digests updated.</summary>
    Task IdeasUpdatedAsync(Guid workspaceId, Guid? digestId, int ideasCount, CancellationToken ct) => Task.CompletedTask;

    /// <summary>A Performance Strategist report was generated for the workspace.</summary>
    Task StrategyReportUpdatedAsync(Guid workspaceId, Guid reportId, string status, CancellationToken ct) => Task.CompletedTask;

    /// <summary>A Smart Queue, its slots, its items, or an evergreen recycle updated.</summary>
    Task SmartQueueUpdatedAsync(Guid workspaceId, Guid queueId, string action, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// Sends to the workspace's group alone, so one workspace never hears of another's posts. A send that fails is logged as an error and
/// not thrown: the post's row in GeekRepository is the truth, a page that missed an event reads it when it next loads, and a send or a
/// route must not fail because a screen was not listening.
/// </summary>
public sealed class PublishingNotifier(IHubContext<PublishingHub> hub, ILogger<PublishingNotifier> logger) : IPublishingNotifier
{
    public const string PostUpdated = "PostUpdated";
    public const string PostRemoved = "PostRemoved";
    public const string MetricsUpdated = "MetricsUpdated";
    public const string AccountUpdated = "AccountUpdated";
    public const string InboxThreadUpdated = "InboxThreadUpdated";
    public const string InboxLockChanged = "InboxLockChanged";
    public const string InboxSlaBreached = "InboxSlaBreached";
    public const string InboxTriageUpdated = "InboxTriageUpdated";
    public const string IdeasUpdated = "IdeasUpdated";
    public const string StrategyReportUpdated = "StrategyReportUpdated";
    public const string SmartQueueUpdated = "SmartQueueUpdated";

    public Task PostUpdatedAsync(Guid workspaceId, Guid postId, string status, CancellationToken ct) =>
        SendAsync(workspaceId, PostUpdated, new { postId, status }, ct);

    public Task PostRemovedAsync(Guid workspaceId, Guid postId, CancellationToken ct) =>
        SendAsync(workspaceId, PostRemoved, new { postId }, ct);

    public Task MetricsUpdatedAsync(Guid workspaceId, Guid postId, string checkpoint, CancellationToken ct) =>
        SendAsync(workspaceId, MetricsUpdated, new { postId, checkpoint }, ct);

    public Task AccountUpdatedAsync(Guid workspaceId, Guid accountId, string status, CancellationToken ct) =>
        SendAsync(workspaceId, AccountUpdated, new { accountId, status }, ct);

    public Task InboxThreadUpdatedAsync(Guid workspaceId, Guid threadId, string status, CancellationToken ct) =>
        SendAsync(workspaceId, InboxThreadUpdated, new { threadId, status }, ct);

    public Task InboxLockChangedAsync(Guid workspaceId, Guid threadId, Guid? lockedByUserId, DateTimeOffset? lockedUntil, CancellationToken ct) =>
        SendAsync(workspaceId, InboxLockChanged, new { threadId, lockedByUserId, lockedUntil }, ct);

    public Task InboxSlaBreachedAsync(Guid workspaceId, Guid threadId, DateTimeOffset breachedAt, CancellationToken ct) =>
        SendAsync(workspaceId, InboxSlaBreached, new { threadId, breachedAt }, ct);

    public Task InboxTriageUpdatedAsync(Guid workspaceId, Guid threadId, string status, CancellationToken ct) =>
        SendAsync(workspaceId, InboxTriageUpdated, new { threadId, status }, ct);

    public Task IdeasUpdatedAsync(Guid workspaceId, Guid? digestId, int ideasCount, CancellationToken ct) =>
        SendAsync(workspaceId, IdeasUpdated, new { digestId, ideasCount }, ct);

    public Task StrategyReportUpdatedAsync(Guid workspaceId, Guid reportId, string status, CancellationToken ct) =>
        SendAsync(workspaceId, StrategyReportUpdated, new { reportId, status }, ct);

    public Task SmartQueueUpdatedAsync(Guid workspaceId, Guid queueId, string action, CancellationToken ct) =>
        SendAsync(workspaceId, SmartQueueUpdated, new { queueId, action }, ct);

    private async Task SendAsync(Guid workspaceId, string method, object message, CancellationToken ct)
    {
        try
        {
            await hub.Clients.Group(PublishingHub.WorkspaceGroup(workspaceId)).SendAsync(method, message, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "{Method} could not be sent to workspace {WorkspaceId}; the row stays the truth.", method, workspaceId);
        }
    }
}

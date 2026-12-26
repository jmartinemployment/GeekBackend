using System.Security.Claims;
using GeekAPI.Controllers.Publishing;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Sending;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace GeekBackend.Tests.Publishing;

public sealed class PostRescheduleTests
{
    private static readonly Guid OwnerId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid WorkspaceId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid PostId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid AccountId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static PostsController BuildController(
        IPostStore posts,
        RecordingPublishSchedule publishing,
        RecordingNotifier notifier)
    {
        var ctrl = new PostsController(
            new StubWorkspaceStore(WorkspaceId, OwnerId),
            null!,
            posts,
            publishing,
            notifier,
            null!,
            null!,
            null!);
        ctrl.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", OwnerId.ToString("D"))], "test")),
            },
        };
        return ctrl;
    }

    private static Post SamplePost(string status, DateTimeOffset scheduledFor) => new(
        PostId, WorkspaceId, Guid.NewGuid(), "linkedin", "graphic",
        "Launch update", "Shipping this week.", Guid.NewGuid(), null, null,
        status, scheduledFor, null, status == PostStatuses.Failed ? "Previous error" : null,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, AccountId);

    [Fact]
    public async Task Reschedule_UpdatesPost_ReArmsTimer_AndBroadcastsUpdate()
    {
        var nextTime = DateTimeOffset.UtcNow.AddDays(2);
        var updated = SamplePost(PostStatuses.Scheduled, nextTime);
        var store = new StubPostStore(Result<Post>.Success(updated));
        var schedule = new RecordingPublishSchedule();
        var notifier = new RecordingNotifier();
        var ctrl = BuildController(store, schedule, notifier);

        var res = await ctrl.Reschedule(PostId, new PostsController.ReschedulePostRequest(nextTime), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(res);
        var body = Assert.IsType<Post>(ok.Value);
        Assert.Equal(nextTime, body.ScheduledFor);
        Assert.Equal(PostStatuses.Scheduled, body.Status);
        Assert.Equal(PostId, store.LastRescheduledId);
        Assert.Equal(nextTime, store.LastCommand!.ScheduledFor);
        Assert.Contains(PostId, schedule.Forgotten);
        var watched = Assert.Single(schedule.Watched);
        Assert.Equal(PostId, watched.Id);
        Assert.Equal(nextTime, watched.ScheduledFor);
        Assert.Single(notifier.Updated);
    }

    [Fact]
    public async Task Reschedule_RefusesMissingTime_AndRefusesConflictWithoutTouchingTimer()
    {
        var store = new StubPostStore(Result<Post>.Failure("Already published.", StoreFailureCodes.Conflict));
        var schedule = new RecordingPublishSchedule();
        var notifier = new RecordingNotifier();
        var ctrl = BuildController(store, schedule, notifier);

        var missing = await ctrl.Reschedule(PostId, new PostsController.ReschedulePostRequest(null), CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ObjectResult>(missing).StatusCode);
        Assert.Null(store.LastRescheduledId);

        var conflict = await ctrl.Reschedule(PostId, new PostsController.ReschedulePostRequest(DateTimeOffset.UtcNow.AddHours(4)), CancellationToken.None);
        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<ObjectResult>(conflict).StatusCode);
        Assert.Empty(schedule.Forgotten);
        Assert.Empty(schedule.Watched);
        Assert.Empty(notifier.Updated);
    }

    private sealed class StubPostStore(Result<Post> rescheduleResult) : IPostStore
    {
        public Guid? LastRescheduledId { get; private set; }
        public ReschedulePostCommand? LastCommand { get; private set; }

        public Task<Result<IReadOnlyList<Post>>> ListAsync(Guid workspaceId, string? status, int limit, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<Post>> GetAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<Post>> CreateAsync(Guid workspaceId, NewPostCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<Post>> DeleteAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => throw new NotImplementedException();

        public Task<Result<Post>> RescheduleAsync(Guid workspaceId, Guid postId, ReschedulePostCommand command, CancellationToken ct = default)
        {
            LastRescheduledId = postId;
            LastCommand = command;
            return Task.FromResult(rescheduleResult);
        }
    }

    private sealed class RecordingPublishSchedule : IPublishSchedule
    {
        public List<Guid> Forgotten { get; } = [];
        public List<SenderPost> Watched { get; } = [];
        public bool Sends(string network, string postType) => true;
        public bool NeedsPreparation(string network, string postType) => false;
        public bool SendNowWaitsForPreparation(string network, string postType) => false;
        public void Watch(SenderPost post) => Watched.Add(post);
        public void Forget(Guid postId) => Forgotten.Add(postId);
    }

    private sealed class RecordingNotifier : IPublishingNotifier
    {
        public List<(Guid WorkspaceId, Guid PostId, string Status)> Updated { get; } = [];
        public Task PostUpdatedAsync(Guid workspaceId, Guid postId, string status, CancellationToken ct = default)
        {
            Updated.Add((workspaceId, postId, status));
            return Task.CompletedTask;
        }
        public Task PostRemovedAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => Task.CompletedTask;
        public Task AccountUpdatedAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) => Task.CompletedTask;
        public Task AccountRemovedAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) => Task.CompletedTask;
        public Task MetricsUpdatedAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => Task.CompletedTask;
        public Task InboxThreadUpdatedAsync(Guid workspaceId, Guid threadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task InboxLockChangedAsync(Guid workspaceId, Guid threadId, Guid? lockedByUserId, CancellationToken ct = default) => Task.CompletedTask;
        public Task InboxSlaBreachedAsync(Guid workspaceId, Guid threadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task InboxTriageUpdatedAsync(Guid workspaceId, Guid threadId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubWorkspaceStore(Guid id, Guid ownerId) : IWorkspaceStore
    {
        private readonly Workspace _ws = new(id, ownerId, "Agency", 1024L, DateTimeOffset.UtcNow, false);
        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
    }
}

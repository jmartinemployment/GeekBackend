using System.Security.Claims;
using GeekAPI.Controllers.Workflow.Hubs;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The multi-agent runs on /hubs/workflow-realtime: JoinAgentRuns puts a connection in the group of the workspace its own token's
/// subject owns, and no other; a caller with no workspace, or whose workspace cannot be read, is refused and joins nothing; and an
/// announcement for one workspace goes to that workspace's group alone.
/// </summary>
public sealed class AgentRunsHubTests
{
    private static readonly Guid OwnerA = Guid.Parse("aaaaaaaa-0000-0000-0000-0000000000a2");
    private static readonly Guid OwnerB = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000b2");
    private static readonly Guid OwnerDown = Guid.Parse("dddddddd-0000-0000-0000-0000000000d2");
    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-2222-0000-0000-0000000000a2");
    private static readonly Guid WorkspaceB = Guid.Parse("bbbbbbbb-2222-0000-0000-0000000000b2");

    /// <summary>Two people with one workspace each; one whose store is down; anyone else has none.</summary>
    private sealed class Workspaces : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(ownerUserId == OwnerA ? Result<Workspace>.Success(new(WorkspaceA, OwnerA, "A", 1, DateTimeOffset.UnixEpoch, false))
                : ownerUserId == OwnerB ? Result<Workspace>.Success(new(WorkspaceB, OwnerB, "B", 1, DateTimeOffset.UnixEpoch, false))
                : ownerUserId == OwnerDown ? Result<Workspace>.Failure("GeekRepository did not answer.", StoreFailureCodes.StoreUnavailable)
                : Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Caller(string connectionId, string? subject) : HubCallerContext
    {
        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => subject;
        public override ClaimsPrincipal? User { get; } = new(new ClaimsIdentity(subject is null ? [] : [new Claim("sub", subject)], "test"));
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;

        public override void Abort()
        {
        }
    }

    private sealed class Groups : IGroupManager
    {
        public List<(string Connection, string Group)> Joined { get; } = [];

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Joined.Add((connectionId, groupName));
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static Task JoinAsync(Groups groups, string connectionId, string? subject)
    {
        // The two job stores serve the hub's other joins; joining a workspace's runs never reaches them.
        var hub = new WorkflowRealtimeHub(null!, null!, new Workspaces(), NullLogger<WorkflowRealtimeHub>.Instance)
        {
            Context = new Caller(connectionId, subject),
            Groups = groups,
        };
        return hub.JoinAgentRuns();
    }

    private sealed class Sent : IHubContext<WorkflowRealtimeHub>, IHubClients
    {
        public List<(string Group, string Method, string? Body)> Messages { get; } = [];

        public IHubClients Clients => this;
        public IGroupManager Groups => throw new NotSupportedException();
        public IClientProxy Group(string groupName) => new Proxy(this, groupName);
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Client(string connectionId) => throw new NotSupportedException();
        IClientProxy IHubClients<IClientProxy>.Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        IClientProxy IHubClients<IClientProxy>.Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();

        private sealed class Proxy(Sent sent, string group) : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                sent.Messages.Add((group, method, Assert.Single(args)?.ToString()));
                return Task.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task A_connection_joins_its_own_workspaces_runs_and_no_other()
    {
        var groups = new Groups();

        await JoinAsync(groups, "conn-a", OwnerA.ToString());
        await JoinAsync(groups, "conn-b", OwnerB.ToString());

        Assert.Equal(
            [("conn-a", WorkflowRealtimeHub.AgentRunsGroup(WorkspaceA)), ("conn-b", WorkflowRealtimeHub.AgentRunsGroup(WorkspaceB))],
            groups.Joined);
        Assert.NotEqual(WorkflowRealtimeHub.AgentRunsGroup(WorkspaceA), WorkflowRealtimeHub.AgentRunsGroup(WorkspaceB));
        Assert.NotEqual(WorkflowRealtimeHub.AgentRunsGroup(WorkspaceA), GeekAPI.Controllers.Publishing.Hubs.PublishingHub.WorkspaceGroup(WorkspaceA));
    }

    [Theory]
    [InlineData(null, "The token's subject is not a user id.")]
    [InlineData("not-a-user", "The token's subject is not a user id.")]
    [InlineData("00000000-0000-0000-0000-000000000000", "The token's subject is not a user id.")]
    [InlineData("cccccccc-0000-0000-0000-0000000000c2", "Create your workspace before connecting.")]
    [InlineData("dddddddd-0000-0000-0000-0000000000d2", "Your workspace could not be found just now. Try again.")]
    public async Task A_caller_without_a_workspace_of_its_own_is_refused_and_joins_nothing(string? subject, string refusal)
    {
        var groups = new Groups();

        var refused = await Assert.ThrowsAsync<HubException>(() => JoinAsync(groups, "conn-x", subject));

        Assert.Equal(refusal, refused.Message);
        Assert.Empty(groups.Joined);
    }

    [Fact]
    public async Task An_announcement_for_one_workspace_goes_to_that_workspaces_runs_group_alone()
    {
        var sent = new Sent();
        var notifier = new AgentRunNotifier(sent, NullLogger<AgentRunNotifier>.Instance);
        var run = Guid.NewGuid();
        var media = Guid.NewGuid();
        var draft = Guid.NewGuid();

        await notifier.RunProgressAsync(WorkspaceA, run, "in_progress", "ingestion_agent", 7, default);
        await notifier.MediaStoredAsync(WorkspaceA, media, default);
        await notifier.MediaMadeAsync(WorkspaceA, media, "video", "ai", default);
        await notifier.DraftUpdatedAsync(WorkspaceA, draft, default);
        await notifier.DraftRemovedAsync(WorkspaceA, draft, default);

        var group = WorkflowRealtimeHub.AgentRunsGroup(WorkspaceA);
        Assert.Equal(
            [
                (group, AgentRunNotifier.AgentRunUpdated, $"{{ runId = {run}, status = in_progress, currentStep = ingestion_agent, stepSeq = 7 }}"),
                (group, AgentRunNotifier.MediaStored, $"{{ mediaId = {media} }}"),
                (group, AgentRunNotifier.MediaMade, $"{{ mediaId = {media}, kind = video, origin = ai }}"),
                (group, AgentRunNotifier.DraftUpdated, $"{{ draftId = {draft} }}"),
                (group, AgentRunNotifier.DraftRemoved, $"{{ draftId = {draft} }}"),
            ],
            sent.Messages);
    }
}

using System.Reflection;
using System.Security.Claims;
using GeekAPI.Controllers.Publishing.Hubs;
using GeekAPI.Services.Publishing;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Publishing;

/// <summary>
/// Publishing's hub and its notifier: a connection joins the group of the workspace its own token's subject owns, and no other; a
/// person with no workspace is refused; a client has no method to call, so it can never name a workspace; an announcement for one
/// workspace goes to that workspace's group alone; and the hub closes a connection when its token expires.
/// </summary>
public sealed class PublishingHubTests
{
    private static readonly Guid OwnerA = Guid.Parse("aaaaaaaa-0000-0000-0000-0000000000a1");
    private static readonly Guid OwnerB = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000b1");
    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-1111-0000-0000-0000000000a1");
    private static readonly Guid WorkspaceB = Guid.Parse("bbbbbbbb-1111-0000-0000-0000000000b1");

    /// <summary>Two people, each with one workspace; anyone else has none.</summary>
    private sealed class Workspaces : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(ownerUserId == OwnerA ? Result<Workspace>.Success(new(WorkspaceA, OwnerA, "A", 1, DateTimeOffset.UnixEpoch, false))
                : ownerUserId == OwnerB ? Result<Workspace>.Success(new(WorkspaceB, OwnerB, "B", 1, DateTimeOffset.UnixEpoch, false))
                : Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Caller(string connectionId, Guid owner) : HubCallerContext
    {
        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => owner.ToString();
        public override ClaimsPrincipal? User { get; } = new(new ClaimsIdentity([new Claim("sub", owner.ToString())], "test"));
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;

        public override void Abort()
        {
        }
    }

    /// <summary>Each connection's groups, as SignalR would hold them.</summary>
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

    private static async Task<Groups> ConnectAsync(Groups groups, string connectionId, Guid owner)
    {
        var hub = new PublishingHub(new Workspaces(), NullLogger<PublishingHub>.Instance) { Context = new Caller(connectionId, owner), Groups = groups };
        await hub.OnConnectedAsync();
        return groups;
    }

    /// <summary>The hub's clients as the notifier sees them: every send recorded with the group it went to.</summary>
    private sealed class Sent : IHubContext<PublishingHub>, IHubClients
    {
        public List<(string Group, string Method, object? Body)> Messages { get; } = [];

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
                sent.Messages.Add((group, method, Assert.Single(args)));
                return Task.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task A_connection_joins_its_own_workspace_group_and_no_other()
    {
        var groups = new Groups();
        await ConnectAsync(groups, "conn-a", OwnerA);
        await ConnectAsync(groups, "conn-b", OwnerB);

        Assert.Equal(
            [("conn-a", PublishingHub.WorkspaceGroup(WorkspaceA)), ("conn-b", PublishingHub.WorkspaceGroup(WorkspaceB))],
            groups.Joined);
        Assert.NotEqual(PublishingHub.WorkspaceGroup(WorkspaceA), PublishingHub.WorkspaceGroup(WorkspaceB));
    }

    [Fact]
    public async Task A_person_with_no_workspace_is_refused_and_joins_nothing()
    {
        var groups = new Groups();

        var refused = await Assert.ThrowsAsync<HubException>(() => ConnectAsync(groups, "conn-x", Guid.NewGuid()));

        Assert.Equal("Create your Geek-Social-v2 workspace before connecting.", refused.Message);
        Assert.Empty(groups.Joined);
    }

    [Fact]
    public void A_client_has_no_method_to_call_so_it_can_never_name_a_workspace()
    {
        var callable = typeof(PublishingHub).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .Select(m => m.Name);

        Assert.Equal([nameof(PublishingHub.OnConnectedAsync)], callable);
    }

    [Fact]
    public async Task An_announcement_for_one_workspace_goes_to_that_workspaces_group_alone()
    {
        var sent = new Sent();
        var notifier = new PublishingNotifier(sent, NullLogger<PublishingNotifier>.Instance);
        var post = Guid.NewGuid();

        await notifier.PostUpdatedAsync(WorkspaceA, post, PostStatuses.Scheduled, default);
        await notifier.PostRemovedAsync(WorkspaceA, post, default);

        Assert.Equal(
            [
                (PublishingHub.WorkspaceGroup(WorkspaceA), PublishingNotifier.PostUpdated, $"{{ postId = {post}, status = scheduled }}"),
                (PublishingHub.WorkspaceGroup(WorkspaceA), PublishingNotifier.PostRemoved, $"{{ postId = {post} }}"),
            ],
            sent.Messages.Select(m => (m.Group, m.Method, m.Body?.ToString())));
        Assert.DoesNotContain(sent.Messages, m => m.Group == PublishingHub.WorkspaceGroup(WorkspaceB));
    }

    [Fact]
    public void Publishings_hub_closes_a_connection_when_its_token_expires_and_the_old_run_hub_is_gone()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GeekAPI", "GeekAPI.csproj"))) dir = dir.Parent;
        var program = File.ReadAllText(Path.Combine(dir?.FullName ?? throw new InvalidOperationException("GeekAPI/GeekAPI.csproj was not found."), "GeekAPI", "Program.cs"));

        var start = program.IndexOf("app.MapHub<GeekAPI.Controllers.Publishing.Hubs.PublishingHub>", StringComparison.Ordinal);
        Assert.True(start >= 0, "PublishingHub is not mapped.");
        var call = program[start..program.IndexOf(");", start, StringComparison.Ordinal)];
        Assert.Contains("options.CloseOnAuthenticationExpiration = true", call, StringComparison.Ordinal);
        Assert.DoesNotContain("RepurposeHub", program, StringComparison.Ordinal);
        Assert.DoesNotContain("/hubs/repurpose", program, StringComparison.Ordinal);
    }
}

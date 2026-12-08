using System.Security.Claims;
using System.Text.Json;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Workspaces;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The demo account (<c>demo@geekatyourspot.com</c>) recognised by the sign-in's email and recorded on its workspace: at the sign-up, or
/// the first time it reads a workspace made before; never unmarked, and never set for anyone else. A token with no email is refused,
/// never read as "not the demo". The demo's workspace may start project runs, as the RAG owner's may.
/// </summary>
public sealed class DemoWorkspaceTests
{
    private static readonly Guid Owner = Guid.Parse("dddddddd-0000-0000-0000-0000000000d1");
    private static readonly Guid WorkspaceId = Guid.Parse("dddddddd-0000-0000-0000-0000000000d2");
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>The person's one workspace, as GeekRepository keeps it, with every create and mark recorded.</summary>
    private sealed class Store(bool exists, bool demo = false) : IWorkspaceStore, IOperatorWorkspaces
    {
        private Workspace? _row = exists ? new Workspace(WorkspaceId, Owner, "Geek", 1, DateTimeOffset.UnixEpoch, demo) : null;

        public List<CreateWorkspaceCommand> Created { get; } = [];
        public List<Guid> Marked { get; } = [];

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(_row is { } row && row.OwnerUserId == ownerUserId
                ? Result<Workspace>.Success(row)
                : Result<Workspace>.Failure("That person has no workspace yet.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default)
        {
            Created.Add(command);
            if (_row is not null) return Task.FromResult(Result<Workspace>.Failure("That person already has a workspace.", StoreFailureCodes.Conflict));
            _row = new Workspace(WorkspaceId, command.OwnerUserId, command.Name, 1, DateTimeOffset.UnixEpoch, command.Demo);
            return Task.FromResult(Result<Workspace>.Success(_row));
        }

        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default)
        {
            Marked.Add(workspaceId);
            _row = _row! with { Demo = true };
            return Task.FromResult(Result<Workspace>.Success(_row));
        }

        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default)
        {
            _row = _row! with { DemoFilledAt = _row.DemoFilledAt ?? DateTimeOffset.UnixEpoch };
            return Task.FromResult(Result<Workspace>.Success(_row));
        }

        public List<bool> OperatorMarks { get; } = [];

        public Task<Result<Workspace>> SetOperatorAsync(Guid workspaceId, bool isOperator, CancellationToken ct = default)
        {
            OperatorMarks.Add(isOperator);
            _row = _row! with { OperatorSince = isOperator ? _row.OperatorSince ?? DateTimeOffset.UnixEpoch : null };
            return Task.FromResult(Result<Workspace>.Success(_row));
        }

        /// <summary>The operator's workspace as GeekRepository finds it; none unless a test sets one.</summary>
        public Workspace? OperatorWorkspace { get; init; }

        public Task<Result<Workspace>> GetOperatorAsync(CancellationToken ct = default) =>
            Task.FromResult(OperatorWorkspace is { } found
                ? Result<Workspace>.Success(found)
                : Result<Workspace>.Failure("Nobody holding GeekOAuth's operator role has signed in to Geek-Social-v2 yet.", StoreFailureCodes.NotFound));
    }

    /// <summary>The demo's copy, made by recording it on the store as done; every workspace it is asked to fill is recorded.</summary>
    private sealed class Fill(Store store) : IDemoData
    {
        public List<Guid> Filled { get; } = [];

        public Task<Result<Workspace>> FillAsync(Workspace workspace, CancellationToken ct)
        {
            Filled.Add(workspace.Id);
            return store.MarkDemoFilledAsync(workspace.Id, ct);
        }
    }

    private static WorkspaceController Routes(Store store, string? email, Guid? ragOwner = null, Fill? fill = null) =>
        new(store, store, new Libraries(), fill ?? new Fill(store))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = RagAccessKit.Principal(Owner, isOperator: ragOwner == Owner, email is null ? [] : [new Claim("email", email)]),
                },
            },
        };

    private static JsonElement Answer(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web);

    [Theory]
    [InlineData("demo@geekatyourspot.com", true)]
    [InlineData("  Demo@GeekAtYourSpot.com ", true)]
    [InlineData("jeff@geekatyourspot.com", false)]
    [InlineData("demo@geekatyourspot.com.example", false)]
    public void The_demo_is_the_sign_in_whose_email_is_the_demo_accounts(string email, bool demo) =>
        Assert.Equal(demo, DemoSignIn.Of(new ClaimsPrincipal(new ClaimsIdentity([new Claim("email", email)], "test"))));

    [Fact]
    public void A_sign_in_with_no_email_is_neither_the_demo_nor_anyone_else() =>
        Assert.Null(DemoSignIn.Of(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Owner.ToString())], "test"))));

    [Fact]
    public async Task The_demos_sign_up_records_its_workspace_as_the_demos_and_it_may_start_project_runs()
    {
        var store = new Store(exists: false);

        var answer = Answer(await Routes(store, DemoSignIn.Email).Create(new("Juniper Ledger"), default));

        Assert.True(Assert.Single(store.Created).Demo);
        Assert.True(answer.GetProperty("workspace").GetProperty("demo").GetBoolean());
        Assert.True(answer.GetProperty("ragAccess").GetBoolean());
    }

    [Fact]
    public async Task Anyone_elses_sign_up_is_not_the_demos_and_may_not_start_project_runs()
    {
        var store = new Store(exists: false);

        var answer = Answer(await Routes(store, "someone@example.com").Create(new("Mine"), default));

        Assert.False(Assert.Single(store.Created).Demo);
        Assert.False(answer.GetProperty("workspace").GetProperty("demo").GetBoolean());
        Assert.False(answer.GetProperty("ragAccess").GetBoolean());
    }

    [Fact]
    public async Task The_demo_reading_a_workspace_made_before_marks_it_once_and_answers_it_marked()
    {
        var store = new Store(exists: true);

        var first = Answer(await Routes(store, DemoSignIn.Email).Get(default));
        var second = Answer(await Routes(store, DemoSignIn.Email).Get(default));

        Assert.Equal([WorkspaceId], store.Marked);
        Assert.True(first.GetProperty("workspace").GetProperty("demo").GetBoolean());
        Assert.True(second.GetProperty("workspace").GetProperty("demo").GetBoolean());
        Assert.True(first.GetProperty("ragAccess").GetBoolean());
    }

    [Fact]
    public async Task Anyone_else_reading_their_workspace_marks_nothing_and_the_rag_owner_still_may_start_project_runs()
    {
        var store = new Store(exists: true);

        var answer = Answer(await Routes(store, "jeff@geekatyourspot.com", ragOwner: Owner).Get(default));

        Assert.Empty(store.Marked);
        Assert.False(answer.GetProperty("workspace").GetProperty("demo").GetBoolean());
        Assert.True(answer.GetProperty("ragAccess").GetBoolean());
    }

    [Fact]
    public async Task A_read_with_the_operator_role_marks_the_workspace_once_and_a_read_without_it_clears_the_mark()
    {
        var store = new Store(exists: true);

        var first = Answer(await Routes(store, "jeff@geekatyourspot.com", ragOwner: Owner).Get(default));
        var second = Answer(await Routes(store, "jeff@geekatyourspot.com", ragOwner: Owner).Get(default));
        var without = Answer(await Routes(store, "jeff@geekatyourspot.com").Get(default));

        // Written only when it changes: marked on the first read, left alone on the second, cleared when the role is gone.
        Assert.Equal([true, false], store.OperatorMarks);
        Assert.True(first.GetProperty("ragAccess").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, second.GetProperty("workspace").GetProperty("operatorSince").ValueKind);
        Assert.False(without.GetProperty("ragAccess").GetBoolean());
        Assert.Equal(JsonValueKind.Null, without.GetProperty("workspace").GetProperty("operatorSince").ValueKind);
    }

    [Fact]
    public async Task An_operator_signed_in_under_another_account_is_not_given_a_second_empty_workspace()
    {
        // 8 Dec 2026: a sign-in under a new user id would be given an empty workspace, and every Accounts panel would say nothing is
        // connected while the accounts sit in the operator's own workspace.
        var elsewhere = new Workspace(Guid.NewGuid(), Guid.Parse("dddddddd-0000-0000-0000-0000000000d9"), "Geek", 1, DateTimeOffset.UnixEpoch, false,
            OperatorSince: DateTimeOffset.UnixEpoch);
        var store = new Store(exists: false) { OperatorWorkspace = elsewhere };

        var refused = Assert.IsType<ObjectResult>(await Routes(store, "jeff@geekatyourspot.com", ragOwner: Owner).Create(new("Geek"), default));

        Assert.Equal(StatusCodes.Status409Conflict, refused.StatusCode);
        Assert.Equal(WorkspaceController.OperatorWorkspaceElsewhere, JsonSerializer.SerializeToElement(refused.Value).GetProperty("error").GetString());
        Assert.Empty(store.Created);
    }

    [Fact]
    public async Task An_operators_first_sign_up_makes_the_workspace_when_no_operator_has_one()
    {
        var store = new Store(exists: false);

        var answer = Answer(await Routes(store, "jeff@geekatyourspot.com", ragOwner: Owner).Create(new("Geek"), default));

        Assert.Single(store.Created);
        Assert.True(answer.GetProperty("ragAccess").GetBoolean());
        Assert.Equal([true], store.OperatorMarks);
    }

    [Fact]
    public async Task A_token_with_no_email_is_refused_and_nothing_is_made_or_marked()
    {
        var store = new Store(exists: false);

        foreach (var result in new[] { await Routes(store, null).Get(default), await Routes(store, null).Create(new("Mine"), default) })
        {
            var refused = Assert.IsType<ObjectResult>(result);
            Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
            Assert.Equal(DemoSignIn.NoEmail, JsonSerializer.SerializeToElement(refused.Value).GetProperty("error").GetString());
        }

        Assert.Empty(store.Created);
        Assert.Empty(store.Marked);
    }
}

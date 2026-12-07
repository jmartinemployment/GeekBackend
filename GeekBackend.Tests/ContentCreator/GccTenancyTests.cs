using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.ContentCreator;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.ContentWriterV3;
using GeekApplication.Models.ContentCreator;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace GeekBackend.Tests.ContentCreator;

/// <summary>
/// A person sees in Content Creator only what is under the clients they own, and the operator also what is under the clients with no
/// owner (Jeff, 2026-12-05). GeekAPI's half of it: who the person is and who the operator is (<see cref="RepurposingRagAccess.ViewerOf"/>),
/// the 404 in front of every route that names a client, project, create, page or version (<see cref="GccSeesAttribute"/>), the ids a body
/// carries, the client routes, and the questions sent to GeekRepository, whose one query answers them (<c>GccOwnProjectRepositoryTests</c>).
/// </summary>
public sealed class GccTenancyTests
{
    private static readonly Guid Me = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Operator = Guid.Parse("33333333-3333-3333-3333-333333333333");

    // ----- who is looking -----

    [Fact]
    public void Only_a_request_by_someone_holding_the_operator_role_names_an_operator()
    {
        var set = Sights.Rag(Operator);
        var unset = Sights.Rag(null);

        Assert.Equal(new GccViewer(Me, null), set.ViewerOf(Me));
        Assert.False(set.ViewerOf(Me).SeesOwnerless);
        Assert.Equal(new GccViewer(Operator, Operator), set.ViewerOf(Operator));
        Assert.True(set.ViewerOf(Operator).SeesOwnerless);
        Assert.Equal(new GccViewer(Operator, null), unset.ViewerOf(Operator));
        Assert.False(unset.ViewerOf(Operator).SeesOwnerless);
    }

    // ----- the 404 in front of a route -----

    [Fact]
    public async Task A_route_naming_a_thing_the_caller_does_not_see_answers_404_and_the_action_never_runs()
    {
        var theirs = Guid.NewGuid();
        var sight = Sights.Of(Me, (_, id) => id != theirs, Operator);

        var (result, ran) = await FilterAsync(sight, GccHeld.Project, "id", theirs);

        Assert.IsType<NotFoundResult>(result);
        Assert.False(ran);
        var asked = Assert.Single(sight.Tenancy.Asked);
        Assert.Equal((new GccViewer(Me, null), GccHeld.Project, theirs), asked);
    }

    [Fact]
    public async Task A_route_naming_a_thing_the_caller_sees_runs_and_is_asked_by_the_kind_and_argument_it_names()
    {
        var mine = Guid.NewGuid();
        var sight = Sights.Of(Me, (held, id) => held == GccHeld.Version && id == mine, Operator);

        var (result, ran) = await FilterAsync(sight, GccHeld.Version, "versionId", mine);

        Assert.Null(result);
        Assert.True(ran);
        Assert.Equal((new GccViewer(Me, null), GccHeld.Version, mine), Assert.Single(sight.Tenancy.Asked));
    }

    [Fact]
    public async Task No_person_is_401_and_nothing_is_asked()
    {
        var sight = Sights.Of(null, (_, _) => true, Operator);

        var (result, ran) = await FilterAsync(sight, GccHeld.Client, "id", Guid.NewGuid());

        Assert.IsType<UnauthorizedResult>(result);
        Assert.False(ran);
        Assert.Empty(sight.Tenancy.Asked);
    }

    [Fact]
    public async Task An_absent_or_empty_id_is_left_to_the_action_which_refuses_it_as_missing()
    {
        var sight = Sights.Of(Me, (_, _) => false, Operator);

        var (empty, ranEmpty) = await FilterAsync(sight, GccHeld.Client, "clientId", Guid.Empty);
        var (absent, ranAbsent) = await FilterAsync(sight, GccHeld.Client, "clientId", null);

        Assert.Null(empty);
        Assert.True(ranEmpty);
        Assert.Null(absent);
        Assert.True(ranAbsent);
        Assert.Empty(sight.Tenancy.Asked);
    }

    [Fact]
    public async Task GeekRepository_failing_to_answer_fails_the_request_and_is_never_read_as_a_yes()
    {
        var sight = Sights.Of(Me, (_, _) => throw new HttpRequestException("GeekRepository is down."), Operator);

        await Assert.ThrowsAsync<HttpRequestException>(() => FilterAsync(sight, GccHeld.Project, "id", Guid.NewGuid()));
    }

    private static readonly Type[] Controllers = [typeof(GccProjectsController), typeof(GccController)];

    private static IEnumerable<(Type Controller, MethodInfo Action, string Template)> Routes() =>
        from controller in Controllers
        from action in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        from verb in action.GetCustomAttributes<HttpMethodAttribute>()
        select (controller, action, verb.Template ?? "");

    [Fact]
    public void Every_route_whose_address_names_an_id_is_held_to_what_the_caller_sees_by_the_kind_of_thing_it_is()
    {
        var checkedRoutes = 0;
        foreach (var (controller, action, template) in Routes().Where(r => r.Template.Contains("{id", StringComparison.Ordinal)))
        {
            var expected = controller == typeof(GccProjectsController)
                ? GccHeld.Project
                : template.Split('/')[0] switch
                {
                    "creates" => GccHeld.Create,
                    "clients" => GccHeld.Client,
                    "artifacts" => GccHeld.Artifact,
                    "versions" => GccHeld.Version,
                    var other => throw new Xunit.Sdk.XunitException($"{controller.Name}.{action.Name} ({template}) names an id of \"{other}\", which no test holds."),
                };
            var sees = action.GetCustomAttributes<GccSeesAttribute>().Where(a => a.Argument == "id").ToList();
            Assert.True(sees.Count == 1, $"{controller.Name}.{action.Name} ({template}) answers for an id without asking whether the caller sees it.");
            Assert.Equal(expected, sees[0].Held);
            checkedRoutes++;
        }
        // 23 project routes and 15 of GccController's; the three lists named by a query are held below. A count that falls means a route
        // lost its address, and one that rises a route this test now holds.
        Assert.Equal(38, checkedRoutes);
    }

    [Fact]
    public void The_lists_named_by_a_query_are_held_to_it_too()
    {
        Assert.Equal((GccHeld.Client, "clientId"), Sees(typeof(GccProjectsController), nameof(GccProjectsController.ListByClient)));
        Assert.Equal((GccHeld.Client, "clientId"), Sees(typeof(GccController), nameof(GccController.ListCreates)));
        Assert.Equal((GccHeld.Artifact, "artifactId"), Sees(typeof(GccController), nameof(GccController.ListVersions)));
    }

    [Fact]
    public void Every_check_names_a_parameter_of_its_action_that_holds_an_id_so_an_absent_one_is_never_a_misspelled_one()
    {
        foreach (var (controller, action, _) in Routes())
        foreach (var sees in action.GetCustomAttributes<GccSeesAttribute>())
        {
            var parameter = action.GetParameters().SingleOrDefault(p => p.Name == sees.Argument);
            Assert.True(parameter is not null, $"{controller.Name}.{action.Name} checks \"{sees.Argument}\", which it does not take.");
            Assert.True(parameter.ParameterType == typeof(Guid) || parameter.ParameterType == typeof(Guid?),
                $"{controller.Name}.{action.Name}'s \"{sees.Argument}\" is a {parameter.ParameterType.Name}, not an id.");
        }
    }

    [Fact]
    public async Task The_attribute_makes_the_filter_it_names_with_the_kind_and_argument_it_was_given()
    {
        var theirs = Guid.NewGuid();
        var sight = Sights.Of(Me, (_, _) => false, Operator);
        var services = new ServiceCollection().AddSingleton(sight.Sight).BuildServiceProvider();

        var filter = Assert.IsType<GccSeesFilter>(new GccSeesAttribute(GccHeld.Create, "createId").CreateInstance(services));
        var (result, ran) = await RunAsync(filter, "createId", theirs);

        Assert.IsType<NotFoundResult>(result);
        Assert.False(ran);
        Assert.Equal((new GccViewer(Me, null), GccHeld.Create, theirs), Assert.Single(sight.Tenancy.Asked));
    }

    // ----- ids a body carries -----

    [Fact]
    public async Task A_create_under_a_client_or_project_the_caller_does_not_see_is_404_and_nothing_is_written()
    {
        var client = Guid.NewGuid();
        var project = Guid.NewGuid();
        var repository = new Repository();

        var unseenClient = Sights.Of(Me, (_, _) => false, Operator);
        var refused = await Gcc(repository, unseenClient).CreateCreate(new GccController.CreateCreateRequest(
            client, "blog", "invoices", null, null, null, ProjectId: project), default);
        var unseenProject = Sights.Of(Me, (held, _) => held == GccHeld.Client, Operator);
        var refusedProject = await Gcc(repository, unseenProject).CreateCreate(new GccController.CreateCreateRequest(
            client, "blog", "invoices", null, null, null, ProjectId: project), default);

        Assert.IsType<NotFoundResult>(refused.Result);
        Assert.IsType<NotFoundResult>(refusedProject.Result);
        Assert.Equal([(GccHeld.Client, client)], unseenClient.Tenancy.Asked.Select(a => (a.Held, a.Id)));
        Assert.Equal([(GccHeld.Client, client), (GccHeld.Project, project)], unseenProject.Tenancy.Asked.Select(a => (a.Held, a.Id)));
        Assert.Empty(repository.Requests);
    }

    [Fact]
    public async Task An_image_prompt_from_a_create_or_page_the_caller_does_not_see_is_404_and_nothing_is_read()
    {
        var repository = new Repository();
        var provider = Enum.GetNames<ContentGeneratorProvider>()[0];

        var fromCreate = await Gcc(repository, Sights.Of(Me, (_, _) => false, Operator)).GenerateImagePrompt(
            new GccController.ImagePromptRequest(Guid.NewGuid(), "invoices", null, null, provider), default);
        var fromPage = await Gcc(repository, Sights.Of(Me, (held, _) => held == GccHeld.Create, Operator)).GenerateImagePrompt(
            new GccController.ImagePromptRequest(Guid.NewGuid(), "invoices", null, Guid.NewGuid(), provider), default);

        Assert.IsType<NotFoundResult>(fromCreate.Result);
        Assert.IsType<NotFoundResult>(fromPage.Result);
        Assert.Empty(repository.Requests);
    }

    [Fact]
    public async Task Partner_quote_readiness_for_a_project_the_caller_does_not_see_is_404()
    {
        var project = Guid.NewGuid();
        var sight = Sights.Of(Me, (_, _) => false, Operator);

        var refused = await Gcc(new Repository(), sight).PartnerQuoteReadiness(
            new GccController.PartnerQuoteReadinessRequest(project, "invoices", null), default);

        Assert.IsType<NotFoundResult>(refused);
        Assert.Equal((GccHeld.Project, project), (Assert.Single(sight.Tenancy.Asked).Held, sight.Tenancy.Asked[0].Id));
    }

    [Fact]
    public async Task Every_clients_creates_are_cut_down_to_the_clients_the_caller_sees()
    {
        var mine = Guid.NewGuid();
        var theirs = Guid.NewGuid();
        var repository = new Repository
        {
            Creates = [Create(mine), Create(theirs), Create(mine)],
        };
        var sight = Sights.Of(Me, (held, id) => held == GccHeld.Client && id == mine, Operator);

        var listed = await Gcc(repository, sight).ListCreates(null, default);

        var creates = Assert.IsAssignableFrom<IReadOnlyList<GccCreateDto>>(Assert.IsType<OkObjectResult>(listed.Result).Value);
        Assert.Equal(2, creates.Count);
        Assert.All(creates, c => Assert.Equal(mine, c.ClientId));
        // Asked once per client, never once per create.
        Assert.Equal(2, sight.Tenancy.Asked.Count);
    }

    // ----- the client routes -----

    [Fact]
    public async Task The_client_list_and_lookup_ask_for_the_callers_own_with_the_operator_named()
    {
        var repository = new Repository { Clients = [Client("Acme")] };
        // The caller holds the operator role, so the questions name them as the operator.
        var controller = Gcc(repository, Sights.Of(Me, (_, _) => true, Me));

        Assert.IsType<OkObjectResult>(await controller.GetClients(null, default));
        Assert.IsType<OkObjectResult>(await controller.GetClients("Acme", default));

        Assert.Equal(
            [
                $"/repo/content-creator/clients/all?viewer={Me:D}&operator={Me:D}",
                $"/repo/content-creator/clients?name=Acme&viewer={Me:D}&operator={Me:D}",
            ],
            repository.Requests.Select(r => r.PathAndQuery));
    }

    [Fact]
    public async Task With_no_operator_set_the_question_names_none_and_no_person_is_401()
    {
        var repository = new Repository { Clients = [] };

        Assert.IsType<NotFoundResult>(await Gcc(repository, Sights.Of(Me, (_, _) => true, null)).GetClients("Acme", default));
        Assert.IsType<UnauthorizedResult>(await Gcc(repository, Sights.Of(null, (_, _) => true, Operator)).GetClients(null, default));

        Assert.Equal([$"/repo/content-creator/clients?name=Acme&viewer={Me:D}"], repository.Requests.Select(r => r.PathAndQuery));
    }

    [Fact]
    public async Task Two_clients_of_one_name_are_said_rather_than_one_picked()
    {
        var repository = new Repository { Clients = [Client("Acme"), Client("acme")] };

        var answer = await Gcc(repository, Sights.Of(Me, (_, _) => true, Operator)).GetClients("Acme", default);

        Assert.Contains("2 clients named \"Acme\"", Assert.IsType<string>(Assert.IsType<ConflictObjectResult>(answer).Value), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/json")]
    public async Task A_name_the_caller_already_has_is_409_in_GeekRepositorys_words_and_the_new_client_is_made_as_the_caller(string said)
    {
        var refusal = "You already have a client named \"Acme\". Nothing was saved: give this one another name.";
        var repository = new Repository { ClientWrite = (HttpStatusCode.Conflict, said == "text/plain" ? refusal : JsonSerializer.Serialize(refusal), said) };

        var answer = await Gcc(repository, Sights.Of(Me, (_, _) => true, Me)).CreateClient(ClientCommand("Acme"), default);

        Assert.Equal(refusal, Assert.IsType<ConflictObjectResult>(answer.Result).Value);
        Assert.Equal($"/repo/content-creator/clients?viewer={Me:D}&operator={Me:D}", Assert.Single(repository.Requests).PathAndQuery);
    }

    [Fact]
    public async Task A_409_that_says_nothing_is_an_error_not_an_empty_refusal()
    {
        var repository = new Repository { ClientWrite = (HttpStatusCode.Conflict, "", "text/plain") };

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Gcc(repository, Sights.Of(Me, (_, _) => true, Operator)).CreateClient(ClientCommand("Acme"), default));
    }

    // ----- asking GeekRepository -----

    [Theory]
    [InlineData(HttpStatusCode.NoContent, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task GeekRepositorys_204_is_yes_and_404_is_no(HttpStatusCode status, bool sees)
    {
        var id = Guid.NewGuid();
        var handler = new Answering(status);
        var tenancy = new HttpGccTenancy(new HttpClient(handler) { BaseAddress = new Uri("http://repo.test/") });

        Assert.Equal(sees, await tenancy.SeesAsync(new GccViewer(Me, Operator), GccHeld.Artifact, id));
        Assert.Equal($"/repo/content-creator/viewers/{Me:D}/sees/Artifact/{id:D}?operator={Operator:D}", Assert.Single(handler.Asked));

        Assert.Equal(sees, await tenancy.SeesAsync(new GccViewer(Me, null), GccHeld.Artifact, id));
        Assert.Equal($"/repo/content-creator/viewers/{Me:D}/sees/Artifact/{id:D}", handler.Asked[1]);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Any_other_answer_from_GeekRepository_throws_and_is_never_read_as_yes_or_no(HttpStatusCode status)
    {
        var tenancy = new HttpGccTenancy(new HttpClient(new Answering(status)) { BaseAddress = new Uri("http://repo.test/") });

        await Assert.ThrowsAsync<HttpRequestException>(() => tenancy.SeesAsync(new GccViewer(Me, Operator), GccHeld.Project, Guid.NewGuid()));
    }

    [Fact]
    public async Task Geek_Social_v2s_project_reads_name_the_person_and_the_operator()
    {
        var id = Guid.NewGuid();
        var handler = new Answering(HttpStatusCode.NotFound);
        var own = new HttpGccOwnProjectRepository(new HttpClient(handler) { BaseAddress = new Uri("http://repo.test/") });

        Assert.Null(await own.GetAsync(id, new GccViewer(Me, Operator)));
        Assert.Null(await own.GetAsync(id, new GccViewer(Me, null)));

        Assert.Equal(
            [$"/repo/content-creator/own-projects/{Me:D}/{id:D}?operator={Operator:D}", $"/repo/content-creator/own-projects/{Me:D}/{id:D}"],
            handler.Asked);
    }

    // ----- building it -----

    private static (GccHeld, string) Sees(Type controller, string action)
    {
        var sees = Assert.Single(controller.GetMethod(action)!.GetCustomAttributes<GccSeesAttribute>());
        return (sees.Held, sees.Argument);
    }

    private static Task<(IActionResult? Result, bool Ran)> FilterAsync(Sights.Watched sight, GccHeld held, string argument, Guid? id) =>
        RunAsync(new GccSeesFilter(held, argument, sight.Sight), argument, id);

    private static async Task<(IActionResult? Result, bool Ran)> RunAsync(GccSeesFilter filter, string argument, Guid? id)
    {
        var action = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        var arguments = new Dictionary<string, object?>();
        if (id is { } value) arguments[argument] = value;
        var context = new ActionExecutingContext(action, [], arguments, new object());
        var ran = false;
        await filter.OnActionExecutionAsync(context, () =>
        {
            ran = true;
            return Task.FromResult(new ActionExecutedContext(action, [], new object()));
        });
        return (context.Result, ran);
    }

    private static GccController Gcc(Repository repository, Sights.Watched sight)
    {
        var repo = new HttpGccRepository(
            new HttpClient(repository) { BaseAddress = new Uri("http://repo.test/") }, NullLogger<HttpGccRepository>.Instance);
        return new GccController(
            repo, null!, null!, Options.Create(new CompanyProfileOptions()), null!, null!, null!, null!, null!, null!, sight.Person, null!,
            null!, null!, null!, sight.Sight, NullLogger<GccController>.Instance);
    }

    private static GccCreateDto Create(Guid client) =>
        new(Guid.NewGuid(), client, Me, "blog", "invoices", null, null, null, null, null, "draft", DateTime.UtcNow, DateTime.UtcNow);

    private static GccClientDto Client(string name) =>
        new(Guid.NewGuid(), name, null, "Pat", "pat@example.test", null, null, "billing@example.test", new GccClientAddress(), new GccClientAddress(),
            30, null, "USD", null, null, null, DateTime.UtcNow, DateTime.UtcNow);

    private static CreateGccClientCommand ClientCommand(string name) =>
        new(name, "Pat", "pat@example.test", "billing@example.test", 30, "USD");

    /// <summary>GeekRepository's Content Creator routes these tests reach, with every request recorded.</summary>
    private sealed class Repository : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        public List<Uri> Requests { get; } = [];
        public IReadOnlyList<GccCreateDto> Creates { get; init; } = [];
        public IReadOnlyList<GccClientDto> Clients { get; init; } = [];
        public (HttpStatusCode Status, string Body, string MediaType)? ClientWrite { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            if (uri.AbsolutePath == "/repo/content-creator/creates") return Task.FromResult(Json(Creates));
            if (uri.AbsolutePath == "/repo/content-creator/clients/all") return Task.FromResult(Json(Clients));
            if (uri.AbsolutePath == "/repo/content-creator/clients" && request.Method == HttpMethod.Get) return Task.FromResult(Json(Clients));
            if (uri.AbsolutePath == "/repo/content-creator/clients" && ClientWrite is { } written)
                return Task.FromResult(new HttpResponseMessage(written.Status)
                {
                    Content = new StringContent(written.Body, Encoding.UTF8, written.MediaType),
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotImplemented));
        }

        private static HttpResponseMessage Json(object value) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };
    }

    /// <summary>Answers every request with one status, and records what was asked.</summary>
    private sealed class Answering(HttpStatusCode status) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }
}

/// <summary>A <see cref="GccSight"/> for a test: a person (or none), an operator (or none), and a rule for what they see, every question recorded.</summary>
internal static class Sights
{
    public sealed record Watched(GccSight Sight, Person Person, Tenancy Tenancy);

    /// <summary>The token's subject, or no person when <paramref name="id"/> is null.</summary>
    public sealed class Person(Guid? id) : ICurrentUserContext
    {
        public Guid UserId => id ?? throw new UnauthorizedAccessException("User is not authenticated.");
        public bool IsAuthenticated => id is not null;
    }

    public sealed class Tenancy(Func<GccHeld, Guid, bool> sees) : IGccTenancy
    {
        public List<(GccViewer Viewer, GccHeld Held, Guid Id)> Asked { get; } = [];

        public Task<bool> SeesAsync(GccViewer viewer, GccHeld held, Guid id, CancellationToken ct = default)
        {
            Asked.Add((viewer, held, id));
            return Task.FromResult(sees(held, id));
        }
    }

    /// <summary>A request made by <paramref name="op"/> holding GeekOAuth's operator role; nobody's when null.</summary>
    public static RepurposingRagAccess Rag(Guid? op) => RagAccessKit.Of(op, isOperator: op is not null);

    public static Watched Of(Guid? person, Func<GccHeld, Guid, bool> sees, Guid? op)
    {
        var who = new Person(person);
        var tenancy = new Tenancy(sees);
        return new Watched(new GccSight(who, Rag(op), tenancy), who, tenancy);
    }
}

using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.ContentCreator;
using GeekAPI.Controllers.Social;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Social;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Social.Content;
using GeekAPI.Services.Workflow.Domain.Entities;
using GeekAPI.Services.Workflow.Providers;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using GeekBackend.Tests.ContentCreator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Repo = GeekBackend.Tests.ContentCreator.GccProjectGenerateRouteTests.Repo;
using Routes = GeekBackend.Tests.ContentCreator.GccProjectGenerateRouteTests;

namespace GeekBackend.Tests.Social;

/// <summary>
/// GeekSocial's Content screen reads and writes only the signed-in person's own projects, and a script written from it
/// is Content Creator's own Repurpose: the same gates, the same one running place, and the choices sent with it.
/// </summary>
public sealed class ContentProjectsControllerTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly Guid Tenant = Guid.Parse("99999999-9999-9999-9999-999999999999");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly ContentProjectsController.WriteVideoScriptRequest ShortTallMe =
        new("OpenAi", "short", "tall", "me", null);

    private static readonly ContentProjectsController.WritePostsRequest OnFacebook = new("OpenAi", ["facebook"]);

    // ----- whose -----

    [Fact]
    public void Every_route_needs_geeksocial_manage()
    {
        Assert.Equal(GeekSocialAuthConstants.ManagePolicy,
            typeof(ContentProjectsController).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.All(
            typeof(ContentProjectsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
            route => Assert.Null(route.GetCustomAttribute<AllowAnonymousAttribute>()));
    }

    [Fact]
    public async Task The_list_is_asked_for_as_the_signed_in_person()
    {
        var own = new Own(null) { Listed = [new GccOwnProjectDto(Guid.NewGuid(), "Ad Spend Optimization", "Ad Spend Optimization", "finished", new DateOnly(2026, 10, 29), DateTime.UtcNow)] };

        var ok = Assert.IsType<OkObjectResult>(await Controller(own, new Repo(null, null)).List(Ct));

        Assert.Equal("Ad Spend Optimization", Json(ok).GetProperty("projects")[0].GetProperty("name").GetString());
        Assert.Equal([Routes.Sub], own.AskedAs);
    }

    [Fact]
    public async Task A_person_with_no_tenant_is_refused_and_no_project_is_read()
    {
        var own = new Own(Project());
        var controller = Controller(own, new Repo(own.Project, null), hasTenant: false);

        Assert.IsType<ForbidResult>(await controller.List(Ct));
        Assert.IsType<ForbidResult>(await controller.Get(own.Project!.Id, Ct));
        Assert.IsType<ForbidResult>(await controller.WriteVideoScript(own.Project.Id, Guid.NewGuid(), ShortTallMe, Ct));
        Assert.IsType<ForbidResult>(await controller.WritePosts(own.Project.Id, Guid.NewGuid(), OnFacebook, Ct));
        Assert.Empty(own.AskedAs);
    }

    [Fact]
    public async Task Another_persons_project_is_a_404_on_every_route_and_nothing_of_it_is_read_or_started()
    {
        var project = Project();
        var page = Page(project.Id);
        var repo = new Repo(project, null) { Page = page, PageBody = PageBody, Artifacts = [page] };
        var controller = Controller(new Own(null), repo);

        IActionResult[] answers =
        [
            await controller.Get(project.Id, Ct),
            await controller.Research(project.Id, Ct),
            await controller.Page(project.Id, page.Id, Ct),
            await controller.Target(project.Id, page.Id, Ct),
            await controller.WriteVideoScript(project.Id, page.Id, ShortTallMe, Ct),
            await controller.WritePosts(project.Id, page.Id, OnFacebook, Ct),
            await controller.SaveVideoScript(project.Id, page.Id, new VideoScriptEdit(Guid.NewGuid(), "T", [], null), Ct),
        ];

        Assert.All(answers, answer =>
        {
            Assert.Equal(404, Assert.IsType<ObjectResult>(answer).StatusCode);
            Assert.Equal("not_found", Json(answer).GetProperty("code").GetString());
        });
        Assert.Empty(repo.Starts);
    }

    [Fact]
    public void The_app_can_build_the_controller_from_what_it_registers()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.AddSignalRCore();
        services.AddHttpClient("GeekRepository", c => c.BaseAddress = new Uri("http://geek-repository.test/"));
        services.AddHttpClient<IGeekCrawlerRagClient, HttpGeekCrawlerRagClient>();
        // The Content Creator's, as Program.cs and AddGeekCrawler register them.
        services.AddScoped(sp => new HttpGeekCrawlerRepository(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"), sp.GetRequiredService<ILogger<HttpGeekCrawlerRepository>>()));
        services.AddScoped<IGccCrawlPageReader>(sp => sp.GetRequiredService<HttpGeekCrawlerRepository>());
        services.AddScoped(sp => new HttpGccRepository(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"), sp.GetRequiredService<ILogger<HttpGccRepository>>()));
        // Who sees what in Content Creator, as Program.cs and AddMultiAgent register it: the person, the operator, and GeekRepository's answer.
        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentUserContext, CurrentUserContext>();
        services.AddSingleton(sp => new RepurposingRagAccess(sp.GetRequiredService<IHttpContextAccessor>()));
        services.AddScoped<IGccTenancy>(sp => new HttpGccTenancy(sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository")));
        services.AddScoped<GccSight>();
        services.AddScoped<GccProjectSiteStructureReader>();
        services.AddScoped<GccMustMentionBlockBuilder>();
        services.AddScoped<GccDeclaredUrlValidator>();
        services.AddScoped<GccPublishedAddresses>();
        services.AddSingleton<GccGenerateNotifier>();
        services.AddSingleton<GccGenerateJobRunner>();
        services.AddSingleton<GccJobStore>();
        services.AddSingleton<LlmConcurrencyGate>(new LlmConcurrencyGate(1));
        services.AddSocialPersistence();
        services.AddSocialIntake();
        services.AddSocialAgents();
        services.AddSocialSending();
        services.AddSocialContent();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();

        Assert.NotNull(ActivatorUtilities.CreateInstance<ContentProjectsController>(scope.ServiceProvider));
    }

    // ----- what there is -----

    [Fact]
    public async Task A_project_is_its_brief_and_the_pages_something_can_be_written_from()
    {
        var project = Project();
        var pillar = Page(project.Id);
        var tool = Page(project.Id) with { Type = "tool", Name = "Cometly" };
        var blog = Page(project.Id) with { Type = "blog" };
        var social = Page(project.Id) with { Type = "social", ParentArtifactId = pillar.Id };
        var deck = Page(project.Id) with { Type = "linkedin-document" };
        var repo = new Repo(project, null) { Artifacts = [tool, social, deck, blog, pillar] };

        var body = Json(await Controller(new Own(project), repo).Get(project.Id, Ct));

        Assert.Equal(["pillar", "blog", "tool"], body.GetProperty("pages").EnumerateArray().Select(p => p.GetProperty("type").GetString()));
        Assert.Equal(JsonValueKind.Object, body.GetProperty("brief").ValueKind);
        Assert.Equal(project.Topic, body.GetProperty("topic").GetString());
        Assert.Equal("cometly.test", body.GetProperty("pages")[2].GetProperty("productHost").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("pages")[0].GetProperty("productHost").ValueKind);
        Assert.False(body.TryGetProperty("clientId", out _));
        Assert.False(body.TryGetProperty("budget", out _));
    }

    [Fact]
    public async Task The_research_names_each_crawl_with_why_it_cannot_be_written_from()
    {
        var project = Project();
        var empty = project.PartnerUrls[0];
        var controller = Controller(new Own(project), new Repo(project, null), Routes.Index(project, empty));

        var crawls = Json(await controller.Research(project.Id, Ct)).GetProperty("crawls").EnumerateArray().ToList();

        Assert.Equal(1 + project.PartnerUrls.Count + project.CompetitorUrls.Count, crawls.Count);
        Assert.Equal("site", crawls[0].GetProperty("kind").GetString());
        var refused = Assert.Single(crawls, crawl => !crawl.GetProperty("usable").GetBoolean());
        Assert.Equal(empty, refused.GetProperty("url").GetString());
        Assert.NotEqual(string.Empty, refused.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_page_with_no_script_and_no_run_says_neither()
    {
        var project = Project();
        var page = Page(project.Id);
        var body = Json(await Controller(new Own(project), new Repo(project, null) { Artifacts = [page] }).Page(project.Id, page.Id, Ct));

        Assert.Equal(JsonValueKind.Null, body.GetProperty("script").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("run").ValueKind);
    }

    [Fact]
    public async Task A_page_shows_its_script_as_a_document_and_a_run_that_failed_says_why()
    {
        var project = Project();
        var page = Page(project.Id);
        var script = Script(project.Id, page.Id);
        var failed = Routes.Job(project.Id) with { RequestedTypes = ["video-script"], Status = "failed", Error = "Refused: a figure.", SourcePageId = page.Id };
        var repo = new Repo(project, null) { Artifacts = [page, script], Page = script, PageBody = ScriptBody, LatestRepurpose = failed };

        var body = Json(await Controller(new Own(project), repo).Page(project.Id, page.Id, Ct));

        Assert.Equal("Which ad worked?", body.GetProperty("script").GetProperty("body").GetProperty("title").GetString());
        Assert.Equal("failed", body.GetProperty("run").GetProperty("status").GetString());
        Assert.Equal("Refused: a figure.", body.GetProperty("run").GetProperty("error").GetString());
        Assert.False(body.GetProperty("run").TryGetProperty("ownerUserId", out _));
        Assert.False(body.GetProperty("run").TryGetProperty("createId", out _));
    }

    [Fact]
    public async Task A_run_that_wrote_something_else_from_the_page_is_not_this_scripts_run()
    {
        var project = Project();
        var page = Page(project.Id);
        var social = Routes.Job(project.Id) with { RequestedTypes = ["social"], SourcePageId = page.Id };
        var repo = new Repo(project, null) { Artifacts = [page], LatestRepurpose = social };

        Assert.Equal(JsonValueKind.Null, Json(await Controller(new Own(project), repo).Page(project.Id, page.Id, Ct)).GetProperty("run").ValueKind);
    }

    [Fact]
    public async Task A_page_shows_the_newest_post_for_each_network_and_the_run_that_wrote_them()
    {
        var project = Project();
        var page = Page(project.Id);
        var older = Page(project.Id) with { Type = "facebook", ParentArtifactId = page.Id, LatestVersionAtUtc = DateTime.UtcNow.AddDays(-2) };
        var newer = older with { Id = Guid.NewGuid(), LatestVersionAtUtc = DateTime.UtcNow };
        var elsewhere = older with { Id = Guid.NewGuid(), Type = "linkedin", ParentArtifactId = Guid.NewGuid() };
        var run = Routes.Job(project.Id) with { RequestedTypes = ["facebook"], Status = "failed", Error = "Refused: a figure.", SourcePageId = page.Id };
        var repo = new Repo(project, null)
        {
            Artifacts = [page, older, newer, elsewhere], Page = newer, PageBody = """{"text":"Which ad worked?"}""", LatestRepurpose = run,
        };

        var body = Json(await Controller(new Own(project), repo).Page(project.Id, page.Id, Ct));

        var post = Assert.Single(body.GetProperty("posts").EnumerateArray());
        Assert.Equal("facebook", post.GetProperty("network").GetString());
        Assert.Equal("Which ad worked?", post.GetProperty("body").GetProperty("text").GetString());
        Assert.Equal("Refused: a figure.", body.GetProperty("postsRun").GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("run").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("script").ValueKind);
    }

    [Fact]
    public async Task A_page_that_is_not_on_the_project_or_is_a_piece_under_one_is_a_404()
    {
        var project = Project();
        var page = Page(project.Id);
        var piece = Page(project.Id) with { ParentArtifactId = page.Id };
        var controller = Controller(new Own(project), new Repo(project, null) { Artifacts = [page, piece] });

        Assert.Equal(404, Assert.IsType<ObjectResult>(await controller.Page(project.Id, Guid.NewGuid(), Ct)).StatusCode);
        Assert.Equal(404, Assert.IsType<ObjectResult>(await controller.Page(project.Id, piece.Id, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_page_the_crawl_of_the_site_does_not_hold_has_no_address_and_a_store_that_is_down_is_said()
    {
        var project = Project() with { ProjectSiteRunId = Guid.NewGuid() };
        var page = Page(project.Id);
        var repo = new Repo(project, null) { Artifacts = [page], Page = page, PageBody = PageBody };

        Assert.Equal(JsonValueKind.Null, Json(await Controller(new Own(project), repo).Target(project.Id, page.Id, Ct)).GetProperty("url").ValueKind);
        Assert.Equal(404, Assert.IsType<ObjectResult>(await Controller(new Own(project), repo).Target(Guid.NewGuid(), Guid.NewGuid(), Ct)).StatusCode);

        var down = Assert.IsType<ObjectResult>(await Controller(new Own(project) { Down = true }, repo).Target(project.Id, page.Id, Ct));
        Assert.Equal(503, down.StatusCode);
        Assert.Equal("store_unavailable", Json(down).GetProperty("code").GetString());
    }

    // ----- writing -----

    [Fact]
    public async Task Writing_starts_content_creators_own_repurpose_of_that_page()
    {
        var project = Project();
        var page = Page(project.Id);
        var repo = new Repo(project, Routes.Create(project.Id)) { Page = page, PageBody = PageBody };

        var accepted = Assert.IsType<AcceptedResult>(await Controller(new Own(project), repo).WriteVideoScript(project.Id, page.Id, ShortTallMe, Ct));

        var start = Assert.Single(repo.Starts);
        Assert.Equal(["video-script"], start.RequestedTypes);
        Assert.Equal(page.Id, start.SourcePageId);
        Assert.Equal(Guid.Parse(Routes.Sub), start.OwnerUserId);
        Assert.Equal(start.Id, JsonSerializer.SerializeToElement(accepted.Value, Web).GetProperty("jobId").GetGuid());
        await repo.Failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(null, "tall", "me", "length")]
    [InlineData("medium", "tall", "me", "length")]
    [InlineData("0", "tall", "me", "length")]
    [InlineData("short", "", "me", "shape")]
    [InlineData("short", "tall", "someone", "on camera")]
    public async Task A_choice_left_out_or_unknown_is_refused_and_nothing_starts(string? length, string? shape, string? camera, string named)
    {
        var project = Project();
        var page = Page(project.Id);
        var repo = new Repo(project, null) { Page = page, PageBody = PageBody };

        var refused = await Controller(new Own(project), repo)
            .WriteVideoScript(project.Id, page.Id, new("OpenAi", length, shape, camera, null), Ct);

        Assert.Equal(400, Assert.IsType<ObjectResult>(refused).StatusCode);
        Assert.Contains(named, Json(refused).GetProperty("error").GetString());
        Assert.Empty(repo.Starts);
    }

    [Fact]
    public async Task Writing_posts_starts_content_creators_own_repurpose_for_just_the_networks_asked_for()
    {
        var project = Project();
        var page = Page(project.Id);
        var repo = new Repo(project, Routes.Create(project.Id)) { Page = page, PageBody = PageBody };

        var accepted = Assert.IsType<AcceptedResult>(await Controller(new Own(project), repo)
            .WritePosts(project.Id, page.Id, new("OpenAi", ["linkedin", "facebook", "facebook"]), Ct));

        var start = Assert.Single(repo.Starts);
        Assert.Equal(["facebook", "linkedin"], start.RequestedTypes.Order());
        Assert.Equal(page.Id, start.SourcePageId);
        Assert.Equal(start.Id, JsonSerializer.SerializeToElement(accepted.Value, Web).GetProperty("jobId").GetGuid());
        await repo.Failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("pillar")]
    [InlineData("email")]
    [InlineData("youtube")]
    [InlineData("Facebook")]
    public async Task A_network_no_post_is_written_for_is_refused_and_nothing_starts(string? network)
    {
        var project = Project();
        var page = Page(project.Id);
        var repo = new Repo(project, null) { Page = page, PageBody = PageBody };

        var refused = await Controller(new Own(project), repo)
            .WritePosts(project.Id, page.Id, new("OpenAi", network is null ? null : [network]), Ct);

        Assert.Equal(400, Assert.IsType<ObjectResult>(refused).StatusCode);
        Assert.Empty(repo.Starts);
    }

    [Fact]
    public async Task Nothing_is_sent_to_the_ai_provider_before_the_ai_terms_are_accepted()
    {
        var project = Project();
        var page = Page(project.Id);
        var repo = new Repo(project, null) { Page = page, PageBody = PageBody };

        var refused = await Controller(new Own(project), repo, acceptedAiTerms: false).WriteVideoScript(project.Id, page.Id, ShortTallMe, Ct);
        var refusedPosts = await Controller(new Own(project), repo, acceptedAiTerms: false).WritePosts(project.Id, page.Id, OnFacebook, Ct);

        Assert.Equal(403, Assert.IsType<ObjectResult>(refused).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(refusedPosts).StatusCode);
        Assert.Empty(repo.Starts);
    }

    [Fact]
    public async Task Content_creators_gates_hold_and_their_own_words_reach_the_screen()
    {
        var project = Project();
        var page = Page(project.Id);
        var repo = new Repo(project, null) { Page = page, PageBody = PageBody };

        var refused = await Controller(new Own(project), repo, Routes.Index(project, project.SiteUrl!))
            .WriteVideoScript(project.Id, page.Id, ShortTallMe, Ct);

        Assert.Equal(409, Assert.IsType<ObjectResult>(refused).StatusCode);
        Assert.Equal("conflict", Json(refused).GetProperty("code").GetString());
        Assert.StartsWith("Nothing was started", Json(refused).GetProperty("error").GetString());
        Assert.Empty(repo.Starts);
    }

    // ----- saving a person's own changes -----

    [Fact]
    public async Task A_persons_changes_are_saved_as_a_new_version_over_the_one_they_were_looking_at()
    {
        var project = Project();
        var page = Page(project.Id);
        var script = Script(project.Id, page.Id);
        var store = new ScriptStore([page, script], script, ScriptBody);

        var answer = await Controller(new Own(project), store).SaveVideoScript(
            project.Id, page.Id,
            new VideoScriptEdit(store.VersionId, " A new title ", [new("Words I changed.", "On screen", "Me", "The page"), new("And one of mine.", "", "", "You")], "Mine"), Ct);

        var saved = JsonDocument.Parse(Assert.Single(store.Created).BodyDocumentJson).RootElement;
        Assert.Equal("A new title", saved.GetProperty("title").GetString());
        Assert.Equal("Words I changed.", saved.GetProperty("hook").GetString());
        Assert.Equal(7, saved.GetProperty("words").GetInt32());
        Assert.Equal(1, saved.GetProperty("scenes")[1].GetProperty("startSeconds").GetInt32());
        // What a person cannot change is as it was.
        Assert.Equal("https://geekatyourspot.com/tools/cometly", saved.GetProperty("target").GetProperty("url").GetString());
        Assert.Equal("kept", saved.GetProperty("imagePrompt").GetString());
        Assert.Equal("{\"by\":\"model\"}", store.Created[0].MetadataJson);
        Assert.Equal("A new title", Json(answer).GetProperty("body").GetProperty("title").GetString());
    }

    [Fact]
    public async Task A_save_over_a_newer_script_is_refused()
    {
        var project = Project();
        var page = Page(project.Id);
        var script = Script(project.Id, page.Id);
        var store = new ScriptStore([page, script], script, ScriptBody);

        var refused = await Controller(new Own(project), store).SaveVideoScript(
            project.Id, page.Id, new VideoScriptEdit(Guid.NewGuid(), "T", [new("Say.", "", "", "The page")], null), Ct);

        Assert.Equal(409, Assert.IsType<ObjectResult>(refused).StatusCode);
        Assert.Empty(store.Created);
    }

    [Theory]
    [InlineData("", "Say.", "The page", "title")]
    [InlineData("Title", " ", "The page", "says nothing")]
    [InlineData("Title", "Say.", "cometly.com", "not written from")]
    [InlineData("Title", "Say.", null, "not written from")]
    public async Task A_script_that_cannot_be_saved_says_why(string title, string say, string? from, string why)
    {
        var project = Project();
        var page = Page(project.Id);
        var script = Script(project.Id, page.Id);
        var store = new ScriptStore([page, script], script, ScriptBody);

        var refused = await Controller(new Own(project), store).SaveVideoScript(
            project.Id, page.Id, new VideoScriptEdit(store.VersionId, title, [new(say, "", "", from)], null), Ct);

        Assert.Equal(400, Assert.IsType<ObjectResult>(refused).StatusCode);
        Assert.Contains(why, Json(refused).GetProperty("error").GetString());
        Assert.Empty(store.Created);
    }

    // ----- the Brief -----

    [Fact]
    public async Task A_brief_save_changes_only_the_fields_sent_and_goes_through_content_creators_own_save()
    {
        var project = Project() with { BriefJson = SavedBrief, Version = 4 };
        var store = new ScriptStore([], Page(project.Id), ScriptBody) { Project = project };

        var answer = await Controller(new Own(project), store).SaveBrief(
            project.Id,
            new ProjectBriefEdit(4, new Dictionary<string, string?> { ["angle"] = "comparative", ["coreProblem"] = " Ads nobody calls from. " }), Ct);

        var saved = Assert.Single(store.Briefs);
        Assert.Equal(4, saved.ExpectedVersion);
        Assert.Equal(Routes.Sub, saved.ActorUserId);
        Assert.Null(saved.Topic);
        var brief = JsonDocument.Parse(saved.BriefJson!).RootElement;
        Assert.Equal("comparative", brief.GetProperty("angle").GetString());
        Assert.Equal("Ads nobody calls from.", brief.GetProperty("nicheFraming").GetProperty("coreProblem").GetString());
        // Everything GeekSocial does not show is as Content Creator saved it.
        Assert.Equal("in_market", brief.GetProperty("audienceSegment").GetString());
        Assert.Equal("Why?", brief.GetProperty("paaQuestions")[0].GetProperty("question").GetString());
        Assert.Equal("Cometly's hook", brief.GetProperty("nicheFraming").GetProperty("perTool").GetProperty("cometly.com").GetProperty("automationToPitch").GetString());
        Assert.Equal(5, Json(answer).GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task A_brief_save_over_a_newer_one_is_refused()
    {
        var project = Project() with { BriefJson = SavedBrief };
        var store = new ScriptStore([], Page(project.Id), ScriptBody) { Project = project, BriefAnswer = HttpStatusCode.Conflict };

        var refused = await Controller(new Own(project), store).SaveBrief(
            project.Id, new ProjectBriefEdit(1, new Dictionary<string, string?> { ["angle"] = "comparative" }), Ct);

        Assert.Equal(409, Assert.IsType<ObjectResult>(refused).StatusCode);
        Assert.Equal("conflict", Json(refused).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(SavedBrief, "angle", "sideways", "not one of the choices")]
    [InlineData(SavedBrief, "lengthBand", "long", "no field called lengthBand")]
    [InlineData(SavedBrief, "nicheFraming", "{}", "no field called nicheFraming")]
    [InlineData(null, "angle", "comparative", "no saved Brief yet")]
    [InlineData("[]", "angle", "comparative", "could not be read")]
    public void A_brief_that_cannot_be_saved_says_why(string? saved, string field, string value, string why)
    {
        var (brief, refusal) = ProjectBriefEdits.Apply(saved, new Dictionary<string, string?> { [field] = value });

        Assert.Null(brief);
        Assert.Contains(why, refusal);
    }

    [Fact]
    public void A_choice_can_be_cleared_and_the_older_name_of_a_field_does_not_survive_a_change_to_it()
    {
        var (brief, _) = ProjectBriefEdits.Apply(
            """{"intent":"local","audienceDetail":"Old notes","audienceExclude":"Agencies","secondaryIntent":"local"}""",
            new Dictionary<string, string?> { ["primaryIntent"] = "informational", ["secondaryIntent"] = "", ["audienceNotes"] = "New notes" });

        Assert.Equal("""{"secondaryIntent":"","primaryIntent":"informational","audienceNotes":"New notes"}""", brief);
        Assert.Contains("Nothing was changed", ProjectBriefEdits.Apply("{}", new Dictionary<string, string?>()).Refusal);
    }

    // ----- the live update -----

    [Fact]
    public async Task The_screen_is_told_once_when_the_run_ends_and_only_its_tenant()
    {
        var jobs = new GccJobStore();
        var realtime = new FakeRealtime();
        var job = jobs.Create("generate", Guid.NewGuid(), Routes.Sub);
        var (project, page) = (Guid.NewGuid(), Guid.NewGuid());

        var watching = new ContentRunWatch(jobs, realtime, TimeProvider.System, NullLogger<ContentRunWatch>.Instance)
            .WatchAsync(Tenant, project, page, job.Id);
        Assert.Empty(realtime.Sent);
        jobs.Fail(job.Id, "why");
        await watching.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([("contentChanged", page, project, string.Empty)], realtime.Sent);
        Assert.Equal([Tenant], realtime.Tenants);
    }

    [Fact]
    public async Task A_wait_for_a_run_that_has_already_ended_or_is_not_here_ends_at_once()
    {
        var jobs = new GccJobStore();
        var ended = jobs.Create("generate", Guid.NewGuid(), Routes.Sub);
        jobs.Complete(ended.Id, new { });

        await jobs.WhenEndedAsync(ended.Id).WaitAsync(TimeSpan.FromSeconds(10));
        await jobs.WhenEndedAsync(Guid.NewGuid()).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Every_wait_for_one_run_ends_with_it_and_another_runs_does_not()
    {
        var jobs = new GccJobStore();
        var job = jobs.Create("generate", Guid.NewGuid(), Routes.Sub);
        var other = jobs.Create("generate", Guid.NewGuid(), Routes.Sub);
        var (first, second, still) = (jobs.WhenEndedAsync(job.Id), jobs.WhenEndedAsync(job.Id), jobs.WhenEndedAsync(other.Id));
        Assert.False(first.IsCompleted);

        jobs.Complete(job.Id, new { });

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(still.IsCompleted);
    }

    // ----- helpers -----

    private static JsonElement Json(IActionResult answer) =>
        JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<ObjectResult>(answer).Value, Web);

    private static GccProjectDto Project() => Routes.Project(Routes.CompleteBrief, briefVersion: 3) with
    {
        PartnerUrls = ["https://cometly.test", "https://wask.test"],
        CompetitorUrls = ["https://madgicx.test"],
    };

    private static GccArtifactDto Page(Guid projectId) =>
        new(Guid.NewGuid(), Guid.NewGuid(), projectId, null, "pillar", "Ad Spend Optimization", "draft",
            DateTime.UtcNow, DateTime.UtcNow, 1, DateTime.UtcNow);

    private static GccArtifactDto Script(Guid projectId, Guid pageId) =>
        Page(projectId) with { Type = "video-script", ParentArtifactId = pageId };

    private static readonly string PageBody = JsonSerializer.Serialize(
        new
        {
            title = "Ad spend",
            body = new ContentDocument(
                new Section("p", "", [new TextParagraph([new Run("An ad brings a call or it does not.")])], null, []), []),
        },
        GccDocumentJson.Options);

    private const string ScriptBody = """
        {"title":"Which ad worked?","hook":"Which of your ads brought a customer?","length":"short","shape":"tall","onCamera":"me",
         "scenes":[{"startSeconds":0,"say":"Which of your ads brought a customer?","onScreen":"Which ad?","show":"Me","from":"The page"},
                   {"startSeconds":3,"say":"The page is below.","onScreen":"geekatyourspot.com","show":"Card","from":"Target"}],
         "caption":"Read it.","target":{"name":"Cometly, tool page","url":"https://geekatyourspot.com/tools/cometly"},
         "words":11,"seconds":5,"warnings":[],"imagePrompt":"kept"}
        """;

    private const string SavedBrief = """
        {"audienceSegment":"in_market","angle":"problem_solution","paaQuestions":[{"question":"Why?","answer":"Because."}],
         "nicheFraming":{"coreProblem":"Old","automationToPitch":"Old pitch","perTool":{"cometly.com":{"automationToPitch":"Cometly's hook"}}}}
        """;

    private static ContentProjectsController Controller(
        Own own, HttpMessageHandler repo, GccDeclaredUrlValidator? index = null, bool hasTenant = true, bool acceptedAiTerms = true)
    {
        var http = new HttpGccRepository(
            new HttpClient(repo) { BaseAddress = new Uri("http://repo.test/") }, NullLogger<HttpGccRepository>.Instance);
        var tenant = new SocialTenant
        {
            Id = Tenant, OwnerUserId = Guid.Parse(Routes.Sub), Name = "Geek", AiConsentAcceptedAt = acceptedAiTerms ? DateTime.UtcNow : null,
        };
        var social = new FakeSocialStore
        {
            OnGetTenantByOwner = owner => hasTenant && owner == tenant.OwnerUserId
                ? Result<SocialTenant>.Success(tenant)
                : Result<SocialTenant>.Failure("No tenant.", SocialFailureCodes.NotFound),
            OnGetTenant = _ => Result<SocialTenant>.Success(tenant),
        };
        var jobs = new GccJobStore();
        var project = own.Project;
        index ??= project is null ? null! : Routes.Index(project);
        var rag = RagAccessKit.Nobody();
        return new ContentProjectsController(
            own, rag, http, index,
            new ContentPageAddress(
                own, http,
                new GccPublishedAddresses(new GccCompetitorAnalysisResolverTests.FakePages([]), Options.Create(new CompanyProfileOptions())),
                new MemoryCache(new MemoryCacheOptions()), ProjectCrawlOnly.Instance),
            jobs,
            repo is Repo routes
                ? Routes.Controller(routes, index)
                : new GccProjectsController(http, null!, null!, null!, null!, NullLogger<GccProjectsController>.Instance),
            new ContentRunWatch(jobs, new FakeRealtime(), TimeProvider.System, NullLogger<ContentRunWatch>.Instance),
            social)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Routes.Sub)], "test")),
                },
            },
        };
    }

    /// <summary>The person's own projects: the one given, and no other.</summary>
    private sealed class Own(GccProjectDto? project) : IGccOwnProjectRepository
    {
        public GccProjectDto? Project => project;
        public IReadOnlyList<GccOwnProjectDto> Listed { get; init; } = [];
        public List<string> AskedAs { get; } = [];
        public bool Down { get; init; }

        public Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(GccViewer viewer, CancellationToken ct = default)
        {
            AskedAs.Add(viewer.UserId.ToString("D"));
            return Task.FromResult(Listed);
        }

        public Task<GccProjectDto?> GetAsync(Guid projectId, GccViewer viewer, CancellationToken ct = default)
        {
            if (Down) throw new HttpRequestException("down");
            AskedAs.Add(viewer.UserId.ToString("D"));
            return Task.FromResult(project?.Id == projectId ? project : null);
        }
    }

    /// <summary>GeekRepository with one script saved under a page, recording what is saved over it.</summary>
    private sealed class ScriptStore(IReadOnlyList<GccArtifactDto> artifacts, GccArtifactDto script, string body) : HttpMessageHandler
    {
        public Guid VersionId { get; } = Guid.NewGuid();
        public List<CreateGccArtifactVersionCommand> Created { get; } = [];
        public List<SaveGccProjectBriefCommand> Briefs { get; } = [];
        public GccProjectDto? Project { get; init; }
        public HttpStatusCode BriefAnswer { get; init; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/artifacts")) return Answer(artifacts);
            if (request.Method == HttpMethod.Get && path == "/repo/content-creator/versions")
                return Answer(new[] { new GccArtifactVersionDto(VersionId, script.Id, 1, body, "{\"by\":\"model\"}", 1, DateTime.UtcNow) });
            if (request.Method == HttpMethod.Post && path == "/repo/content-creator/versions")
            {
                var command = JsonSerializer.Deserialize<CreateGccArtifactVersionCommand>(await request.Content!.ReadAsStringAsync(ct), Web)!;
                Created.Add(command);
                return Answer(new GccArtifactVersionDto(Guid.NewGuid(), command.ArtifactId, 2, command.BodyDocumentJson, command.MetadataJson, 2, DateTime.UtcNow));
            }

            if (request.Method == HttpMethod.Patch && path.EndsWith("/brief"))
            {
                var command = JsonSerializer.Deserialize<SaveGccProjectBriefCommand>(await request.Content!.ReadAsStringAsync(ct), Web)!;
                Briefs.Add(command);
                return BriefAnswer == HttpStatusCode.OK
                    ? Answer(GccProjectBriefSaveResult.Saved(
                        Project! with { BriefJson = command.BriefJson, Version = command.ExpectedVersion + 1 },
                        new GccProjectRevisionDto(Guid.NewGuid(), command.ProjectId, "manual", command.BriefJson, command.Topic, command.ActorUserId, DateTime.UtcNow)))
                    : new HttpResponseMessage(BriefAnswer);
            }

            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        }

        private static HttpResponseMessage Answer(object value) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };
    }
}

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using GeekAPI.Controllers.ContentCreator.MultiAgent;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Social.Content;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using SocialFailureCodes = GeekApplication.Models.Social.SocialFailureCodes;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// GET api/geek-content-creator/rag-projects/{id}/pages, which New run's "Short pieces link to" and "Page to start from" read: each of the
/// project's long-form pages with the address a run's start would find for it (<see cref="IContentPageAddress"/>, asked once per page as
/// the start asks it), or, when the crawl of the site holds no one page that is it, no address and the start's own refusal beside it. A
/// lookup that fails fails the whole answer with its own error and code: no page is answered without its address, and none is skipped.
/// </summary>
public sealed class RagProjectPagesTests
{
    private static readonly Guid Owner = Guid.Parse("11111111-0000-0000-0000-0000000000a1");
    private static readonly Guid WorkspaceId = Guid.Parse("aaaaaaaa-0000-0000-0000-0000000000a2");
    private static readonly Guid Project = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000a3");
    private static readonly Guid Pillar = Guid.Parse("cccccccc-0000-0000-0000-0000000000a4");
    private static readonly Guid Blog = Guid.Parse("cccccccc-0000-0000-0000-0000000000a5");
    private static readonly Guid Section = Guid.Parse("cccccccc-0000-0000-0000-0000000000a6");
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private const string PillarAddress = "https://juniperledger.example/month-end-close";

    /// <summary>The signed-in person's one workspace.</summary>
    private sealed class OwnWorkspace : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(ownerUserId == Owner
                ? Result<Workspace>.Success(new Workspace(WorkspaceId, Owner, "Juniper Ledger", 1, DateTimeOffset.UnixEpoch, Demo: false))
                : Result<Workspace>.Failure("That person has no workspace yet.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>The owner's one Content Creator project; nobody owns anything else.</summary>
    private sealed class OwnProjects : IGccOwnProjectRepository
    {
        public Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(GccViewer viewer, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GccOwnProjectDto>>([]);

        public Task<GccProjectDto?> GetAsync(Guid projectId, GccViewer viewer, CancellationToken ct = default) =>
            Task.FromResult(projectId == Project && viewer.UserId == Owner
                ? new GccProjectDto(Project, Guid.NewGuid(), "Juniper Ledger", null, null, "active", "https://juniperledger.example", Guid.NewGuid(), null,
                    [], [], DateOnly.FromDateTime(DateTime.UtcNow), null, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow)
                : null);
    }

    /// <summary>Content Creator's list of the project's artifacts: a blog, a pillar, and a section of the pillar, which no run starts from.</summary>
    private sealed class Artifacts : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal($"/repo/content-creator/projects/{Project}/artifacts", request.RequestUri!.AbsolutePath);
            var written = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
            GccArtifactDto[] artifacts =
            [
                new(Blog, Guid.NewGuid(), Project, null, "blog", "Close your books in five days", "ready", written, written),
                new(Pillar, Guid.NewGuid(), Project, null, "pillar", "Month-end close for service businesses", "ready", written, written),
                new(Section, Guid.NewGuid(), Project, Pillar, "pillar", "Why day fifteen", "ready", written, written),
            ];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(artifacts, Web), Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>The address lookup, answered for each page as the test gives it, with every page it is asked for recorded in order.</summary>
    private sealed class Addresses(IReadOnlyDictionary<Guid, Result<string?>> answers, DateTimeOffset? crawledAt = null) : IContentPageAddress
    {
        public List<(string UserId, Guid ProjectId, Guid PageId)> Asked { get; } = [];

        public Task<DateTimeOffset?> CrawledAtAsync(GccViewer viewer, Guid projectId, CancellationToken ct) => Task.FromResult(crawledAt);

        public Task<Result<string?>> OfAsync(GccViewer viewer, Guid projectId, Guid pageId, CancellationToken ct)
        {
            Asked.Add((viewer.UserId.ToString(), projectId, pageId));
            return Task.FromResult(answers[pageId]);
        }
    }

    private static MultiAgentRagProjectsController Routes(Addresses addresses) =>
        new(
            new OwnWorkspace(),
            RagAccessKit.Of(Owner, isOperator: true),
            new OwnProjects(),
            new HttpGccRepository(new HttpClient(new Artifacts()) { BaseAddress = new Uri("http://geek-repository.test/") }, NullLogger<HttpGccRepository>.Instance),
            addresses)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Owner.ToString())], "test")) },
            },
        };

    private static JsonElement Pages(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web).GetProperty("pages");

    [Fact]
    public async Task Each_page_carries_the_address_a_runs_start_would_find_for_it()
    {
        var addresses = new Addresses(new Dictionary<Guid, Result<string?>>
        {
            [Blog] = Result<string?>.Success("https://juniperledger.example/blog/five-day-close"),
            [Pillar] = Result<string?>.Success(PillarAddress),
        });

        var pages = Pages(await Routes(addresses).Pages(Project, default));

        Assert.Equal([(Owner.ToString(), Project, Blog), (Owner.ToString(), Project, Pillar)], addresses.Asked);
        Assert.Equal(2, pages.GetArrayLength());
        var pillar = pages[1];
        Assert.Equal(Pillar, pillar.GetProperty("id").GetGuid());
        Assert.Equal("pillar", pillar.GetProperty("type").GetString());
        Assert.Equal("Month-end close for service businesses", pillar.GetProperty("name").GetString());
        Assert.Equal(PillarAddress, pillar.GetProperty("address").GetString());
        Assert.Equal(JsonValueKind.Null, pillar.GetProperty("noAddress").ValueKind);
        Assert.Equal("https://juniperledger.example/blog/five-day-close", pages[0].GetProperty("address").GetString());
    }

    [Fact]
    public async Task A_page_the_crawl_holds_no_one_page_for_has_no_address_and_says_why_in_the_starts_words()
    {
        var addresses = new Addresses(new Dictionary<Guid, Result<string?>>
        {
            [Blog] = Result<string?>.Success(null),
            [Pillar] = Result<string?>.Success(PillarAddress),
        });

        var pages = Pages(await Routes(addresses).Pages(Project, default));

        var blog = pages[0];
        Assert.Equal(Blog, blog.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, blog.GetProperty("address").ValueKind);
        Assert.Equal(
            "The newest crawl of your site holds no one page that is \"Close your books in five days\", so the short pieces would have nothing to link to. "
            + "Once the page is published and the site is crawled again, write the pieces again.",
            blog.GetProperty("noAddress").GetString());
        Assert.Equal(RepurposeWorkflowStarter.NoAddress("Close your books in five days"), blog.GetProperty("noAddress").GetString());
        Assert.Equal(PillarAddress, pages[1].GetProperty("address").GetString());
    }

    [Fact]
    public async Task Each_page_says_when_the_crawl_it_was_looked_for_in_was_made_and_a_missing_page_says_it_in_its_reason()
    {
        var crawled = new DateTimeOffset(2026, 12, 8, 14, 30, 0, TimeSpan.Zero);
        var addresses = new Addresses(new Dictionary<Guid, Result<string?>>
        {
            [Blog] = Result<string?>.Success(null),
            [Pillar] = Result<string?>.Success(PillarAddress),
        }, crawled);

        var pages = Pages(await Routes(addresses).Pages(Project, default));

        foreach (var page in pages.EnumerateArray()) Assert.Equal(crawled, page.GetProperty("crawledAt").GetDateTimeOffset());
        Assert.StartsWith("The newest crawl of your site (made December 8, 2026) holds no one page", pages[0].GetProperty("noAddress").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_lookup_that_fails_fails_the_whole_answer_with_its_error_and_code_and_no_page_is_answered()
    {
        const string unreadable = "Where the page is published could not be read just now (HttpRequestException). Nothing was changed.";
        var addresses = new Addresses(new Dictionary<Guid, Result<string?>>
        {
            [Blog] = Result<string?>.Failure(unreadable, SocialFailureCodes.StoreUnavailable),
            [Pillar] = Result<string?>.Success(PillarAddress),
        });

        var result = await Routes(addresses).Pages(Project, default);

        var refused = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, refused.StatusCode);
        var body = JsonSerializer.SerializeToElement(refused.Value, Web);
        Assert.Equal(unreadable, body.GetProperty("error").GetString());
        Assert.Equal(StoreFailureCodes.StoreUnavailable, body.GetProperty("code").GetString());
        Assert.False(body.TryGetProperty("pages", out _));
        // The first failure ends the answer: the pages after it are not read as if the failed one had no address.
        Assert.Equal([(Owner.ToString(), Project, Blog)], addresses.Asked);
    }

    [Fact]
    public async Task A_page_whose_lookup_is_refused_as_invalid_fails_the_answer_as_invalid_never_as_no_address()
    {
        const string unusable = "That page has no written version to read.";
        var addresses = new Addresses(new Dictionary<Guid, Result<string?>>
        {
            [Blog] = Result<string?>.Success("https://juniperledger.example/blog/five-day-close"),
            [Pillar] = Result<string?>.Failure(unusable, SocialFailureCodes.InvalidRequest),
        });

        var refused = Assert.IsType<ObjectResult>(await Routes(addresses).Pages(Project, default));

        Assert.Equal(StatusCodes.Status400BadRequest, refused.StatusCode);
        var body = JsonSerializer.SerializeToElement(refused.Value, Web);
        Assert.Equal(unusable, body.GetProperty("error").GetString());
        Assert.Equal(StoreFailureCodes.InvalidRequest, body.GetProperty("code").GetString());
    }
}

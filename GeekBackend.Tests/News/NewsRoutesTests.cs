using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using GeekAPI.Auth;
using GeekAPI.Controllers.News;
using GeekRepository.Controllers.News;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace GeekBackend.Tests.News;

/// <summary>
/// The news routes are the contract: GeekRepository declares exactly these under repo/news, GeekAPI's proxy declares the
/// same ones under api/news, and each proxy route forwards to the store route of the same name. A path typed wrongly on
/// one side would otherwise fail only when the aggregator calls it.
/// </summary>
public class NewsRoutesTests
{
    /// <summary>The contract's routes, relative to the root of each controller: verb, then template.</summary>
    private static readonly string[] Contract =
    [
        "POST feeds",
        "GET feeds/enabled",
        "POST runs",
        "POST runs/{id}/complete",
        "POST runs/{id}/fail",
        "POST runs/{id}/feeds",
        "POST articles",
        "POST articles/{id}/resolved-url",
        "POST articles/{id}/skipped",
        "POST articles/{id}/verified",
        "GET runs/{id}/verified",
        "GET verified",
        "POST deliveries",
    ];

    /// <summary>The batch queue's routes: the aggregator's queue, and the crawl machine's claim and finish.</summary>
    private static readonly string[] BatchRoutes = ["POST batches", "POST batches/claim", "POST batches/{id}/finish"];

    private static readonly string[] FeedRoutes = ["POST /repo/news/feeds", "GET /repo/news/feeds/enabled"];

    [Fact]
    public void The_store_declares_exactly_the_contract_routes_under_repo_news()
    {
        Assert.Equal("repo/news", RootOf(typeof(NewsController)));
        Assert.Equal(
            Contract.Concat(BatchRoutes).OrderBy(r => r, StringComparer.Ordinal),
            Declared(typeof(NewsController)).OrderBy(r => r, StringComparer.Ordinal));
    }

    [Fact]
    public void The_proxy_declares_exactly_the_contract_routes_under_api_news()
    {
        Assert.Equal("api/news", RootOf(typeof(NewsProxyController)));
        Assert.Equal(Contract.OrderBy(r => r, StringComparer.Ordinal), Declared(typeof(NewsProxyController)).OrderBy(r => r, StringComparer.Ordinal));
    }

    [Fact]
    public void Every_proxy_route_forwards_to_the_store_route_of_the_same_name()
    {
        var store = Declared(typeof(NewsController)).ToHashSet(StringComparer.Ordinal);
        Assert.All(Declared(typeof(NewsProxyController)), route => Assert.Contains(route, store));
    }

    [Fact]
    public void The_proxy_requires_an_api_key_and_admits_only_the_news_aggregator()
    {
        Assert.NotEmpty(typeof(NewsProxyController).GetCustomAttributes<RequireApiKeyAttribute>());
        Assert.Equal("geek-news-aggregator", NewsProxyController.Caller);
    }

    [Theory]
    [InlineData("POST", "/api/news/feeds")]
    [InlineData("GET", "/api/news/feeds/enabled")]
    [InlineData("POST", "/api/news/runs")]
    [InlineData("POST", "/api/news/runs/3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10/complete")]
    [InlineData("POST", "/api/news/articles/3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10/verified")]
    [InlineData("GET", "/api/news/verified")]
    [InlineData("POST", "/api/news/deliveries")]
    public void The_contract_paths_match_a_declared_route_under_their_verb(string verb, string path)
    {
        // Routing matches a request by verb and path, so a route declared under another verb would not match here.
        var matched = Declared(typeof(NewsProxyController))
            .Select(route => route.Split(' ', 2))
            .Any(parts => parts[0] == verb && MatchesTemplate(parts[1], path));
        Assert.True(matched, $"{verb} {path} matches no declared route");
    }

    [Fact]
    public async Task The_news_aggregator_is_forwarded_to_each_store_route_with_the_same_verb()
    {
        var recorder = new Recorder(HttpStatusCode.OK);
        var proxy = NewProxy(recorder, Caller("geek-news-aggregator"));

        await proxy.AddFeed(CancellationToken.None);
        await proxy.EnabledFeeds(CancellationToken.None);

        Assert.Equal(
            FeedRoutes,
            recorder.Calls.Select(c => $"{c.Method} {c.PathAndQuery}"));
    }

    [Fact]
    public async Task Ids_in_the_route_are_forwarded_into_the_store_route()
    {
        var id = Guid.Parse("3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10");
        var recorder = new Recorder(HttpStatusCode.NoContent);
        var proxy = NewProxy(recorder, Caller("geek-news-aggregator"));

        await proxy.CompleteRun(id, CancellationToken.None);
        await proxy.FailRun(id, CancellationToken.None);
        await proxy.RecordFeedResult(id, CancellationToken.None);
        await proxy.VerifiedForRun(id, CancellationToken.None);

        Assert.Equal(
            new[]
            {
                $"POST /repo/news/runs/{id}/complete",
                $"POST /repo/news/runs/{id}/fail",
                $"POST /repo/news/runs/{id}/feeds",
                $"GET /repo/news/runs/{id}/verified",
            },
            recorder.Calls.Select(c => $"{c.Method} {c.PathAndQuery}"));
    }

    [Fact]
    public async Task The_topic_and_since_query_is_forwarded_escaped()
    {
        var recorder = new Recorder(HttpStatusCode.OK);
        var proxy = NewProxy(recorder, Caller("geek-news-aggregator"));

        await proxy.VerifiedSince("ai & ml", "2026-12-01T00:00:00Z", CancellationToken.None);

        Assert.Equal(
            "GET /repo/news/verified?topic=ai%20%26%20ml&since=2026-12-01T00%3A00%3A00Z",
            $"{recorder.Calls.Single().Method} {recorder.Calls.Single().PathAndQuery}");
    }

    [Fact]
    public async Task A_request_body_is_passed_to_the_store_unchanged()
    {
        var body = """[{"articleId":"3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10","consumer":"geek-crawler","status":"handed_off"}]""";
        var recorder = new Recorder(HttpStatusCode.NoContent);
        var proxy = NewProxy(recorder, Caller("geek-news-aggregator"), body);

        await proxy.RecordDeliveries(CancellationToken.None);

        Assert.Equal(body, recorder.Calls.Single().Body);
        Assert.Equal("application/json", recorder.Calls.Single().ContentType);
    }

    [Theory]
    [InlineData("geek-crawler")]
    [InlineData("geek-receptionist")]
    [InlineData("")]
    public async Task Any_other_caller_is_refused_and_the_store_is_not_called(string caller)
    {
        var recorder = new Recorder(HttpStatusCode.OK);
        var context = caller.Length == 0 ? new DefaultHttpContext() : Caller(caller);
        var proxy = NewProxy(recorder, context);

        await proxy.AddFeed(CancellationToken.None);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.Empty(recorder.Calls);
    }

    private sealed record Call(HttpMethod Method, string PathAndQuery, string? Body, string? ContentType);

    private sealed class Recorder(HttpStatusCode status) : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Calls.Add(new Call(request.Method, request.RequestUri!.PathAndQuery, body, request.Content?.Headers.ContentType?.MediaType));
            return new HttpResponseMessage(status);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("http://repo.test/") };
    }

    private static NewsProxyController NewProxy(Recorder recorder, HttpContext context, string? body = null)
    {
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Request.ContentType = "application/json";
        }

        return new NewsProxyController(new Factory(recorder))
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
    }

    private static DefaultHttpContext Caller(string caller)
    {
        var context = new DefaultHttpContext();
        context.Items[ApiCallerKeys.CallerItem] = caller;
        return context;
    }

    private static string RootOf(Type controller) =>
        controller.GetCustomAttribute<RouteAttribute>()!.Template;

    /// <summary>Every declared route as "VERB template", the template relative to the controller's root and its constraints removed.</summary>
    private static IEnumerable<string> Declared(Type controller)
    {
        foreach (var method in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            foreach (var attribute in method.GetCustomAttributes<HttpMethodAttribute>())
            {
                var template = Regex.Replace(attribute.Template!, @"\{(\w+):[^}]+\}", "{$1}");
                yield return $"{attribute.HttpMethods.Single()} {template}";
            }
        }
    }

    /// <summary>Whether a relative template such as "runs/{id}/verified" matches a request path, its parameters matching any one segment.</summary>
    private static bool MatchesTemplate(string template, string path)
    {
        var relative = path.StartsWith("/api/news/", StringComparison.Ordinal) ? path["/api/news/".Length..] : path;
        var templateSegments = template.Split('/');
        var pathSegments = relative.Split('?')[0].Split('/');
        if (templateSegments.Length != pathSegments.Length) return false;
        return templateSegments.Zip(pathSegments).All(pair =>
            pair.First.StartsWith('{') ? pair.Second.Length > 0 : pair.First == pair.Second);
    }
}

using System.Net;
using GeekAPI.Services.Social.LinkedIn;
using GeekApplication.Models.Social;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Creating something on LinkedIn is one attempt. A 201 carries the new post's URN in <c>x-restli-id</c>; any answer that
/// does not prove LinkedIn refused the call is outcome_unknown and is never sent again.
/// </summary>
public class LinkedInClientTests
{
    private static readonly SocialToken Token = new("PRIVATE-LI-TOKEN");

    private static LinkedInClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new HttpClient(new ScriptedModelHandler((request, _) => respond(request))) { BaseAddress = new Uri("https://api.linkedin.com/") });

    private static HttpResponseMessage Created(string? id)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Created);
        if (id is not null) response.Headers.Add("x-restli-id", id);
        return response;
    }

    [Fact]
    public async Task A_201_with_the_URN_header_is_the_new_posts_id()
    {
        var created = await Client(_ => Created("urn:li:share:6844785523593134080")).CreateAsync("posts", "{}", Token, default);

        Assert.True(created.IsSuccess, created.Error);
        Assert.Equal("urn:li:share:6844785523593134080", created.Value);
    }

    [Fact]
    public async Task A_201_without_the_URN_header_is_outcome_unknown()
    {
        var created = await Client(_ => Created(null)).CreateAsync("posts", "{}", Token, default);

        Assert.Equal(SocialFailureCodes.OutcomeUnknown, created.ErrorCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_5xx_on_a_create_is_outcome_unknown(HttpStatusCode status)
    {
        var created = await Client(_ => ScriptedModelHandler.Json(status, "{}")).CreateAsync("posts", "{}", Token, default);

        Assert.Equal(SocialFailureCodes.OutcomeUnknown, created.ErrorCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, SocialFailureCodes.TokenInvalid)]
    [InlineData(HttpStatusCode.Forbidden, SocialFailureCodes.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests, SocialFailureCodes.RateLimited)]
    [InlineData(HttpStatusCode.UnprocessableEntity, SocialFailureCodes.PlatformRejected)]
    [InlineData(HttpStatusCode.BadRequest, SocialFailureCodes.PlatformRejected)]
    public async Task A_refusal_on_a_create_is_named_by_its_status_and_never_by_the_body(HttpStatusCode status, string code)
    {
        var created = await Client(_ => ScriptedModelHandler.Json(status, """{"message":"PRIVATE","status":0}"""))
            .CreateAsync("posts", "{}", Token, default);

        Assert.Equal(code, created.ErrorCode);
        Assert.Contains($"HTTP {(int)status}", created.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", created.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_create_sends_JSON_with_the_token_and_both_version_headers_to_the_rest_path()
    {
        HttpRequestMessage? seen = null;
        string? body = null;
        var client = new LinkedInClient(new HttpClient(new ScriptedModelHandler((request, content) =>
        {
            seen = request;
            body = content;
            return Created("urn:li:share:1");
        })) { BaseAddress = new Uri("https://api.linkedin.com/") });

        await client.CreateAsync("posts", """{"commentary":"x"}""", Token, default);

        Assert.Equal("https://api.linkedin.com/rest/posts", seen!.RequestUri!.ToString());
        Assert.Equal("Bearer PRIVATE-LI-TOKEN", seen.Headers.Authorization!.ToString());
        Assert.Equal(LinkedInClient.ApiVersion, seen.Headers.GetValues("Linkedin-Version").Single());
        Assert.Equal("2.0.0", seen.Headers.GetValues("X-Restli-Protocol-Version").Single());
        Assert.Equal("""{"commentary":"x"}""", body);
    }
}

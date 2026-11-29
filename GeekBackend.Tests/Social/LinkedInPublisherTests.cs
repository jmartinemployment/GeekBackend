using System.Net;
using System.Text.Json;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Sending;
using GeekApplication.Models.Social;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Publishing to a LinkedIn company Page, against the Posts API as LinkedIn's page documents it: the Page as author, a
/// public main-feed post created PUBLISHED, little-text escaping of the commentary, an article carrying its own title and
/// description, the URN from <c>x-restli-id</c>, and everything LinkedIn cannot take refused before any call.
/// </summary>
public class LinkedInPublisherTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 18, 0, 0, TimeSpan.Zero);
    private static readonly SocialToken Token = new("PRIVATE-LI-TOKEN");
    private static readonly SocialAccount Page = new() { Platform = SocialPlatforms.LinkedInOrganization, PlatformAccountId = "111" };

    private sealed class Seen
    {
        public List<(HttpRequestMessage Request, string? Body)> Calls { get; } = new();
    }

    private static (LinkedInPublisher Publisher, Seen Seen) Publisher(Func<HttpRequestMessage, HttpResponseMessage>? respond = null)
    {
        var seen = new Seen();
        var http = new HttpClient(new ScriptedModelHandler((request, body) =>
        {
            seen.Calls.Add((request, body));
            if (respond is not null) return respond(request);
            var created = new HttpResponseMessage(HttpStatusCode.Created);
            created.Headers.Add("x-restli-id", "urn:li:share:6844785523593134080");
            return created;
        })) { BaseAddress = new Uri("https://api.linkedin.com/") };
        return (new LinkedInPublisher(new LinkedInClient(http), new MetaEngagementReaderTests.FixedClock(Now)), seen);
    }

    private static SocialPostRequest Text(string text = "Open Saturday, 9 to 1.") => new() { Kind = SocialPostKinds.Text, Text = text };

    private static SocialPostRequest Link() => new()
    {
        Kind = SocialPostKinds.Link,
        Text = "Our new guide.",
        LinkUrl = "https://geekatyourspot.com/blog/example",
        LinkTitle = "  A guide  ",
        LinkDescription = "What it covers.",
    };

    [Fact]
    public async Task A_text_post_is_one_public_main_feed_post_by_the_Page_created_published_and_its_URN_is_the_id()
    {
        var (publisher, seen) = Publisher();

        var published = await publisher.PublishAsync(Page, Token, Text());

        Assert.True(published.IsSuccess, published.Error);
        Assert.Equal("urn:li:share:6844785523593134080", published.Value!.PlatformPostId);
        Assert.False(published.Value.Scheduled);

        var (request, body) = Assert.Single(seen.Calls);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.linkedin.com/rest/posts", request.RequestUri!.ToString());
        Assert.Equal("Bearer PRIVATE-LI-TOKEN", request.Headers.Authorization!.ToString());
        Assert.Equal(LinkedInClient.ApiVersion, request.Headers.GetValues("Linkedin-Version").Single());

        using var json = JsonDocument.Parse(body!);
        var root = json.RootElement;
        Assert.Equal("urn:li:organization:111", root.GetProperty("author").GetString());
        Assert.Equal("Open Saturday, 9 to 1.", root.GetProperty("commentary").GetString());
        Assert.Equal("PUBLIC", root.GetProperty("visibility").GetString());
        Assert.Equal("PUBLISHED", root.GetProperty("lifecycleState").GetString());
        Assert.False(root.GetProperty("isReshareDisabledByAuthor").GetBoolean());
        var distribution = root.GetProperty("distribution");
        Assert.Equal("MAIN_FEED", distribution.GetProperty("feedDistribution").GetString());
        Assert.Equal(0, distribution.GetProperty("targetEntities").GetArrayLength());
        Assert.Equal(0, distribution.GetProperty("thirdPartyDistributionChannels").GetArrayLength());
        Assert.False(root.TryGetProperty("content", out _));
    }

    [Fact]
    public async Task A_link_post_carries_the_article_with_its_own_title_and_description()
    {
        var (publisher, seen) = Publisher();

        var published = await publisher.PublishAsync(Page, Token, Link());

        Assert.True(published.IsSuccess, published.Error);
        using var json = JsonDocument.Parse(Assert.Single(seen.Calls).Body!);
        var article = json.RootElement.GetProperty("content").GetProperty("article");
        Assert.Equal("https://geekatyourspot.com/blog/example", article.GetProperty("source").GetString());
        Assert.Equal("A guide", article.GetProperty("title").GetString());
        Assert.Equal("What it covers.", article.GetProperty("description").GetString());
        Assert.False(article.TryGetProperty("thumbnail", out _));
    }

    [Fact]
    public async Task A_link_post_without_a_description_sends_none()
    {
        var (publisher, seen) = Publisher();
        var request = Link();
        request.LinkDescription = " ";

        Assert.True((await publisher.PublishAsync(Page, Token, request)).IsSuccess);

        using var json = JsonDocument.Parse(Assert.Single(seen.Calls).Body!);
        Assert.False(json.RootElement.GetProperty("content").GetProperty("article").TryGetProperty("description", out _));
    }

    [Fact]
    public async Task Every_character_little_text_reserves_is_escaped_so_the_post_reads_as_typed()
    {
        var (publisher, seen) = Publisher();

        await publisher.PublishAsync(Page, Token, Text(@"Save 20% (today) #deal @you [a|b] {x} <y> *z* _w_ ~v~ c:\path"));

        using var json = JsonDocument.Parse(Assert.Single(seen.Calls).Body!);
        Assert.Equal(
            @"Save 20% \(today\) \#deal \@you \[a\|b\] \{x\} \<y\> \*z\* \_w\_ \~v\~ c:\\path",
            json.RootElement.GetProperty("commentary").GetString());
    }

    public static TheoryData<SocialPostRequest, string> Refused()
    {
        var withPicture = Link();
        withPicture.ImageUrl = "https://geekatyourspot.com/thumb.png";
        var scheduled = Text();
        scheduled.ScheduledFor = Now.UtcDateTime.AddDays(1);
        var noTitle = Link();
        noTitle.LinkTitle = null;
        return new TheoryData<SocialPostRequest, string>
        {
            { withPicture, SocialFailureCodes.NotSupported },
            { scheduled, SocialFailureCodes.NotSupported },
            { new SocialPostRequest { Kind = SocialPostKinds.Image, Text = "A caption.", ImageUrl = "https://geekatyourspot.com/a.png" }, SocialFailureCodes.NotSupported },
            { noTitle, SocialFailureCodes.InvalidRequest },
            { Text("   "), SocialFailureCodes.InvalidRequest },
        };
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task What_LinkedIn_cannot_take_is_refused_before_any_call(SocialPostRequest request, string code)
    {
        var (publisher, seen) = Publisher();

        var published = await publisher.PublishAsync(Page, Token, request);

        Assert.Equal(code, published.ErrorCode);
        Assert.Empty(seen.Calls);
    }

    [Fact]
    public async Task Another_platforms_account_or_a_stored_id_that_is_not_an_organization_id_sends_nothing()
    {
        var (publisher, seen) = Publisher();

        var facebook = await publisher.PublishAsync(new SocialAccount { Platform = SocialPlatforms.Facebook, PlatformAccountId = "111" }, Token, Text());
        var badId = await publisher.PublishAsync(new SocialAccount { Platform = SocialPlatforms.LinkedInOrganization, PlatformAccountId = "urn:li:organization:111" }, Token, Text());

        Assert.Equal(SocialFailureCodes.InvalidRequest, facebook.ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, badId.ErrorCode);
        Assert.Empty(seen.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, SocialFailureCodes.PlatformRejected)]
    [InlineData(HttpStatusCode.Forbidden, SocialFailureCodes.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized, SocialFailureCodes.TokenInvalid)]
    [InlineData(HttpStatusCode.BadGateway, SocialFailureCodes.OutcomeUnknown)]
    public async Task LinkedIns_answer_is_reported_once_and_never_retried(HttpStatusCode status, string code)
    {
        var (publisher, seen) = Publisher(_ => ScriptedModelHandler.Json(status, """{"message":"PRIVATE","status":0}"""));

        var published = await publisher.PublishAsync(Page, Token, Text());

        Assert.Equal(code, published.ErrorCode);
        Assert.DoesNotContain("PRIVATE", published.Error, StringComparison.Ordinal);
        Assert.Single(seen.Calls);
    }
}

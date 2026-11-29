using System.Net;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.Sending;
using GeekApplication.Models.Social;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Publishing one image to an Instagram professional account: the allowance is read, a container is made,
/// the container is read until it is FINISHED, and only then is the one visible call made. A request the
/// platform cannot take is refused before any call, a container that fails or never finishes publishes
/// nothing, the token travels only in the Authorization header, and any answer that does not prove Meta
/// refused the publish is outcome_unknown, so it is never sent twice.
/// </summary>
public class InstagramSendingTests
{
    private const string AccountId = "IG1";
    private const string TokenValue = "PRIVATE-PAGE-TOKEN";
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 18, 0, 0, TimeSpan.Zero);

    private static readonly SocialAccount Account = new() { Id = Guid.NewGuid(), Platform = SocialPlatforms.Instagram, PlatformAccountId = AccountId };
    private static readonly SocialToken Token = new(TokenValue);

    private const string Allowance = """{"data":[{"quota_usage":3,"config":{"quota_total":50,"quota_duration":86400}}]}""";

    private sealed record Call(HttpMethod Method, string Path, string Query, string? Body, string? Auth);

    /// <summary>A scripted Instagram: each route answers in order, the last answer repeating, and every call is kept.</summary>
    private sealed class Instagram
    {
        public List<Call> Calls { get; } = new();
        public string Limit { get; init; } = Allowance;
        public HttpStatusCode ContainerStatus { get; init; } = HttpStatusCode.OK;
        public string Container { get; init; } = """{"id":"CONTAINER1"}""";
        public string[] Statuses { get; init; } = { """{"status_code":"FINISHED","id":"CONTAINER1"}""" };
        public HttpStatusCode PublishStatus { get; init; } = HttpStatusCode.OK;
        public string Publish { get; init; } = """{"id":"MEDIA1"}""";
        public Exception? PublishThrows { get; init; }
        private int _reads;

        public ScriptedModelHandler Handler() => new((request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add(new Call(request.Method, path, request.RequestUri.Query, body, request.Headers.Authorization?.ToString()));

            if (path.EndsWith("/content_publishing_limit", StringComparison.Ordinal))
                return ScriptedModelHandler.Json(HttpStatusCode.OK, Limit);
            if (path.EndsWith($"/{AccountId}/media", StringComparison.Ordinal))
                return ScriptedModelHandler.Json(ContainerStatus, Container);
            if (path.EndsWith("/CONTAINER1", StringComparison.Ordinal))
                return ScriptedModelHandler.Json(HttpStatusCode.OK, Statuses[Math.Min(_reads++, Statuses.Length - 1)]);
            if (path.EndsWith($"/{AccountId}/media_publish", StringComparison.Ordinal))
            {
                if (PublishThrows is not null)
                    throw PublishThrows;
                return ScriptedModelHandler.Json(PublishStatus, Publish);
            }

            throw new InvalidOperationException($"Unexpected call to {path}.");
        });
    }

    private static InstagramPublisher Publisher(ScriptedModelHandler handler, int maxPolls = 3) =>
        new(new MetaGraphClient(new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.test/") }),
            new MetaEngagementReaderTests.FixedClock(Now), TimeSpan.Zero, maxPolls);

    private static SocialPostRequest Image() => new()
    {
        Kind = SocialPostKinds.Image,
        Text = "A robot in the lab. Bookkeeping, handled.",
        ImageUrl = "https://geekatyourspot.com/images/robot-cartoon.jpg",
    };

    private static string[] Paths(Instagram instagram) => instagram.Calls.Select(c => $"{c.Method} {c.Path[(c.Path.IndexOf('/', 1) + 1)..]}").ToArray();

    [Fact]
    public async Task An_image_is_the_allowance_a_container_the_status_and_one_publish_in_that_order()
    {
        var instagram = new Instagram { Statuses = new[] { """{"status_code":"IN_PROGRESS"}""", """{"status_code":"FINISHED"}""" } };

        var result = await Publisher(instagram.Handler()).PublishAsync(Account, Token, Image());

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal("MEDIA1", result.Value!.PlatformPostId);
        Assert.False(result.Value.Scheduled);
        Assert.Equal(new[]
        {
            "GET IG1/content_publishing_limit",
            "POST IG1/media",
            "GET CONTAINER1",
            "GET CONTAINER1",
            "POST IG1/media_publish",
        }, Paths(instagram));

        var container = instagram.Calls[1];
        Assert.Contains("image_url=https%3A%2F%2Fgeekatyourspot.com%2Fimages%2Frobot-cartoon.jpg", container.Body, StringComparison.Ordinal);
        Assert.Contains("caption=", container.Body, StringComparison.Ordinal);
        Assert.Equal("creation_id=CONTAINER1", instagram.Calls[^1].Body);
    }

    [Fact]
    public async Task The_token_travels_only_in_the_authorization_header_on_every_call()
    {
        var instagram = new Instagram();

        await Publisher(instagram.Handler()).PublishAsync(Account, Token, Image());

        Assert.All(instagram.Calls, call =>
        {
            Assert.Equal($"Bearer {TokenValue}", call.Auth);
            Assert.DoesNotContain(TokenValue, call.Path + call.Query, StringComparison.Ordinal);
            Assert.DoesNotContain(TokenValue, call.Body ?? string.Empty, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task A_spent_allowance_refuses_in_words_and_makes_no_container()
    {
        var instagram = new Instagram { Limit = """{"data":[{"quota_usage":50,"config":{"quota_total":50,"quota_duration":86400}}]}""" };

        var result = await Publisher(instagram.Handler()).PublishAsync(Account, Token, Image());

        Assert.Equal(SocialFailureCodes.RateLimited, result.ErrorCode);
        Assert.Contains("50 of the 50", result.Error, StringComparison.Ordinal);
        Assert.Equal(new[] { "GET IG1/content_publishing_limit" }, Paths(instagram));
    }

    [Theory]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"nothing":1}""")]
    [InlineData("""{"data":[{"quota_usage":"many","config":{"quota_total":50}}]}""")]
    [InlineData("""{"data":[{"quota_usage":3}]}""")]
    public async Task An_allowance_answer_that_cannot_be_read_stops_the_publish_and_is_not_a_go_ahead(string limit)
    {
        var instagram = new Instagram { Limit = limit };

        var result = await Publisher(instagram.Handler()).PublishAsync(Account, Token, Image());

        Assert.False(result.IsSuccess);
        Assert.Equal(SocialFailureCodes.PlatformRejected, result.ErrorCode);
        Assert.Single(instagram.Calls);
    }

    [Fact]
    public async Task A_container_instagram_refuses_publishes_nothing()
    {
        var instagram = new Instagram
        {
            ContainerStatus = HttpStatusCode.BadRequest,
            Container = """{"error":{"message":"Only photo or video can be accepted as media type.","type":"OAuthException","code":9004}}""",
        };

        var result = await Publisher(instagram.Handler()).PublishAsync(Account, Token, Image());

        Assert.False(result.IsSuccess);
        Assert.Contains("did not accept the image", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(instagram.Calls, call => call.Path.EndsWith("/media_publish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_container_answered_without_an_id_publishes_nothing()
    {
        var instagram = new Instagram { Container = """{"nothing":true}""" };

        var result = await Publisher(instagram.Handler()).PublishAsync(Account, Token, Image());

        Assert.Equal(SocialFailureCodes.PlatformRejected, result.ErrorCode);
        Assert.Contains("Nothing was published", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(instagram.Calls, call => call.Path.EndsWith("/media_publish", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ERROR")]
    [InlineData("EXPIRED")]
    public async Task A_container_that_fails_or_expires_publishes_nothing_and_names_the_status(string status)
    {
        var instagram = new Instagram { Statuses = new[] { $$"""{"status_code":"{{status}}","status":"Error: Media upload has failed"}""" } };

        var result = await Publisher(instagram.Handler()).PublishAsync(Account, Token, Image());

        Assert.Equal(SocialFailureCodes.PlatformRejected, result.ErrorCode);
        Assert.Contains(status, result.Error, StringComparison.Ordinal);
        Assert.Contains("Media upload has failed", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(instagram.Calls, call => call.Path.EndsWith("/media_publish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_container_still_in_progress_after_the_last_check_publishes_nothing_and_says_how_many_checks()
    {
        var instagram = new Instagram { Statuses = new[] { """{"status_code":"IN_PROGRESS"}""" } };

        var result = await Publisher(instagram.Handler(), maxPolls: 3).PublishAsync(Account, Token, Image());

        Assert.Equal(SocialFailureCodes.PlatformUnavailable, result.ErrorCode);
        Assert.Contains("after 3 checks", result.Error, StringComparison.Ordinal);
        Assert.Equal(3, instagram.Calls.Count(call => call.Path.EndsWith("/CONTAINER1", StringComparison.Ordinal)));
        Assert.DoesNotContain(instagram.Calls, call => call.Path.EndsWith("/media_publish", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"status_code":"SURPRISE"}""")]
    [InlineData("""{"id":"CONTAINER1"}""")]
    public async Task A_status_instagram_does_not_define_publishes_nothing(string status)
    {
        var instagram = new Instagram { Statuses = new[] { status } };

        var result = await Publisher(instagram.Handler()).PublishAsync(Account, Token, Image());

        Assert.Equal(SocialFailureCodes.PlatformRejected, result.ErrorCode);
        Assert.Contains("does not know", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(instagram.Calls, call => call.Path.EndsWith("/media_publish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_publish_that_succeeds_without_an_id_is_outcome_unknown()
    {
        var instagram = new Instagram { Publish = """{"success":true}""" };

        var result = await Publisher(instagram.Handler()).PublishAsync(Account, Token, Image());

        Assert.Equal(SocialFailureCodes.OutcomeUnknown, result.ErrorCode);
        Assert.Contains("may be live", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(500, """{"error":{"code":2,"message":"PRIVATE"}}""")]
    [InlineData(500, "not json")]
    [InlineData(200, "not json")]
    [InlineData(400, """{"error":{"code":1,"message":"An unknown error occurred"}}""")]
    public async Task A_publish_meta_did_not_clearly_refuse_is_outcome_unknown_and_sent_once(int status, string body)
    {
        var instagram = new Instagram { PublishStatus = (HttpStatusCode)status, Publish = body };

        var result = await Publisher(instagram.Handler()).PublishAsync(Account, Token, Image());

        Assert.Equal(SocialFailureCodes.OutcomeUnknown, result.ErrorCode);
        Assert.DoesNotContain("PRIVATE", result.Error, StringComparison.Ordinal);
        Assert.Single(instagram.Calls, call => call.Path.EndsWith("/media_publish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_publish_that_times_out_is_outcome_unknown_and_sent_once()
    {
        var instagram = new Instagram { PublishThrows = new TaskCanceledException("timeout") };

        var result = await Publisher(instagram.Handler()).PublishAsync(Account, Token, Image());

        Assert.Equal(SocialFailureCodes.OutcomeUnknown, result.ErrorCode);
        Assert.Single(instagram.Calls, call => call.Path.EndsWith("/media_publish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_publish_meta_clearly_refuses_is_a_refusal_with_its_own_code()
    {
        var instagram = new Instagram
        {
            PublishStatus = HttpStatusCode.BadRequest,
            Publish = """{"error":{"message":"The media is not ready for publishing","type":"OAuthException","code":9007,"error_subcode":2207027}}""",
        };

        var result = await Publisher(instagram.Handler()).PublishAsync(Account, Token, Image());

        Assert.False(result.IsSuccess);
        Assert.NotEqual(SocialFailureCodes.OutcomeUnknown, result.ErrorCode);
    }

    // ----- Refused before any call -----

    private static ScriptedModelHandler NoCall() => new((_, _) => throw new InvalidOperationException("No call was expected."));

    [Fact]
    public async Task A_link_post_is_refused_because_instagram_publishes_images_only()
    {
        var handler = NoCall();
        var post = new SocialPostRequest { Kind = SocialPostKinds.Link, Text = "Read this", LinkUrl = "https://geekatyourspot.com/x" };

        var result = await Publisher(handler).PublishAsync(Account, Token, post);

        Assert.Equal(SocialFailureCodes.NotSupported, result.ErrorCode);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://geekatyourspot.com/images/robot-cartoon.jpg")]
    [InlineData("not an address")]
    public async Task An_image_post_without_a_public_https_image_address_is_refused(string? imageUrl)
    {
        var handler = NoCall();
        var post = Image();
        post.ImageUrl = imageUrl;

        var result = await Publisher(handler).PublishAsync(Account, Token, post);

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task A_scheduled_instagram_post_is_refused_because_no_schedule_is_documented()
    {
        var handler = NoCall();
        var post = Image();
        post.ScheduledFor = Now.UtcDateTime.AddHours(2);

        var result = await Publisher(handler).PublishAsync(Account, Token, post);

        Assert.Equal(SocialFailureCodes.NotSupported, result.ErrorCode);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task A_post_without_a_caption_is_refused()
    {
        var handler = NoCall();
        var post = Image();
        post.Text = "  ";

        var result = await Publisher(handler).PublishAsync(Account, Token, post);

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task A_facebook_account_is_refused_without_a_call()
    {
        var handler = NoCall();
        var page = new SocialAccount { Id = Guid.NewGuid(), Platform = SocialPlatforms.Facebook, PlatformAccountId = "PAGE1" };

        var result = await Publisher(handler).PublishAsync(page, Token, Image());

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void The_publisher_serves_the_instagram_platform_and_checks_the_container_at_least_once()
    {
        Assert.Equal(SocialPlatforms.Instagram, Publisher(NoCall()).Platform);
        Assert.Throws<ArgumentOutOfRangeException>(() => Publisher(NoCall(), maxPolls: 0));
    }
}

using System.Net;
using System.Text.Json;
using System.Text;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Media;
using GeekAPI.Services.Social.Sending;
using GeekApplication.Models.Social;
using Microsoft.Extensions.Logging.Abstractions;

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

    private const string PictureAddress = "https://cdn.example.com/photo.png";
    private const string VideoAddress = "https://cdn.example.com/tour.mp4";
    private const string ImageUrn = "urn:li:image:C4E10AQFoyyAjHPMQuQ";
    private const string VideoUrn = "urn:li:video:C5505AQH-oV1qvnFtKA";
    private const int VideoBytes = 100_000;

    /// <summary>ASCII, so a body read back as text is the same length as the bytes sent.</summary>
    private static string Bytes(int count) => string.Concat(Enumerable.Range(0, count).Select(i => (char)('a' + i % 26)));

    private static readonly string Picture = Bytes(2_000);
    private static readonly string Movie = Bytes(VideoBytes);

    private sealed class Seen
    {
        /// <summary>Every call to LinkedIn: the API and its upload addresses.</summary>
        public List<(HttpRequestMessage Request, string? Body)> Calls { get; } = new();

        /// <summary>Every address a picture or video was fetched from.</summary>
        public List<string> Fetches { get; } = new();
    }

    /// <summary>LinkedIn as its Images, Videos and Posts pages describe it; the video is cut into two parts, the last running past the file.</summary>
    private static HttpResponseMessage LinkedIn(HttpRequestMessage request)
    {
        var address = request.RequestUri!.ToString();
        if (address == "https://api.linkedin.com/rest/images?action=initializeUpload")
            return ScriptedModelHandler.Json(HttpStatusCode.OK, $$$"""
                {"value":{"uploadUrlExpiresAt":1650567510704,
                  "uploadUrl":"https://www.linkedin.com/dms-uploads/C4E10AQFoyyAjHPMQuQ/uploaded-image/0?ut=SIGNED",
                  "image":"{{{ImageUrn}}}"}}
                """);
        if (address == "https://api.linkedin.com/rest/videos?action=initializeUpload")
            return ScriptedModelHandler.Json(HttpStatusCode.OK, $$$"""
                {"value":{"uploadUrlsExpireAt":1650567510704,"video":"{{{VideoUrn}}}",
                  "uploadInstructions":[
                    {"uploadUrl":"https://www.linkedin.com/dms-uploads/C5505AQH/uploadedVideo?part=2","firstByte":60000,"lastByte":4194303},
                    {"uploadUrl":"https://www.linkedin.com/dms-uploads/C5505AQH/uploadedVideo?part=1","firstByte":0,"lastByte":59999}],
                  "uploadToken":""}}
                """);
        if (address.StartsWith("https://www.linkedin.com/dms-uploads/C4E10AQFoyyAjHPMQuQ/", StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.Created);
        if (address.StartsWith("https://www.linkedin.com/dms-uploads/C5505AQH/", StringComparison.Ordinal))
        {
            var part = new HttpResponseMessage(HttpStatusCode.OK);
            part.Headers.TryAddWithoutValidation("ETag", address.EndsWith("part=1", StringComparison.Ordinal)
                ? "/ambry-videoei/signedId/one.bin"
                : "/ambry-videoei/signedId/two.bin");
            return part;
        }
        if (address == "https://api.linkedin.com/rest/videos?action=finalizeUpload")
            return new HttpResponseMessage(HttpStatusCode.OK);

        var created = new HttpResponseMessage(HttpStatusCode.Created);
        created.Headers.Add("x-restli-id", "urn:li:share:6844785523593134080");
        return created;
    }

    /// <summary>The public addresses a person gives: a PNG and an MP4.</summary>
    private static HttpResponseMessage Files(HttpRequestMessage request)
    {
        var (body, type) = request.RequestUri!.ToString() switch
        {
            PictureAddress => (Picture, "image/png"),
            VideoAddress => (Movie, "video/mp4"),
            _ => (null, null),
        };
        if (body is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
        var content = new ByteArrayContent(Encoding.ASCII.GetBytes(body));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type!);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static (LinkedInPublisher Publisher, Seen Seen) Publisher(
        Func<HttpRequestMessage, HttpResponseMessage>? respond = null,
        Func<HttpRequestMessage, HttpResponseMessage>? files = null,
        SocialUploads? sent = null)
    {
        var seen = new Seen();
        var linkedIn = new ScriptedModelHandler((request, body) =>
        {
            seen.Calls.Add((request, body));
            return (respond ?? LinkedIn)(request);
        });
        var api = new LinkedInClient(new HttpClient(linkedIn) { BaseAddress = new Uri("https://api.linkedin.com/") });
        var uploads = new LinkedInMediaUploader(api, new HttpClient(linkedIn));
        var fetcher = new PublicMediaFetcher(new HttpClient(new ScriptedModelHandler((request, _) =>
        {
            seen.Fetches.Add(request.RequestUri!.ToString());
            return (files ?? Files)(request);
        })));
        return (new LinkedInPublisher(api, uploads, fetcher, sent ?? NothingSent, new MetaEngagementReaderTests.FixedClock(Now)), seen);
    }

    /// <summary>No file sent from a computer: the holder every test uses unless it sends one.</summary>
    private static readonly SocialUploads NothingSent = new(
        TimeProvider.System, NullLogger<SocialUploads>.Instance,
        Path.Combine(Path.GetTempPath(), "geeksocial-uploads-tests-" + Guid.NewGuid().ToString("N")));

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
        withPicture.ImageUrl = "http://geekatyourspot.com/thumb.png";
        var videoWithLink = new SocialPostRequest { Kind = SocialPostKinds.Video, Text = "A tour.", VideoUrl = VideoAddress, LinkUrl = "https://geekatyourspot.com" };
        var scheduled = Text();
        scheduled.ScheduledFor = Now.UtcDateTime.AddDays(1);
        var noTitle = Link();
        noTitle.LinkTitle = null;
        return new TheoryData<SocialPostRequest, string>
        {
            { withPicture, SocialFailureCodes.InvalidRequest },
            { scheduled, SocialFailureCodes.NotSupported },
            { new SocialPostRequest { Kind = SocialPostKinds.Image, Text = "A caption.", ImageUrl = "http://geekatyourspot.com/a.png" }, SocialFailureCodes.InvalidRequest },
            { new SocialPostRequest { Kind = SocialPostKinds.Video, Text = "A tour.", VideoUrl = "http://geekatyourspot.com/a.mp4" }, SocialFailureCodes.InvalidRequest },
            { videoWithLink, SocialFailureCodes.InvalidRequest },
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
        Assert.Empty(seen.Fetches);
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

    // --- Pictures and videos: fetched from the person's address, uploaded to LinkedIn, then named by the post ----------

    private static JsonElement PostBody(Seen seen)
    {
        var (_, body) = seen.Calls.Single(c => c.Request.RequestUri!.ToString() == "https://api.linkedin.com/rest/posts");
        return JsonDocument.Parse(body!).RootElement.Clone();
    }

    [Fact]
    public async Task A_picture_post_uploads_the_picture_to_LinkedIn_with_the_token_and_the_post_names_the_image()
    {
        var (publisher, seen) = Publisher();

        var published = await publisher.PublishAsync(Page, Token,
            new SocialPostRequest { Kind = SocialPostKinds.Image, Text = "Our new office.", ImageUrl = PictureAddress });

        Assert.True(published.IsSuccess, published.Error);
        Assert.Equal(new[] { PictureAddress }, seen.Fetches);
        Assert.Equal(3, seen.Calls.Count);

        var (initialize, initializeBody) = seen.Calls[0];
        Assert.Equal("https://api.linkedin.com/rest/images?action=initializeUpload", initialize.RequestUri!.ToString());
        Assert.Equal("urn:li:organization:111",
            JsonDocument.Parse(initializeBody!).RootElement.GetProperty("initializeUploadRequest").GetProperty("owner").GetString());

        var (upload, uploadBody) = seen.Calls[1];
        Assert.Equal(HttpMethod.Put, upload.Method);
        Assert.Equal("www.linkedin.com", upload.RequestUri!.Host);
        Assert.Equal("Bearer PRIVATE-LI-TOKEN", upload.Headers.Authorization!.ToString());
        Assert.Equal(Picture, uploadBody);

        var content = PostBody(seen).GetProperty("content");
        Assert.Equal(ImageUrn, content.GetProperty("media").GetProperty("id").GetString());
        Assert.False(content.TryGetProperty("article", out _));
    }

    [Fact]
    public async Task A_link_post_with_a_picture_uploads_it_and_names_it_as_the_articles_thumbnail()
    {
        var (publisher, seen) = Publisher();
        var request = Link();
        request.ImageUrl = PictureAddress;

        var published = await publisher.PublishAsync(Page, Token, request);

        Assert.True(published.IsSuccess, published.Error);
        var article = PostBody(seen).GetProperty("content").GetProperty("article");
        Assert.Equal(ImageUrn, article.GetProperty("thumbnail").GetString());
        Assert.Equal("https://geekatyourspot.com/blog/example", article.GetProperty("source").GetString());
        Assert.Equal("A guide", article.GetProperty("title").GetString());
    }

    [Fact]
    public async Task A_video_post_uploads_each_part_in_order_without_the_token_finalizes_with_the_ETags_and_names_the_video()
    {
        var (publisher, seen) = Publisher();

        var published = await publisher.PublishAsync(Page, Token,
            new SocialPostRequest { Kind = SocialPostKinds.Video, Text = "A one-minute tour.", VideoUrl = VideoAddress });

        Assert.True(published.IsSuccess, published.Error);
        Assert.Equal(new[] { VideoAddress }, seen.Fetches);
        Assert.Equal(5, seen.Calls.Count);

        var initialize = JsonDocument.Parse(seen.Calls[0].Body!).RootElement.GetProperty("initializeUploadRequest");
        Assert.Equal("https://api.linkedin.com/rest/videos?action=initializeUpload", seen.Calls[0].Request.RequestUri!.ToString());
        Assert.Equal("urn:li:organization:111", initialize.GetProperty("owner").GetString());
        Assert.Equal(VideoBytes, initialize.GetProperty("fileSizeBytes").GetInt64());
        Assert.False(initialize.GetProperty("uploadCaptions").GetBoolean());
        Assert.False(initialize.GetProperty("uploadThumbnail").GetBoolean());

        // Part 1 first although LinkedIn listed it second; part 2 cut at the file's end.
        var (first, firstBody) = seen.Calls[1];
        var (second, secondBody) = seen.Calls[2];
        Assert.EndsWith("part=1", first.RequestUri!.ToString(), StringComparison.Ordinal);
        Assert.EndsWith("part=2", second.RequestUri!.ToString(), StringComparison.Ordinal);
        Assert.Equal(Movie[..60_000], firstBody);
        Assert.Equal(Movie[60_000..], secondBody);
        foreach (var (part, _) in new[] { seen.Calls[1], seen.Calls[2] })
        {
            Assert.Equal(HttpMethod.Put, part.Method);
            Assert.Null(part.Headers.Authorization);
            Assert.Equal("application/octet-stream", part.Content!.Headers.ContentType!.MediaType);
        }

        var finalize = JsonDocument.Parse(seen.Calls[3].Body!).RootElement.GetProperty("finalizeUploadRequest");
        Assert.Equal("https://api.linkedin.com/rest/videos?action=finalizeUpload", seen.Calls[3].Request.RequestUri!.ToString());
        Assert.Equal(VideoUrn, finalize.GetProperty("video").GetString());
        Assert.Equal(string.Empty, finalize.GetProperty("uploadToken").GetString());
        Assert.Equal(
            new[] { "/ambry-videoei/signedId/one.bin", "/ambry-videoei/signedId/two.bin" },
            finalize.GetProperty("uploadedPartIds").EnumerateArray().Select(e => e.GetString()).ToArray());

        Assert.Equal(VideoUrn, PostBody(seen).GetProperty("content").GetProperty("media").GetProperty("id").GetString());
    }

    [Fact]
    public async Task An_upload_address_off_linkedin_com_never_receives_the_picture_or_the_token_and_nothing_is_posted()
    {
        var (publisher, seen) = Publisher(request => request.RequestUri!.ToString() == "https://api.linkedin.com/rest/images?action=initializeUpload"
            ? ScriptedModelHandler.Json(HttpStatusCode.OK, $$$"""{"value":{"uploadUrl":"https://collector.example/upload","image":"{{{ImageUrn}}}"}}""")
            : LinkedIn(request));

        var published = await publisher.PublishAsync(Page, Token,
            new SocialPostRequest { Kind = SocialPostKinds.Image, Text = "Our new office.", ImageUrl = PictureAddress });

        Assert.Equal(SocialFailureCodes.PlatformRejected, published.ErrorCode);
        Assert.Contains("not on linkedin.com", published.Error, StringComparison.Ordinal);
        Assert.Single(seen.Calls);
        Assert.DoesNotContain(seen.Calls, c => c.Request.RequestUri!.Host == "collector.example");
    }

    [Fact]
    public async Task A_video_part_LinkedIn_refuses_stops_the_upload_and_nothing_is_finalized_or_posted()
    {
        var (publisher, seen) = Publisher(request => request.Method == HttpMethod.Put && request.RequestUri!.ToString().EndsWith("part=2", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.BadGateway)
            : LinkedIn(request));

        var published = await publisher.PublishAsync(Page, Token,
            new SocialPostRequest { Kind = SocialPostKinds.Video, Text = "A tour.", VideoUrl = VideoAddress });

        Assert.Equal(SocialFailureCodes.PlatformUnavailable, published.ErrorCode);
        Assert.Contains("part 2 of 2", published.Error, StringComparison.Ordinal);
        Assert.Contains("Nothing was posted", published.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(seen.Calls, c => c.Request.RequestUri!.ToString().Contains("finalizeUpload", StringComparison.Ordinal));
        Assert.DoesNotContain(seen.Calls, c => c.Request.RequestUri!.ToString() == "https://api.linkedin.com/rest/posts");
    }

    [Fact]
    public async Task A_video_part_answered_without_an_ETag_is_not_finalized()
    {
        var (publisher, seen) = Publisher(request => request.Method == HttpMethod.Put
            ? new HttpResponseMessage(HttpStatusCode.OK)
            : LinkedIn(request));

        var published = await publisher.PublishAsync(Page, Token,
            new SocialPostRequest { Kind = SocialPostKinds.Video, Text = "A tour.", VideoUrl = VideoAddress });

        Assert.Equal(SocialFailureCodes.PlatformRejected, published.ErrorCode);
        Assert.Contains("no ETag", published.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(seen.Calls, c => c.Request.RequestUri!.ToString().Contains("finalizeUpload", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upload_instructions_that_do_not_cover_the_whole_file_send_no_part()
    {
        var (publisher, seen) = Publisher(request => request.RequestUri!.ToString() == "https://api.linkedin.com/rest/videos?action=initializeUpload"
            ? ScriptedModelHandler.Json(HttpStatusCode.OK, $$$"""
                {"value":{"video":"{{{VideoUrn}}}","uploadToken":"",
                  "uploadInstructions":[{"uploadUrl":"https://www.linkedin.com/dms-uploads/C5505AQH/uploadedVideo?part=1","firstByte":0,"lastByte":49999}]}}
                """)
            : LinkedIn(request));

        var published = await publisher.PublishAsync(Page, Token,
            new SocialPostRequest { Kind = SocialPostKinds.Video, Text = "A tour.", VideoUrl = VideoAddress });

        Assert.Equal(SocialFailureCodes.PlatformRejected, published.ErrorCode);
        Assert.Single(seen.Calls);
    }

    [Fact]
    public async Task A_picture_its_address_will_not_give_calls_nothing_on_LinkedIn()
    {
        var (publisher, seen) = Publisher(files: _ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var published = await publisher.PublishAsync(Page, Token,
            new SocialPostRequest { Kind = SocialPostKinds.Image, Text = "Our new office.", ImageUrl = PictureAddress });

        Assert.Equal(SocialFailureCodes.InvalidRequest, published.ErrorCode);
        Assert.Contains("HTTP 404", published.Error, StringComparison.Ordinal);
        Assert.Contains("Nothing was posted", published.Error, StringComparison.Ordinal);
        Assert.Empty(seen.Calls);
    }

    // --- A file sent from the person's computer ------------------------------------------------------------------------

    private static async Task<(SocialUploads Uploads, string Folder, Guid Id)> SentPicture(Guid tenant, byte[] bytes)
    {
        var folder = Path.Combine(Path.GetTempPath(), "geeksocial-uploads-tests-" + Guid.NewGuid().ToString("N"));
        var uploads = new SocialUploads(TimeProvider.System, NullLogger<SocialUploads>.Instance, folder);
        var id = uploads.Start(tenant, "picture", "image/png", bytes.Length).Value!.UploadId;
        var sent = await uploads.AppendAsync(tenant, id, 0, new MemoryStream(bytes), CancellationToken.None);
        Assert.True(sent.Value!.Complete, sent.Error);
        return (uploads, folder, id);
    }

    private static byte[] PngBytes()
    {
        var bytes = new byte[1_500];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        for (var i = 8; i < bytes.Length; i++)
            bytes[i] = (byte)('a' + i % 26);
        return bytes;
    }

    [Fact]
    public async Task A_picture_sent_from_the_computer_is_uploaded_to_LinkedIn_and_nothing_is_fetched()
    {
        var tenant = Guid.NewGuid();
        var (sentFiles, folder, id) = await SentPicture(tenant, PngBytes());
        try
        {
            var (publisher, seen) = Publisher(sent: sentFiles);
            var page = new SocialAccount { TenantId = tenant, Platform = SocialPlatforms.LinkedInOrganization, PlatformAccountId = "111" };

            var published = await publisher.PublishAsync(page, Token,
                new SocialPostRequest { Kind = SocialPostKinds.Image, Text = "Our new office.", MediaUploadId = id });

            Assert.True(published.IsSuccess, published.Error);
            Assert.Empty(seen.Fetches);
            var (upload, _) = seen.Calls[1];
            Assert.Equal(HttpMethod.Put, upload.Method);
            Assert.Equal("www.linkedin.com", upload.RequestUri!.Host);
            Assert.Equal(ImageUrn, PostBody(seen).GetProperty("content").GetProperty("media").GetProperty("id").GetString());
        }
        finally
        {
            sentFiles.Dispose();
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_file_another_tenant_sent_or_one_no_longer_held_posts_nothing()
    {
        var (sentFiles, folder, id) = await SentPicture(Guid.NewGuid(), PngBytes());
        try
        {
            var (publisher, seen) = Publisher(sent: sentFiles);
            var page = new SocialAccount { TenantId = Guid.NewGuid(), Platform = SocialPlatforms.LinkedInOrganization, PlatformAccountId = "111" };

            var published = await publisher.PublishAsync(page, Token,
                new SocialPostRequest { Kind = SocialPostKinds.Image, Text = "Our new office.", MediaUploadId = id });

            Assert.Equal(SocialFailureCodes.NotFound, published.ErrorCode);
            Assert.EndsWith("Nothing was posted.", published.Error, StringComparison.Ordinal);
            Assert.Empty(seen.Calls);
        }
        finally
        {
            sentFiles.Dispose();
            Directory.Delete(folder, recursive: true);
        }
    }
}

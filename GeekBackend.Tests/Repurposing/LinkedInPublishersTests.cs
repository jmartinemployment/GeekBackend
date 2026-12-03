using System.Net;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static GeekBackend.Tests.Repurposing.PublisherTestKit;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The LinkedIn publishers, adapted from GeekSocial's LinkedIn publisher tests: a text post goes to /rest/posts as the Page or the
/// person, its text escaped and its tags written as LinkedIn's hashtag template; a carousel is rendered to a PDF, uploaded through the
/// Documents API and posted with its title; LinkedIn's refusal is a failure in LinkedIn's words with nothing published, an answer that
/// proves nothing may have been published, and no token reaches a failure or a log line.
/// </summary>
public sealed class LinkedInPublishersTests
{
    private const string PageId = "2414183";
    private const string UploadAddress = "https://www.linkedin.com/dms-uploads/D5510AQHX/ads-uploadedDocument/0?ca=vector_ads&ut=PRIVATE-SIGNED";
    private static readonly JsonElement Tags = JsonDocument.Parse("""["accounting","close","finance"]""").RootElement;

    private sealed class Setup
    {
        public Rig Rig { get; } = new();
        public Network LinkedIn { get; }
        public Network Uploads { get; }
        public ServiceProvider Provider { get; }

        public Setup(Func<Seen, HttpResponseMessage> linkedIn, Func<Seen, HttpResponseMessage>? uploads = null)
        {
            LinkedIn = new Network(linkedIn);
            Uploads = new Network(uploads ?? (seen => throw new InvalidOperationException($"No upload expected: {seen.Address}")));
            Provider = Rig.Services(services =>
            {
                services.AddTransient(_ => new LinkedInClient(new HttpClient(LinkedIn) { BaseAddress = new Uri("https://api.linkedin.com/") }));
                services.AddTransient(sp => new LinkedInDocumentUploader(sp.GetRequiredService<LinkedInClient>(), new HttpClient(Uploads)));
            });
        }

        public LinkedInPostPublisher Posts() => new(Provider.GetRequiredService<IServiceScopeFactory>());

        public LinkedInCarouselPublisher Carousels() => new(
            Provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new CompanyProfileOptions()),
            Provider.GetRequiredService<ILogger<LinkedInCarouselPublisher>>());
    }

    private static HttpResponseMessage Created(string urn)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Created);
        response.Headers.Add("x-restli-id", urn);
        return response;
    }

    private static Post TextPost(string body = "Close #faster @ 50% (really)", JsonElement? tags = null) =>
        Post(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, null, body, hashtags: tags ?? Tags);

    private static Post CarouselPost() => Post(PostPlatforms.LinkedIn, PostTypes.CarouselPdf, "Shorter close", "Shorter close",
        slides: JsonSerializer.SerializeToElement(new[] { new CarouselSlide("Close in three days", "Reconcile daily."), new CarouselSlide("Why", "Less rework.") }, Web));

    [Fact]
    public async Task A_text_post_goes_to_the_posts_api_as_the_page_escaped_with_its_tags_as_hashtag_templates_and_answers_its_urn()
    {
        var setup = new Setup(_ => Created("urn:li:share:7001"));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);

        var outcome = await setup.Posts().PublishAsync(Sending(TextPost(), page), default);

        Assert.Equal(PublishOutcome.Done("urn:li:share:7001"), outcome);
        var call = Assert.Single(setup.LinkedIn.Calls);
        Assert.Equal((HttpMethod.Post, "https://api.linkedin.com/rest/posts"), (call.Method, call.Address));
        Assert.Equal(($"Bearer {AccessToken}", LinkedInClient.ApiVersion, "2.0.0"), (call.Header("Authorization"), call.Header("Linkedin-Version"), call.Header("X-Restli-Protocol-Version")));
        var body = call.Json();
        Assert.Equal("urn:li:organization:" + PageId, body.GetProperty("author").GetString());
        Assert.Equal(
            "Close \\#faster \\@ 50% \\(really\\)\n\n{hashtag|\\#|accounting} {hashtag|\\#|close} {hashtag|\\#|finance}",
            body.GetProperty("commentary").GetString());
        Assert.Equal(("PUBLIC", "PUBLISHED", "MAIN_FEED"), (body.GetProperty("visibility").GetString(), body.GetProperty("lifecycleState").GetString(),
            body.GetProperty("distribution").GetProperty("feedDistribution").GetString()));
        Assert.False(body.TryGetProperty("content", out _));
    }

    [Fact]
    public async Task A_profiles_post_is_by_the_person_and_a_post_without_tags_carries_none()
    {
        var setup = new Setup(_ => Created("urn:li:share:7002"));
        var profile = setup.Rig.Seed(SocialAccountPlatforms.LinkedInMember, "aBc-123_x");

        var outcome = await setup.Posts().PublishAsync(Sending(TextPost("Plain words.", JsonDocument.Parse("null").RootElement), profile), default);

        Assert.True(outcome.Published, outcome.Error);
        var body = Assert.Single(setup.LinkedIn.Calls).Json();
        Assert.Equal(("urn:li:person:aBc-123_x", "Plain words."), (body.GetProperty("author").GetString(), body.GetProperty("commentary").GetString()));
    }

    [Fact]
    public async Task Linkedins_refusal_fails_the_post_in_linkedins_words_with_nothing_published()
    {
        var setup = new Setup(_ => PlatformTestKit.Json(HttpStatusCode.UnprocessableEntity, """{"code":"UNPROCESSABLE_ENTITY","serviceErrorCode":100,"message":"Ann's text"}"""));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);

        var outcome = await setup.Posts().PublishAsync(Sending(TextPost(), page), default);

        Assert.False(outcome.Published);
        Assert.Equal("LinkedIn refused the post. LinkedIn refused the call (HTTP 422, UNPROCESSABLE_ENTITY, serviceErrorCode 100). Nothing was published.", outcome.Error);
        setup.Rig.AssertNothingCarries([outcome.Error]);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Created)]
    public async Task An_answer_that_proves_nothing_may_have_been_published(HttpStatusCode status)
    {
        var setup = new Setup(_ => new HttpResponseMessage(status));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);

        var outcome = await setup.Posts().PublishAsync(Sending(TextPost(), page), default);

        Assert.False(outcome.Published);
        Assert.Contains("It may have been published: check the LinkedIn account before scheduling it again.", outcome.Error, StringComparison.Ordinal);
        setup.Rig.AssertNothingCarries([outcome.Error]);
    }

    [Fact]
    public async Task A_connection_that_broke_after_the_post_left_may_have_published_it()
    {
        var setup = new Setup(_ => throw new HttpRequestException("reset", null, HttpStatusCode.BadGateway));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);

        var outcome = await setup.Posts().PublishAsync(Sending(TextPost(), page), default);

        Assert.Contains("may have been published", outcome.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_account_that_must_be_connected_again_sends_nothing()
    {
        var setup = new Setup(seen => throw new InvalidOperationException($"No call expected: {seen.Address}"));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId, status: SocialAccountStatuses.NeedsReconnect);

        var outcome = await setup.Posts().PublishAsync(Sending(TextPost(), page), default);

        Assert.False(outcome.Published);
        Assert.StartsWith("The LinkedIn account's sign-in could not be used: The account must be connected again", outcome.Error, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was published.", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(setup.LinkedIn.Calls);
    }

    [Fact]
    public async Task Tags_that_are_not_a_posts_tags_send_nothing()
    {
        var setup = new Setup(seen => throw new InvalidOperationException($"No call expected: {seen.Address}"));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);

        var outcome = await setup.Posts().PublishAsync(Sending(TextPost(tags: JsonDocument.Parse("""["#close","two"]""").RootElement), page), default);

        Assert.StartsWith("The post's hashtags cannot be sent:", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(setup.LinkedIn.Calls);
    }

    [Fact]
    public async Task A_carousel_is_rendered_uploaded_through_the_documents_api_and_posted_with_its_title()
    {
        var setup = new Setup(
            seen => seen.Address.EndsWith("/rest/documents?action=initializeUpload", StringComparison.Ordinal)
                ? Answer(HttpStatusCode.OK, new { value = new { uploadUrlExpiresAt = 1, uploadUrl = UploadAddress, document = "urn:li:document:D5510AQ" } })
                : Created("urn:li:share:7003"),
            _ => new HttpResponseMessage(HttpStatusCode.Created));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);

        var outcome = await setup.Carousels().PublishAsync(Sending(CarouselPost(), page), default);

        Assert.Equal(PublishOutcome.Done("urn:li:share:7003"), outcome);
        Assert.Equal(["https://api.linkedin.com/rest/documents?action=initializeUpload", "https://api.linkedin.com/rest/posts"], setup.LinkedIn.Calls.Select(c => c.Address));
        Assert.Equal("urn:li:organization:" + PageId, setup.LinkedIn.Calls[0].Json().GetProperty("initializeUploadRequest").GetProperty("owner").GetString());

        var upload = Assert.Single(setup.Uploads.Calls);
        Assert.Equal((HttpMethod.Put, UploadAddress, $"Bearer {AccessToken}"), (upload.Method, upload.Address, upload.Header("Authorization")));
        Assert.StartsWith("%PDF", upload.Body, StringComparison.Ordinal);

        var post = setup.LinkedIn.Calls[1].Json();
        Assert.Equal(("Shorter close", "urn:li:document:D5510AQ", "Shorter close"),
            (post.GetProperty("content").GetProperty("media").GetProperty("title").GetString(),
             post.GetProperty("content").GetProperty("media").GetProperty("id").GetString(),
             post.GetProperty("commentary").GetString()));
        setup.Rig.AssertNothingCarries([], UploadAddress, "PRIVATE-SIGNED");
    }

    [Fact]
    public async Task A_carousel_linkedin_would_not_take_is_never_posted()
    {
        var setup = new Setup(
            seen => seen.Address.EndsWith("/rest/documents?action=initializeUpload", StringComparison.Ordinal)
                ? Answer(HttpStatusCode.OK, new { value = new { uploadUrl = UploadAddress, document = "urn:li:document:D5510AQ" } })
                : throw new InvalidOperationException("Nothing is posted after a refused upload."),
            _ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);

        var outcome = await setup.Carousels().PublishAsync(Sending(CarouselPost(), page), default);

        Assert.Equal("LinkedIn refused the carousel's PDF (HTTP 403). Nothing was published.", outcome.Error);
        Assert.Single(setup.LinkedIn.Calls);
        setup.Rig.AssertNothingCarries([outcome.Error], UploadAddress, "PRIVATE-SIGNED");
    }

    [Fact]
    public async Task An_upload_address_off_linkedin_never_receives_the_carousel_or_the_token()
    {
        var setup = new Setup(_ => Answer(HttpStatusCode.OK, new { value = new { uploadUrl = "https://uploads.example.test/put", document = "urn:li:document:D1" } }));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);

        var outcome = await setup.Carousels().PublishAsync(Sending(CarouselPost(), page), default);

        Assert.StartsWith("LinkedIn's answer named an upload address that is not on linkedin.com", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(setup.Uploads.Calls);
    }

    [Fact]
    public async Task A_carousel_whose_slides_do_not_read_sends_nothing()
    {
        var setup = new Setup(seen => throw new InvalidOperationException($"No call expected: {seen.Address}"));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);
        var broken = CarouselPost() with { CarouselSlides = JsonDocument.Parse("[]").RootElement };

        var outcome = await setup.Carousels().PublishAsync(Sending(broken, page), default);

        Assert.Equal("The carousel has no slides. Nothing was published.", outcome.Error);
        Assert.Empty(setup.LinkedIn.Calls);
    }

    [Fact]
    public async Task Each_sends_one_kind_of_post_through_either_linkedin_account_and_needs_no_preparation()
    {
        var setup = new Setup(_ => Created("urn:li:share:1"));
        IPostPublisher posts = setup.Posts(), carousels = setup.Carousels();

        foreach (var account in new[] { SocialAccountPlatforms.LinkedInOrganization, SocialAccountPlatforms.LinkedInMember })
        {
            Assert.True(posts.Sends(account, PostTypes.AuthorityPost));
            Assert.True(carousels.Sends(account, PostTypes.CarouselPdf));
            Assert.False(posts.Sends(account, PostTypes.CarouselPdf));
            Assert.False(carousels.Sends(account, PostTypes.Article));
        }

        Assert.False(posts.Sends(SocialAccountPlatforms.Facebook, PostTypes.AuthorityPost));
        Assert.False(posts.NeedsPreparation || carousels.NeedsPreparation);
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => posts.PrepareAsync(Sending(TextPost(), page), default));
    }
}

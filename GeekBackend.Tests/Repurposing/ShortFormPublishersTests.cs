using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static GeekBackend.Tests.Repurposing.PublisherTestKit;
using Post = GeekApplication.Models.Publishing.Post;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The publishers for Stage 2's new places, each against a fake network (plans/screens.md, Stage 2 items 4 and 6). A LinkedIn text post
/// carries its link after its words and before its tags; a LinkedIn graphic uploads the JPEG the media server holds through the Images
/// API and posts it with its caption and link; a Facebook text post is the feed call with its link; a Facebook graphic is the photos call
/// with the media server's fetch address and its link after the caption; an Instagram graphic is the allowance, the container (kept from its
/// preparation, or made at its time), a bounded status check and the publish, and never carries the link. A refusal is said with nothing published, an answer that proves nothing may have
/// published, and no token or signed address reaches a failure or a log line.
/// </summary>
public sealed class ShortFormPublishersTests
{
    private const string PageId = "2414183";
    private const string FacebookPage = "100000000000001";
    private const string IgUser = "17841400000000001";
    private const string Container = "17900000000000042";
    private const string Link = "https://site.test/close_faster";
    private const string ImageUpload = "https://www.linkedin.com/dms-uploads/C4E10AQ/uploaded-image/0?ca=vector_feedshare&ut=PRIVATE-SIGNED";
    private static readonly string Graph = $"https://graph.facebook.test/{MetaOptions.GraphVersion}/";
    private static readonly Guid File = Guid.Parse("f1f1f1f1-0000-0000-0000-0000000000f1");

    /// <summary>The graphic's JPEG as the media server holds it: bytes no renderer makes, so the test can tell them from a drawn one.</summary>
    private static readonly byte[] StoredJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x10, 0x4A, 0x46, 0x49, 0x46, 0xFF, 0xD9];

    private sealed class Setup
    {
        public Rig Rig { get; } = new();
        public Network Platform { get; }
        public Network Uploads { get; }
        public Network Media { get; }
        public ServiceProvider Provider { get; }
        private readonly RepurposingMediaSettings _media = PublisherTestKit.Media();

        public Setup(Func<Seen, HttpResponseMessage> platform, Func<Seen, HttpResponseMessage>? uploads = null, Func<Seen, HttpResponseMessage>? media = null)
        {
            Platform = new Network(platform);
            Uploads = new Network(uploads ?? (seen => throw new InvalidOperationException($"No upload expected: {seen.Address}")));
            Media = new Network(media ?? Stored);
            var settings = _media;
            Provider = Rig.Services(services =>
            {
                services.AddTransient(_ => new LinkedInClient(new HttpClient(Platform) { BaseAddress = new Uri("https://api.linkedin.com/") }));
                services.AddTransient(sp => new LinkedInMediaUploader(sp.GetRequiredService<LinkedInClient>(), new HttpClient(Uploads)));
                services.AddTransient(_ => new MetaGraphClient(new HttpClient(Platform) { BaseAddress = new Uri("https://graph.facebook.test/") }));
                services.AddTransient<IVpsMediaClient>(sp => new VpsMediaClient(
                    new HttpClient(Media) { BaseAddress = settings.BaseUrl }, settings, new MediaUploadTokenSigner(settings, Rig.Clock),
                    sp.GetRequiredService<ILogger<VpsMediaClient>>()));
            });
        }

        private IServiceScopeFactory Scopes => Provider.GetRequiredService<IServiceScopeFactory>();
        private MediaUploadTokenSigner Signer() => new(_media, Rig.Clock);

        public LinkedInPostPublisher LinkedInPosts() => new(Scopes);
        public LinkedInGraphicPublisher LinkedInGraphics() => new(Scopes);
        public FacebookTextPostPublisher FacebookPosts() => new(Scopes);
        public FacebookGraphicPublisher FacebookGraphics() => new(Scopes, _media, Signer());
        public InstagramGraphicPublisher InstagramGraphics() => new(Scopes, _media, Signer(), TimeSpan.Zero);

        /// <summary>The fetch addresses the platform was handed, to show none of them reached a failure or a log line.</summary>
        public string[] FetchAddresses() => Platform.Calls
            .Select(c => c.Body is { } body && body.Contains("url=", StringComparison.Ordinal)
                ? body.Contains("image_url=", StringComparison.Ordinal) ? c.Form("image_url") : c.Form("url")
                : null)
            .Where(a => a is not null).Select(a => a!).ToArray();
    }

    /// <summary>The media server answering a fetch of the graphic's file, through a signed address only.</summary>
    private static HttpResponseMessage Stored(Seen seen)
    {
        if (seen.Method != HttpMethod.Get || !seen.Address.StartsWith(MediaServer + "m/", StringComparison.Ordinal))
            throw new InvalidOperationException($"No media call expected: {seen.Method} {seen.Address}");
        var content = new ByteArrayContent(StoredJpeg);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Created(string urn)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Created);
        response.Headers.Add("x-restli-id", urn);
        return response;
    }

    private static HttpResponseMessage Unexpected(Seen seen) => throw new InvalidOperationException($"No call expected: {seen.Method} {seen.Address}");

    private static Post Graphic(string platform, string? link = Link) =>
        Post(platform, PostTypes.Graphic, "Close in 4 days", "Daily matching cut the close to 4 days.", File) with { LinkUrl = link };

    private static Post TextPost(string platform, string? link = Link, JsonElement? tags = null) =>
        Post(platform, PostTypes.AuthorityPost, null, "Close (faster) every month.", hashtags: tags) with { LinkUrl = link };

    // ----- LinkedIn -----

    [Fact]
    public async Task A_linkedin_text_post_carries_its_link_after_its_words_and_before_its_tags_escaped_as_the_words_are()
    {
        var setup = new Setup(_ => Created("urn:li:share:7101"));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);

        var outcome = await setup.LinkedInPosts().PublishAsync(Sending(
            TextPost(PostPlatforms.LinkedIn, tags: JsonDocument.Parse("""["accounting","close","finance"]""").RootElement), page), default);

        Assert.Equal(PublishOutcome.Done("urn:li:share:7101"), outcome);
        Assert.Equal(
            "Close \\(faster\\) every month.\n\nhttps://site.test/close\\_faster\n\n{hashtag|\\#|accounting} {hashtag|\\#|close} {hashtag|\\#|finance}",
            Assert.Single(setup.Platform.Calls).Json().GetProperty("commentary").GetString());
    }

    [Fact]
    public async Task A_linkedin_graphic_uploads_the_jpeg_the_media_server_holds_through_the_images_api_and_posts_it_with_its_caption_and_link()
    {
        var setup = new Setup(
            seen => seen.Address.EndsWith("/rest/images?action=initializeUpload", StringComparison.Ordinal)
                ? Answer(HttpStatusCode.OK, new { value = new { uploadUrlExpiresAt = 1, uploadUrl = ImageUpload, image = "urn:li:image:C4E10AQ" } })
                : Created("urn:li:share:7102"),
            _ => new HttpResponseMessage(HttpStatusCode.Created));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);

        var outcome = await setup.LinkedInGraphics().PublishAsync(Sending(Graphic(PostPlatforms.LinkedIn), page), default);

        Assert.Equal(PublishOutcome.Done("urn:li:share:7102"), outcome);
        Assert.Equal(["https://api.linkedin.com/rest/images?action=initializeUpload", "https://api.linkedin.com/rest/posts"], setup.Platform.Calls.Select(c => c.Address));
        Assert.Equal("urn:li:organization:" + PageId, setup.Platform.Calls[0].Json().GetProperty("initializeUploadRequest").GetProperty("owner").GetString());

        var fetch = Assert.Single(setup.Media.Calls);
        Assert.StartsWith(MediaServer + "m/", fetch.Address, StringComparison.Ordinal);
        var upload = Assert.Single(setup.Uploads.Calls);
        Assert.Equal((HttpMethod.Put, ImageUpload, $"Bearer {AccessToken}"), (upload.Method, upload.Address, upload.Header("Authorization")));
        Assert.Equal(StoredJpeg.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), upload.Header("Content-Length"));

        var post = setup.Platform.Calls[1].Json();
        var media = post.GetProperty("content").GetProperty("media");
        Assert.Equal(("urn:li:image:C4E10AQ", "Close in 4 days"), (media.GetProperty("id").GetString(), media.GetProperty("altText").GetString()));
        Assert.False(media.TryGetProperty("title", out _));
        Assert.Equal("Daily matching cut the close to 4 days.\n\nhttps://site.test/close\\_faster", post.GetProperty("commentary").GetString());
        setup.Rig.AssertNothingCarries([], ImageUpload, "PRIVATE-SIGNED", fetch.Address[(MediaServer.Length + 2)..]);
    }

    [Fact]
    public async Task A_linkedin_graphic_whose_jpeg_cannot_be_fetched_fails_with_the_reason_and_nothing_reaches_linkedin()
    {
        var setup = new Setup(Unexpected, media: _ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInMember, "aBc-123_x");

        var outcome = await setup.LinkedInGraphics().PublishAsync(Sending(Graphic(PostPlatforms.LinkedIn), page), default);

        Assert.Equal("The graphic could not be fetched from the media server: The file is no longer on the media server. Nothing was published.", outcome.Error);
        Assert.Empty(setup.Platform.Calls);
        Assert.Empty(setup.Uploads.Calls);
    }

    [Fact]
    public async Task A_linkedin_graphic_linkedin_would_not_take_is_never_posted()
    {
        var setup = new Setup(
            seen => seen.Address.EndsWith("/rest/images?action=initializeUpload", StringComparison.Ordinal)
                ? Answer(HttpStatusCode.OK, new { value = new { uploadUrl = ImageUpload, image = "urn:li:image:C4E10AQ" } })
                : throw new InvalidOperationException("Nothing is posted after a refused upload."),
            _ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);

        var outcome = await setup.LinkedInGraphics().PublishAsync(Sending(Graphic(PostPlatforms.LinkedIn), page), default);

        Assert.False(outcome.Published);
        Assert.EndsWith("Nothing was published.", outcome.Error, StringComparison.Ordinal);
        Assert.Single(setup.Platform.Calls);
        setup.Rig.AssertNothingCarries([outcome.Error], ImageUpload, "PRIVATE-SIGNED");
    }

    // ----- Facebook -----

    [Fact]
    public async Task A_facebook_text_post_is_the_feed_call_with_its_words_and_its_link_and_answers_the_posts_id()
    {
        var setup = new Setup(seen => seen.Address == $"{Graph}{FacebookPage}/feed"
            ? Answer(HttpStatusCode.OK, new { id = $"{FacebookPage}_200000000000002" })
            : Unexpected(seen));
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, FacebookPage);

        var outcome = await setup.FacebookPosts().PublishAsync(Sending(TextPost(PostPlatforms.Facebook), page), default);

        Assert.Equal(PublishOutcome.Done($"{FacebookPage}_200000000000002"), outcome);
        var call = Assert.Single(setup.Platform.Calls);
        Assert.Equal((HttpMethod.Post, $"Bearer {AccessToken}"), (call.Method, call.Header("Authorization")));
        Assert.Equal(("Close (faster) every month.", Link), (call.Form("message"), call.Form("link")));
    }

    [Fact]
    public async Task A_facebook_text_post_with_no_link_is_its_words_alone()
    {
        var setup = new Setup(_ => Answer(HttpStatusCode.OK, new { id = $"{FacebookPage}_200000000000003" }));
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, FacebookPage);

        var outcome = await setup.FacebookPosts().PublishAsync(Sending(TextPost(PostPlatforms.Facebook, link: null), page), default);

        Assert.True(outcome.Published, outcome.Error);
        Assert.DoesNotContain("link=", Assert.Single(setup.Platform.Calls).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Facebooks_refusal_is_said_with_nothing_published_and_an_unclear_answer_may_have_published()
    {
        var refusing = new Setup(_ => PlatformTestKit.Json(HttpStatusCode.BadRequest, """{"error":{"message":"Invalid parameter","type":"OAuthException","code":100,"fbtrace_id":"AbC"}}"""));
        var page = refusing.Rig.Seed(SocialAccountPlatforms.Facebook, FacebookPage);
        var refused = await refusing.FacebookPosts().PublishAsync(Sending(TextPost(PostPlatforms.Facebook), page), default);

        Assert.Equal("Facebook refused the post. Meta refused the call (HTTP 400, error 100, trace AbC). Nothing was published.", refused.Error);
        refusing.Rig.AssertNothingCarries([refused.Error]);

        var unclear = new Setup(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var other = unclear.Rig.Seed(SocialAccountPlatforms.Facebook, FacebookPage);
        var maybe = await unclear.FacebookPosts().PublishAsync(Sending(TextPost(PostPlatforms.Facebook), other), default);

        Assert.EndsWith("It may have been published: check the Facebook account before scheduling it again.", maybe.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_facebook_graphic_is_the_photos_call_with_the_media_servers_fetch_address_and_its_link_after_its_caption()
    {
        var setup = new Setup(seen => seen.Address == $"{Graph}{FacebookPage}/photos"
            ? Answer(HttpStatusCode.OK, new { id = "300000000000004", post_id = $"{FacebookPage}_200000000000004" })
            : Unexpected(seen));
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, FacebookPage);

        var outcome = await setup.FacebookGraphics().PublishAsync(Sending(Graphic(PostPlatforms.Facebook), page), default);

        Assert.Equal(PublishOutcome.Done($"{FacebookPage}_200000000000004"), outcome);
        var call = Assert.Single(setup.Platform.Calls);
        Assert.Contains("name=source", call.Body, StringComparison.Ordinal);
        Assert.Contains($"Daily matching cut the close to 4 days.\n\n{Link}", call.Body, StringComparison.Ordinal);
        Assert.Single(setup.Media.Calls);
        setup.Rig.AssertNothingCarries([], setup.FetchAddresses());
    }

    [Fact]
    public async Task A_facebook_graphic_naming_no_file_sends_nothing()
    {
        var setup = new Setup(Unexpected);
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, FacebookPage);

        var outcome = await setup.FacebookGraphics().PublishAsync(Sending(Graphic(PostPlatforms.Facebook) with { MediaId = null }, page), default);

        Assert.Equal("The graphic names no file on the media server. Nothing was published.", outcome.Error);
        Assert.Empty(setup.Platform.Calls);
    }

    // ----- Instagram -----

    private static Func<Seen, HttpResponseMessage> Instagram(string status = "FINISHED", long used = 3) => Instagram(_ => status, used);

    private static Func<Seen, HttpResponseMessage> Instagram(Func<int, string> statusOnCheck, long used = 3)
    {
        var checks = 0;
        return seen => seen.Address switch
        {
            var a when a == $"{Graph}{IgUser}/content_publishing_limit?fields=quota_usage%2Cconfig" =>
                Answer(HttpStatusCode.OK, new { data = new[] { new { quota_usage = used, config = new { quota_total = 100, quota_duration = 86400 } } } }),
            var a when a == $"{Graph}{IgUser}/media" => Answer(HttpStatusCode.OK, new { id = Container }),
            var a when a == $"{Graph}{Container}?fields=status_code%2Cstatus" => StatusAnswer(statusOnCheck(++checks)),
            var a when a == $"{Graph}{IgUser}/media_publish" => Answer(HttpStatusCode.OK, new { id = "17950000000000099" }),
            _ => Unexpected(seen),
        };
    }

    private static HttpResponseMessage StatusAnswer(string status) => Answer(HttpStatusCode.OK, new { status_code = status, status, id = Container });

    [Fact]
    public async Task An_unprepared_instagram_graphic_reads_the_allowance_makes_a_container_from_the_fetch_address_checks_it_and_publishes_it_without_the_link()
    {
        var setup = new Setup(Instagram());
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var outcome = await setup.InstagramGraphics().PublishAsync(Sending(Graphic(PostPlatforms.Instagram), account), default);

        Assert.Equal(PublishOutcome.Done("17950000000000099"), outcome);
        Assert.Equal(
            [$"{Graph}{IgUser}/content_publishing_limit?fields=quota_usage%2Cconfig", $"{Graph}{IgUser}/media", $"{Graph}{Container}?fields=status_code%2Cstatus", $"{Graph}{IgUser}/media_publish"],
            setup.Platform.Calls.Select(c => c.Address));
        var container = setup.Platform.Calls[1];
        Assert.StartsWith($"{MediaServer}m/", container.Form("image_url"), StringComparison.Ordinal);
        Assert.Equal("Daily matching cut the close to 4 days.", container.Form("caption"));
        Assert.DoesNotContain("close_faster", Uri.UnescapeDataString(container.Body!), StringComparison.Ordinal);
        Assert.Equal(Container, setup.Platform.Calls[3].Form("creation_id"));
        setup.Rig.AssertNothingCarries([], setup.FetchAddresses());
    }

    [Fact]
    public async Task An_instagram_graphic_still_processing_after_the_bounded_checks_fails_naming_metas_status_and_is_not_published()
    {
        var setup = new Setup(Instagram("IN_PROGRESS"));
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var outcome = await setup.InstagramGraphics().PublishAsync(Sending(Graphic(PostPlatforms.Instagram), account), default);

        Assert.Equal("Instagram had not finished preparing the graphic after 5 checks: its status was IN_PROGRESS: IN_PROGRESS. Nothing was published. Try Send now in a few minutes.", outcome.Error);
        Assert.Equal(PostFailureKinds.StillProcessing, outcome.FailureKind);
        Assert.DoesNotContain(setup.Platform.Calls, c => c.Address.EndsWith("/media_publish", StringComparison.Ordinal));
        Assert.Equal(InstagramContainerReadiness.MaxChecks, setup.Platform.Calls.Count(c => c.Address.Contains("status_code", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task An_instagram_graphic_still_processing_on_the_first_check_is_published_once_meta_finishes()
    {
        var setup = new Setup(Instagram(check => check < 3 ? "IN_PROGRESS" : "FINISHED"));
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var outcome = await setup.InstagramGraphics().PublishAsync(Sending(Graphic(PostPlatforms.Instagram), account), default);

        Assert.Equal(PublishOutcome.Done("17950000000000099"), outcome);
        Assert.Equal(3, setup.Platform.Calls.Count(c => c.Address.Contains("status_code", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task An_instagram_graphic_is_prepared_ahead_as_a_container_and_its_send_publishes_that_container_without_making_another()
    {
        var setup = new Setup(Instagram());
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);
        var publisher = setup.InstagramGraphics();

        var prepared = await publisher.PrepareAsync(Sending(Graphic(PostPlatforms.Instagram), account), default);
        Assert.Equal(Container, prepared);
        Assert.Equal([$"{Graph}{IgUser}/media"], setup.Platform.Calls.Select(c => c.Address));

        var outcome = await publisher.PublishAsync(Sending(Graphic(PostPlatforms.Instagram) with { PlatformMediaId = prepared }, account), default);

        Assert.Equal(PublishOutcome.Done("17950000000000099"), outcome);
        Assert.Single(setup.Platform.Calls, c => c.Address == $"{Graph}{IgUser}/media");
        Assert.Equal(Container, setup.Platform.Calls[^1].Form("creation_id"));
    }

    [Fact]
    public async Task An_instagram_graphic_with_a_kept_id_meta_never_writes_is_not_sent()
    {
        var setup = new Setup(Instagram());
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var outcome = await setup.InstagramGraphics().PublishAsync(Sending(Graphic(PostPlatforms.Instagram) with { PlatformMediaId = "../me" }, account), default);

        Assert.False(outcome.Published);
        Assert.DoesNotContain(setup.Platform.Calls, c => c.Address.EndsWith("/media", StringComparison.Ordinal) || c.Address.EndsWith("/media_publish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_instagram_account_that_has_spent_its_allowance_makes_no_container()
    {
        var setup = new Setup(Instagram(used: 100));
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var outcome = await setup.InstagramGraphics().PublishAsync(Sending(Graphic(PostPlatforms.Instagram), account), default);

        Assert.Equal("This Instagram account has published 100 of the 100 posts Instagram allows in 24 hours. Nothing was published.", outcome.Error);
        Assert.Single(setup.Platform.Calls);
    }

    // ----- Which publisher sends what -----

    [Fact]
    public void Each_sends_one_kind_of_post_through_its_accounts_and_only_the_instagram_graphic_is_prepared_ahead()
    {
        var setup = new Setup(Unexpected);
        IPostPublisher linkedIn = setup.LinkedInGraphics(), facebookPosts = setup.FacebookPosts(), facebookGraphics = setup.FacebookGraphics(),
            instagram = setup.InstagramGraphics();

        Assert.True(linkedIn.Sends(SocialAccountPlatforms.LinkedInOrganization, PostTypes.Graphic));
        Assert.True(linkedIn.Sends(SocialAccountPlatforms.LinkedInMember, PostTypes.Graphic));
        Assert.True(facebookPosts.Sends(SocialAccountPlatforms.Facebook, PostTypes.AuthorityPost));
        Assert.True(facebookGraphics.Sends(SocialAccountPlatforms.Facebook, PostTypes.Graphic));
        Assert.True(instagram.Sends(SocialAccountPlatforms.Instagram, PostTypes.Graphic));
        Assert.False(facebookPosts.Sends(SocialAccountPlatforms.Instagram, PostTypes.AuthorityPost));
        Assert.False(instagram.Sends(SocialAccountPlatforms.Instagram, PostTypes.AuthorityPost));
        Assert.False(linkedIn.NeedsPreparation || facebookPosts.NeedsPreparation || facebookGraphics.NeedsPreparation);
        Assert.True(instagram.NeedsPreparation);
        Assert.False(instagram.SendNowWaitsForPreparation);
    }

    [Fact]
    public void An_instagram_graphic_is_prepared_ahead_but_send_now_does_not_wait_for_it()
    {
        var setup = new Setup(Unexpected);
        var publishers = new PostPublishers([setup.InstagramGraphics()]);

        Assert.True(publishers.NeedsPreparation(PostPlatforms.Instagram, PostTypes.Graphic));
        Assert.False(publishers.SendNowWaitsForPreparation(PostPlatforms.Instagram, PostTypes.Graphic));
    }
}

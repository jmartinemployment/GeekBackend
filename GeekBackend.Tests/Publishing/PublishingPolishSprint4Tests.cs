using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Scheduling;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.YouTube;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Post = GeekApplication.Models.Publishing.Post;
using SocialAccount = GeekApplication.Models.Publishing.SocialAccount;
using SocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;
using ConnectSocialAccountCommand = GeekApplication.Models.Publishing.ConnectSocialAccountCommand;

namespace GeekBackend.Tests.Publishing;

public sealed class PublishingPolishSprint4Tests
{
    private static readonly Guid WorkspaceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid WorkspaceB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid AccountId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid DraftId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 16, 0, 0, TimeSpan.Zero);

    // ----- 1. Migration 0139 invariants -----

    [Fact]
    public void Migration_0139_is_additive_idempotent_and_contains_no_tenant_reference()
    {
        var path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "GeekRepository", "Migrations", "Sql", "0139_publishing_polish_and_quota.sql"));
        var sql = File.ReadAllText(path);

        Assert.DoesNotContain("DROP TABLE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(new Regex(@"tenant", RegexOptions.IgnoreCase), sql);
        Assert.Contains("ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS first_comment_text", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS first_comment_platform_id", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS first_comment_status", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS utm_params_json", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS validation_content_hash", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS media_preflight_json", sql, StringComparison.Ordinal);
        Assert.Contains("'carousel_images'", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS geek_publishing.youtube_quota_ledger", sql, StringComparison.Ordinal);
    }

    // ----- 2. UtmLinkBuilder edge cases -----

    [Fact]
    public void UtmLinkBuilder_merges_existing_query_preserves_fragment_and_excludes_instagram()
    {
        var utmJson = UtmLinkBuilder.NormalizeForStorage(
            "https://geekatyourspot.com/pricing?ref=nav&utm_source=old#plans",
            new UtmParams(Campaign: "q4-launch"),
            PostPlatforms.LinkedIn,
            DraftId);

        var built = UtmLinkBuilder.Build(
            "https://geekatyourspot.com/pricing?ref=nav&utm_source=old#plans",
            utmJson,
            PostPlatforms.LinkedIn,
            DraftId);

        Assert.NotNull(built);
        Assert.StartsWith("https://geekatyourspot.com/pricing?", built, StringComparison.Ordinal);
        Assert.Contains("ref=nav", built, StringComparison.Ordinal);
        Assert.Contains("utm_source=linkedin", built, StringComparison.Ordinal);
        Assert.Contains("utm_medium=social", built, StringComparison.Ordinal);
        Assert.Contains("utm_campaign=q4-launch", built, StringComparison.Ordinal);
        Assert.Contains($"utm_content={DraftId:D}", built, StringComparison.Ordinal);
        Assert.DoesNotContain("utm_source=old", built, StringComparison.Ordinal);
        Assert.EndsWith("#plans", built, StringComparison.Ordinal);

        // Instagram must never receive a caption URL or stored UTM params.
        Assert.Null(UtmLinkBuilder.NormalizeForStorage("https://geekatyourspot.com/pricing", new UtmParams(Campaign: "q4"), PostPlatforms.Instagram, DraftId));
        Assert.Null(UtmLinkBuilder.Build("https://geekatyourspot.com/pricing", utmJson, PostPlatforms.Instagram, DraftId));

        // Null UTM json returns trimmed link unchanged for non-Instagram platforms.
        Assert.Equal("https://geekatyourspot.com/pricing", UtmLinkBuilder.Build("  https://geekatyourspot.com/pricing  ", (JsonElement?)null, PostPlatforms.Facebook, DraftId));
    }

    [Fact]
    public void UtmLinkBuilder_standardizes_values_and_supports_canonical_and_short_keys()
    {
        var normalized = UtmLinkBuilder.NormalizeForStorage(
            "https://geekatyourspot.com/book",
            new UtmParams(Source: "  LinkedIn Page ", Medium: " Organic Social ", Campaign: " Q4 Launch 2026 ", Content: " Hero CTA ", Term: " Small Business "),
            PostPlatforms.GoogleBusiness,
            DraftId);

        Assert.NotNull(normalized);
        var built = UtmLinkBuilder.Build("https://geekatyourspot.com/book", normalized, PostPlatforms.GoogleBusiness, DraftId);
        Assert.NotNull(built);
        Assert.Contains("utm_source=linkedin-page", built, StringComparison.Ordinal);
        Assert.Contains("utm_medium=organic-social", built, StringComparison.Ordinal);
        Assert.Contains("utm_campaign=q4-launch-2026", built, StringComparison.Ordinal);
        Assert.Contains("utm_content=hero-cta", built, StringComparison.Ordinal);
        Assert.Contains("utm_term=small-business", built, StringComparison.Ordinal);

        // ParseParams reads both canonical utm_* and short keys and standardizes their values.
        using var shortDoc = JsonDocument.Parse("""{"source":"Google Business","medium":"Local Post","campaign":"Winter Promo"}""");
        var parsed = UtmLinkBuilder.ParseParams(shortDoc.RootElement);
        Assert.Equal("google-business", parsed.Source);
        Assert.Equal("local-post", parsed.Medium);
        Assert.Equal("winter-promo", parsed.Campaign);
    }

    // ----- 3. MediaPreflightInspector limits across all 4 channels -----

    [Fact]
    public void MediaPreflightInspector_enforces_instagram_facebook_linkedin_and_youtube_limits()
    {
        // Instagram: PNG rejected, > 8MB rejected, aspect ratio out of bounds rejected; a caption URL is only a note, never a block.
        var igBad = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.Instagram,
            PostTypes.Graphic,
            "Headline",
            "Check out https://example.com right now",
            Guid.NewGuid(),
            null,
            Now.AddHours(2),
            Asset: new MediaAssetFacts("image/png", MediaPreflightInspector.InstagramMaxImageBytes + 1, 1000, 2000)),
            Now);
        Assert.False(igBad.Passed);
        Assert.DoesNotContain(igBad.Violations, v => v.Code.StartsWith("IG_CAPTION_URL", StringComparison.Ordinal));
        Assert.Contains(igBad.Notes!, v => v.Code == "IG_CAPTION_URL_NOT_CLICKABLE");
        Assert.Contains(igBad.Violations, v => v.Code == "IG_JPEG_ONLY");
        Assert.Contains(igBad.Violations, v => v.Code == "IG_IMAGE_TOO_LARGE");
        Assert.Contains(igBad.Violations, v => v.Code == "IG_ASPECT_RATIO_OUT_OF_RANGE");

        // Instagram Reel < 30 min lead rejected.
        var igReelTooSoon = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.Instagram,
            PostTypes.ShortVideo,
            null,
            "Clean caption without links.",
            Guid.NewGuid(),
            null,
            Now.AddMinutes(10)),
            Now);
        Assert.False(igReelTooSoon.Passed);
        Assert.Contains(igReelTooSoon.Violations, v => v.Code == "IG_REEL_LEAD_TIME");

        // Instagram valid 4:5 JPEG graphic passes.
        var igOk = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.Instagram,
            PostTypes.Graphic,
            "Headline",
            "Clean caption pointing to link in bio.",
            Guid.NewGuid(),
            null,
            Now.AddHours(2),
            Asset: new MediaAssetFacts("image/jpeg", 512_000, 1080, 1350)),
            Now);
        Assert.True(igOk.Passed);

        // Plain URL text (no https:// or www.) in an ad caption passes on every platform. Clickable links (https://, http://, www.)
        // are blocked on the other ad platforms; on Instagram they publish as plain text (Jeff, 16 Dec 2026), so they only add a note.
        var igPlainUrlOk = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.Instagram,
            PostTypes.Graphic,
            "Headline",
            "Gusto keeps payroll on time with Geek @ Your Spot.\n\nLearn more: geekatyourspot.com/tools/accounting/gusto\n\nGet Your Free AI Assessment\ngeekatyourspot.com",
            Guid.NewGuid(),
            null,
            Now.AddHours(2),
            Asset: new MediaAssetFacts("image/jpeg", 512_000, 1080, 1350)),
            Now);
        Assert.True(igPlainUrlOk.Passed);

        var igLinkNoted = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.Instagram,
            PostTypes.Graphic,
            "Headline",
            "Gusto keeps payroll on time with Geek @ Your Spot.\n\nLearn more: https://geekatyourspot.com/tools/accounting/gusto",
            Guid.NewGuid(),
            null,
            Now.AddHours(2),
            Asset: new MediaAssetFacts("image/jpeg", 512_000, 1080, 1350)),
            Now);
        Assert.True(igLinkNoted.Passed);
        Assert.Empty(igLinkNoted.Violations);
        Assert.Contains(igLinkNoted.Notes!, v => v.Code == "IG_CAPTION_URL_NOT_CLICKABLE");

        var fbAdLinkBlocked = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.Facebook,
            PostTypes.Graphic,
            "Headline",
            "Gusto keeps payroll on time with Geek @ Your Spot.\n\nLearn more: https://geekatyourspot.com/tools/accounting/gusto",
            Guid.NewGuid(),
            null,
            Now.AddHours(2),
            Asset: new MediaAssetFacts("image/jpeg", 512_000, 1080, 1080)),
            Now);
        Assert.False(fbAdLinkBlocked.Passed);
        Assert.Contains(fbAdLinkBlocked.Violations, v => v.Code == "AD_CAPTION_LINK_DISALLOWED");

        var gbpAdPlainUrlOk = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.GoogleBusiness,
            PostTypes.Graphic,
            "Headline",
            "Gusto keeps payroll on time with Geek @ Your Spot.\n\nLearn more: geekatyourspot.com/tools/accounting/gusto\n\nGet Your Free AI Assessment\ngeekatyourspot.com",
            Guid.NewGuid(),
            null,
            Now.AddHours(2),
            Asset: new MediaAssetFacts("image/jpeg", 512_000, 1200, 900)),
            Now);
        Assert.True(gbpAdPlainUrlOk.Passed);

        // Instagram carousel_images: 1 slide rejected, 3 slides passes.
        var oneSlide = JsonSerializer.SerializeToElement(new[] { new CarouselSlide("Cover", "One line") });
        var igCarouselBad = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.Instagram, PostTypes.CarouselImages, "Deck", "Swipe through.", null, oneSlide, Now.AddHours(1)), Now);
        Assert.False(igCarouselBad.Passed);
        Assert.Contains(igCarouselBad.Violations, v => v.Code == "IG_CAROUSEL_SLIDE_COUNT");

        var threeSlides = JsonSerializer.SerializeToElement(new[]
        {
            new CarouselSlide("Cover", "One line"),
            new CarouselSlide("Point 1", "Detail"),
            new CarouselSlide("Next", "Action"),
        });
        var igCarouselOk = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.Instagram, PostTypes.CarouselImages, "Deck", "Swipe through.", null, threeSlides, Now.AddHours(1)), Now);
        Assert.True(igCarouselOk.Passed);

        // Facebook: JPEG/PNG <= 10MB passes; > 10MB or WebP rejected.
        var fbBad = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.Facebook, PostTypes.Graphic, null, "Caption", Guid.NewGuid(), null, Now.AddHours(1),
            Asset: new MediaAssetFacts("image/webp", MediaPreflightInspector.FacebookMaxImageBytes + 1, 1080, 1080)), Now);
        Assert.False(fbBad.Passed);
        Assert.Contains(fbBad.Violations, v => v.Code == "FB_IMAGE_FORMAT");
        Assert.Contains(fbBad.Violations, v => v.Code == "FB_IMAGE_TOO_LARGE");

        // LinkedIn PDF: > 100 MB or > 300 pages rejected.
        var liPdfBad = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.LinkedIn, PostTypes.CarouselPdf, "Deck", "Commentary", Guid.NewGuid(), threeSlides, Now.AddHours(1),
            Asset: new MediaAssetFacts("application/pdf", MediaPreflightInspector.LinkedInMaxPdfBytes + 1, PdfPageCount: 301)), Now);
        Assert.False(liPdfBad.Passed);
        Assert.Contains(liPdfBad.Violations, v => v.Code == "LI_PDF_TOO_LARGE");
        Assert.Contains(liPdfBad.Violations, v => v.Code == "LI_PDF_TOO_MANY_PAGES");

        // YouTube: title with '<', description > 5000 bytes, missing YouTube settings rejected.
        var ytBad = MediaPreflightInspector.Evaluate(new MediaPreflightInput(
            PostPlatforms.YouTube, PostTypes.ShortVideo, "Bad <title>", new string('a', 5005), Guid.NewGuid(), null, Now.AddHours(1), YouTube: null), Now);
        Assert.False(ytBad.Passed);
        Assert.Contains(ytBad.Violations, v => v.Code == "YT_TITLE_INVALID");
        Assert.Contains(ytBad.Violations, v => v.Code == "YT_DESCRIPTION_INVALID");
        Assert.Contains(ytBad.Violations, v => v.Code == "YT_SETTINGS_REQUIRED");
    }

    // ----- 4. Pre-publish hash tamper block & Brand Brain guardrail gate in PostSendWork -----

    [Fact]
    public async Task PostSendWork_blocks_tampered_content_hash_and_never_calls_publisher()
    {
        var approvedHash = UnifiedCopyGuardrail.ComputeContentHash(PostPlatforms.LinkedIn, "bodyText", "Original approved copy.");
        var tamperedPost = SamplePost(
            PostPlatforms.LinkedIn,
            PostTypes.AuthorityPost,
            bodyText: "Tampered post body changed after approval.",
            validationContentHash: approvedHash);

        var publisher = new RecordingPublisher(SocialAccountPlatforms.LinkedInOrganization, PostTypes.AuthorityPost);
        var (sender, sendingStore, notifier, stepFailures) = BuildPostSendWork(tamperedPost, SocialAccountPlatforms.LinkedInOrganization, publisher);

        var released = await sender.ReleaseAsync(tamperedPost);

        Assert.True(released.IsSuccess);
        Assert.Equal(PostStatuses.Failed, released.Value!.Status);
        Assert.Equal(PostFailureKinds.Rejected, released.Value.FailureKind);
        Assert.Equal(0, publisher.PublishCalls);
        Assert.Single(stepFailures.Recorded);
        Assert.Equal(PublishingFailureCodes.ContentHashMismatch, stepFailures.Recorded[0].Code);
        Assert.Contains(notifier.Updates, u => u.PostId == tamperedPost.Id && u.Status == PostStatuses.Failed);
        Assert.Equal(PostFailureKinds.Rejected, sendingStore.LastFinish?.FailureKind);
    }

    [Fact]
    public async Task PostSendWork_blocks_brand_policy_violation_and_never_calls_publisher()
    {
        var body = "We help SMBs close books faster.";
        var hash = UnifiedCopyGuardrail.ComputeContentHash(PostPlatforms.LinkedIn, "bodyText", body);
        var post = SamplePost(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, bodyText: body, validationContentHash: hash);

        var publisher = new RecordingPublisher(SocialAccountPlatforms.LinkedInOrganization, PostTypes.AuthorityPost);
        var brand = new FakeBrandBrainStore(WorkspaceBrandPolicy.OperatorDefault(WorkspaceId));
        var (sender, _, notifier, stepFailures) = BuildPostSendWork(post, SocialAccountPlatforms.LinkedInOrganization, publisher, brand);

        var released = await sender.ReleaseAsync(post);

        Assert.True(released.IsSuccess);
        Assert.Equal(PostStatuses.Failed, released.Value!.Status);
        Assert.Equal(PostFailureKinds.Rejected, released.Value.FailureKind);
        Assert.Equal(0, publisher.PublishCalls);
        Assert.Single(stepFailures.Recorded);
        Assert.Equal(PublishingFailureCodes.CopyGuardrailBlocked, stepFailures.Recorded[0].Code);
        Assert.Contains(notifier.Updates, u => u.PostId == post.Id && u.Status == PostStatuses.Failed);
    }

    // ----- 5. LinkedIn & Facebook first-comment chaining (success + comment failure isolation) -----

    [Fact]
    public async Task LinkedInPostPublisher_chains_first_comment_and_applies_deterministic_utms()
    {
        var requests = new List<(string Url, string Body, string? Version)>();
        var http = new HttpClient(new StubHttpHandler((req, body) =>
        {
            var version = req.Headers.TryGetValues("Linkedin-Version", out var v) ? v.FirstOrDefault() : null;
            requests.Add((req.RequestUri!.PathAndQuery, body, version));

            if (req.RequestUri.AbsolutePath.EndsWith("/rest/posts", StringComparison.Ordinal))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Created);
                resp.Headers.Add("x-restli-id", "urn:li:share:99887766");
                return resp;
            }
            if (req.RequestUri.AbsolutePath.Contains("/rest/socialActions/", StringComparison.Ordinal))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Created);
                resp.Headers.Add("x-restli-id", "urn:li:comment:(urn:li:share:99887766,554433)");
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://api.linkedin.com/"),
        };

        var utmJson = UtmLinkBuilder.NormalizeForStorage("https://geekatyourspot.com/guide", new UtmParams(Campaign: "sprint4"), PostPlatforms.LinkedIn, DraftId);
        var post = SamplePost(
            PostPlatforms.LinkedIn,
            PostTypes.AuthorityPost,
            bodyText: "Here is our quarterly checklist.",
            linkUrl: "https://geekatyourspot.com/guide",
            firstCommentText: "Full template is linked in the post above.",
            utmParamsJson: utmJson);

        var services = BuildPublisherServices(
            SocialAccountPlatforms.LinkedInOrganization,
            "123456",
            linkedInClient: new LinkedInClient(http));

        var publisher = new LinkedInPostPublisher(services.GetRequiredService<IServiceScopeFactory>());
        var outcome = await publisher.PublishAsync(new PostForSending(post, SampleAccount(SocialAccountPlatforms.LinkedInOrganization, "123456")), CancellationToken.None);

        Assert.True(outcome.Published);
        Assert.Equal("urn:li:share:99887766", outcome.PlatformPostId);
        Assert.Equal("urn:li:comment:(urn:li:share:99887766,554433)", outcome.FirstCommentPlatformId);
        Assert.Equal(FirstCommentStatuses.Published, outcome.FirstCommentStatus);
        Assert.Equal(2, requests.Count);
        Assert.Contains("utm\\\\_source=linkedin", requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("utm\\\\_campaign=sprint4", requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("/rest/socialActions/urn%3Ali%3Ashare%3A99887766/comments", requests[1].Url, StringComparison.Ordinal);
        Assert.Equal(LinkedInClient.ApiVersion, requests[1].Version);
    }

    [Fact]
    public async Task LinkedInPostPublisher_isolates_first_comment_failure_without_failing_main_post()
    {
        var postCalls = 0;
        var http = new HttpClient(new StubHttpHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/rest/posts", StringComparison.Ordinal))
            {
                postCalls++;
                var resp = new HttpResponseMessage(HttpStatusCode.Created);
                resp.Headers.Add("x-restli-id", "urn:li:share:11223344");
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"code":"ACCESS_DENIED"}""", Encoding.UTF8, "application/json"),
            };
        }))
        {
            BaseAddress = new Uri("https://api.linkedin.com/"),
        };

        var stepFailures = new FakeStepFailureStore();
        var services = BuildPublisherServices(
            SocialAccountPlatforms.LinkedInOrganization,
            "123456",
            linkedInClient: new LinkedInClient(http),
            stepFailures: stepFailures);

        var post = SamplePost(
            PostPlatforms.LinkedIn,
            PostTypes.AuthorityPost,
            bodyText: "Main post body.",
            firstCommentText: "Follow up comment.");

        var publisher = new LinkedInPostPublisher(services.GetRequiredService<IServiceScopeFactory>());
        var outcome = await publisher.PublishAsync(new PostForSending(post, SampleAccount(SocialAccountPlatforms.LinkedInOrganization, "123456")), CancellationToken.None);

        Assert.True(outcome.Published);
        Assert.Equal("urn:li:share:11223344", outcome.PlatformPostId);
        Assert.Null(outcome.FirstCommentPlatformId);
        Assert.Equal(FirstCommentStatuses.Failed, outcome.FirstCommentStatus);
        Assert.Equal(1, postCalls);
        Assert.Single(stepFailures.Recorded);
        Assert.Equal("linkedin_first_comment", stepFailures.Recorded[0].Step);
    }

    [Fact]
    public async Task FacebookTextPostPublisher_chains_first_comment_and_isolates_comment_failure()
    {
        var calls = new List<(string Url, string Body)>();
        var failComment = false;
        var http = new HttpClient(new StubHttpHandler((req, body) =>
        {
            calls.Add((req.RequestUri!.PathAndQuery, body));
            if (req.RequestUri.AbsolutePath.EndsWith("/987654321/feed", StringComparison.Ordinal))
                return JsonResponse("""{"id":"987654321_100200300"}""");
            if (req.RequestUri.AbsolutePath.EndsWith("/987654321_100200300/comments", StringComparison.Ordinal))
            {
                return failComment
                    ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":{"code":100,"message":"Bad request"}}""", Encoding.UTF8, "application/json") }
                    : JsonResponse("""{"id":"987654321_555666"}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://graph.facebook.com/v22.0/"),
        };

        var stepFailures = new FakeStepFailureStore();
        var services = BuildPublisherServices(
            SocialAccountPlatforms.Facebook,
            "987654321",
            metaGraph: new MetaGraphClient(http),
            stepFailures: stepFailures);

        var utmJson = UtmLinkBuilder.NormalizeForStorage("https://geekatyourspot.com/offer", new UtmParams(Campaign: "fb-test"), PostPlatforms.Facebook, DraftId);
        var post = SamplePost(
            PostPlatforms.Facebook,
            PostTypes.AuthorityPost,
            bodyText: "New post on Facebook.",
            linkUrl: "https://geekatyourspot.com/offer",
            firstCommentText: "Drop your questions below.",
            utmParamsJson: utmJson);

        var publisher = new FacebookTextPostPublisher(services.GetRequiredService<IServiceScopeFactory>());
        var okOutcome = await publisher.PublishAsync(new PostForSending(post, SampleAccount(SocialAccountPlatforms.Facebook, "987654321")), CancellationToken.None);

        Assert.True(okOutcome.Published);
        Assert.Equal("987654321_100200300", okOutcome.PlatformPostId);
        Assert.Equal("987654321_555666", okOutcome.FirstCommentPlatformId);
        Assert.Equal(FirstCommentStatuses.Published, okOutcome.FirstCommentStatus);
        Assert.Contains("utm_source%3Dfacebook", calls[0].Body, StringComparison.Ordinal);

        // Now verify comment failure leaves main post published and logs step_failure.
        failComment = true;
        var isolatedOutcome = await publisher.PublishAsync(new PostForSending(post, SampleAccount(SocialAccountPlatforms.Facebook, "987654321")), CancellationToken.None);
        Assert.True(isolatedOutcome.Published);
        Assert.Equal("987654321_100200300", isolatedOutcome.PlatformPostId);
        Assert.Equal(FirstCommentStatuses.Failed, isolatedOutcome.FirstCommentStatus);
        Assert.Single(stepFailures.Recorded);
        Assert.Equal("facebook_first_comment", stepFailures.Recorded[0].Step);
    }

    // ----- 6. InstagramCarouselPublisher container sequence & quota gate -----

    [Fact]
    public async Task InstagramCarouselPublisher_blocks_with_QUOTA_EXCEEDED_before_creating_containers()
    {
        var calls = new List<string>();
        var http = new HttpClient(new StubHttpHandler((req, _) =>
        {
            calls.Add($"{req.Method} {req.RequestUri!.AbsolutePath}");
            if (req.RequestUri.AbsolutePath.EndsWith("/17841400001/content_publishing_limit", StringComparison.Ordinal))
                return JsonResponse("""{"data":[{"quota_usage":50,"config":{"quota_total":50}}]}""");
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }))
        {
            BaseAddress = new Uri("https://graph.facebook.com/v22.0/"),
        };

        var stepFailures = new FakeStepFailureStore();
        var vpsMedia = new FakeVpsMediaClient();
        var services = BuildPublisherServices(
            SocialAccountPlatforms.Instagram,
            "17841400001",
            metaGraph: new MetaGraphClient(http),
            vpsMedia: vpsMedia,
            stepFailures: stepFailures);

        var mediaSettings = TestMediaSettings();
        var signer = new MediaUploadTokenSigner(mediaSettings, TimeProvider.System);
        var publisher = new InstagramCarouselPublisher(
            services.GetRequiredService<IServiceScopeFactory>(),
            mediaSettings,
            signer,
            Options.Create(new CompanyProfileOptions()),
            new FakeSlideRenderer(3),
            TimeSpan.Zero);

        var post = SampleInstagramCarouselPost(3);
        var outcome = await publisher.PublishAsync(new PostForSending(post, SampleAccount(SocialAccountPlatforms.Instagram, "17841400001")), CancellationToken.None);

        Assert.False(outcome.Published);
        Assert.Equal(PostFailureKinds.Rejected, outcome.FailureKind);
        Assert.Contains(PublishingFailureCodes.QuotaExceeded, outcome.Error, StringComparison.Ordinal);
        Assert.Single(calls); // Only the quota check ran; zero containers created.
        Assert.Empty(vpsMedia.UploadedIds);
        Assert.Single(stepFailures.Recorded);
        Assert.Equal(PublishingFailureCodes.QuotaExceeded, stepFailures.Recorded[0].Code);
    }

    [Fact]
    public async Task InstagramCarouselPublisher_runs_full_child_parent_status_publish_sequence_and_cleans_up_slides()
    {
        var calls = new List<(string Method, string Path, string Body)>();
        var childCounter = 0;
        var statusChecks = 0;

        var http = new HttpClient(new StubHttpHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            calls.Add((req.Method.Method, path, body));

            if (path.EndsWith("/17841400001/content_publishing_limit", StringComparison.Ordinal))
                return JsonResponse("""{"data":[{"quota_usage":2,"config":{"quota_total":50}}]}""");

            if (path.EndsWith("/17841400001/media", StringComparison.Ordinal))
            {
                if (body.Contains("is_carousel_item=true", StringComparison.Ordinal))
                {
                    childCounter++;
                    return JsonResponse($$"""{"id":"9000{{childCounter}}"}""");
                }
                if (body.Contains("media_type=CAROUSEL", StringComparison.Ordinal))
                {
                    return JsonResponse("""{"id":"990001"}""");
                }
            }

            if (path.EndsWith("/990001", StringComparison.Ordinal))
            {
                statusChecks++;
                return statusChecks == 1
                    ? JsonResponse("""{"status_code":"IN_PROGRESS"}""")
                    : JsonResponse("""{"status_code":"FINISHED"}""");
            }

            if (path.EndsWith("/17841400001/media_publish", StringComparison.Ordinal))
                return JsonResponse("""{"id":"17999888777"}""");

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://graph.facebook.com/v22.0/"),
        };

        var vpsMedia = new FakeVpsMediaClient();
        var services = BuildPublisherServices(
            SocialAccountPlatforms.Instagram,
            "17841400001",
            metaGraph: new MetaGraphClient(http),
            vpsMedia: vpsMedia);

        var mediaSettings = TestMediaSettings();
        var signer = new MediaUploadTokenSigner(mediaSettings, TimeProvider.System);
        var publisher = new InstagramCarouselPublisher(
            services.GetRequiredService<IServiceScopeFactory>(),
            mediaSettings,
            signer,
            Options.Create(new CompanyProfileOptions()),
            new FakeSlideRenderer(3),
            TimeSpan.Zero);

        var post = SampleInstagramCarouselPost(3);
        var outcome = await publisher.PublishAsync(new PostForSending(post, SampleAccount(SocialAccountPlatforms.Instagram, "17841400001")), CancellationToken.None);

        Assert.True(outcome.Published);
        Assert.Equal("17999888777", outcome.PlatformPostId);
        Assert.Equal(3, vpsMedia.UploadedIds.Count);
        Assert.Equal(3, vpsMedia.DeletedIds.Count);
        Assert.Equal(2, statusChecks);

        // Verify exact call order: quota -> 3 children -> 1 parent -> 2 status checks -> 1 publish.
        Assert.Equal(8, calls.Count);
        Assert.Contains("children=90001%2C90002%2C90003", calls[4].Body, StringComparison.Ordinal);
        Assert.Contains("creation_id=990001", calls[7].Body, StringComparison.Ordinal);
    }

    // ----- 7. YouTubeQuotaGuard atomic cap enforcement & Pacific Time day boundary -----

    [Fact]
    public async Task YouTubeQuotaGuard_enforces_pacific_time_day_boundary_and_atomic_caps()
    {
        // 2026-12-12 06:30 UTC is 2026-12-11 22:30 PST (America/Los_Angeles is UTC-8 in December).
        Assert.Equal(new DateOnly(2026, 12, 11), YouTubeQuotaGuard.QuotaDayFor(new DateTimeOffset(2026, 12, 12, 6, 30, 0, TimeSpan.Zero)));
        // 2026-12-12 08:05 UTC is 2026-12-12 00:05 PST.
        Assert.Equal(new DateOnly(2026, 12, 12), YouTubeQuotaGuard.QuotaDayFor(new DateTimeOffset(2026, 12, 12, 8, 5, 0, TimeSpan.Zero)));

        var ledger = new InMemoryYouTubeQuotaStore();
        var options = Options.Create(new YouTubeQuotaOptions
        {
            ProjectMaxUploadsPerDay = 3,
            ProjectMaxUnitsPerDay = 4_800,
            WorkspaceMaxUploadsPerDay = 2,
            WorkspaceMaxUnitsPerDay = 3_200,
            UploadUnitCost = 1_600,
        });
        var guard = new YouTubeQuotaGuard(ledger, options, new FixedTimeProvider(new DateTimeOffset(2026, 12, 12, 6, 30, 0, TimeSpan.Zero)));

        // Workspace A gets 2 uploads (reaches WorkspaceMaxUploads = 2 / WorkspaceMaxUnits = 3,200).
        Assert.True((await guard.ReserveUploadAsync(WorkspaceId)).IsSuccess);
        Assert.True((await guard.ReserveUploadAsync(WorkspaceId)).IsSuccess);

        // 3rd upload for Workspace A is refused by fair-share cap with PLATFORM_DAILY_QUOTA_REACHED.
        var thirdA = await guard.ReserveUploadAsync(WorkspaceId);
        Assert.False(thirdA.IsSuccess);
        Assert.Equal(PublishingFailureCodes.PlatformDailyQuotaReached, thirdA.ErrorCode);

        // Workspace B can still take the 3rd project slot (total 3 uploads / 4,800 units).
        Assert.True((await guard.ReserveUploadAsync(WorkspaceB)).IsSuccess);

        // Next upload from Workspace B hits shared project-wide cap and fails closed.
        var fourthProject = await guard.ReserveUploadAsync(WorkspaceB);
        Assert.False(fourthProject.IsSuccess);
        Assert.Equal(PublishingFailureCodes.PlatformDailyQuotaReached, fourthProject.ErrorCode);
    }

    [Fact]
    public async Task YouTubeShortPublisher_refuses_upload_before_opening_resumable_session_when_quota_exhausted()
    {
        var openUploadCalled = false;
        var ytHttp = new HttpClient(new StubHttpHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("channels", StringComparison.Ordinal))
                return JsonResponse("""{"items":[{"id":"UC_TEST_CHANNEL"}]}""");
            openUploadCalled = true;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }))
        {
            BaseAddress = new Uri("https://www.googleapis.com/youtube/v3/"),
        };

        var mediaId = Guid.NewGuid();
        var vpsMedia = new FakeVpsMediaClient();
        vpsMedia.ListedFiles.Add(new MediaItem(mediaId, MediaKinds.Derived, "video/mp4", 1_000_000, "short.mp4", Now));

        var exhaustedQuotaStore = new InMemoryYouTubeQuotaStore(preUsedProjectUploads: 100, preUsedProjectUnits: 10_000, preUsedDay: YouTubeQuotaGuard.QuotaDayFor(Now));
        var stepFailures = new FakeStepFailureStore();

        var services = BuildPublisherServices(
            SocialAccountPlatforms.YouTube,
            "UC_TEST_CHANNEL",
            youTubeClient: new YouTubeClient(ytHttp),
            vpsMedia: vpsMedia,
            quotaStore: exhaustedQuotaStore,
            stepFailures: stepFailures,
            clock: new FixedTimeProvider(Now));

        var post = SamplePost(
            PostPlatforms.YouTube,
            PostTypes.ShortVideo,
            title: "Short title",
            bodyText: "Short description",
            mediaId: mediaId) with
        {
            YouTubePrivacy = YouTubePrivacies.Public,
            YouTubeMadeForKids = false,
            YouTubeAlteredContent = false,
        };

        var publisher = new YouTubeShortPublisher(services.GetRequiredService<IServiceScopeFactory>());
        var outcome = await publisher.PublishAsync(new PostForSending(post, SampleAccount(SocialAccountPlatforms.YouTube, "UC_TEST_CHANNEL")), CancellationToken.None);

        Assert.False(outcome.Published);
        Assert.Equal(PostFailureKinds.Rejected, outcome.FailureKind);
        Assert.Contains(PublishingFailureCodes.PlatformDailyQuotaReached, outcome.Error, StringComparison.Ordinal);
        Assert.False(openUploadCalled);
        Assert.Single(stepFailures.Recorded);
        Assert.Equal(PublishingFailureCodes.PlatformDailyQuotaReached, stepFailures.Recorded[0].Code);
    }

    // ----- Helpers -----

    private static Post SamplePost(
        string platform,
        string postType,
        string? title = null,
        string bodyText = "Clean text.",
        Guid? mediaId = null,
        JsonElement? carouselSlides = null,
        string? linkUrl = null,
        string? firstCommentText = null,
        JsonElement? utmParamsJson = null,
        string? validationContentHash = null) => new(
        Guid.NewGuid(), WorkspaceId, DraftId, platform, postType, title, bodyText, mediaId, carouselSlides, null,
        PostStatuses.Scheduled, Now.AddHours(1), null, null, Now, Now, AccountId,
        LinkUrl: linkUrl,
        FirstCommentText: firstCommentText,
        UtmParamsJson: utmParamsJson,
        ValidationContentHash: validationContentHash);

    private static Post SampleInstagramCarouselPost(int slideCount)
    {
        var slides = Enumerable.Range(1, slideCount)
            .Select(i => new CarouselSlide($"Slide {i}", $"Point {i} detail."))
            .ToArray();
        return SamplePost(
            PostPlatforms.Instagram,
            PostTypes.CarouselImages,
            title: "Instagram Deck",
            bodyText: "Swipe through these tips.",
            carouselSlides: JsonSerializer.SerializeToElement(slides, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static SocialAccountTokens SampleAccount(string platform, string platformAccountId) => new(
        AccountId, WorkspaceId, platform, platformAccountId, "Test Account", false,
        "sealed-access", null, Now.AddDays(30), null, SocialAccountStatuses.Connected, null, Now, Now);

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (PostSendWork Sender, FakePostSendingStore Store, FakePublishingNotifier Notifier, FakeStepFailureStore StepFailures)
        BuildPostSendWork(Post post, string accountPlatform, IPostPublisher publisher, IBrandBrainStore? brand = null)
    {
        var sendingStore = new FakePostSendingStore(post, SampleAccount(accountPlatform, "acct-1"));
        var notifier = new FakePublishingNotifier();
        var stepFailures = new FakeStepFailureStore();

        var collection = new ServiceCollection();
        collection.AddScoped<IPostSendingStore>(_ => sendingStore);
        collection.AddScoped<IPublishingNotifier>(_ => notifier);
        collection.AddScoped<IWorkspaceStore>(_ => new FakeWorkspaceStore(demo: false));
        collection.AddScoped<IMediaStaging>(_ => new NoopMediaStaging());
        collection.AddScoped<IPublishingStepFailureStore>(_ => stepFailures);
        if (brand is not null) collection.AddScoped<IBrandBrainStore>(_ => brand);

        var provider = collection.BuildServiceProvider();
        var sender = new PostSendWork(provider.GetRequiredService<IServiceScopeFactory>(), new PostPublishers([publisher]), NullLogger<PostSendWork>.Instance);
        return (sender, sendingStore, notifier, stepFailures);
    }

    private static RepurposingMediaSettings TestMediaSettings()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pkcs8 = Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey());
        return RepurposingMediaSettings.From(name => name switch
        {
            RepurposingMediaSettings.UrlVariable => "https://media.example.test",
            RepurposingMediaSettings.ApiKeyVariable => "test-media-api-key",
            RepurposingMediaSettings.SigningKeyVariable => pkcs8,
            _ => null,
        }, () => [RepurposingMediaSettings.Caller]);
    }

    private static PublishingPlatformSettings TestPlatformSettings()
    {
        var key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var stateKey = Convert.ToBase64String(Enumerable.Range(41, 32).Select(i => (byte)i).ToArray());
        return PublishingPlatformSettings.From(name => name switch
        {
            PublishingPlatformSettings.EncryptionKeyVariable => $"v1:{key}",
            PublishingPlatformSettings.StateKeyVariable => stateKey,
            PublishingPlatformSettings.AppUrlVariable => "https://social.geekatyourspot.com",
            _ => null,
        });
    }

    private static ServiceProvider BuildPublisherServices(
        string accountPlatform,
        string platformAccountId,
        LinkedInClient? linkedInClient = null,
        MetaGraphClient? metaGraph = null,
        YouTubeClient? youTubeClient = null,
        FakeVpsMediaClient? vpsMedia = null,
        IYouTubeQuotaStore? quotaStore = null,
        FakeStepFailureStore? stepFailures = null,
        TimeProvider? clock = null)
    {
        var protector = new PublishingTokenProtector(TestPlatformSettings());
        var owner = new TokenOwner(WorkspaceId, accountPlatform, platformAccountId);
        var sealedAccess = protector.Seal(new SocialToken("access-token-value"), owner).Value!;
        var account = SampleAccount(accountPlatform, platformAccountId) with { AccessToken = sealedAccess };

        var collection = new ServiceCollection();
        collection.AddScoped<ISocialAccountStore>(_ => new FakeSocialAccountStore(account));
        collection.AddSingleton(protector);
        collection.AddSingleton(TimeProvider.System);
        collection.AddSingleton(new PlatformConnectors([], [], []));
        collection.AddSingleton(new AccountRenewalLocks());
        collection.AddScoped<AccountTokenProvider>(sp => new AccountTokenProvider(
            sp.GetRequiredService<ISocialAccountStore>(),
            sp.GetRequiredService<PublishingTokenProtector>(),
            sp.GetRequiredService<PlatformConnectors>(),
            sp.GetRequiredService<AccountRenewalLocks>(),
            clock ?? TimeProvider.System,
            NullLogger<AccountTokenProvider>.Instance));
        collection.AddScoped<IWorkspaceStore>(_ => new FakeWorkspaceStore(demo: false));

        if (linkedInClient is not null) collection.AddSingleton(linkedInClient);
        if (metaGraph is not null) collection.AddSingleton(metaGraph);
        if (youTubeClient is not null) collection.AddSingleton(youTubeClient);
        if (vpsMedia is not null) collection.AddSingleton<IVpsMediaClient>(vpsMedia);
        if (stepFailures is not null) collection.AddSingleton<IPublishingStepFailureStore>(stepFailures);
        if (quotaStore is not null)
        {
            collection.AddSingleton(quotaStore);
            collection.AddSingleton(Options.Create(new YouTubeQuotaOptions()));
            collection.AddScoped<YouTubeQuotaGuard>(sp => new YouTubeQuotaGuard(
                sp.GetRequiredService<IYouTubeQuotaStore>(),
                sp.GetRequiredService<IOptions<YouTubeQuotaOptions>>(),
                clock ?? TimeProvider.System));
        }

        return collection.BuildServiceProvider();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return responder(request, body);
        }
    }

    private sealed class RecordingPublisher(string accountPlatform, string postType) : IPostPublisher
    {
        public int PublishCalls { get; private set; }
        public bool Sends(string p, string t) => p == accountPlatform && t == postType;
        public bool NeedsPreparation => false;
        public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => Task.FromResult("prep-1");
        public Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
        {
            PublishCalls++;
            return Task.FromResult(PublishOutcome.Done("platform-id-1"));
        }
    }

    private sealed class FakeSlideRenderer(int count) : IInstagramCarouselSlideRenderer
    {
        public IReadOnlyList<byte[]> RenderSlides(string title, IReadOnlyList<CarouselSlide> slides) =>
            Enumerable.Range(0, count).Select(_ => new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }).ToList();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeWorkspaceStore(bool demo) : IWorkspaceStore
    {
        private readonly Workspace _workspace = new(WorkspaceId, Guid.NewGuid(), "Test Workspace", 100_000_000, Now, demo);
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_workspace));
        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_workspace));
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_workspace));
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_workspace));
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_workspace));
    }

    private sealed class FakePublishingNotifier : IPublishingNotifier
    {
        public List<(Guid WorkspaceId, Guid PostId, string Status)> Updates { get; } = [];
        public Task PostUpdatedAsync(Guid workspaceId, Guid postId, string status, CancellationToken ct = default) { Updates.Add((workspaceId, postId, status)); return Task.CompletedTask; }
        public Task PostRemovedAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => Task.CompletedTask;
        public Task AccountChangedAsync(Guid workspaceId, Guid accountId, string status, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoopMediaStaging : IMediaStaging
    {
        public Task<MediaStagingOutcome> ClearIfDoneAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
            Task.FromResult(MediaStagingOutcome.Kept);
    }

    private sealed class FakeStepFailureStore : IPublishingStepFailureStore
    {
        public List<RecordPublishingStepFailureCommand> Recorded { get; } = [];
        public Task<Result<PublishingStepFailure>> RecordAsync(RecordPublishingStepFailureCommand command, CancellationToken ct = default)
        {
            Recorded.Add(command);
            return Task.FromResult(Result<PublishingStepFailure>.Success(new PublishingStepFailure(
                Guid.NewGuid(), command.WorkspaceId, command.Step, command.Code, command.OccurredAt)));
        }
        public Task<Result<IReadOnlyList<PublishingStepFailure>>> ListAsync(Guid? workspaceId = null, int limit = 100, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<PublishingStepFailure>>.Success((IReadOnlyList<PublishingStepFailure>)[]));
    }

    private sealed class FakePostSendingStore(Post post, SocialAccountTokens account) : IPostSendingStore
    {
        public FinishPostCommand? LastFinish { get; private set; }
        public Task<Result<IReadOnlyList<SenderPost>>> ListForSenderAsync(CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<SenderPost>>.Success((IReadOnlyList<SenderPost>)[]));
        public Task<Result<PostForSending>> ReadScheduledAsync(Guid postId, ReadScheduledPostCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<PostForSending>.Success(new PostForSending(post, account)));
        public Task<Result<Post>> PrepareAsync(Guid postId, PreparePostCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<Post>.Success(post));
        public Task<Result<PostForSending>> ClaimAsync(Guid postId, ClaimPostCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<PostForSending>.Success(new PostForSending(post with { Status = PostStatuses.Publishing, ClaimId = command.ClaimId }, account)));
        public Task<Result<Post>> FinishAsync(Guid postId, FinishPostCommand command, CancellationToken ct = default)
        {
            LastFinish = command;
            return Task.FromResult(Result<Post>.Success(post with
            {
                Status = command.Status,
                PlatformPostId = command.PlatformPostId,
                ErrorMessage = command.Error,
                FailureKind = command.FailureKind,
                FirstCommentPlatformId = command.FirstCommentPlatformId,
                FirstCommentStatus = command.FirstCommentStatus,
            }));
        }
        public Task<Result<IReadOnlyList<Post>>> FailStaleAsync(FailStalePostsCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<Post>>.Success((IReadOnlyList<Post>)[]));
    }

    private sealed class FakeBrandBrainStore(WorkspaceBrandPolicy policy) : IBrandBrainStore
    {
        private static readonly JsonElement EmptyArray = JsonSerializer.SerializeToElement(Array.Empty<string>());
        public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<BrandProfile>.Success(new BrandProfile(
                Guid.NewGuid(), workspaceId, null, "Base", "Brand", policy.CanonicalBrandName ?? "Brand",
                null, null, null, EmptyArray, EmptyArray, null, null, 1, Now, Now)));
        public Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(Guid workspaceId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandPolicyRule>>.Success(policy.Rules));
        public Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(Guid workspaceId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<BrandFact>> UpdateFactStatusAsync(Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class FakeSocialAccountStore(SocialAccountTokens account) : ISocialAccountStore
    {
        public Task<Result<IReadOnlyList<SocialAccount>>> ListAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<SocialAccount>> ConnectAsync(Guid workspaceId, ConnectSocialAccountCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<SocialAccount>> ConnectDemoAsync(Guid workspaceId, ConnectDemoAccountCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<DisconnectedSocialAccount>> DisconnectAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<SocialAccountTokens>> GetTokensAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) => Task.FromResult(Result<SocialAccountTokens>.Success(account));
        public Task<Result<SocialAccountTokens>> GetTokensForSenderAsync(Guid accountId, CancellationToken ct = default) => Task.FromResult(Result<SocialAccountTokens>.Success(account));
        public Task<Result<SocialAccountTokens>> RenewAsync(Guid accountId, RenewSocialAccountCommand command, CancellationToken ct = default) => Task.FromResult(Result<SocialAccountTokens>.Success(account));
        public Task<Result<SocialAccount>> MarkNeedsReconnectAsync(Guid accountId, SocialAccountProblemCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<SocialAccount>.Success(new SocialAccount(account.Id, account.WorkspaceId, account.Platform, account.PlatformAccountId, account.DisplayName, false, false, null, null, SocialAccountStatuses.NeedsReconnect, command.Reason, Now, Now)));
        public Task<Result<RemovedPublishingAccounts>> RemoveByPlatformUserAsync(RemovePublishingAccountsByPlatformUserCommand command, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class FakeVpsMediaClient : IVpsMediaClient
    {
        public List<Guid> UploadedIds { get; } = [];
        public List<Guid> DeletedIds { get; } = [];
        public List<MediaItem> ListedFiles { get; } = [];

        public Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct) =>
            Task.FromResult(Result<WorkspaceMedia>.Success(new WorkspaceMedia(ListedFiles, ListedFiles.Sum(f => f.Bytes))));
        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct)
        {
            DeletedIds.Add(mediaId);
            return Task.FromResult(Result<bool>.Success(true));
        }
        public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct) =>
            Task.FromResult(Result<bool>.Success(true));
        public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) =>
            Task.FromResult(Result<bool>.Success(true));
        public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct) =>
            Task.FromResult(Result<bool>.Success(true));
        public Task<Result<bool>> UploadAsync(Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct)
        {
            UploadedIds.Add(mediaId);
            return Task.FromResult(Result<bool>.Success(true));
        }
        public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct) =>
            Task.FromResult(Result<byte[]>.Success(new byte[] { 1, 2, 3 }));
    }

    private sealed class InMemoryYouTubeQuotaStore(int preUsedProjectUploads = 0, int preUsedProjectUnits = 0, DateOnly? preUsedDay = null) : IYouTubeQuotaStore
    {
        private readonly Dictionary<(DateOnly Day, Guid WorkspaceId), (int Uploads, int Units)> _rows = preUsedDay is { } d && (preUsedProjectUploads > 0 || preUsedProjectUnits > 0)
            ? new Dictionary<(DateOnly, Guid), (int, int)> { [(d, Guid.Empty)] = (preUsedProjectUploads, preUsedProjectUnits) }
            : [];

        public Task<Result<YouTubeQuotaReservation>> ReserveAsync(ReserveYouTubeQuotaCommand c, CancellationToken ct = default)
        {
            var projUploads = _rows.Where(kv => kv.Key.Day == c.QuotaDay).Sum(kv => kv.Value.Uploads);
            var projUnits = _rows.Where(kv => kv.Key.Day == c.QuotaDay).Sum(kv => kv.Value.Units);
            _rows.TryGetValue((c.QuotaDay, c.WorkspaceId), out var ws);

            if (projUploads + c.UploadsRequested > c.ProjectMaxUploads)
                return Task.FromResult(Result<YouTubeQuotaReservation>.Success(new YouTubeQuotaReservation(false, c.QuotaDay, projUploads, projUnits, ws.Uploads, ws.Units, "Project upload cap reached.")));
            if (projUnits + c.UnitsRequested > c.ProjectMaxUnits)
                return Task.FromResult(Result<YouTubeQuotaReservation>.Success(new YouTubeQuotaReservation(false, c.QuotaDay, projUploads, projUnits, ws.Uploads, ws.Units, "Project unit cap reached.")));
            if (ws.Uploads + c.UploadsRequested > c.WorkspaceMaxUploads)
                return Task.FromResult(Result<YouTubeQuotaReservation>.Success(new YouTubeQuotaReservation(false, c.QuotaDay, projUploads, projUnits, ws.Uploads, ws.Units, "Workspace upload cap reached.")));
            if (ws.Units + c.UnitsRequested > c.WorkspaceMaxUnits)
                return Task.FromResult(Result<YouTubeQuotaReservation>.Success(new YouTubeQuotaReservation(false, c.QuotaDay, projUploads, projUnits, ws.Uploads, ws.Units, "Workspace unit cap reached.")));

            var nextWs = (ws.Uploads + c.UploadsRequested, ws.Units + c.UnitsRequested);
            _rows[(c.QuotaDay, c.WorkspaceId)] = nextWs;
            return Task.FromResult(Result<YouTubeQuotaReservation>.Success(new YouTubeQuotaReservation(
                true, c.QuotaDay, projUploads + c.UploadsRequested, projUnits + c.UnitsRequested, nextWs.Item1, nextWs.Item2)));
        }

        public Task<Result<YouTubeQuotaUsage>> GetUsageAsync(DateOnly quotaDay, Guid workspaceId, CancellationToken ct = default)
        {
            var projUploads = _rows.Where(kv => kv.Key.Day == quotaDay).Sum(kv => kv.Value.Uploads);
            var projUnits = _rows.Where(kv => kv.Key.Day == quotaDay).Sum(kv => kv.Value.Units);
            _rows.TryGetValue((quotaDay, workspaceId), out var ws);
            return Task.FromResult(Result<YouTubeQuotaUsage>.Success(new YouTubeQuotaUsage(quotaDay, projUploads, projUnits, ws.Uploads, ws.Units)));
        }
    }
}

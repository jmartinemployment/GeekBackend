using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekApplication.Models.Publishing;
using ImageMagick;
using UglyToad.PdfPig;

namespace GeekAPI.Services.Publishing;

/// <summary>Inspected properties of a staged image or PDF asset used during pre-flight verification.</summary>
public sealed record MediaAssetFacts(
    string? ContentType = null,
    long? ByteLength = null,
    int? Width = null,
    int? Height = null,
    int? PdfPageCount = null);

/// <summary>Input for <see cref="MediaPreflightInspector.Evaluate"/>.</summary>
public sealed record MediaPreflightInput(
    string Platform,
    string PostType,
    string? Title,
    string BodyText,
    Guid? MediaId,
    JsonElement? CarouselSlides,
    DateTimeOffset ScheduledFor,
    YouTubeSettings? YouTube = null,
    MediaAssetFacts? Asset = null,
    string? FirstCommentText = null,
    bool RequireMediaId = true,
    IReadOnlyList<Guid>? SlideMediaIds = null);

/// <summary>One pre-flight finding: in <see cref="MediaPreflightReport.Violations"/> it blocks scheduling, in <see cref="MediaPreflightReport.Notes"/> it does not.</summary>
public sealed record MediaPreflightViolation(string Code, string Message);

/// <summary>Structured pre-flight verdict stored in <c>geek_publishing.posts.media_preflight_json</c>.</summary>
public sealed record MediaPreflightReport(
    bool Passed,
    string Platform,
    string PostType,
    DateTimeOffset CheckedAtUtc,
    IReadOnlyList<string> ChecksRun,
    IReadOnlyList<MediaPreflightViolation> Violations,
    IReadOnlyList<MediaPreflightViolation>? Notes = null);

/// <summary>
/// Deterministic channel media and metadata pre-flight inspector. Runs prior to scheduling and produces
/// a structured <see cref="MediaPreflightReport"/> persisted on <c>geek_publishing.posts.media_preflight_json</c>.
/// </summary>
public static partial class MediaPreflightInspector
{
    public const long InstagramMaxImageBytes = 8L * 1024 * 1024;
    public const double InstagramMinAspectRatio = 0.8d;
    public const double InstagramMaxAspectRatio = 1.91d;
    public const int InstagramCarouselMinSlides = 2;
    public const int InstagramCarouselMaxSlides = 10;

    public const long FacebookMaxImageBytes = 10L * 1024 * 1024;

    public const long LinkedInMaxImageBytes = 10L * 1024 * 1024;
    public const long LinkedInMaxPdfBytes = 100L * 1024 * 1024;
    public const int LinkedInMaxPdfPages = 300;

    public const long GoogleBusinessMaxImageBytes = 10L * 1024 * 1024;
    public const int GoogleBusinessMaxSummaryCharacters = 1500;

    public const int ThreadsMaxCharacters = 500;
    public const long ThreadsMaxImageBytes = 8L * 1024 * 1024;
    public const int ThreadsCarouselMinSlides = 2;
    public const int ThreadsCarouselMaxSlides = 20;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static MediaPreflightReport Evaluate(MediaPreflightInput input, DateTimeOffset? nowUtc = null)
    {
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var checks = new List<string>();
        var violations = new List<MediaPreflightViolation>();
        var notes = new List<MediaPreflightViolation>();

        switch (input.Platform)
        {
            case PostPlatforms.Instagram:
                EvaluateInstagram(input, now, checks, violations, notes);
                break;
            case PostPlatforms.Facebook:
                EvaluateFacebook(input, now, checks, violations);
                break;
            case PostPlatforms.LinkedIn:
                EvaluateLinkedIn(input, checks, violations);
                break;
            case PostPlatforms.YouTube:
                EvaluateYouTube(input, checks, violations);
                break;
            case PostPlatforms.GoogleBusiness:
                EvaluateGoogleBusiness(input, checks, violations);
                break;
            case PostPlatforms.Threads:
                EvaluateThreads(input, checks, violations);
                break;
            default:
                checks.Add("platform_supported");
                violations.Add(new MediaPreflightViolation("UNSUPPORTED_PLATFORM", $"Platform {input.Platform} is not publishable."));
                break;
        }

        if (input.PostType == PostTypes.Graphic && input.Platform is not (PostPlatforms.Instagram or PostPlatforms.Threads))
        {
            checks.Add("ad_no_caption_links");
            if (!string.IsNullOrWhiteSpace(input.BodyText) && CaptionUrlPattern().IsMatch(input.BodyText))
            {
                violations.Add(new MediaPreflightViolation(
                    "AD_CAPTION_LINK_DISALLOWED",
                    "Ad captions cannot include clickable links (https://, http://, or www.); use plain URL text such as geekatyourspot.com instead."));
            }
        }

        if (!string.IsNullOrWhiteSpace(input.FirstCommentText))
        {
            checks.Add("first_comment_channel");
            if (!FirstCommentStatuses.SupportedForPlatform(input.Platform))
            {
                violations.Add(new MediaPreflightViolation(
                    "FIRST_COMMENT_UNSUPPORTED",
                    "First comments are supported on LinkedIn and Facebook posts only."));
            }
        }

        return new MediaPreflightReport(
            Passed: violations.Count == 0,
            Platform: input.Platform,
            PostType: input.PostType,
            CheckedAtUtc: now,
            ChecksRun: checks,
            Violations: violations,
            Notes: notes);
    }

    /// <summary>Inspects raw image bytes (format and pixel dimensions) deterministically.</summary>
    public static MediaAssetFacts InspectImageBytes(byte[] bytes)
    {
        try
        {
            var info = new MagickImageInfo(bytes);
            var contentType = info.Format switch
            {
                MagickFormat.Jpeg or MagickFormat.Jpg or MagickFormat.Pjpeg => "image/jpeg",
                MagickFormat.Png or MagickFormat.Png8 or MagickFormat.Png24 or MagickFormat.Png32 => "image/png",
                MagickFormat.Gif or MagickFormat.Gif87 => "image/gif",
                MagickFormat.WebP => "image/webp",
                _ => $"application/octet-stream",
            };
            return new MediaAssetFacts(contentType, bytes.LongLength, (int)info.Width, (int)info.Height, null);
        }
        catch (MagickException)
        {
            return new MediaAssetFacts("application/octet-stream", bytes.LongLength, null, null, null);
        }
    }

    /// <summary>Inspects raw PDF bytes (length and page count via PdfPig) deterministically.</summary>
    public static MediaAssetFacts InspectPdfBytes(byte[] bytes)
    {
        try
        {
            using var doc = PdfDocument.Open(bytes);
            return new MediaAssetFacts("application/pdf", bytes.LongLength, null, null, doc.NumberOfPages);
        }
        catch (Exception)
        {
            return new MediaAssetFacts("application/pdf", bytes.LongLength, null, null, null);
        }
    }

    public static JsonElement ToJson(MediaPreflightReport report) =>
        JsonSerializer.SerializeToElement(report, Web);

    private static void EvaluateInstagram(
        MediaPreflightInput input,
        DateTimeOffset now,
        List<string> checks,
        List<MediaPreflightViolation> violations,
        List<MediaPreflightViolation> notes)
    {
        // A note, never a block (Jeff, 16 Dec 2026): Instagram's API publishes a caption with a URL in it, it is only not clickable
        // (the BotPenguin post e8e234d0 went out with one), and blocking it left approved Instagram drafts unscheduled.
        checks.Add("instagram_caption_urls");
        if (!string.IsNullOrWhiteSpace(input.BodyText) && CaptionUrlPattern().IsMatch(input.BodyText))
        {
            notes.Add(new MediaPreflightViolation(
                "IG_CAPTION_URL_NOT_CLICKABLE",
                "Instagram shows links in captions as plain text, not clickable links."));
        }

        if (input.PostType == PostTypes.Graphic)
        {
            checks.Add("instagram_image_specs");
            if (input.RequireMediaId && input.MediaId is null)
                violations.Add(new MediaPreflightViolation("IG_MEDIA_REQUIRED", "An Instagram graphic requires an image file on the media server."));

            if (input.Asset is { } asset)
            {
                if (!string.Equals(asset.ContentType, "image/jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add(new MediaPreflightViolation(
                        "IG_JPEG_ONLY",
                        $"Instagram requires JPEG images (image/jpeg); got {asset.ContentType ?? "unknown"}."));
                }
                if (asset.ByteLength is > InstagramMaxImageBytes)
                {
                    violations.Add(new MediaPreflightViolation(
                        "IG_IMAGE_TOO_LARGE",
                        $"Instagram images must be at most {InstagramMaxImageBytes:N0} bytes (8 MB); got {asset.ByteLength.Value:N0} bytes."));
                }
                if (asset.Width is > 0 && asset.Height is > 0)
                {
                    var ratio = (double)asset.Width.Value / asset.Height.Value;
                    if (ratio < InstagramMinAspectRatio - 0.001d || ratio > InstagramMaxAspectRatio + 0.001d)
                    {
                        violations.Add(new MediaPreflightViolation(
                            "IG_ASPECT_RATIO_OUT_OF_RANGE",
                            string.Create(CultureInfo.InvariantCulture,
                                $"Instagram aspect ratio must be between {InstagramMinAspectRatio:0.0} (4:5) and {InstagramMaxAspectRatio:0.00} (1.91:1); got {ratio:0.00} ({asset.Width}x{asset.Height}).")));
                    }
                }
            }
        }
        else if (input.PostType == PostTypes.CarouselImages)
        {
            checks.Add("instagram_carousel_slides");
            if (input.SlideMediaIds is { Count: > 0 } storedSlides)
            {
                if (storedSlides.Count < InstagramCarouselMinSlides || storedSlides.Count > InstagramCarouselMaxSlides)
                {
                    violations.Add(new MediaPreflightViolation(
                        "IG_CAROUSEL_SLIDE_COUNT",
                        $"Instagram carousels require between {InstagramCarouselMinSlides} and {InstagramCarouselMaxSlides} slides; got {storedSlides.Count}."));
                }
            }
            else if (input.CarouselSlides is not { ValueKind: JsonValueKind.Array } slides)
            {
                violations.Add(new MediaPreflightViolation(
                    "IG_CAROUSEL_SLIDES_REQUIRED",
                    "An Instagram carousel requires 2 to 10 slides."));
            }
            else
            {
                var count = slides.GetArrayLength();
                if (count < InstagramCarouselMinSlides || count > InstagramCarouselMaxSlides)
                {
                    violations.Add(new MediaPreflightViolation(
                        "IG_CAROUSEL_SLIDE_COUNT",
                        $"Instagram carousels require between {InstagramCarouselMinSlides} and {InstagramCarouselMaxSlides} slides; got {count}."));
                }
            }
        }
        else if (input.PostType == PostTypes.ShortVideo)
        {
            checks.Add("instagram_reel_lead_time");
            if (input.RequireMediaId && input.MediaId is null)
                violations.Add(new MediaPreflightViolation("IG_REEL_MEDIA_REQUIRED", "An Instagram Reel requires a video file on the media server."));
            if (input.ScheduledFor.ToUniversalTime() - now < PostTypes.ReelLead)
            {
                violations.Add(new MediaPreflightViolation(
                    "IG_REEL_LEAD_TIME",
                    $"An Instagram Reel must be scheduled at least {PostTypes.ReelLead.TotalMinutes:0} minutes ahead."));
            }
        }
    }

    private static void EvaluateFacebook(
        MediaPreflightInput input,
        DateTimeOffset now,
        List<string> checks,
        List<MediaPreflightViolation> violations)
    {
        if (input.PostType == PostTypes.Graphic)
        {
            checks.Add("facebook_image_specs");
            if (input.RequireMediaId && input.MediaId is null)
                violations.Add(new MediaPreflightViolation("FB_MEDIA_REQUIRED", "A Facebook graphic requires an image file on the media server."));

            if (input.Asset is { } asset)
            {
                var allowed = string.Equals(asset.ContentType, "image/jpeg", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(asset.ContentType, "image/png", StringComparison.OrdinalIgnoreCase);
                if (!allowed)
                {
                    violations.Add(new MediaPreflightViolation(
                        "FB_IMAGE_FORMAT",
                        $"Facebook graphics must be JPEG or PNG; got {asset.ContentType ?? "unknown"}."));
                }
                if (asset.ByteLength is > FacebookMaxImageBytes)
                {
                    violations.Add(new MediaPreflightViolation(
                        "FB_IMAGE_TOO_LARGE",
                        $"Facebook images must be at most {FacebookMaxImageBytes:N0} bytes (10 MB); got {asset.ByteLength.Value:N0} bytes."));
                }
            }
        }
        else if (input.PostType == PostTypes.CarouselImages)
        {
            checks.Add("facebook_carousel_slides");
            var count = input.SlideMediaIds?.Count ?? 0;
            if (count < InstagramCarouselMinSlides || count > InstagramCarouselMaxSlides)
            {
                violations.Add(new MediaPreflightViolation(
                    "FB_CAROUSEL_SLIDE_COUNT",
                    $"Facebook multi-photo posts require between {InstagramCarouselMinSlides} and {InstagramCarouselMaxSlides} slide images; got {count}."));
            }
            if (string.IsNullOrWhiteSpace(input.BodyText))
                violations.Add(new MediaPreflightViolation("FB_TEXT_REQUIRED", "A Facebook post requires text."));
        }
        else if (input.PostType == PostTypes.ShortVideo)
        {
            checks.Add("facebook_reel_lead_time");
            if (input.RequireMediaId && input.MediaId is null)
                violations.Add(new MediaPreflightViolation("FB_REEL_MEDIA_REQUIRED", "A Facebook Reel requires a video file on the media server."));
            if (input.ScheduledFor.ToUniversalTime() - now < PostTypes.ReelLead)
            {
                violations.Add(new MediaPreflightViolation(
                    "FB_REEL_LEAD_TIME",
                    $"A Facebook Reel must be scheduled at least {PostTypes.ReelLead.TotalMinutes:0} minutes ahead."));
            }
        }
        else
        {
            checks.Add("facebook_text_present");
            if (string.IsNullOrWhiteSpace(input.BodyText))
                violations.Add(new MediaPreflightViolation("FB_TEXT_REQUIRED", "A Facebook post requires text."));
        }
    }

    private static void EvaluateLinkedIn(
        MediaPreflightInput input,
        List<string> checks,
        List<MediaPreflightViolation> violations)
    {
        if (input.PostType == PostTypes.Graphic)
        {
            checks.Add("linkedin_image_specs");
            if (input.RequireMediaId && input.MediaId is null)
                violations.Add(new MediaPreflightViolation("LI_MEDIA_REQUIRED", "A LinkedIn graphic requires an image file on the media server."));

            if (input.Asset is { } asset)
            {
                var allowed = string.Equals(asset.ContentType, "image/jpeg", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(asset.ContentType, "image/png", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(asset.ContentType, "image/gif", StringComparison.OrdinalIgnoreCase);
                if (!allowed)
                {
                    violations.Add(new MediaPreflightViolation(
                        "LI_IMAGE_FORMAT",
                        $"LinkedIn graphics must be JPEG, PNG, or GIF; got {asset.ContentType ?? "unknown"}."));
                }
                if (asset.ByteLength is > LinkedInMaxImageBytes)
                {
                    violations.Add(new MediaPreflightViolation(
                        "LI_IMAGE_TOO_LARGE",
                        $"LinkedIn images must be at most {LinkedInMaxImageBytes:N0} bytes (10 MB); got {asset.ByteLength.Value:N0} bytes."));
                }
            }
        }
        else if (input.PostType == PostTypes.CarouselPdf)
        {
            checks.Add("linkedin_pdf_specs");
            if (input.RequireMediaId && input.MediaId is null)
                violations.Add(new MediaPreflightViolation("LI_PDF_REQUIRED", "A LinkedIn carousel requires its rendered PDF on the media server."));

            if (input.Asset is { } asset)
            {
                if (asset.ByteLength is > LinkedInMaxPdfBytes)
                {
                    violations.Add(new MediaPreflightViolation(
                        "LI_PDF_TOO_LARGE",
                        $"LinkedIn PDF documents must be at most {LinkedInMaxPdfBytes:N0} bytes (100 MB); got {asset.ByteLength.Value:N0} bytes."));
                }
                if (asset.PdfPageCount is > LinkedInMaxPdfPages)
                {
                    violations.Add(new MediaPreflightViolation(
                        "LI_PDF_TOO_MANY_PAGES",
                        $"LinkedIn PDF documents must have at most {LinkedInMaxPdfPages} pages; got {asset.PdfPageCount.Value}."));
                }
                if (asset.PdfPageCount is <= 0)
                {
                    violations.Add(new MediaPreflightViolation(
                        "LI_PDF_EMPTY",
                        "LinkedIn PDF document has zero readable pages."));
                }
            }
        }
        else if (input.PostType == PostTypes.ShortVideo)
        {
            checks.Add("linkedin_video_specs");
            if (input.RequireMediaId && input.MediaId is null)
                violations.Add(new MediaPreflightViolation("LI_VIDEO_REQUIRED", "A LinkedIn short video requires a video file on the media server."));
            if (string.IsNullOrWhiteSpace(input.BodyText))
                violations.Add(new MediaPreflightViolation("LI_TEXT_REQUIRED", "A LinkedIn post requires text."));
        }
        else
        {
            checks.Add("linkedin_text_present");
            if (string.IsNullOrWhiteSpace(input.BodyText))
                violations.Add(new MediaPreflightViolation("LI_TEXT_REQUIRED", "A LinkedIn post requires text."));
        }
    }

    private static void EvaluateYouTube(
        MediaPreflightInput input,
        List<string> checks,
        List<MediaPreflightViolation> violations)
    {
        checks.Add("youtube_metadata_specs");
        if (input.RequireMediaId && input.MediaId is null)
        {
            var mediaMsg = input.PostType == PostTypes.VideoLongForm
                ? "A YouTube video requires a video file on the media server."
                : "A YouTube Short requires a video file on the media server.";
            violations.Add(new MediaPreflightViolation("YT_MEDIA_REQUIRED", mediaMsg));
        }

        if (YouTubeShortRules.TitleProblem(input.Title) is { } titleProblem)
            violations.Add(new MediaPreflightViolation("YT_TITLE_INVALID", titleProblem));

        if (YouTubeShortRules.DescriptionProblem(input.BodyText) is { } descProblem)
            violations.Add(new MediaPreflightViolation("YT_DESCRIPTION_INVALID", descProblem));

        if (input.YouTube is null)
        {
            violations.Add(new MediaPreflightViolation("YT_SETTINGS_REQUIRED", YouTubeShortRules.PrivacyQuestion));
        }
        else if (YouTubeShortRules.AnswersProblem(input.YouTube.Privacy, input.YouTube.MadeForKids, input.YouTube.AlteredContent) is { } ansProblem)
        {
            violations.Add(new MediaPreflightViolation("YT_SETTINGS_INVALID", ansProblem));
        }
    }

    private static void EvaluateGoogleBusiness(
        MediaPreflightInput input,
        List<string> checks,
        List<MediaPreflightViolation> violations)
    {
        checks.Add("google_business_graphic_specs");
        if (input.PostType != PostTypes.Graphic)
        {
            violations.Add(new MediaPreflightViolation(
                "GBP_POST_TYPE_INVALID",
                $"Google Business Profile publishes graphic posts only; got {input.PostType}."));
            return;
        }

        if (input.RequireMediaId && input.MediaId is null)
            violations.Add(new MediaPreflightViolation("GBP_MEDIA_REQUIRED", "A Google Business Profile graphic requires an image file on the media server."));

        if (!string.IsNullOrEmpty(input.BodyText) && input.BodyText.Length > GoogleBusinessMaxSummaryCharacters)
        {
            violations.Add(new MediaPreflightViolation(
                "GBP_SUMMARY_TOO_LONG",
                $"Google Business Profile post summary must be at most {GoogleBusinessMaxSummaryCharacters} characters; got {input.BodyText.Length}."));
        }

        if (input.Asset is { } asset)
        {
            var allowed = string.Equals(asset.ContentType, "image/jpeg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(asset.ContentType, "image/png", StringComparison.OrdinalIgnoreCase);
            if (!allowed)
            {
                violations.Add(new MediaPreflightViolation(
                    "GBP_IMAGE_FORMAT",
                    $"Google Business Profile graphics must be JPEG or PNG; got {asset.ContentType ?? "unknown"}."));
            }
            if (asset.ByteLength is > GoogleBusinessMaxImageBytes)
            {
                violations.Add(new MediaPreflightViolation(
                    "GBP_IMAGE_TOO_LARGE",
                    $"Google Business Profile images must be at most {GoogleBusinessMaxImageBytes:N0} bytes (10 MB); got {asset.ByteLength.Value:N0} bytes."));
            }
        }
    }

    private static void EvaluateThreads(
        MediaPreflightInput input,
        List<string> checks,
        List<MediaPreflightViolation> violations)
    {
        checks.Add("threads_specs");
        if (input.PostType is not (PostTypes.AuthorityPost or PostTypes.Graphic or PostTypes.CarouselImages or PostTypes.ShortVideo))
        {
            violations.Add(new MediaPreflightViolation(
                "THREADS_POST_TYPE_INVALID",
                $"Threads publishes text posts, graphics, photo carousels, and short videos; got {input.PostType}."));
            return;
        }

        if (!string.IsNullOrEmpty(input.BodyText) && input.BodyText.Length > ThreadsMaxCharacters)
        {
            violations.Add(new MediaPreflightViolation(
                "THREADS_TEXT_TOO_LONG",
                $"Threads posts must be at most {ThreadsMaxCharacters} characters; got {input.BodyText.Length}."));
        }

        if (input.PostType is PostTypes.Graphic or PostTypes.ShortVideo && input.RequireMediaId && input.MediaId is null)
            violations.Add(new MediaPreflightViolation("THREADS_MEDIA_REQUIRED", $"A Threads {input.PostType} requires a media file on the media server."));

        if (input.PostType == PostTypes.CarouselImages)
        {
            var count = input.SlideMediaIds?.Count ?? 0;
            if (count > 0 && count is < ThreadsCarouselMinSlides or > ThreadsCarouselMaxSlides)
            {
                violations.Add(new MediaPreflightViolation(
                    "THREADS_CAROUSEL_COUNT",
                    $"Threads carousels require between {ThreadsCarouselMinSlides} and {ThreadsCarouselMaxSlides} images; got {count}."));
            }
        }

        if (input.PostType == PostTypes.Graphic && input.Asset is { ByteLength: > ThreadsMaxImageBytes } asset)
        {
            violations.Add(new MediaPreflightViolation(
                "THREADS_IMAGE_TOO_LARGE",
                $"Threads images must be at most {ThreadsMaxImageBytes:N0} bytes (8 MB); got {asset.ByteLength.Value:N0} bytes."));
        }
    }

    [GeneratedRegex(@"(?i)\b(?:https?://|www\.)\S+", RegexOptions.CultureInvariant)]
    private static partial Regex CaptionUrlPattern();
}

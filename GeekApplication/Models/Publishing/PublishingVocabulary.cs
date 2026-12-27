namespace GeekApplication.Models.Publishing;

/// <summary>
/// A post's state. A post is made scheduled, from a draft; the scheduler moves it to <see cref="Publishing"/> and then to
/// <see cref="Published"/> or <see cref="Failed"/>, or, in the demo account's workspace, to <see cref="NotSent"/>: its time came and
/// nothing was sent anywhere. Unscheduling deletes it, and the draft stays.
/// </summary>
public static class PostStatuses
{
    public const string Scheduled = "scheduled";
    public const string Publishing = "publishing";
    public const string Published = "published";
    public const string Failed = "failed";
    public const string NotSent = "not_sent";

    public static readonly IReadOnlyList<string> All = [Scheduled, Publishing, Published, Failed, NotSent];

    /// <summary>The states of a post under way: a draft has at most one such post for each account.</summary>
    public static readonly IReadOnlyList<string> UnderWay = [Scheduled, Publishing];

    /// <summary>
    /// States in which a post still needs its media file: everything but published and not sent. A demo post's time has come and gone as
    /// a published post's has, so its file is cleared the same way.
    /// </summary>
    public static readonly IReadOnlyList<string> HoldingMedia = [Scheduled, Publishing, Failed];

    /// <summary>
    /// States a person may delete a post from: scheduled (unscheduling it), failed, or not sent (a demo post). One being sent or sent
    /// stays.
    /// </summary>
    public static readonly IReadOnlyList<string> Deletable = [Scheduled, Failed, NotSent];
}

/// <summary>
/// The accounts a workspace connects (geek_publishing.social_accounts.platform). LinkedIn has two: a Page, and a person's own profile; a
/// post for <c>linkedin</c> goes to either. A Google Business Profile account is one location of a Business Profile (migration 0130); a
/// post for <c>google_business</c> would go to it, once that place is posted (<see cref="PostPlatforms.GoogleBusiness"/>).
/// </summary>
public static class SocialAccountPlatforms
{
    public const string YouTube = "youtube";
    public const string Facebook = "facebook";
    public const string Instagram = "instagram";
    public const string InstagramDirect = "instagram_direct";
    public const string Threads = "threads";
    public const string LinkedInOrganization = "linkedin_organization";
    public const string LinkedInMember = "linkedin_member";
    public const string GoogleBusiness = PostPlatforms.GoogleBusiness;

    public static readonly IReadOnlyList<string> All = [YouTube, Facebook, Instagram, InstagramDirect, Threads, LinkedInOrganization, LinkedInMember, GoogleBusiness];

    /// <summary>The network (<see cref="PostPlatforms"/>) a post sent through an account of <paramref name="platform"/> goes to.</summary>
    public static string Network(string platform) => platform switch
    {
        LinkedInOrganization or LinkedInMember => PostPlatforms.LinkedIn,
        InstagramDirect => PostPlatforms.Instagram,
        _ => platform,
    };
}

/// <summary>A connected account's state. One that must be connected again says why.</summary>
public static class SocialAccountStatuses
{
    public const string Connected = "connected";
    public const string NeedsReconnect = "needs_reconnect";

    public static readonly IReadOnlyList<string> All = [Connected, NeedsReconnect];
}

/// <summary>
/// The place a draft is written for, and the network a post goes to. Meta ads and Google ads are places a draft is written for only:
/// an ad is copied into Meta Ads Manager or Google Ads by hand, so no post is ever one (<see cref="Posted"/>).
/// </summary>
public static class PostPlatforms
{
    public const string LinkedIn = "linkedin";
    public const string YouTube = "youtube";
    public const string Facebook = "facebook";
    public const string Instagram = "instagram";
    public const string Threads = "threads";
    public const string MetaAds = "meta_ads";
    public const string GoogleAds = "google_ads";

    /// <summary>
    /// A Google Business Profile local post (graphic). Published directly through a connected Business Profile location
    /// (<see cref="SocialAccountPlatforms.GoogleBusiness"/>) once Google Business Profile API access is approved.
    /// </summary>
    public const string GoogleBusiness = "google_business";

    /// <summary>Every place a draft may be written for.</summary>
    public static readonly IReadOnlyList<string> All = [LinkedIn, YouTube, Facebook, Instagram, Threads, MetaAds, GoogleAds, GoogleBusiness];

    /// <summary>The networks a post goes to: every place but the two ad places.</summary>
    public static readonly IReadOnlyList<string> Posted = [LinkedIn, YouTube, Facebook, Instagram, Threads, GoogleBusiness];

    /// <summary>The ad places, whose drafts are copied out and never scheduled.</summary>
    public static readonly IReadOnlyList<string> Ads = [MetaAds, GoogleAds];

    /// <summary>Why a draft for <paramref name="platform"/> is not scheduled, in the words the planner shows; null when it may be.</summary>
    public static string? CopiedOut(string platform) => platform switch
    {
        MetaAds => "An ad for Meta is not posted: copy its words and its files into Meta Ads Manager.",
        GoogleAds => "An ad for Google is not posted: copy its words and its files into Google Ads.",
        _ => null,
    };
}

/// <summary>
/// The one link a draft or a post carries, set by code and kept apart from its words as its tags are: the page a run's short pieces
/// point to, or the CTA an ad points to. An absolute http or https address of at most <see cref="MaxCharacters"/>, as the columns' own
/// check holds it.
/// </summary>
public static class PostLinks
{
    public const int MaxCharacters = 2048;

    /// <summary>Why <paramref name="link"/> cannot be a piece's link, or null when it can (or when there is none).</summary>
    public static string? Problem(string? link)
    {
        if (link is null) return null;
        if (link.Length > MaxCharacters) return $"A link is at most {MaxCharacters} characters.";
        if (link.Any(char.IsWhiteSpace) || link.Any(char.IsControl)) return "A link holds no spaces or control characters.";
        if (!Uri.TryCreate(link, UriKind.Absolute, out var address) || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(address.Host)
            || !(link.StartsWith("http://", StringComparison.Ordinal) || link.StartsWith("https://", StringComparison.Ordinal)))
            return "A link is an absolute http or https address.";
        return null;
    }
}

/// <summary>
/// A LinkedIn post's tags: 3 to 5 plain words of letters and digits, starting with a letter, without the #. LinkedIn's text format
/// reserves #, so a tag is sent as its hashtag template, never typed into the text. The planner, GeekRepository and the pass/fail check
/// all hold tags to this one rule.
/// </summary>
public static class PostHashtags
{
    public const int MinCount = 3;
    public const int MaxCount = 5;
    public const int MaxLength = 40;

    public static bool IsPlain(string? tag) =>
        tag is { Length: >= 2 and <= MaxLength } && char.IsAsciiLetter(tag[0]) && tag.All(char.IsAsciiLetterOrDigit);

    /// <summary>Why <paramref name="tags"/> are not a post's tags, or null when they are: a JSON array of 3 to 5 plain, distinct words.</summary>
    public static string? Problem(System.Text.Json.JsonElement tags)
    {
        if (tags.ValueKind != System.Text.Json.JsonValueKind.Array) return "A post's hashtags are a JSON array.";
        var words = new List<string>();
        foreach (var item in tags.EnumerateArray())
        {
            if (item.ValueKind != System.Text.Json.JsonValueKind.String || !IsPlain(item.GetString()))
                return "A hashtag is one plain word of letters and digits, starting with a letter, without the #.";
            words.Add(item.GetString()!);
        }
        if (words.Count is < MinCount or > MaxCount) return $"A post has {MinCount} to {MaxCount} hashtags.";
        if (words.Distinct(StringComparer.OrdinalIgnoreCase).Count() != words.Count) return "A hashtag is given once.";
        return null;
    }
}

/// <summary>What a draft is, the places each kind may be written for, and which kinds become posts.</summary>
public static class PostTypes
{
    /// <summary>The long-form article. LinkedIn has no public API for articles, so it is copied, never published.</summary>
    public const string Article = "article";

    /// <summary>A text post: its words, with its link and (on LinkedIn only) its tags kept apart from them.</summary>
    public const string AuthorityPost = "authority_post";
    public const string CarouselPdf = "carousel_pdf";
    public const string CarouselImages = "carousel_images";
    public const string ShortVideo = "short_video";
    /// <summary>A 16:9 long-form video published to a YouTube channel.</summary>
    public const string VideoLongForm = "video_long_form";
    /// <summary>A talking-head script to record; the recording is uploaded and starts a video run.</summary>
    public const string ShortScript = "short_script";

    /// <summary>
    /// A graphic: one drawn file (<c>media_id</c>) and its caption. On Meta ads and Google ads it is the ad, one draft per size, its
    /// words laid out to copy.
    /// </summary>
    public const string Graphic = "graphic";

    public static readonly IReadOnlyList<string> All = [Article, AuthorityPost, CarouselPdf, CarouselImages, ShortVideo, VideoLongForm, ShortScript, Graphic];

    /// <summary>
    /// The kinds that are sent to a network, the only kinds a post is. An article and a video script stay drafts, as does a graphic on
    /// an ad place (<see cref="PostPlatforms.Posted"/>).
    /// </summary>
    public static readonly IReadOnlyList<string> Publishable = [AuthorityPost, CarouselPdf, CarouselImages, ShortVideo, VideoLongForm, Graphic];

    /// <summary>Whether <paramref name="postType"/> is a slide deck carousel (LinkedIn PDF or Instagram multi-image).</summary>
    public static bool IsCarousel(string postType) => postType is CarouselPdf or CarouselImages;

    /// <summary>How far ahead a Reel is scheduled at least: Meta is asked to fetch and prepare it this long before its time.</summary>
    public static readonly TimeSpan ReelLead = TimeSpan.FromMinutes(30);

    /// <summary>Whether the post is a Reel: a Short sent to Instagram or Facebook, which Meta prepares before it is published.</summary>
    public static bool IsReel(string postType, string platform) =>
        postType == ShortVideo && platform is PostPlatforms.Instagram or PostPlatforms.Facebook;

    /// <summary>Whether the post is a YouTube Short: the one kind of post scheduled with YouTube's three answers (<see cref="YouTubeSettings"/>).</summary>
    public static bool IsYouTubeShort(string postType, string platform) =>
        postType == ShortVideo && platform == PostPlatforms.YouTube;

    /// <summary>Whether the post is a YouTube video (Short or long-form) requiring YouTube's three explicit answers (<see cref="YouTubeSettings"/>).</summary>
    public static bool IsYouTubeVideo(string postType, string platform) =>
        platform == PostPlatforms.YouTube && postType is ShortVideo or VideoLongForm;

    /// <summary>
    /// Whether a draft of <paramref name="postType"/> may be written for <paramref name="platform"/>: the places a run's kinds go to
    /// (<c>AgentRunPlaces.Taking</c>), with the article on LinkedIn and the script kept under YouTube as they always were. The
    /// migration checks the same pairs.
    /// </summary>
    public static bool Fits(string postType, string platform) => postType switch
    {
        Article or CarouselPdf => platform == PostPlatforms.LinkedIn,
        CarouselImages => platform is PostPlatforms.Instagram or PostPlatforms.Facebook or PostPlatforms.Threads,
        AuthorityPost => platform is PostPlatforms.LinkedIn or PostPlatforms.Facebook or PostPlatforms.Threads,
        ShortScript => platform == PostPlatforms.YouTube,
        ShortVideo => platform is PostPlatforms.YouTube or PostPlatforms.Facebook or PostPlatforms.Instagram or PostPlatforms.LinkedIn or PostPlatforms.Threads,
        VideoLongForm => platform == PostPlatforms.YouTube,
        Graphic => platform is PostPlatforms.LinkedIn or PostPlatforms.Facebook or PostPlatforms.Instagram or PostPlatforms.Threads or PostPlatforms.MetaAds or PostPlatforms.GoogleAds
            or PostPlatforms.GoogleBusiness,
        _ => false,
    };

    /// <summary>Whether a draft of <paramref name="postType"/> for <paramref name="platform"/> carries tags: a LinkedIn text post alone.</summary>
    public static bool TakesHashtags(string postType, string platform) => postType == AuthorityPost && platform == PostPlatforms.LinkedIn;

    /// <summary>Why a graphic's words, or an ad's, are not edited: the files are drawn from them, and the words go with the files.</summary>
    public const string GraphicWordsAreDrawn = "A graphic's words, and an ad's, go with the files drawn from them, so they are not edited.";

    /// <summary>Whether a draft of <paramref name="postType"/> names its file on the media server, which it must.</summary>
    public static bool NamesItsFile(string postType) => postType is ShortVideo or VideoLongForm or CarouselPdf or Graphic;
}

/// <summary>Who can see a YouTube Short (videos.insert <c>status.privacyStatus</c>). The person chooses; nothing is assumed.</summary>
public static class YouTubePrivacies
{
    public const string Public = "public";
    public const string Unlisted = "unlisted";
    public const string Private = "private";

    public static readonly IReadOnlyList<string> All = [Public, Unlisted, Private];
}

/// <summary>
/// What a YouTube Short must be before it is scheduled, so it is refused then rather than failing at its time: the three answers YouTube
/// asks (each named by its question, so a form can show the refusal as it is), and a title and description YouTube takes. The limits are
/// YouTube's own (videos.insert, as GeekSocial's <c>SocialVideoUploadValidator</c> holds them): a title of 1 to 100 characters, a
/// description of at most 5,000 bytes, and no <c>&lt;</c> or <c>&gt;</c> in either. A text that breaks one is refused, never shortened.
/// </summary>
public static class YouTubeShortRules
{
    public const int MaxTitleCharacters = 100;
    public const int MaxDescriptionBytes = 5000;

    public const string PrivacyQuestion = "Choose who can see the video: public, unlisted or private.";
    public const string MadeForKidsQuestion = "Say whether the video is made for kids. YouTube requires an answer.";
    public const string AlteredContentQuestion = "Say whether the video shows realistic altered or AI-made content. YouTube requires an answer.";

    /// <summary>The first of YouTube's questions left unanswered (or answered with a privacy that is not one), or null when all three are.</summary>
    public static string? AnswersProblem(string? privacy, bool? madeForKids, bool? alteredContent)
    {
        if (privacy is null || !YouTubePrivacies.All.Contains(privacy)) return PrivacyQuestion;
        if (madeForKids is null) return MadeForKidsQuestion;
        if (alteredContent is null) return AlteredContentQuestion;
        return null;
    }

    /// <summary>Why the Short's title cannot be YouTube's, or null when it can. The title is sent trimmed.</summary>
    public static string? TitleProblem(string? title)
    {
        var trimmed = title?.Trim() ?? string.Empty;
        if (trimmed.Length == 0) return "A YouTube Short needs a title. Give the draft one before scheduling it.";
        var characters = trimmed.EnumerateRunes().Count();
        if (characters > MaxTitleCharacters)
            return $"A YouTube title is at most {MaxTitleCharacters} characters and this one has {characters}. Shorten it before scheduling.";
        if (trimmed.AsSpan().IndexOfAny('<', '>') >= 0) return "YouTube allows no < or > in a title. Remove them before scheduling.";
        return null;
    }

    /// <summary>Why the Short's text cannot be YouTube's description, or null when it can. The description is sent trimmed.</summary>
    public static string? DescriptionProblem(string? description)
    {
        var trimmed = description?.Trim() ?? string.Empty;
        var bytes = System.Text.Encoding.UTF8.GetByteCount(trimmed);
        if (bytes > MaxDescriptionBytes)
            return $"A YouTube description is at most {MaxDescriptionBytes} bytes and this one has {bytes}. Shorten it before scheduling.";
        if (trimmed.AsSpan().IndexOfAny('<', '>') >= 0) return "YouTube allows no < or > in a description. Remove them before scheduling.";
        return null;
    }

    /// <summary>Why the Short's words cannot be sent to YouTube as they are, or null when they can.</summary>
    public static string? WordsProblem(string? title, string? description) => TitleProblem(title) ?? DescriptionProblem(description);
}

/// <summary>
/// Why a post failed (<c>geek_publishing.posts.failure_kind</c>, migration 0121); null for a post that has not failed. Two kinds are
/// try-again kinds, whose cause has passed: Send now takes such a post again, and scheduling its draft again replaces it. The other two
/// keep the rule that a failed post is deleted once its cause is fixed. A failure written before the column reads as null and counts as
/// <see cref="Other"/>.
/// </summary>
public static class PostFailureKinds
{
    /// <summary>GeekAPI reached the post more than its late limit after its time: it was not running then.</summary>
    public const string MissedTime = "missed_time";

    /// <summary>The network had not finished preparing the post's media at its time.</summary>
    public const string StillProcessing = "still_processing";

    /// <summary>The network refused the media, or the media it had prepared expired.</summary>
    public const string Rejected = "rejected";

    /// <summary>Anything else, including a send that may have reached the network.</summary>
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = [MissedTime, StillProcessing, Rejected, Other];

    /// <summary>The kinds whose cause has passed, so the post may be sent again as it is.</summary>
    public static readonly IReadOnlyList<string> TryAgain = [MissedTime, StillProcessing];

    /// <summary>Whether a failure of <paramref name="kind"/> may be sent again as it is: its cause has passed.</summary>
    public static bool IsTryAgain(string? kind) => kind is not null && TryAgain.Contains(kind);
}

/// <summary>Status of an optional chained first comment (<c>geek_publishing.posts.first_comment_status</c>).</summary>
public static class FirstCommentStatuses
{
    public const string Pending = "pending";
    public const string Published = "published";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Pending, Published, Failed];

    /// <summary>Whether <paramref name="platform"/> supports chained first comments.</summary>
    public static bool SupportedForPlatform(string platform) =>
        platform is PostPlatforms.LinkedIn or PostPlatforms.Facebook;
}

/// <summary>Structured error codes returned by publishing preflight, quota, and guardrail gates.</summary>
public static class PublishingFailureCodes
{
    public const string QuotaExceeded = "QUOTA_EXCEEDED";
    public const string PlatformDailyQuotaReached = "PLATFORM_DAILY_QUOTA_REACHED";
    public const string ContentHashMismatch = "CONTENT_HASH_MISMATCH";
    public const string CopyGuardrailBlocked = "COPY_GUARDRAIL_BLOCKED";
    public const string MediaPreflightFailed = "MEDIA_PREFLIGHT_FAILED";
    public const string AwaitingYouTubeUrl = "awaiting_youtube_url";
}

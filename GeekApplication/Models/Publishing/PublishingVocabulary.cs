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
/// post for <c>linkedin</c> goes to either.
/// </summary>
public static class SocialAccountPlatforms
{
    public const string YouTube = "youtube";
    public const string Facebook = "facebook";
    public const string Instagram = "instagram";
    public const string LinkedInOrganization = "linkedin_organization";
    public const string LinkedInMember = "linkedin_member";

    public static readonly IReadOnlyList<string> All = [YouTube, Facebook, Instagram, LinkedInOrganization, LinkedInMember];

    /// <summary>The network (<see cref="PostPlatforms"/>) a post sent through an account of <paramref name="platform"/> goes to.</summary>
    public static string Network(string platform) =>
        platform is LinkedInOrganization or LinkedInMember ? PostPlatforms.LinkedIn : platform;
}

/// <summary>A connected account's state. One that must be connected again says why.</summary>
public static class SocialAccountStatuses
{
    public const string Connected = "connected";
    public const string NeedsReconnect = "needs_reconnect";

    public static readonly IReadOnlyList<string> All = [Connected, NeedsReconnect];
}

/// <summary>The network a draft is written for and a post goes to.</summary>
public static class PostPlatforms
{
    public const string LinkedIn = "linkedin";
    public const string YouTube = "youtube";
    public const string Facebook = "facebook";
    public const string Instagram = "instagram";

    public static readonly IReadOnlyList<string> All = [LinkedIn, YouTube, Facebook, Instagram];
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

/// <summary>What a draft is, the networks each kind may be written for, and which kinds become posts.</summary>
public static class PostTypes
{
    /// <summary>The long-form article. LinkedIn has no public API for articles, so it is copied, never published.</summary>
    public const string Article = "article";
    public const string AuthorityPost = "authority_post";
    public const string CarouselPdf = "carousel_pdf";
    public const string ShortVideo = "short_video";
    /// <summary>A talking-head script to record; the recording is uploaded and starts a video run.</summary>
    public const string ShortScript = "short_script";

    public static readonly IReadOnlyList<string> All = [Article, AuthorityPost, CarouselPdf, ShortVideo, ShortScript];

    /// <summary>The kinds that are sent to a network, the only kinds a post is. An article and a video script stay drafts.</summary>
    public static readonly IReadOnlyList<string> Publishable = [AuthorityPost, CarouselPdf, ShortVideo];

    /// <summary>How far ahead a Reel is scheduled at least: Meta is asked to fetch and prepare it this long before its time.</summary>
    public static readonly TimeSpan ReelLead = TimeSpan.FromMinutes(30);

    /// <summary>Whether the post is a Reel: a Short sent to Instagram or Facebook, which Meta prepares before it is published.</summary>
    public static bool IsReel(string postType, string platform) =>
        postType == ShortVideo && platform is PostPlatforms.Instagram or PostPlatforms.Facebook;

    /// <summary>Whether the post is a YouTube Short: the one kind of post scheduled with YouTube's three answers (<see cref="YouTubeSettings"/>).</summary>
    public static bool IsYouTubeShort(string postType, string platform) =>
        postType == ShortVideo && platform == PostPlatforms.YouTube;

    /// <summary>Whether a draft of <paramref name="postType"/> may be written for <paramref name="platform"/>. The migration checks the same pairs.</summary>
    public static bool Fits(string postType, string platform) => postType switch
    {
        Article or AuthorityPost or CarouselPdf => platform == PostPlatforms.LinkedIn,
        ShortScript => platform == PostPlatforms.YouTube,
        ShortVideo => platform is PostPlatforms.YouTube or PostPlatforms.Facebook or PostPlatforms.Instagram,
        _ => false,
    };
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

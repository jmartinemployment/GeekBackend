namespace GeekApplication.Models.Repurposing;

/// <summary>
/// Where a workflow's content comes from. <see cref="RagProject"/> is an indexed Content Creator project and is allowed for one
/// tenant only (GeekAPI decides that, from REPURPOSING_RAG_OWNER_USER_ID); <see cref="Video"/> is an upload on the media server;
/// <see cref="Text"/> is text the person pasted.
/// </summary>
public static class RepurposeSourceTypes
{
    public const string RagProject = "rag_project";
    public const string Video = "video";
    public const string Text = "text";

    public static readonly IReadOnlyList<string> All = [RagProject, Video, Text];
}

/// <summary>
/// A workflow's state. <see cref="Queued"/> is ready to be claimed at its current step; <see cref="InProgress"/> is held by a worker
/// (a lock id and a lease); <see cref="WaitingForVps"/> is released while the media server works and is moved on only by the
/// server's report; <see cref="Completed"/> and <see cref="Failed"/> are final.
/// </summary>
public static class RepurposeWorkflowStatuses
{
    public const string Queued = "queued";
    public const string WaitingForVps = "waiting_for_vps";
    public const string InProgress = "in_progress";
    public const string Completed = "completed";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Queued, WaitingForVps, InProgress, Completed, Failed];

    /// <summary>The states a worker may claim from. A held row whose lease has lapsed is claimable: its worker stopped.</summary>
    public static readonly IReadOnlyList<string> Claimable = [Queued, InProgress];
}

/// <summary>
/// A workflow's steps, in the order they run. A workflow only ever moves forward through this list; <see cref="Pending"/> is the
/// directive's column default and is never stored by the repository, which sets the first step from the source type.
/// </summary>
public static class RepurposeWorkflowSteps
{
    public const string Pending = "pending";
    public const string VpsTranscription = "vps_transcription";
    public const string IngestionAgent = "ingestion_agent";
    public const string ParallelGeneration = "parallel_generation";
    public const string VpsFfmpegSlicing = "vps_ffmpeg_slicing";
    public const string ChannelQaAgent = "channel_qa_agent";
    public const string PlannerInsertion = "planner_insertion";
    public const string Done = "done";

    public static readonly IReadOnlyList<string> All =
        [Pending, VpsTranscription, IngestionAgent, ParallelGeneration, VpsFfmpegSlicing, ChannelQaAgent, PlannerInsertion, Done];

    /// <summary>The step a new workflow starts at: a video is transcribed first; an indexed project and text go straight to the brief.</summary>
    public static string FirstFor(string sourceType) => sourceType switch
    {
        RepurposeSourceTypes.Video => VpsTranscription,
        RepurposeSourceTypes.RagProject or RepurposeSourceTypes.Text => IngestionAgent,
        _ => throw new ArgumentOutOfRangeException(nameof(sourceType), sourceType, "Not a source type."),
    };

    /// <summary>The step's place in the run order, or -1 for a word that is not a step.</summary>
    public static int Position(string? step) => step is null ? -1 : All.ToList().IndexOf(step);
}

/// <summary>One agent's run within a step, as its step log records it.</summary>
public static class WorkflowStepLogStatuses
{
    public const string Started = "started";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Started, Succeeded, Failed];

    /// <summary>The two states a started log can be finished in.</summary>
    public static readonly IReadOnlyList<string> Finished = [Succeeded, Failed];
}

/// <summary>A held post's state. Only Step 6's scheduler moves a post past <see cref="Draft"/>.</summary>
public static class HeldPostStatuses
{
    public const string Draft = "draft";
    public const string Scheduled = "scheduled";
    public const string Publishing = "publishing";
    public const string Published = "published";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Draft, Scheduled, Publishing, Published, Failed];

    /// <summary>States in which a post still needs its media file: everything but published.</summary>
    public static readonly IReadOnlyList<string> HoldingMedia = [Draft, Scheduled, Publishing, Failed];

    /// <summary>States a person may delete a post from: one that is not on its way to a network and has not reached one.</summary>
    public static readonly IReadOnlyList<string> Deletable = [Draft, Failed];
}

/// <summary>The network a held post is for.</summary>
/// <summary>
/// The accounts a tenant connects (geek_repurposing.social_accounts.platform). LinkedIn has two: a Page, and a person's own
/// profile; a held post for <c>linkedin</c> goes to either.
/// </summary>
public static class SocialAccountPlatforms
{
    public const string YouTube = "youtube";
    public const string Facebook = "facebook";
    public const string Instagram = "instagram";
    public const string LinkedInOrganization = "linkedin_organization";
    public const string LinkedInMember = "linkedin_member";

    public static readonly IReadOnlyList<string> All = [YouTube, Facebook, Instagram, LinkedInOrganization, LinkedInMember];

    /// <summary>The network (<see cref="HeldPostPlatforms"/>) a post sent through an account of <paramref name="platform"/> goes to.</summary>
    public static string Network(string platform) =>
        platform is LinkedInOrganization or LinkedInMember ? HeldPostPlatforms.LinkedIn : platform;
}

/// <summary>A connected account's state. One that must be connected again says why.</summary>
public static class SocialAccountStatuses
{
    public const string Connected = "connected";
    public const string NeedsReconnect = "needs_reconnect";

    public static readonly IReadOnlyList<string> All = [Connected, NeedsReconnect];
}

public static class HeldPostPlatforms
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
public static class HeldPostHashtags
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

/// <summary>What a held post is, and the networks each kind may be held for.</summary>
public static class HeldPostTypes
{
    /// <summary>The long-form article. LinkedIn has no public API for articles, so it is copied, never published.</summary>
    public const string Article = "article";
    public const string AuthorityPost = "authority_post";
    public const string CarouselPdf = "carousel_pdf";
    public const string ShortVideo = "short_video";
    /// <summary>A talking-head script to record; the recording is uploaded and starts a video workflow.</summary>
    public const string ShortScript = "short_script";

    public static readonly IReadOnlyList<string> All = [Article, AuthorityPost, CarouselPdf, ShortVideo, ShortScript];

    /// <summary>The kinds that are sent to a network. An article and a video script stay drafts (the migration checks the same).</summary>
    public static readonly IReadOnlyList<string> Publishable = [AuthorityPost, CarouselPdf, ShortVideo];

    /// <summary>How far ahead a Reel is scheduled at least: Meta is asked to fetch and prepare it this long before its time.</summary>
    public static readonly TimeSpan ReelLead = TimeSpan.FromMinutes(30);

    /// <summary>Whether the post is a Reel: a Short sent to Instagram or Facebook, which Meta prepares before it is published.</summary>
    public static bool IsReel(string postType, string platform) =>
        postType == ShortVideo && platform is HeldPostPlatforms.Instagram or HeldPostPlatforms.Facebook;

    /// <summary>Whether the post is a YouTube Short: the one kind of post scheduled with YouTube's three answers (<see cref="YouTubeSettings"/>).</summary>
    public static bool IsYouTubeShort(string postType, string platform) =>
        postType == ShortVideo && platform == HeldPostPlatforms.YouTube;

    /// <summary>Whether a post of <paramref name="postType"/> may be held for <paramref name="platform"/>. The migration checks the same pairs.</summary>
    public static bool Fits(string postType, string platform) => postType switch
    {
        Article or AuthorityPost or CarouselPdf => platform == HeldPostPlatforms.LinkedIn,
        ShortScript => platform == HeldPostPlatforms.YouTube,
        ShortVideo => platform is HeldPostPlatforms.YouTube or HeldPostPlatforms.Facebook or HeldPostPlatforms.Instagram,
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

/// <summary>
/// The machine-readable reasons a repurposing store call is refused. GeekRepository maps them to HTTP, and GeekAPI reads the code,
/// never the wording.
/// </summary>
public static class RepurposingFailureCodes
{
    public const string InvalidRequest = "invalid_request";
    public const string NotFound = "not_found";
    public const string Conflict = "conflict";

    /// <summary>
    /// The caller's lock is no longer the workflow's: its lease lapsed and another worker claimed it, or it was released. Nothing was
    /// written; the caller stops the step.
    /// </summary>
    public const string LockLost = "lock_lost";

    /// <summary>
    /// GeekAPI's own, never GeekRepository's: GeekRepository could not be reached, answered late, or answered something GeekAPI
    /// could not read. Nothing is known to have been written, and the caller reports it rather than reading it as "nothing there".
    /// </summary>
    public const string StoreUnavailable = "store_unavailable";

    /// <summary>GeekAPI's own: the signed-in person may not do this (no tenant yet, or RAG for a tenant that is not Jeff's).</summary>
    public const string Forbidden = "forbidden";

    /// <summary>GeekAPI's own: a setting a run needs is missing (the agents' provider, the media server), so nothing was started.</summary>
    public const string NotConfigured = "not_configured";

    /// <summary>
    /// GeekAPI's own: the media server could not be reached, answered late, or answered something GeekAPI could not read. Nothing is
    /// known to have changed on it, and the caller reports it rather than reading it as "no files".
    /// </summary>
    public const string MediaUnavailable = "media_unavailable";
}

/// <summary>How a claim came out. Not finding the workflow at all is a not_found failure, not an outcome.</summary>
public static class WorkflowClaimOutcomes
{
    /// <summary>The caller now holds the workflow.</summary>
    public const string Claimed = "claimed";

    /// <summary>Another worker holds it, with a lease that has not lapsed; the claim carries when it does.</summary>
    public const string Held = "held";

    /// <summary>It is waiting for the media server, or finished; no worker may claim it.</summary>
    public const string NotClaimable = "not_claimable";
}

/// <summary>Limits the store enforces on every call that carries them.</summary>
public static class RepurposingLimits
{
    public const int DefaultListLimit = 50;
    public const int MaxListLimit = 200;

    /// <summary>
    /// The shortest and longest hold a worker or a sender may ask for. A hold is taken once and never renewed, so it covers the whole of
    /// the work: a post's send is held for <c>PostSendWork.Hold</c>, the push of the largest Short included.
    /// </summary>
    public const int MinLeaseSeconds = 15;
    public const int MaxLeaseSeconds = 3600;

    /// <summary>The directive's default quota: 50 GiB of media per tenant.</summary>
    public const long DefaultStorageQuotaBytes = 53_687_091_200;

    /// <summary>A CTA's limits, v1's (<c>ContentProfileLimits</c>) and the columns' widths.</summary>
    public const int MaxCtaLabelCharacters = 120;
    public const int MaxCtaPurposeCharacters = 500;
    public const int MaxCtaUrlCharacters = 2048;
}

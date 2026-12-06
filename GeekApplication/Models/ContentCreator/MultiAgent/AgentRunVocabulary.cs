using GeekApplication.Models.Publishing;

namespace GeekApplication.Models.ContentCreator.MultiAgent;

/// <summary>
/// The multi-agent methods Content Creator runs. Each run and each of its drafts names its method, so a new method adds a value here
/// and to the migration's check, not a table.
/// </summary>
public static class AgentRunMethods
{
    /// <summary>One source turned into an article, a LinkedIn post, a carousel, and a Short's script or a video's Shorts.</summary>
    public const string Repurpose = "repurpose";

    public static readonly IReadOnlyList<string> All = [Repurpose];
}

/// <summary>
/// Where a run's content comes from. <see cref="RagProject"/> is an indexed Content Creator project and is allowed for one workspace
/// only (GeekAPI decides that, from REPURPOSING_RAG_OWNER_USER_ID); <see cref="Video"/> is an upload on the media server;
/// <see cref="Text"/> is text the person pasted.
/// </summary>
public static class AgentRunSourceTypes
{
    public const string RagProject = "rag_project";
    public const string Video = "video";
    public const string Text = "text";

    public static readonly IReadOnlyList<string> All = [RagProject, Video, Text];
}

/// <summary>
/// The short pieces a run is asked to make, each with a count (Geek-Social-v2 plans/screens.md, Stage 2 item 1). There is no image and
/// no ad: a picture is made for a graphic, and a graphic sent to Meta ads or Google ads is the ad. Emails come with Stage 5. A count is
/// <see cref="MinCount"/> to <see cref="MaxCount"/>: each writer hands in its whole count in one reply, held to its output limit, so ten
/// text posts, ten graphics and ten carousels are the most one run makes.
/// </summary>
public static class AgentRunPieceKinds
{
    public const string TextPost = "text_post";
    public const string Graphic = "graphic";
    public const string Carousel = "carousel";
    public const string VideoScript = "video_script";

    /// <summary>Shorts cut from the run's video; only a run that starts from a video makes them.</summary>
    public const string ShortVideo = "short_video";

    public static readonly IReadOnlyList<string> All = [TextPost, Graphic, Carousel, VideoScript, ShortVideo];

    public const int MinCount = 1;
    public const int MaxCount = 10;
}

/// <summary>
/// Where a run's pieces go, chosen apart from what is made: the networks a post is sent to, and the two ad places whose drafts are
/// copied out. Each place is the draft's platform of the same name (<see cref="PostPlatforms"/>). Email is Stage 5's.
/// </summary>
public static class AgentRunPlaces
{
    public const string LinkedIn = PostPlatforms.LinkedIn;
    public const string Facebook = PostPlatforms.Facebook;
    public const string Instagram = PostPlatforms.Instagram;
    public const string YouTube = PostPlatforms.YouTube;
    public const string MetaAds = PostPlatforms.MetaAds;
    public const string GoogleAds = PostPlatforms.GoogleAds;

    public static readonly IReadOnlyList<string> All = [LinkedIn, Facebook, Instagram, YouTube, MetaAds, GoogleAds];

    /// <summary>The places a graphic is a social post on, each with its caption; on the ad places it is the ad.</summary>
    public static readonly IReadOnlyList<string> Social = [LinkedIn, Facebook, Instagram];

    public static readonly IReadOnlyList<string> Ads = [MetaAds, GoogleAds];

    /// <summary>
    /// The places that take a kind, in this list's order: a text post on LinkedIn and Facebook; a graphic on LinkedIn, Facebook,
    /// Instagram, Meta ads and Google ads; a carousel on LinkedIn only, as a PDF; a Short on YouTube, Facebook and Instagram (Reels); and
    /// a video script nowhere, since it is copied out to record.
    /// </summary>
    public static IReadOnlyList<string> Taking(string kind) => kind switch
    {
        AgentRunPieceKinds.TextPost => [LinkedIn, Facebook],
        AgentRunPieceKinds.Graphic => [LinkedIn, Facebook, Instagram, MetaAds, GoogleAds],
        AgentRunPieceKinds.Carousel => [LinkedIn],
        AgentRunPieceKinds.ShortVideo => [Facebook, Instagram, YouTube],
        AgentRunPieceKinds.VideoScript => [],
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a kind of piece."),
    };

    /// <summary>Whether <paramref name="place"/> takes <paramref name="kind"/>.</summary>
    public static bool Takes(string place, string kind) => Taking(kind).Contains(place);

    /// <summary>The name a place is shown by, as the screens and the refusals name it.</summary>
    public static string NameOf(string place) => place switch
    {
        LinkedIn => "LinkedIn",
        Facebook => "Facebook",
        Instagram => "Instagram",
        YouTube => "YouTube",
        MetaAds => "Meta ads",
        GoogleAds => "Google ads",
        _ => place,
    };
}

/// <summary>
/// A run's state. <see cref="Queued"/> is ready to be claimed at its current step; <see cref="InProgress"/> is held by a worker (a lock
/// id and a lease); <see cref="WaitingForVps"/> is released while the media server works and is moved on only by the server's report;
/// <see cref="Completed"/> and <see cref="Failed"/> are final.
/// </summary>
public static class AgentRunStatuses
{
    public const string Queued = "queued";
    public const string WaitingForVps = "waiting_for_vps";
    public const string InProgress = "in_progress";
    public const string Completed = "completed";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Queued, WaitingForVps, InProgress, Completed, Failed];

    /// <summary>The states a worker may claim from. A held row whose lease has lapsed is claimable: its worker stopped.</summary>
    public static readonly IReadOnlyList<string> Claimable = [Queued, InProgress];

    /// <summary>The states of a run that has not finished: it still needs its source and the clips it made.</summary>
    public static readonly IReadOnlyList<string> Unfinished = [Queued, WaitingForVps, InProgress];
}

/// <summary>
/// A run's steps, in the order they run. A run only ever moves forward through this list; <see cref="Pending"/> is the column default
/// and is never stored by the repository, which sets the first step from the source type.
/// </summary>
public static class AgentRunSteps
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

    /// <summary>The step a new run starts at: a video is transcribed first; an indexed project and text go straight to the brief.</summary>
    public static string FirstFor(string sourceType) => sourceType switch
    {
        AgentRunSourceTypes.Video => VpsTranscription,
        AgentRunSourceTypes.RagProject or AgentRunSourceTypes.Text => IngestionAgent,
        _ => throw new ArgumentOutOfRangeException(nameof(sourceType), sourceType, "Not a source type."),
    };

    /// <summary>The step's place in the run order, or -1 for a word that is not a step.</summary>
    public static int Position(string? step) => step is null ? -1 : All.ToList().IndexOf(step);
}

/// <summary>One agent's run within a step, as its record keeps it.</summary>
public static class AgentRunStepStatuses
{
    public const string Started = "started";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Started, Succeeded, Failed];

    /// <summary>The two states a started record can be finished in.</summary>
    public static readonly IReadOnlyList<string> Finished = [Succeeded, Failed];
}

/// <summary>How a claim came out. Not finding the run at all is a not_found failure, not an outcome.</summary>
public static class AgentRunClaimOutcomes
{
    /// <summary>The caller now holds the run.</summary>
    public const string Claimed = "claimed";

    /// <summary>Another worker holds it, with a lease that has not lapsed; the claim carries when it does.</summary>
    public const string Held = "held";

    /// <summary>It is waiting for the media server, or finished; no worker may claim it.</summary>
    public const string NotClaimable = "not_claimable";
}

/// <summary>A CTA's limits, GeekSocial v1's (<c>ContentProfileLimits</c>) and the columns' widths.</summary>
public static class CtaLimits
{
    public const int MaxLabelCharacters = 120;
    public const int MaxPurposeCharacters = 500;
    public const int MaxUrlCharacters = 2048;
}

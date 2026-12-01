namespace GeekApplication.Models.Social;

/// <summary>
/// Where a held post is. It waits (<see cref="Queued"/>), is being sent (<see cref="Processing"/>), or is finished
/// as <see cref="Published"/> (every account), <see cref="PartlyPublished"/> (some), <see cref="Failed"/> (none),
/// <see cref="Missed"/> (too late to send) or <see cref="Cancelled"/>.
/// </summary>
public static class SocialHeldPostStatuses
{
    public const string Queued = "queued";
    public const string Processing = "processing";
    public const string Published = "published";
    public const string PartlyPublished = "partly_published";
    public const string Failed = "failed";
    public const string Missed = "missed";
    public const string Cancelled = "cancelled";

    public static readonly IReadOnlyList<string> All =
        new[] { Queued, Processing, Published, PartlyPublished, Failed, Missed, Cancelled };

    /// <summary>The states a post never leaves. Every one of them carries a finish time.</summary>
    public static bool IsFinished(string? status) => status is not null && status != Queued && status != Processing && All.Contains(status);
}

/// <summary>Where one account's send of a held post is. An unknown outcome is final: it is never sent again.</summary>
public static class SocialHeldTargetStatuses
{
    public const string Queued = "queued";
    public const string Processing = "processing";
    public const string Published = "published";
    public const string Refused = "refused";
    public const string OutcomeUnknown = "outcome_unknown";
    public const string Missed = "missed";
    public const string Cancelled = "cancelled";

    public static readonly IReadOnlyList<string> All =
        new[] { Queued, Processing, Published, Refused, OutcomeUnknown, Missed, Cancelled };

    /// <summary>The states a target may be recorded in once its send has been tried or ruled out.</summary>
    public static readonly IReadOnlyList<string> Outcomes =
        new[] { Published, Refused, OutcomeUnknown, Missed, Cancelled };
}

/// <summary>Why a held post was not sent, beyond the codes the platforms give (<see cref="SocialFailureCodes"/>).</summary>
public static class SocialHeldFailureCodes
{
    /// <summary>GeekSocial was not running at the chosen time and the post was too late to send.</summary>
    public const string MissedWindow = "missed_window";

    /// <summary>The Reviewer refused the text at the chosen time. Nothing was sent.</summary>
    public const string ReviewRefused = "review_refused";

    /// <summary>GeekSocial restarted before this account's turn. Nothing was sent to it.</summary>
    public const string Interrupted = "interrupted";
}

/// <summary>A post held until its time, with the accounts it goes to.</summary>
public sealed class HeldPost
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string ActorUserId { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
    public string? VideoUrl { get; set; }
    public string? LinkUrl { get; set; }
    public string? LinkTitle { get; set; }
    public string? LinkDescription { get; set; }

    /// <summary>The address of the page the post is written from, which its words may carry. Found by GeekAPI, never sent by a browser.</summary>
    public string? ApprovedLink { get; set; }
    public DateTime PublishAt { get; set; }
    public string Status { get; set; } = SocialHeldPostStatuses.Queued;
    public DateTime? ClaimedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public IReadOnlyList<HeldPostTarget> Targets { get; set; } = Array.Empty<HeldPostTarget>();
}

/// <summary>One account a held post goes to, and what became of the send.</summary>
public sealed class HeldPostTarget
{
    public Guid Id { get; set; }
    public Guid HeldPostId { get; set; }
    public Guid AccountId { get; set; }
    public string Platform { get; set; } = string.Empty;

    /// <summary>The shape sent to this account's network: the same post is a link on one and a picture on another.</summary>
    public string Kind { get; set; } = SocialPostKinds.Text;

    public string Status { get; set; } = SocialHeldTargetStatuses.Queued;
    public string? PlatformPostId { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureText { get; set; }
    public DateTime? AttemptedAt { get; set; }
}

/// <summary>The account a held post will go to and the shape it takes there.</summary>
public sealed class HoldPostTargetCommand
{
    public Guid AccountId { get; set; }
    public string Kind { get; set; } = SocialPostKinds.Text;
}

/// <summary>A post to hold, already shaped and reviewed. The store keeps it and its targets as one unit.</summary>
public sealed class HoldPostCommand
{
    public string ActorUserId { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
    public string? VideoUrl { get; set; }
    public string? LinkUrl { get; set; }
    public string? LinkTitle { get; set; }
    public string? LinkDescription { get; set; }

    /// <summary>The address of the page the post is written from, which its words may carry. Found by GeekAPI, never sent by a browser.</summary>
    public string? ApprovedLink { get; set; }
    public DateTime PublishAt { get; set; }
    public DateTime At { get; set; }
    public List<HoldPostTargetCommand> Targets { get; set; } = new();
}

/// <summary>The moment a post is cancelled or claimed, as the caller's clock read it.</summary>
public sealed class HeldPostAtCommand
{
    public DateTime At { get; set; }
}

/// <summary>What became of one account's send. A published target names the platform's post; no other does.</summary>
public sealed class RecordHeldTargetOutcomeCommand
{
    public string Status { get; set; } = SocialHeldTargetStatuses.Refused;
    public string? PlatformPostId { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureText { get; set; }
    public DateTime At { get; set; }
}

/// <summary>The state a post ends in, once every target has an outcome.</summary>
public sealed class FinishHeldPostCommand
{
    public string Status { get; set; } = SocialHeldPostStatuses.Failed;
    public DateTime At { get; set; }
}

/// <summary>Claims that no live container owns any more: processing for longer than the caller's cutoff.</summary>
public sealed class FailStaleHeldPostsCommand
{
    public DateTime ClaimedBefore { get; set; }
    public DateTime At { get; set; }
}

/// <summary>The posts a stale-claim recovery failed. Their targets were left as they were, or failed as unknown.</summary>
public sealed class SocialStaleHeldPosts
{
    public List<Guid> HeldPostIds { get; set; } = new();
}

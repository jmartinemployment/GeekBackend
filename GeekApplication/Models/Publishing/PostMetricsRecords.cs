namespace GeekApplication.Models.Publishing;

/// <summary>
/// The newest engagement GeekAPI read for one published post (geek_publishing.post_metrics, migration 0132). A count the post's
/// connection may not read is null, never 0; <see cref="Note"/> says why when one could not be read.
/// </summary>
public sealed record SavePostMetricsCommand(
    Guid PostId, string Platform, string PlatformPostId, int? Likes, int? Comments, int? Shares, int? Reach, int? Impressions, string? Note);

/// <summary>
/// One published post's newest engagement with what it was: its place, when it was published, and, for a campaign draft's post, the
/// campaign, the day's variant and its callout, the tool and the Use Case, so results can be compared callout by callout.
/// </summary>
public sealed record PostMetrics(
    Guid PostId,
    Guid WorkspaceId,
    string Platform,
    string PlatformPostId,
    DateTimeOffset? PublishedAt,
    Guid? DraftId,
    string? Campaign,
    string? Variant,
    string? Callout,
    string? Tool,
    string? UseCase,
    int? Likes,
    int? Comments,
    int? Shares,
    int? Reach,
    int? Impressions,
    string? Note,
    DateTimeOffset FetchedAt);

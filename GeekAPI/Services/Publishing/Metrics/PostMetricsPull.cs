using System.Text.Json;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;

namespace GeekAPI.Services.Publishing.Metrics;

/// <summary>What one read of a workspace's published posts did: how many were read, and why each other one was not.</summary>
public sealed record PostMetricsPullOutcome(int Read, IReadOnlyList<string> NotRead, IReadOnlyList<PostMetrics> Metrics);

/// <summary>
/// Reads back the engagement of a workspace's published posts (Jeff, 9 Dec 2026, the test campaign), asked for once and done, never on
/// a timer: for each post published to a Facebook Page, its reactions, comments and (for a feed post) shares; for each published to
/// Instagram, its likes and comments; each through the account's own token from <see cref="AccountTokenProvider"/>, which publishing uses.
/// Reach and impressions are left null: they need Meta's read_insights and instagram_manage_insights, which the connection does not
/// ask for. LinkedIn and Google Business Profile posts are not read (said in <see cref="PostMetricsPullOutcome.NotRead"/>).
/// </summary>
public sealed class PostMetricsPull(
    IPostStore posts, IPostMetricsStore metrics, AccountTokenProvider tokens, MetaGraphClient graph, ILogger<PostMetricsPull> logger)
{
    public const int MaxPosts = 200;
    public const string NoInsights =
        "Reach and impressions need Meta's read_insights (Facebook) or instagram_manage_insights (Instagram), which the connection does not ask for.";

    public async Task<PostMetricsPullOutcome> PullAsync(Guid workspaceId, CancellationToken ct)
    {
        var listed = await posts.ListAsync(workspaceId, PostStatuses.Published, MaxPosts, ct).ConfigureAwait(false);
        if (!listed.IsSuccess) return new PostMetricsPullOutcome(0, [$"The published posts could not be read: {listed.Error}"], []);

        var notRead = new List<string>();
        var saved = new List<PostMetrics>();
        var opened = new Dictionary<Guid, (GeekApplication.Models.Social.SocialToken? Token, string? Problem)>();
        foreach (var post in listed.Value!)
        {
            if (post.Platform is not (PostPlatforms.Facebook or PostPlatforms.Instagram))
            {
                notRead.Add($"{post.Id} ({post.Platform}): engagement is read from Facebook and Instagram only.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(post.PlatformPostId) || post.AccountId is not { } accountId)
            {
                notRead.Add($"{post.Id} ({post.Platform}): the post names no id on its network or no account.");
                continue;
            }

            if (!opened.TryGetValue(accountId, out var session))
            {
                var usable = await tokens.GetAsync(accountId, ct).ConfigureAwait(false);
                session = usable.IsSuccess ? (usable.Value!.AccessToken, null) : (null, usable.Error);
                opened[accountId] = session;
            }

            if (session.Token is null)
            {
                notRead.Add($"{post.Id} ({post.Platform}): the account's sign-in could not be used ({session.Problem}).");
                continue;
            }

            var read = await graph.GetAsync(post.PlatformPostId, session.Token, [new("fields", FieldsFor(post.Platform, post.PlatformPostId))], ct)
                .ConfigureAwait(false);
            if (!read.IsSuccess)
            {
                if (await tokens.MarkNeedsReconnectIfAuthRefusedAsync(accountId, read.ErrorCode, read.Error, ct).ConfigureAwait(false))
                    opened[accountId] = (null, read.Error);
                notRead.Add($"{post.Id} ({post.Platform}): Meta did not answer its counts ({read.Error}).");
                continue;
            }

            var (likes, comments, shares) = CountsOf(post.Platform, read.Value);
            var recorded = await metrics.SaveAsync(post.WorkspaceId,
                new SavePostMetricsCommand(post.Id, post.Platform, post.PlatformPostId, likes, comments, shares, null, null, NoInsights), ct)
                .ConfigureAwait(false);
            if (recorded.IsSuccess) saved.Add(recorded.Value!);
            else notRead.Add($"{post.Id} ({post.Platform}): its counts could not be recorded ({recorded.Error}).");
        }

        logger.LogInformation("Engagement read for {Read} published post(s) of workspace {WorkspaceId}; {NotRead} not read.", saved.Count, workspaceId, notRead.Count);
        return new PostMetricsPullOutcome(saved.Count, notRead, saved);
    }

    /// <summary>
    /// The fields asked of a post: a Facebook feed post's id is the Page's and the post's joined by "_", and only such a post has shares;
    /// a photo or a video is asked its reactions and comments. An Instagram post is asked its likes and comments.
    /// </summary>
    public static string FieldsFor(string platform, string platformPostId) => platform == PostPlatforms.Instagram
        ? "like_count,comments_count"
        : "reactions.summary(total_count).limit(0),comments.summary(total_count).limit(0)" + (platformPostId.Contains('_', StringComparison.Ordinal) ? ",shares" : "");

    /// <summary>The counts in Meta's answer; a count it did not give is null, never 0.</summary>
    public static (int? Likes, int? Comments, int? Shares) CountsOf(string platform, JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object) return (null, null, null);
        if (platform == PostPlatforms.Instagram) return (Int(answer, "like_count"), Int(answer, "comments_count"), null);
        return (Summary(answer, "reactions"), Summary(answer, "comments"),
            answer.TryGetProperty("shares", out var shares) && shares.ValueKind == JsonValueKind.Object ? Int(shares, "count") : null);
    }

    private static int? Summary(JsonElement answer, string edge) =>
        answer.TryGetProperty(edge, out var value) && value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Object
            ? Int(summary, "total_count")
            : null;

    private static int? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= 0
            ? number
            : null;
}

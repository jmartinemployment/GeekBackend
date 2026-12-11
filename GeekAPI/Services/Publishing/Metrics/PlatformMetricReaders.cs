using System.Globalization;
using System.Text.Json;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;

namespace GeekAPI.Services.Publishing.Metrics;

/// <summary>Normalized result returned by an <see cref="IPlatformMetricReader"/> for one published post.</summary>
public sealed record PlatformMetricReading(
    string Status,
    int? Impressions = null,
    int? Reach = null,
    int? Likes = null,
    int? Comments = null,
    int? Shares = null,
    int? Saves = null,
    int? Clicks = null,
    int? VideoViews = null,
    decimal? AvgWatchSeconds = null,
    string? Note = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    bool AuthRefused = false)
{
    public const string OkStatus = "ok";
    public const string SkippedStatus = "skipped";
    public const string FailedStatus = "failed";

    public static PlatformMetricReading Ok(
        int? impressions = null,
        int? reach = null,
        int? likes = null,
        int? comments = null,
        int? shares = null,
        int? saves = null,
        int? clicks = null,
        int? videoViews = null,
        decimal? avgWatchSeconds = null,
        string? note = null) =>
        new(OkStatus, impressions, reach, likes, comments, shares, saves, clicks, videoViews, avgWatchSeconds, note);

    public static PlatformMetricReading Skipped(string note) =>
        new(SkippedStatus, Note: note);

    public static PlatformMetricReading Failed(string errorCode, string errorMessage, bool authRefused = false) =>
        new(FailedStatus, ErrorCode: errorCode, ErrorMessage: errorMessage, AuthRefused: authRefused);
}

/// <summary>Reads normalized engagement metrics from one external platform using a logger-stripped outbound client.</summary>
public interface IPlatformMetricReader
{
    bool Supports(string postPlatform, string? accountPlatform);

    Task<PlatformMetricReading> ReadAsync(Post post, string? accountPlatform, CancellationToken ct);
}

/// <summary>
/// LinkedIn metric reader (<c>Linkedin-Version: 202610</c> via logger-stripped <see cref="LinkedInClient"/>).
/// Organization posts query <c>organizationalEntityShareStatistics</c>; personal member posts
/// (<c>linkedin_member</c>) are explicitly marked <c>skipped</c> because LinkedIn's <c>r_member_social</c>
/// permission is closed, so zero counts are never fabricated.
/// </summary>
public sealed class LinkedInMetricReader(
    AccountTokenProvider tokens,
    LinkedInClient linkedIn) : IPlatformMetricReader
{
    public const string MemberUnavailableNote = "LinkedIn member analytics unavailable: r_member_social closed";

    public bool Supports(string postPlatform, string? accountPlatform) =>
        string.Equals(postPlatform, PostPlatforms.LinkedIn, StringComparison.Ordinal)
        || accountPlatform is SocialAccountPlatforms.LinkedInOrganization or SocialAccountPlatforms.LinkedInMember;

    public async Task<PlatformMetricReading> ReadAsync(Post post, string? accountPlatform, CancellationToken ct)
    {
        if (string.Equals(accountPlatform, SocialAccountPlatforms.LinkedInMember, StringComparison.Ordinal))
            return PlatformMetricReading.Skipped(MemberUnavailableNote);

        if (post.AccountId is not { } accountId || string.IsNullOrWhiteSpace(post.PlatformPostId))
            return PlatformMetricReading.Failed(SocialFailureCodes.InvalidRequest, "The LinkedIn post is missing its account or platform post id.");

        var usable = await tokens.GetAsync(accountId, ct).ConfigureAwait(false);
        if (!usable.IsSuccess)
        {
            var authRefused = usable.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformMetricReading.Failed(usable.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, usable.Error!, authRefused);
        }

        if (string.Equals(usable.Value!.Account.Platform, SocialAccountPlatforms.LinkedInMember, StringComparison.Ordinal))
            return PlatformMetricReading.Skipped(MemberUnavailableNote);

        var orgUrn = NormalizeOrgUrn(usable.Value.Account.PlatformAccountId);
        var postUrn = post.PlatformPostId.Trim();
        var listParam = postUrn.StartsWith("urn:li:ugcPost:", StringComparison.Ordinal) ? "ugcPosts" : "shares";
        var path = $"organizationalEntityShareStatistics?q=organizationalEntity&organizationalEntity={Uri.EscapeDataString(orgUrn)}&{listParam}=List({Uri.EscapeDataString(postUrn)})";

        var response = await linkedIn.GetAsync(path, usable.Value.AccessToken, ct).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            var authRefused = response.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformMetricReading.Failed(response.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, response.Error!, authRefused);
        }

        return ParseOrgStatistics(response.Value);
    }

    public static PlatformMetricReading ParseOrgStatistics(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("elements", out var elements)
            || elements.ValueKind != JsonValueKind.Array
            || elements.GetArrayLength() == 0)
        {
            return PlatformMetricReading.Ok(note: "LinkedIn returned no statistics yet for this organization post.");
        }

        var first = elements[0];
        var stats = first.TryGetProperty("totalShareStatistics", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : first;

        return PlatformMetricReading.Ok(
            impressions: ReadInt(stats, "impressionCount"),
            reach: ReadInt(stats, "uniqueImpressionsCount"),
            likes: ReadInt(stats, "likeCount"),
            comments: ReadInt(stats, "commentCount"),
            shares: ReadInt(stats, "shareCount"),
            clicks: ReadInt(stats, "clickCount"));
    }

    private static string NormalizeOrgUrn(string platformAccountId)
    {
        var trimmed = platformAccountId.Trim();
        return trimmed.StartsWith("urn:li:organization:", StringComparison.Ordinal)
            ? trimmed
            : $"urn:li:organization:{trimmed}";
    }

    private static int? ReadInt(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
        && number >= 0
            ? number
            : null;
}

/// <summary>
/// Meta metric reader (Graph <c>v27.0</c> via logger-stripped <see cref="MetaGraphClient"/>).
/// Reads Facebook Page post counts + insights and Instagram Media counts + insights (impressions, reach,
/// likes, comments, shares, saves, video_views). Marks <see cref="PlatformMetricReading.AuthRefused"/> on
/// <c>token_invalid</c> or Meta permission errors (codes 10, 190, 200-299).
/// </summary>
public sealed class MetaMetricReader(
    AccountTokenProvider tokens,
    MetaGraphClient graph) : IPlatformMetricReader
{
    public bool Supports(string postPlatform, string? accountPlatform) =>
        postPlatform is PostPlatforms.Facebook or PostPlatforms.Instagram
        || accountPlatform is SocialAccountPlatforms.Facebook or SocialAccountPlatforms.Instagram;

    public async Task<PlatformMetricReading> ReadAsync(Post post, string? accountPlatform, CancellationToken ct)
    {
        if (post.AccountId is not { } accountId || string.IsNullOrWhiteSpace(post.PlatformPostId))
            return PlatformMetricReading.Failed(SocialFailureCodes.InvalidRequest, "The Meta post is missing its account or platform post id.");

        var usable = await tokens.GetAsync(accountId, ct).ConfigureAwait(false);
        if (!usable.IsSuccess)
        {
            var authRefused = MetaGraphClient.IsAuthOrPermissionRefusal(usable.ErrorCode, usable.Error)
                || usable.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformMetricReading.Failed(usable.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, usable.Error!, authRefused);
        }

        var token = usable.Value!.AccessToken;
        var postId = post.PlatformPostId.Trim();

        var basic = await graph.GetAsync(
            postId,
            token,
            [new("fields", PostMetricsPull.FieldsFor(post.Platform, postId))],
            ct).ConfigureAwait(false);

        if (!basic.IsSuccess)
        {
            var authRefused = MetaGraphClient.IsAuthOrPermissionRefusal(basic.ErrorCode, basic.Error);
            return PlatformMetricReading.Failed(basic.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, basic.Error!, authRefused);
        }

        var (likes, comments, shares) = PostMetricsPull.CountsOf(post.Platform, basic.Value);

        if (string.Equals(post.Platform, PostPlatforms.Instagram, StringComparison.Ordinal))
        {
            var insights = await graph.GetAsync(
                $"{postId}/insights",
                token,
                [new("metric", "impressions,reach,saved,shares,views")],
                ct).ConfigureAwait(false);

            if (!insights.IsSuccess)
            {
                if (string.Equals(insights.ErrorCode, SocialFailureCodes.TokenInvalid, StringComparison.Ordinal))
                    return PlatformMetricReading.Failed(insights.ErrorCode, insights.Error!, authRefused: true);

                return PlatformMetricReading.Ok(
                    likes: likes,
                    comments: comments,
                    shares: shares,
                    note: $"Instagram insights unavailable ({insights.ErrorCode ?? "ungranted"}); basic engagement recorded.");
            }

            var parsed = ParseMetaInsights(insights.Value);
            return PlatformMetricReading.Ok(
                impressions: parsed.Impressions,
                reach: parsed.Reach,
                likes: likes,
                comments: comments,
                shares: parsed.Shares ?? shares,
                saves: parsed.Saves,
                videoViews: parsed.VideoViews);
        }
        else
        {
            var insights = await graph.GetAsync(
                $"{postId}/insights",
                token,
                [new("metric", "post_impressions,post_impressions_unique,post_clicks,post_video_views")],
                ct).ConfigureAwait(false);

            if (!insights.IsSuccess)
            {
                if (string.Equals(insights.ErrorCode, SocialFailureCodes.TokenInvalid, StringComparison.Ordinal))
                    return PlatformMetricReading.Failed(insights.ErrorCode, insights.Error!, authRefused: true);

                return PlatformMetricReading.Ok(
                    likes: likes,
                    comments: comments,
                    shares: shares,
                    note: $"Facebook Page insights unavailable ({insights.ErrorCode ?? "ungranted"}); basic engagement recorded.");
            }

            var parsed = ParseMetaInsights(insights.Value);
            return PlatformMetricReading.Ok(
                impressions: parsed.Impressions,
                reach: parsed.Reach,
                likes: likes,
                comments: comments,
                shares: shares,
                clicks: parsed.Clicks,
                videoViews: parsed.VideoViews);
        }
    }

    public static (int? Impressions, int? Reach, int? Saves, int? Shares, int? Clicks, int? VideoViews) ParseMetaInsights(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return (null, null, null, null, null, null);
        }

        int? impressions = null;
        int? reach = null;
        int? saves = null;
        int? shares = null;
        int? clicks = null;
        int? videoViews = null;

        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(name)) continue;

            var value = ExtractInsightInt(item);
            if (!value.HasValue) continue;

            switch (name)
            {
                case "impressions":
                case "post_impressions":
                    impressions = value;
                    break;
                case "reach":
                case "post_impressions_unique":
                    reach = value;
                    break;
                case "saved":
                    saves = value;
                    break;
                case "shares":
                    shares = value;
                    break;
                case "post_clicks":
                    clicks = value;
                    break;
                case "views":
                case "plays":
                case "video_views":
                case "post_video_views":
                    videoViews = value;
                    break;
            }
        }

        return (impressions, reach, saves, shares, clicks, videoViews);
    }

    private static int? ExtractInsightInt(JsonElement metric)
    {
        if (metric.TryGetProperty("total_value", out var totalValue)
            && totalValue.ValueKind == JsonValueKind.Object
            && totalValue.TryGetProperty("value", out var tv)
            && tv.ValueKind == JsonValueKind.Number
            && tv.TryGetInt32(out var totalInt)
            && totalInt >= 0)
        {
            return totalInt;
        }

        if (metric.TryGetProperty("values", out var values)
            && values.ValueKind == JsonValueKind.Array
            && values.GetArrayLength() > 0)
        {
            var first = values[0];
            if (first.ValueKind == JsonValueKind.Object
                && first.TryGetProperty("value", out var v)
                && v.ValueKind == JsonValueKind.Number
                && v.TryGetInt32(out var valInt)
                && valInt >= 0)
            {
                return valInt;
            }
        }

        return null;
    }
}

/// <summary>
/// YouTube metric reader (Data API v3 <c>videos.list?part=statistics</c> via logger-stripped <see cref="YouTubeClient"/>).
/// Atomically reserves 1 API unit against <see cref="YouTubeQuotaGuard"/> before calling Google; fails closed with
/// <see cref="PublishingFailureCodes.PlatformDailyQuotaReached"/> when shared daily quota is exhausted.
/// </summary>
public sealed class YouTubeMetricReader(
    AccountTokenProvider tokens,
    YouTubeClient youTube,
    YouTubeQuotaGuard quotaGuard) : IPlatformMetricReader
{
    public bool Supports(string postPlatform, string? accountPlatform) =>
        string.Equals(postPlatform, PostPlatforms.YouTube, StringComparison.Ordinal)
        || string.Equals(accountPlatform, SocialAccountPlatforms.YouTube, StringComparison.Ordinal);

    public async Task<PlatformMetricReading> ReadAsync(Post post, string? accountPlatform, CancellationToken ct)
    {
        if (post.AccountId is not { } accountId || string.IsNullOrWhiteSpace(post.PlatformPostId))
            return PlatformMetricReading.Failed(SocialFailureCodes.InvalidRequest, "The YouTube post is missing its account or video id.");

        // Reserve 1 Data API v3 unit atomically before opening any outbound Google call.
        var reserved = await quotaGuard.ReserveMetricReadAsync(post.WorkspaceId, units: 1, ct).ConfigureAwait(false);
        if (!reserved.IsSuccess)
        {
            return PlatformMetricReading.Failed(
                reserved.ErrorCode ?? PublishingFailureCodes.PlatformDailyQuotaReached,
                reserved.Error ?? "Shared YouTube daily quota has been reached.");
        }

        var usable = await tokens.GetAsync(accountId, ct).ConfigureAwait(false);
        if (!usable.IsSuccess)
        {
            var authRefused = usable.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformMetricReading.Failed(usable.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, usable.Error!, authRefused);
        }

        var response = await youTube.GetAsync(
            $"videos?part=statistics&id={Uri.EscapeDataString(post.PlatformPostId.Trim())}",
            usable.Value!.AccessToken,
            ct).ConfigureAwait(false);

        if (!response.IsSuccess)
        {
            var authRefused = response.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformMetricReading.Failed(response.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, response.Error!, authRefused);
        }

        return ParseVideoStatistics(response.Value);
    }

    public static PlatformMetricReading ParseVideoStatistics(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array
            || items.GetArrayLength() == 0)
        {
            return PlatformMetricReading.Ok(note: "YouTube returned no video statistics for this id.");
        }

        var item = items[0];
        if (!item.TryGetProperty("statistics", out var stats) || stats.ValueKind != JsonValueKind.Object)
            return PlatformMetricReading.Ok(note: "YouTube video item did not contain a statistics object.");

        var views = ReadCount(stats, "viewCount");
        var likes = ReadCount(stats, "likeCount");
        var comments = ReadCount(stats, "commentCount");

        return PlatformMetricReading.Ok(
            impressions: views,
            reach: views,
            likes: likes,
            comments: comments,
            videoViews: views);
    }

    private static int? ReadCount(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var num) && num >= 0) return num;
        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= 0)
        {
            return parsed;
        }

        return null;
    }
}

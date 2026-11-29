using System.Globalization;
using System.Text.Json;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.LinkedIn;

/// <summary>
/// Reads the comments under a LinkedIn company Page's posts, for the operator's Resync: <c>GET
/// /rest/socialActions/{postUrn}/comments</c> (Comments API, read 2026-11-29; scope <c>r_organization_social_feed</c>). Each
/// element becomes a comment keyed by its <c>commentUrn</c>, the composite URN a reply and a reaction name it by. LinkedIn's
/// page shows no paging object: when an answer carries one (<c>paging.start</c>, <c>count</c>, <c>total</c>), the next
/// page is read from where it ends; when it carries none, the answer is the whole list. Replies under a comment are listed
/// by LinkedIn under that comment's own URN, which this reader does not read; a reply that does come back in the post's
/// list keeps its <c>parentComment</c>.
/// </summary>
/// <remarks>
/// LinkedIn webhooks are not taken: LinkedIn delivers Page notifications only to apps with webhook access, and its page
/// contradicts itself on whether a comment notification carries the comment's text ("Notifications contain only URNs",
/// while its sample has the text). So the handshake and the delivery both answer not_supported, and no route calls them.
/// Comments arrive by Resync. Not proven against LinkedIn: no LinkedIn app with Community Management access exists yet.
/// </remarks>
public sealed class LinkedInEngagementReader : ISocialEngagementReader
{
    private const string NoWebhooks =
        "GeekSocial does not take LinkedIn webhook deliveries: LinkedIn sends them only to apps with webhook access, and its pages do not settle whether a comment notification carries the comment's text. Use Resync comments on the account.";

    private readonly LinkedInClient _linkedIn;

    public LinkedInEngagementReader(LinkedInClient linkedIn) => _linkedIn = linkedIn;

    public string Platform => SocialPlatforms.LinkedInOrganization;

    public Result<SocialHandshakeResponse> AnswerHandshake(SocialHandshakeRequest request) =>
        Result<SocialHandshakeResponse>.Failure(NoWebhooks, SocialFailureCodes.NotSupported);

    public Result<IReadOnlyList<EngagementEvent>> ParseWebhook(SocialWebhookRequest request) =>
        Result<IReadOnlyList<EngagementEvent>>.Failure(NoWebhooks, SocialFailureCodes.NotSupported);

    /// <summary>The de-duplication key of a created comment, the same however the comment arrives.</summary>
    public static string CreatedCommentEventId(string commentUrn) => $"li:comment:{commentUrn}:created";

    public async Task<Result<SocialCommentPage>> ListCommentsAsync(
        SocialAccount account, SocialToken token, string platformPostId, string? cursor, CancellationToken ct = default)
    {
        if (account.Platform != SocialPlatforms.LinkedInOrganization)
            return Result<SocialCommentPage>.Failure("This reader serves LinkedIn company Pages only.", SocialFailureCodes.InvalidRequest);
        if (!LinkedInUrns.IsPost(platformPostId))
            return Result<SocialCommentPage>.Failure(
                "The stored post id is not a LinkedIn post URN (urn:li:share: or urn:li:ugcPost:), so its comments were not read.",
                SocialFailureCodes.InvalidRequest);

        var path = $"socialActions/{platformPostId}/comments";
        if (cursor is not null)
        {
            if (!TryReadCursor(cursor, out var start, out var count))
                return Result<SocialCommentPage>.Failure("The comment page cursor is not one this reader made.", SocialFailureCodes.InvalidRequest);
            path += $"?start={start.ToString(CultureInfo.InvariantCulture)}&count={count.ToString(CultureInfo.InvariantCulture)}";
        }

        var answer = await _linkedIn.GetAsync(path, token, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return Result<SocialCommentPage>.Failure(answer.Error!, answer.ErrorCode!);

        var root = answer.Value;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array)
            return Result<SocialCommentPage>.Failure("LinkedIn's answer listed no comments array.", SocialFailureCodes.PlatformRejected);

        var page = new SocialCommentPage();
        foreach (var element in elements.EnumerateArray())
        {
            var urn = StringOf(element, "commentUrn");
            if (!LinkedInUrns.IsComment(urn)
                || !element.TryGetProperty("created", out var created) || created.ValueKind != JsonValueKind.Object
                || !created.TryGetProperty("time", out var time) || !time.TryGetInt64(out var milliseconds))
                return Result<SocialCommentPage>.Failure(
                    "LinkedIn returned a comment without a comment URN or a readable time.", SocialFailureCodes.PlatformRejected);

            page.Comments.Add(new SocialComment
            {
                PlatformCommentId = urn!,
                ParentPlatformCommentId = StringOf(element, "parentComment"),
                AuthorPlatformId = StringOf(element, "actor"),
                // LinkedIn's comment carries the commenter's URN only; no name is read for it.
                AuthorDisplayName = null,
                Text = element.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
                    ? StringOf(message, "text") ?? string.Empty
                    : string.Empty,
                CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime,
            });
        }

        // A page carrying paging is continued from its end until the total is reached; a page without it is the whole list.
        if (elements.GetArrayLength() > 0
            && root.TryGetProperty("paging", out var paging) && paging.ValueKind == JsonValueKind.Object
            && paging.TryGetProperty("start", out var startElement) && startElement.TryGetInt32(out var pageStart)
            && paging.TryGetProperty("count", out var countElement) && countElement.TryGetInt32(out var pageCount) && pageCount > 0
            && paging.TryGetProperty("total", out var totalElement) && totalElement.TryGetInt32(out var total)
            && pageStart + elements.GetArrayLength() < total)
        {
            page.NextCursor = $"{pageStart + elements.GetArrayLength()},{pageCount}";
        }

        return Result<SocialCommentPage>.Success(page);
    }

    private static bool TryReadCursor(string cursor, out int start, out int count)
    {
        start = 0;
        count = 0;
        var parts = cursor.Split(',');
        return parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out start)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out count)
            && count is > 0 and <= 100;
    }

    private static string? StringOf(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}

/// <summary>The URN shapes GeekSocial names LinkedIn posts and comments by.</summary>
internal static class LinkedInUrns
{
    public const string OrganizationPrefix = "urn:li:organization:";

    /// <summary>A post as the Posts API names it: <c>urn:li:share:</c> or <c>urn:li:ugcPost:</c>, followed by digits.</summary>
    public static bool IsPost(string? urn) =>
        urn is not null
        && (HasDigitsAfter(urn, "urn:li:share:") || HasDigitsAfter(urn, "urn:li:ugcPost:"));

    /// <summary>A comment URN: <c>urn:li:comment:(</c> its thread's URN, a comma and its id <c>)</c>.</summary>
    public static bool IsComment(string? urn) =>
        urn is not null && urn.StartsWith("urn:li:comment:(", StringComparison.Ordinal) && urn.EndsWith(')') && urn.Contains(',', StringComparison.Ordinal)
        && !urn.Any(char.IsWhiteSpace) && !urn.Contains('/', StringComparison.Ordinal) && !urn.Contains('?', StringComparison.Ordinal);

    private static bool HasDigitsAfter(string urn, string prefix) =>
        urn.StartsWith(prefix, StringComparison.Ordinal) && urn.Length > prefix.Length && urn[prefix.Length..].All(char.IsAsciiDigit);
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GeekAPI.Services.Social.LinkedIn;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Sending;

/// <summary>
/// Publishes one post to a LinkedIn company Page: <c>POST /rest/posts</c> with the Page as author
/// (<c>urn:li:organization:{id}</c>), <c>visibility: PUBLIC</c>, the main feed, and <c>lifecycleState: PUBLISHED</c>, which
/// the Posts API says "is the only accepted field during creation". A text post carries the commentary alone; a link post
/// adds <c>content.article</c> with <c>source</c>, <c>title</c> and <c>description</c>, because LinkedIn does not read them
/// from the page. LinkedIn answers 201 with the post's URN in <c>x-restli-id</c>. One attempt; an answer that does not prove
/// LinkedIn refused it is outcome_unknown. Only <see cref="SocialSender"/> calls it.
/// </summary>
/// <remarks>
/// Not proven against LinkedIn: no LinkedIn app with Community Management access exists yet. The request follows the
/// Posts API page as read on 2026-11-29. LinkedIn has no scheduling field, so a held post is sent at its time by
/// GeekSocial and a request carrying a time is refused by the validator.
/// </remarks>
public sealed class LinkedInPublisher : ISocialPublisher
{
    private const string OrganizationUrnPrefix = "urn:li:organization:";

    /// <summary>
    /// The characters LinkedIn's "little text" format reserves in <c>commentary</c>. Each is written with a backslash before
    /// it, so the text appears as typed; unescaped, LinkedIn reads them as markup and may drop the text after them. A
    /// <c>#</c> therefore stays a plain character and does not become a LinkedIn hashtag link.
    /// </summary>
    private const string Reserved = @"|{}@[]()<>#\*_~";

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly LinkedInClient _linkedIn;
    private readonly TimeProvider _clock;

    public LinkedInPublisher(LinkedInClient linkedIn, TimeProvider clock)
    {
        _linkedIn = linkedIn;
        _clock = clock;
    }

    public string Platform => SocialPlatforms.LinkedInOrganization;

    public async Task<Result<SocialPostResult>> PublishAsync(
        SocialAccount account, SocialToken token, SocialPostRequest request, CancellationToken ct = default)
    {
        if (account.Platform != SocialPlatforms.LinkedInOrganization)
            return Result<SocialPostResult>.Failure("This publisher serves LinkedIn company Pages only.", SocialFailureCodes.InvalidRequest);

        var valid = SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, request, _clock.GetUtcNow().UtcDateTime);
        if (!valid.IsSuccess)
            return Result<SocialPostResult>.Failure(valid.Error!, valid.ErrorCode!);

        if (string.IsNullOrWhiteSpace(request.Text))
            return Result<SocialPostResult>.Failure("A post needs text.", SocialFailureCodes.InvalidRequest);

        if (!long.TryParse(account.PlatformAccountId, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return Result<SocialPostResult>.Failure(
                "The stored LinkedIn Page id is not a LinkedIn organization id, so nothing was sent. Reconnect the Page.",
                SocialFailureCodes.InvalidRequest);

        var body = new PostBody
        {
            Author = OrganizationUrnPrefix + account.PlatformAccountId,
            Commentary = EscapeLittleText(request.Text.Trim()),
            Content = request.Kind == SocialPostKinds.Link
                ? new PostContent
                {
                    Article = new Article
                    {
                        Source = request.LinkUrl!,
                        Title = request.LinkTitle!.Trim(),
                        Description = string.IsNullOrWhiteSpace(request.LinkDescription) ? null : request.LinkDescription.Trim(),
                    },
                }
                : null,
        };

        var created = await _linkedIn.CreateAsync("posts", JsonSerializer.Serialize(body, Json), token, ct).ConfigureAwait(false);
        if (!created.IsSuccess)
            return Result<SocialPostResult>.Failure(created.Error!, created.ErrorCode!);

        return Result<SocialPostResult>.Success(new SocialPostResult { PlatformPostId = created.Value!, Scheduled = false });
    }

    /// <summary>Writes a backslash before each character little text reserves, so LinkedIn shows the text exactly as typed.</summary>
    public static string EscapeLittleText(string text)
    {
        var escaped = new StringBuilder(text.Length + 8);
        foreach (var character in text)
        {
            if (Reserved.Contains(character, StringComparison.Ordinal))
                escaped.Append('\\');
            escaped.Append(character);
        }

        return escaped.ToString();
    }

    private sealed class PostBody
    {
        [JsonPropertyName("author")] public required string Author { get; init; }
        [JsonPropertyName("commentary")] public required string Commentary { get; init; }
        [JsonPropertyName("visibility")] public string Visibility => "PUBLIC";
        [JsonPropertyName("distribution")] public Distribution Distribution { get; } = new();
        [JsonPropertyName("content")] public PostContent? Content { get; init; }
        [JsonPropertyName("lifecycleState")] public string LifecycleState => "PUBLISHED";
        [JsonPropertyName("isReshareDisabledByAuthor")] public bool IsReshareDisabledByAuthor => false;
    }

    private sealed class Distribution
    {
        [JsonPropertyName("feedDistribution")] public string FeedDistribution => "MAIN_FEED";
        [JsonPropertyName("targetEntities")] public string[] TargetEntities => Array.Empty<string>();
        [JsonPropertyName("thirdPartyDistributionChannels")] public string[] ThirdPartyDistributionChannels => Array.Empty<string>();
    }

    private sealed class PostContent
    {
        [JsonPropertyName("article")] public required Article Article { get; init; }
    }

    private sealed class Article
    {
        [JsonPropertyName("source")] public required string Source { get; init; }
        [JsonPropertyName("title")] public required string Title { get; init; }
        [JsonPropertyName("description")] public string? Description { get; init; }
    }
}

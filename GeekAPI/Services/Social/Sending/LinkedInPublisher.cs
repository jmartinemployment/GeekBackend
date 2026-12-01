using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GeekAPI.Services.Social.Connector;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Media;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Sending;

/// <summary>
/// Publishes one post to a LinkedIn company Page or a LinkedIn profile, whichever it is registered for:
/// <c>POST /rest/posts</c> with the Page (<c>urn:li:organization:{id}</c>) or the person (<c>urn:li:person:{id}</c>) as author,
/// <c>visibility: PUBLIC</c>, the main feed, and <c>lifecycleState: PUBLISHED</c>, which
/// the Posts API says "is the only accepted field during creation". A text post carries the commentary alone; a link post
/// adds <c>content.article</c> with <c>source</c>, <c>title</c> and <c>description</c>, because LinkedIn does not read them
/// from the page, and a <c>thumbnail</c> when a picture is given. A picture post and a video post carry
/// <c>content.media.id</c>. LinkedIn takes a picture or video only as bytes uploaded to it, so GeekSocial fetches the file
/// from the public address the person gave (<see cref="PublicMediaFetcher"/>) and uploads it
/// (<see cref="LinkedInMediaUploader"/>) before the post; a failure there means nothing was posted. LinkedIn answers 201
/// with the post's URN in <c>x-restli-id</c>. One attempt; an answer that does not prove LinkedIn refused it is
/// outcome_unknown. Only <see cref="SocialSender"/> calls it.
/// </summary>
/// <remarks>
/// Not proven against LinkedIn. The request follows the Posts API page as read on 2026-11-29, which lists
/// <c>w_member_social</c> for a person and <c>w_organization_social</c> for a Page. The self-serve Share on LinkedIn page
/// still shows the older <c>/v2/ugcPosts</c>, which the Posts API page says it replaces; the first real profile post settles
/// whether a self-serve app's token is taken here. LinkedIn has no scheduling field, so a held post is sent at its time by
/// GeekSocial and a request carrying a time is refused by the validator.
/// </remarks>
public sealed class LinkedInPublisher : ISocialPublisher
{
    private const string OrganizationUrnPrefix = "urn:li:organization:";
    private const string PersonUrnPrefix = "urn:li:person:";

    /// <summary>
    /// The characters LinkedIn's "little text" format reserves in <c>commentary</c>. Each is written with a backslash before
    /// it, so the text appears as typed; unescaped, LinkedIn reads them as markup and may drop the text after them. A
    /// <c>#</c> therefore stays a plain character and does not become a LinkedIn hashtag link.
    /// </summary>
    private const string Reserved = @"|{}@[]()<>#\*_~";

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly LinkedInClient _linkedIn;
    private readonly LinkedInMediaUploader _media;
    private readonly PublicMediaFetcher _fetcher;
    private readonly TimeProvider _clock;

    /// <param name="platform">Whose posts these are: a company Page's or a profile's. Any other is a wiring mistake and stops the app.</param>
    public LinkedInPublisher(string platform, LinkedInClient linkedIn, LinkedInMediaUploader media, PublicMediaFetcher fetcher, TimeProvider clock)
    {
        if (platform is not (SocialPlatforms.LinkedInOrganization or SocialPlatforms.LinkedInMember))
            throw new ArgumentException($"LinkedInPublisher cannot publish to {platform}.", nameof(platform));

        Platform = platform;
        _linkedIn = linkedIn;
        _media = media;
        _fetcher = fetcher;
        _clock = clock;
    }

    public string Platform { get; }

    public async Task<Result<SocialPostResult>> PublishAsync(
        SocialAccount account, SocialToken token, SocialPostRequest request, CancellationToken ct = default)
    {
        if (account.Platform != Platform)
            return Result<SocialPostResult>.Failure(
                Platform == SocialPlatforms.LinkedInOrganization
                    ? "This publisher serves LinkedIn company Pages only."
                    : "This publisher serves LinkedIn profiles only.",
                SocialFailureCodes.InvalidRequest);

        var valid = SocialPostRequestValidator.Validate(Platform, request, _clock.GetUtcNow().UtcDateTime);
        if (!valid.IsSuccess)
            return Result<SocialPostResult>.Failure(valid.Error!, valid.ErrorCode!);

        if (string.IsNullOrWhiteSpace(request.Text))
            return Result<SocialPostResult>.Failure("A post needs text.", SocialFailureCodes.InvalidRequest);

        var authorOf = AuthorOf(account.PlatformAccountId);
        if (!authorOf.IsSuccess)
            return Result<SocialPostResult>.Failure(authorOf.Error!, authorOf.ErrorCode!);

        var author = authorOf.Value!;
        PostContent? content = null;
        switch (request.Kind)
        {
            case SocialPostKinds.Link:
                string? thumbnail = null;
                if (!string.IsNullOrWhiteSpace(request.ImageUrl))
                {
                    var uploaded = await UploadAsync(request.ImageUrl, MediaRules.Picture, author, token, ct).ConfigureAwait(false);
                    if (!uploaded.IsSuccess)
                        return Result<SocialPostResult>.Failure(uploaded.Error!, uploaded.ErrorCode!);
                    thumbnail = uploaded.Value;
                }

                content = new PostContent
                {
                    Article = new Article
                    {
                        Source = request.LinkUrl!,
                        Title = request.LinkTitle!.Trim(),
                        Description = string.IsNullOrWhiteSpace(request.LinkDescription) ? null : request.LinkDescription.Trim(),
                        Thumbnail = thumbnail,
                    },
                };
                break;

            case SocialPostKinds.Image:
            case SocialPostKinds.Video:
                var media = await UploadAsync(
                    request.Kind == SocialPostKinds.Image ? request.ImageUrl! : request.VideoUrl!,
                    request.Kind == SocialPostKinds.Image ? MediaRules.Picture : MediaRules.Video,
                    author, token, ct).ConfigureAwait(false);
                if (!media.IsSuccess)
                    return Result<SocialPostResult>.Failure(media.Error!, media.ErrorCode!);
                content = new PostContent { Media = new Media { Id = media.Value! } };
                break;
        }

        var body = new PostBody
        {
            Author = author,
            Commentary = EscapeLittleText(request.Text.Trim()),
            Content = content,
        };

        var created = await _linkedIn.CreateAsync("posts", JsonSerializer.Serialize(body, Json), token, ct).ConfigureAwait(false);
        if (!created.IsSuccess)
            return Result<SocialPostResult>.Failure(created.Error!, created.ErrorCode!);

        return Result<SocialPostResult>.Success(new SocialPostResult { PlatformPostId = created.Value!, Scheduled = false });
    }

    /// <summary>The URN of the Page or person the post is by. A stored id that is not one sends nothing.</summary>
    private Result<string> AuthorOf(string platformAccountId)
    {
        if (Platform == SocialPlatforms.LinkedInOrganization)
            return long.TryParse(platformAccountId, NumberStyles.None, CultureInfo.InvariantCulture, out _)
                ? Result<string>.Success(OrganizationUrnPrefix + platformAccountId)
                : Result<string>.Failure(
                    "The stored LinkedIn Page id is not a LinkedIn organization id, so nothing was sent. Reconnect the Page.",
                    SocialFailureCodes.InvalidRequest);

        return LinkedInMemberConnector.IsProfileId(platformAccountId)
            ? Result<string>.Success(PersonUrnPrefix + platformAccountId)
            : Result<string>.Failure(
                "The stored LinkedIn profile id is not a LinkedIn person id, so nothing was sent. Reconnect the profile.",
                SocialFailureCodes.InvalidRequest);
    }

    /// <summary>
    /// Fetches the file at <paramref name="address"/> and uploads it to LinkedIn as the author's. Success carries the URN the
    /// post names. Every failure says nothing was posted. The bytes are held in memory only, never on disk.
    /// </summary>
    private async Task<Result<string>> UploadAsync(string address, MediaRules rules, string author, SocialToken token, CancellationToken ct)
    {
        var fetched = await _fetcher.FetchAsync(address, rules, ct).ConfigureAwait(false);
        if (!fetched.IsSuccess)
            return Result<string>.Failure($"{fetched.Error} Nothing was posted.", fetched.ErrorCode!);

        var media = fetched.Value!;
        return rules == MediaRules.Video
            ? await _media.UploadVideoAsync(author, media, token, ct).ConfigureAwait(false)
            : await _media.UploadImageAsync(author, media, token, ct).ConfigureAwait(false);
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
        [JsonPropertyName("article")] public Article? Article { get; init; }
        [JsonPropertyName("media")] public Media? Media { get; init; }
    }

    private sealed class Article
    {
        [JsonPropertyName("source")] public required string Source { get; init; }
        [JsonPropertyName("title")] public required string Title { get; init; }
        [JsonPropertyName("description")] public string? Description { get; init; }

        /// <summary>An uploaded image's URN: the Posts API "does not support URL scraping for article post creation".</summary>
        [JsonPropertyName("thumbnail")] public string? Thumbnail { get; init; }
    }

    /// <summary>One uploaded picture or video (Images API "Create Image content"; Posts API video sample).</summary>
    private sealed class Media
    {
        [JsonPropertyName("id")] public required string Id { get; init; }
    }
}

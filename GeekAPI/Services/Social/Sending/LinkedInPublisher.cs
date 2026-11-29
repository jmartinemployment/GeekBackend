using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Media;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Sending;

/// <summary>
/// Publishes one post to a LinkedIn company Page: <c>POST /rest/posts</c> with the Page as author
/// (<c>urn:li:organization:{id}</c>), <c>visibility: PUBLIC</c>, the main feed, and <c>lifecycleState: PUBLISHED</c>, which
/// the Posts API says "is the only accepted field during creation". A text post carries the commentary alone; a link post
/// adds <c>content.article</c> with <c>source</c>, <c>title</c> and <c>description</c>, because LinkedIn does not read them
/// from the page, and a <c>thumbnail</c> when a picture is given. A picture post and a video post carry
/// <c>content.media.id</c>. LinkedIn takes a picture or video only as bytes uploaded to it, so GeekSocial fetches the file
/// from the public address the person gave (<see cref="PublicMediaFetcher"/>), or takes the file they sent from their
/// computer (<see cref="SocialUploads"/>), and uploads it (<see cref="LinkedInMediaUploader"/>) before the post; a failure
/// there means nothing was posted. LinkedIn answers 201
/// with the post's URN in <c>x-restli-id</c>. One attempt; an answer that does not prove LinkedIn refused it is
/// outcome_unknown. Only <see cref="SocialSender"/> calls it.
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
    private readonly LinkedInMediaUploader _media;
    private readonly PublicMediaFetcher _fetcher;
    private readonly SocialUploads _uploads;
    private readonly TimeProvider _clock;

    public LinkedInPublisher(LinkedInClient linkedIn, LinkedInMediaUploader media, PublicMediaFetcher fetcher, SocialUploads uploads, TimeProvider clock)
    {
        _linkedIn = linkedIn;
        _media = media;
        _fetcher = fetcher;
        _uploads = uploads;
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

        var author = OrganizationUrnPrefix + account.PlatformAccountId;
        PostContent? content = null;
        switch (request.Kind)
        {
            case SocialPostKinds.Link:
                string? thumbnail = null;
                if (!string.IsNullOrWhiteSpace(request.ImageUrl) || request.MediaUploadId is not null)
                {
                    var uploaded = await UploadAsync(account, request.ImageUrl, request.MediaUploadId, MediaRules.Picture, author, token, ct).ConfigureAwait(false);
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
                    account,
                    request.Kind == SocialPostKinds.Image ? request.ImageUrl : request.VideoUrl,
                    request.MediaUploadId,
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

    /// <summary>
    /// Uploads the picture or video to LinkedIn as the Page's: the file the person sent from their computer when
    /// <paramref name="uploadId"/> names one (only the account's own tenant's), otherwise the file fetched from
    /// <paramref name="address"/>. Success carries the URN the post names. Every failure says nothing was posted; a
    /// fetched copy is deleted either way, and a sent file stays until its hour is up.
    /// </summary>
    private async Task<Result<string>> UploadAsync(
        SocialAccount account, string? address, Guid? uploadId, MediaRules rules, string author, SocialToken token, CancellationToken ct)
    {
        var fetched = uploadId is { } id
            ? _uploads.Open(account.TenantId, id, rules)
            : await _fetcher.FetchAsync(address, rules, ct).ConfigureAwait(false);
        if (!fetched.IsSuccess)
            return Result<string>.Failure($"{fetched.Error} Nothing was posted.", fetched.ErrorCode!);

        await using var file = fetched.Value!;
        return rules == MediaRules.Video
            ? await _media.UploadVideoAsync(author, file, token, ct).ConfigureAwait(false)
            : await _media.UploadImageAsync(author, file, token, ct).ConfigureAwait(false);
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

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// A <c>graphic</c> through a Google Business Profile location (9 Dec 2026): one local post, <c>POST
/// https://mybusiness.googleapis.com/v4/{accounts/*/locations/*}/localPosts</c>, a STANDARD post whose summary is the graphic's caption and
/// whose one photo Google fetches from the media server's one-hour <c>/m/{token}</c> address, as Meta fetches a Facebook or Instagram
/// graphic. The graphic's link, when it has one, is the post's Learn more button. Google's answer names the post
/// (<c>accounts/*/locations/*/localPosts/*</c>), which is kept; a post Google answers REJECTED is a refusal. One attempt; nothing is
/// retried. The fetch address goes to Google in the body only, and is never logged or put into a failure.
/// </summary>
/// <remarks>
/// Not yet reached, and not proven against Google: <c>google_business</c> is still a copied-out place (<see cref="PostPlatforms.CopiedOut"/>),
/// so the schedule route and GeekRepository refuse a post for it before any publisher is asked. GeekSocial's Google Cloud project needs
/// Google's approval for Business Profile API access first, and the v4 API that makes local posts can be enabled only after it. Once
/// both are done and a location is connected, the place is moved to <see cref="PostPlatforms.Posted"/> (with the posts table's two
/// checks) and this publisher sends it.
/// </remarks>
public sealed partial class GoogleBusinessGraphicPublisher(IServiceScopeFactory scopes, RepurposingMediaSettings media, MediaUploadTokenSigner signer) : IPostPublisher
{
    private const string Network = "Google Business Profile";

    /// <summary>The language every local post is written in: the daily posts are written in American English.</summary>
    public const string LanguageCode = "en-US";

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.GoogleBusiness && postType == PostTypes.Graphic;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.Post.BodyText)) return PublishFailures.NotSent("The graphic has no caption.");
        var location = post.Account.PlatformAccountId;
        if (!GoogleBusinessConnector.IsLocationName(location))
            return PublishFailures.NotSent("The Google Business Profile account names no location a post can be made under. Connect it again.");

        var address = MetaPosts.FetchAddress(media, signer, post.Post);
        if (!address.IsSuccess) return PublishFailures.NotSent(address.Error!);

        await using var scope = scopes.CreateAsyncScope();
        var usable = await scope.ServiceProvider.GetRequiredService<AccountTokenProvider>().GetAsync(post.Account.Id, ct).ConfigureAwait(false);
        if (!usable.IsSuccess) return PublishFailures.NotSent($"The Google Business Profile account's sign-in could not be used: {usable.Error}");

        var body = JsonSerializer.Serialize(Body(post.Post.BodyText, post.Post.LinkUrl, address.Value!), Json);
        var answer = await scope.ServiceProvider.GetRequiredService<GoogleBusinessClient>()
            .CreateAsync(GoogleBusinessClient.Address(GoogleBusinessClient.LocalPostsHost, $"v4/{location}/localPosts"), body, usable.Value!.AccessToken, ct)
            .ConfigureAwait(false);
        if (!answer.IsSuccess)
        {
            return answer.ErrorCode == SocialFailureCodes.OutcomeUnknown
                ? PublishFailures.MaybeSent(Network, $"Posting the graphic to Google Business Profile ended without a clear answer. {answer.Error}")
                : PublishFailures.NotSent($"Google refused the local post. {answer.Error}");
        }

        var name = PlatformAnswers.StringOf(answer.Value, "name");
        if (name is null || !name.StartsWith($"{location}/localPosts/", StringComparison.Ordinal) || !LocalPostName().IsMatch(name))
            return PublishFailures.MaybeSent(Network, "Google accepted the local post and returned no name for it.");
        if (PlatformAnswers.StringOf(answer.Value, "state") == "REJECTED")
            return PublishFailures.Rejected("Google rejected the local post: it breaks a Business Profile content rule. Check the post in Google Business Profile.");
        return PublishOutcome.Done(name);
    }

    /// <summary>A STANDARD local post: the caption, the one photo Google fetches, and the link as a Learn more button when there is one.</summary>
    internal static LocalPost Body(string caption, string? linkUrl, Uri photo) => new(
        LanguageCode,
        caption.Trim(),
        "STANDARD",
        [new LocalPostMedia("PHOTO", photo.AbsoluteUri)],
        string.IsNullOrWhiteSpace(linkUrl) ? null : new LocalPostAction("LEARN_MORE", linkUrl.Trim()));

    internal sealed record LocalPost(
        [property: JsonPropertyName("languageCode")] string LanguageCode,
        [property: JsonPropertyName("summary")] string Summary,
        [property: JsonPropertyName("topicType")] string TopicType,
        [property: JsonPropertyName("media")] IReadOnlyList<LocalPostMedia> Media,
        [property: JsonPropertyName("callToAction")] LocalPostAction? CallToAction);

    internal sealed record LocalPostMedia(
        [property: JsonPropertyName("mediaFormat")] string MediaFormat,
        [property: JsonPropertyName("sourceUrl")] string SourceUrl);

    internal sealed record LocalPostAction(
        [property: JsonPropertyName("actionType")] string ActionType,
        [property: JsonPropertyName("url")] string Url);

    [GeneratedRegex(@"\Aaccounts/[0-9]{1,32}/locations/[0-9]{1,32}/localPosts/[A-Za-z0-9_-]{1,128}\z")]
    private static partial Regex LocalPostName();
}

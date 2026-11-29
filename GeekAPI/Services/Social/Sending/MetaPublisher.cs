using System.Globalization;
using System.Text.Json;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Sending;

/// <summary>
/// Publishes one post to a Facebook Page. A link post is <c>POST /{page-id}/feed</c> with <c>message</c> and
/// <c>link</c>; a text post is the same call with <c>message</c> alone; a photo post is
/// <c>POST /{page-id}/photos</c> with <c>url</c> and <c>caption</c>. Any of the three may be scheduled with
/// <c>published=false</c> and <c>scheduled_publish_time</c> (docs/PLATFORM-CAPABILITIES.md 2a). One attempt; an
/// answer that does not prove Meta refused it is outcome_unknown. Only <see cref="SocialSender"/> calls it.
/// </summary>
/// <remarks>
/// Facebook reads a link's title, description and picture from the page itself and no longer takes
/// them from the caller, so a request carrying any of them is refused rather than sent without them.
/// </remarks>
public sealed class MetaPublisher : ISocialPublisher
{
    private readonly MetaGraphClient _graph;
    private readonly TimeProvider _clock;

    public MetaPublisher(MetaGraphClient graph, TimeProvider clock)
    {
        _graph = graph;
        _clock = clock;
    }

    public string Platform => SocialPlatforms.Facebook;

    public async Task<Result<SocialPostResult>> PublishAsync(
        SocialAccount account, SocialToken token, SocialPostRequest request, CancellationToken ct = default)
    {
        if (account.Platform != SocialPlatforms.Facebook)
            return Result<SocialPostResult>.Failure("This publisher serves Facebook Pages only.", SocialFailureCodes.InvalidRequest);

        var valid = SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, request, _clock.GetUtcNow().UtcDateTime);
        if (!valid.IsSuccess)
            return Result<SocialPostResult>.Failure(valid.Error!, valid.ErrorCode!);

        if (string.IsNullOrWhiteSpace(request.Text))
            return Result<SocialPostResult>.Failure("A post needs text.", SocialFailureCodes.InvalidRequest);

        var isPhoto = request.Kind == SocialPostKinds.Image;

        // A photo post is POST /{page}/photos with the public image address and the text as its caption;
        // a link post adds the link and a text post sends the message alone, both to /{page}/feed.
        var form = new List<KeyValuePair<string, string>>();
        if (isPhoto)
        {
            form.Add(new("url", request.ImageUrl!));
            form.Add(new("caption", request.Text));
        }
        else
        {
            form.Add(new("message", request.Text));
            if (request.Kind == SocialPostKinds.Link)
                form.Add(new("link", request.LinkUrl!));
        }

        if (request.ScheduledFor is { } scheduledFor)
        {
            form.Add(new("published", "false"));
            form.Add(new("scheduled_publish_time",
                new DateTimeOffset(scheduledFor, TimeSpan.Zero).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        }

        var edge = isPhoto ? "photos" : "feed";
        var answer = await _graph.PostWriteAsync($"{Uri.EscapeDataString(account.PlatformAccountId)}/{edge}", token, form, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return Result<SocialPostResult>.Failure(answer.Error!, answer.ErrorCode!);

        // The photos edge answers with the photo's own id and, as post_id, the Page post that shows it. A photo
        // scheduled with published=false may come back with no post_id yet: the photo's id then names the
        // scheduled item. Meta's photo reference does not say which; the first live scheduled photo settles it.
        var id = isPhoto
            ? MetaAnswers.StringOf(answer.Value, "post_id")
                ?? (request.ScheduledFor is not null ? MetaAnswers.IdOf(answer.Value) : null)
            : MetaAnswers.IdOf(answer.Value);
        if (id is null)
            return Result<SocialPostResult>.Failure(
                "Meta accepted the post and returned no id. It may be live: check the Page.", SocialFailureCodes.OutcomeUnknown);

        return Result<SocialPostResult>.Success(new SocialPostResult
        {
            PlatformPostId = id,
            Scheduled = request.ScheduledFor is not null,
        });
    }
}

/// <summary>Reading the small answers Meta's write calls return.</summary>
internal static class MetaAnswers
{
    /// <summary>The <c>id</c> Meta returned, or null when the answer has none.</summary>
    public static string? IdOf(JsonElement answer) =>
        answer.ValueKind == JsonValueKind.Object
        && answer.TryGetProperty("id", out var id)
        && id.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(id.GetString())
            ? id.GetString()
            : null;

    /// <summary>The text of the named member, or null when the answer has none.</summary>
    public static string? StringOf(JsonElement answer, string name) =>
        answer.ValueKind == JsonValueKind.Object
        && answer.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    /// <summary>True when Meta answered <c>{"success": true}</c>.</summary>
    public static bool Succeeded(JsonElement answer) =>
        answer.ValueKind == JsonValueKind.Object
        && answer.TryGetProperty("success", out var success)
        && success.ValueKind == JsonValueKind.True;
}

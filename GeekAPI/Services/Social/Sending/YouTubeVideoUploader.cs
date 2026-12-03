using System.Globalization;
using System.Text.Json;
using GeekAPI.Services.Social.Connector;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Sending;

/// <summary>
/// Opens the upload of a finished video on one YouTube channel (<c>videos.insert</c>, resumable). The file goes from the
/// person's browser to the address Google answers with; it never passes through GeekAPI or Vercel and is kept on neither.
/// </summary>
/// <remarks>
/// A privacy is always sent, because Google says a video whose privacy is left out "defaults to public". A video with a time
/// is sent private with <c>publishAt</c>, the one way Google publishes at a time; subscribers are told only of a public one.
/// Before opening, the channel the sign-in names is checked to be exactly this account's: a Google login can hold several
/// channels, and the upload goes to whichever one the sign-in is for. Proven against Google on 2026-12-01: a browser sent a
/// private video to the address with no Authorization header. A thumbnail sent the same way is not proven yet.
/// </remarks>
public sealed class YouTubeVideoUploader : ISocialVideoUploader
{
    private readonly YouTubeAccountConnector _connector;
    private readonly YouTubeClient _google;

    public YouTubeVideoUploader(YouTubeAccountConnector connector, YouTubeClient google)
    {
        _connector = connector;
        _google = google;
    }

    public async Task<Result<SocialVideoUploadStart>> StartAsync(
        SocialAccount account, SocialToken token, SocialVideoUploadRequest request, CancellationToken ct = default)
    {
        if (account.Platform != SocialPlatforms.YouTube)
            return Fail("This uploader serves YouTube channels only.", SocialFailureCodes.InvalidRequest);

        var valid = SocialVideoUploadValidator.Validate(request);
        if (!valid.IsSuccess)
            return Fail(valid.Error!, valid.ErrorCode!);

        var traded = await _connector.TradeAsync(token, ct).ConfigureAwait(false);
        if (!traded.IsSuccess)
            return Fail(traded.Error!, traded.ErrorCode!);
        var accessToken = traded.Value.AccessToken;

        var channel = await SignInIsForAsync(account.PlatformAccountId, accessToken, ct).ConfigureAwait(false);
        if (!channel.IsSuccess)
            return Fail(channel.Error!, channel.ErrorCode!);

        var video = valid.Value!;
        var status = new Dictionary<string, object>
        {
            ["privacyStatus"] = video.PublishAt is null ? video.Privacy : SocialVideoPrivacies.Private,
            ["selfDeclaredMadeForKids"] = video.MadeForKids!.Value,
            ["containsSyntheticMedia"] = video.SyntheticMedia!.Value,
        };
        if (video.PublishAt is { } at)
            status["publishAt"] = at.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var json = JsonSerializer.Serialize(new { snippet = new { title = video.Title, description = video.Description }, status });

        var opened = await _google.OpenUploadAsync(
            "snippet,status", json, video.Privacy == SocialVideoPrivacies.Public, video.FileBytes, video.ContentType, accessToken,
            YouTubeOptions.ScreenOrigin, ct).ConfigureAwait(false);
        return opened.IsSuccess
            ? Result<SocialVideoUploadStart>.Success(new SocialVideoUploadStart { UploadUrl = opened.Value!.AbsoluteUri })
            : Fail($"YouTube did not open the upload. {opened.Error}", opened.ErrorCode!);
    }

    public async Task<Result<SocialVideoOnNetwork>> FindAsync(
        SocialAccount account, SocialToken token, string videoId, CancellationToken ct = default)
    {
        var access = await AccessAsync(account, token, videoId, ct).ConfigureAwait(false);
        return access.IsSuccess
            ? await ReadVideoAsync(account.PlatformAccountId, access.Value!, videoId, ct).ConfigureAwait(false)
            : Result<SocialVideoOnNetwork>.Failure(access.Error!, access.ErrorCode!);
    }

    public async Task<Result<SocialVideoUploadStart>> StartThumbnailAsync(
        SocialAccount account, SocialToken token, SocialThumbnailRequest request, CancellationToken ct = default)
    {
        var valid = SocialVideoUploadValidator.Validate(request);
        if (!valid.IsSuccess)
            return Fail(valid.Error!, valid.ErrorCode!);

        var access = await AccessAsync(account, token, request.VideoId, ct).ConfigureAwait(false);
        if (!access.IsSuccess)
            return Fail(access.Error!, access.ErrorCode!);

        var video = await ReadVideoAsync(account.PlatformAccountId, access.Value!, request.VideoId, ct).ConfigureAwait(false);
        if (!video.IsSuccess)
            return Fail(video.Error!, video.ErrorCode!);

        var opened = await _google.OpenThumbnailAsync(request.VideoId, request.FileBytes, request.ContentType, access.Value!, ct).ConfigureAwait(false);
        return opened.IsSuccess
            ? Result<SocialVideoUploadStart>.Success(new SocialVideoUploadStart { UploadUrl = opened.Value!.AbsoluteUri })
            : Fail($"YouTube did not take a thumbnail. {opened.Error}", opened.ErrorCode!);
    }

    private async Task<Result<SocialToken>> AccessAsync(SocialAccount account, SocialToken token, string videoId, CancellationToken ct)
    {
        if (account.Platform != SocialPlatforms.YouTube)
            return Result<SocialToken>.Failure("This uploader serves YouTube channels only.", SocialFailureCodes.InvalidRequest);
        if (!SocialVideoUploadValidator.IsVideoId(videoId))
            return Result<SocialToken>.Failure("That is not a YouTube video id.", SocialFailureCodes.InvalidRequest);

        var traded = await _connector.TradeAsync(token, ct).ConfigureAwait(false);
        return traded.IsSuccess
            ? Result<SocialToken>.Success(traded.Value.AccessToken)
            : Result<SocialToken>.Failure(traded.Error!, traded.ErrorCode!);
    }

    /// <summary>The video, only when it is on exactly this channel and YouTube kept it.</summary>
    private async Task<Result<SocialVideoOnNetwork>> ReadVideoAsync(string channelId, SocialToken accessToken, string videoId, CancellationToken ct)
    {
        var answer = await _google.GetAsync($"videos?part=snippet,status&id={videoId}", accessToken, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return Result<SocialVideoOnNetwork>.Failure($"YouTube did not say whether it has the video. {answer.Error}", answer.ErrorCode!);

        if (answer.Value.ValueKind != JsonValueKind.Object
            || !answer.Value.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() != 1
            || Text(items[0], "id") != videoId
            || !items[0].TryGetProperty("snippet", out var snippet) || Text(snippet, "channelId") != channelId
            || !items[0].TryGetProperty("status", out var status))
            return Result<SocialVideoOnNetwork>.Failure("YouTube has no such video on this channel.", SocialFailureCodes.NotFound);

        if (Text(status, "uploadStatus") is "failed" or "rejected" or "deleted")
            return Result<SocialVideoOnNetwork>.Failure(
                $"YouTube did not keep the video: {Text(status, "uploadStatus")}.", SocialFailureCodes.PlatformRejected);

        var privacy = Text(status, "privacyStatus");
        if (privacy is null || !SocialVideoPrivacies.All.Contains(privacy))
            return Result<SocialVideoOnNetwork>.Failure("YouTube did not say who can see the video.", SocialFailureCodes.PlatformRejected);

        DateTime? publishAt = null;
        if (Text(status, "publishAt") is { } written)
        {
            if (!DateTime.TryParse(written, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
                return Result<SocialVideoOnNetwork>.Failure("YouTube gave a publishing time that is not a time.", SocialFailureCodes.PlatformRejected);
            publishAt = at;
        }

        return Result<SocialVideoOnNetwork>.Success(new SocialVideoOnNetwork
        {
            VideoId = videoId, Title = Text(snippet, "title") ?? string.Empty, Description = Text(snippet, "description") ?? string.Empty,
            Privacy = privacy, PublishAt = publishAt,
        });
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Success only when <c>channels.list?mine=true</c> answers with exactly this channel and no other.</summary>
    private async Task<Result<bool>> SignInIsForAsync(string channelId, SocialToken accessToken, CancellationToken ct)
    {
        var answer = await _google.GetAsync("channels?part=id&mine=true&maxResults=50", accessToken, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return Result<bool>.Failure($"YouTube did not say which channel this sign-in is for. {answer.Error}", answer.ErrorCode!);

        var ids = new List<string>();
        if (answer.Value.ValueKind == JsonValueKind.Object
            && answer.Value.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } text)
                    ids.Add(text);
            }
        }

        return ids.Count == 1 && ids[0] == channelId
            ? Result<bool>.Success(true)
            : Result<bool>.Failure(
                "The Google sign-in is not for this channel alone, so no upload was opened. Connect the channel again and choose it on Google's screen.",
                SocialFailureCodes.Forbidden);
    }

    private static Result<SocialVideoUploadStart> Fail(string error, string code) => Result<SocialVideoUploadStart>.Failure(error, code);
}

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
/// Private is always sent, because Google says a video whose privacy is left out "defaults to public", and no subscriber is
/// notified. Before opening, the channel the sign-in names is checked to be exactly this account's: a Google login can hold
/// several channels, and the upload goes to whichever one the sign-in is for. Not proven against Google: its upload page
/// shows the file being sent with an Authorization header and does not say whether a browser may send it without one.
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
        var json = JsonSerializer.Serialize(new
        {
            snippet = new { title = video.Title, description = video.Description },
            status = new
            {
                privacyStatus = "private",
                selfDeclaredMadeForKids = video.MadeForKids!.Value,
                containsSyntheticMedia = video.SyntheticMedia!.Value,
            },
        });
        var opened = await _google.OpenUploadAsync("snippet,status", json, video.FileBytes, video.ContentType, accessToken, ct).ConfigureAwait(false);
        return opened.IsSuccess
            ? Result<SocialVideoUploadStart>.Success(new SocialVideoUploadStart { UploadUrl = opened.Value!.AbsoluteUri })
            : Fail($"YouTube did not open the upload. {opened.Error}", opened.ErrorCode!);
    }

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

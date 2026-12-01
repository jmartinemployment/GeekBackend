using System.Text;
using GeekApplication.Results;

namespace GeekApplication.Models.Social;

/// <summary>
/// A finished video a person is about to send to YouTube from their own browser. GeekSocial never holds the file: it opens
/// the upload with the words below and hands the browser the address Google gives for this one file.
/// </summary>
public sealed class SocialVideoUploadRequest
{
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    /// <summary>The file's exact size. Google is told it when the upload opens and takes no more than this.</summary>
    public long FileBytes { get; set; }

    /// <summary>The file's own type, as the browser names it (video/mp4).</summary>
    public string ContentType { get; set; } = string.Empty;

    /// <summary>The person's answer to YouTube's required question. Null until they answer, and nothing is opened without it.</summary>
    public bool? MadeForKids { get; set; }

    /// <summary>The person's answer to whether the video shows realistic altered or AI-made content. Null until they answer.</summary>
    public bool? SyntheticMedia { get; set; }
}

/// <summary>An upload Google has opened for one file.</summary>
public sealed class SocialVideoUploadStart
{
    /// <summary>
    /// Where the browser sends the file. It is Google's own address for this one upload and opens nothing else, but whoever
    /// holds it can fill it, so it is returned to the person who asked and never logged.
    /// </summary>
    public string UploadUrl { get; set; } = string.Empty;
}

/// <summary>The rules YouTube states for a video's words and file, checked before anything is opened.</summary>
public static class SocialVideoUploadValidator
{
    /// <summary>snippet.title: "maximum length of 100 characters".</summary>
    public const int MaxTitleCharacters = 100;

    /// <summary>snippet.description: "maximum length of 5000 bytes".</summary>
    public const int MaxDescriptionBytes = 5000;

    /// <summary>videos.insert: "Maximum file size: 256GB".</summary>
    public const long MaxFileBytes = 256L * 1024 * 1024 * 1024;

    public static Result<SocialVideoUploadRequest> Validate(SocialVideoUploadRequest request)
    {
        var title = request.Title?.Trim() ?? string.Empty;
        var description = request.Description?.Trim() ?? string.Empty;
        if (title.Length == 0)
            return Refuse("A video needs a title.");
        if (title.EnumerateRunes().Count() > MaxTitleCharacters)
            return Refuse($"A YouTube title is at most {MaxTitleCharacters} characters.");
        if (Encoding.UTF8.GetByteCount(description) > MaxDescriptionBytes)
            return Refuse($"A YouTube description is at most {MaxDescriptionBytes} bytes.");
        if (title.AsSpan().IndexOfAny('<', '>') >= 0 || description.AsSpan().IndexOfAny('<', '>') >= 0)
            return Refuse("YouTube allows no < or > in a title or a description.");
        if (request.FileBytes <= 0)
            return Refuse("The video file is empty.");
        if (request.FileBytes > MaxFileBytes)
            return Refuse("YouTube takes a file of at most 256 GB.");
        if (!IsVideoType(request.ContentType))
            return Refuse("The file is not a video.");
        if (request.MadeForKids is null)
            return Refuse("Say whether the video is made for kids. YouTube requires an answer.");
        if (request.SyntheticMedia is null)
            return Refuse("Say whether the video shows realistic altered or AI-made content. YouTube requires an answer.");

        return Result<SocialVideoUploadRequest>.Success(new SocialVideoUploadRequest
        {
            Title = title,
            Description = description,
            FileBytes = request.FileBytes,
            ContentType = request.ContentType,
            MadeForKids = request.MadeForKids,
            SyntheticMedia = request.SyntheticMedia,
        });
    }

    /// <summary>A plain video/subtype. Nothing else of the header is taken from the browser.</summary>
    private static bool IsVideoType(string? type)
    {
        const string prefix = "video/";
        return type is not null
            && type.Length is > 6 and <= 64
            && type.StartsWith(prefix, StringComparison.Ordinal)
            && type.AsSpan(prefix.Length).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789.+-") < 0;
    }

    private static Result<SocialVideoUploadRequest> Refuse(string why) =>
        Result<SocialVideoUploadRequest>.Failure(why, SocialFailureCodes.InvalidRequest);
}

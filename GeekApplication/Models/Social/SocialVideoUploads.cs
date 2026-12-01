using System.Text;
using System.Text.Json.Serialization;
using GeekApplication.Results;

namespace GeekApplication.Models.Social;

/// <summary>
/// A finished video a person is about to send to YouTube from their own browser. GeekSocial never holds the file: it opens
/// the upload with the words below and hands the browser the address Google gives for this one file.
/// </summary>
public class SocialVideoUploadRequest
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

    /// <summary>One of <see cref="SocialVideoPrivacies"/>. Private unless the person chose: Google's own default is public and is never used.</summary>
    public string Privacy { get; set; } = SocialVideoPrivacies.Private;

    /// <summary>When YouTube makes it public, in UTC, or null for as soon as it arrives. Only a public video takes a time.</summary>
    public DateTime? PublishAt { get; set; }

    /// <summary>The address of the person's own page the words are written from, found by GeekAPI and never taken from the browser.</summary>
    [JsonIgnore]
    public string? ApprovedLink { get; set; }
}

/// <summary>Who can see a video.</summary>
public static class SocialVideoPrivacies
{
    public const string Public = "public";
    public const string Unlisted = "unlisted";
    public const string Private = "private";

    public static readonly IReadOnlyList<string> All = new[] { Public, Unlisted, Private };
}

/// <summary>A video as YouTube itself answers it, read after the file arrived.</summary>
public sealed class SocialVideoOnNetwork
{
    public string VideoId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Privacy { get; set; } = string.Empty;
    public DateTime? PublishAt { get; set; }
}

/// <summary>A picture a person is about to send as their video's thumbnail. GeekSocial never holds the file.</summary>
public sealed class SocialThumbnailRequest
{
    public string VideoId { get; set; } = string.Empty;
    public long FileBytes { get; set; }
    public string ContentType { get; set; } = string.Empty;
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

    /// <summary>thumbnails.set: "Maximum file size: 50MB", image/jpeg or image/png.</summary>
    public const long MaxThumbnailBytes = 50L * 1024 * 1024;

    public static Result<SocialThumbnailRequest> Validate(SocialThumbnailRequest request)
    {
        if (!IsVideoId(request.VideoId))
            return Result<SocialThumbnailRequest>.Failure("That is not a YouTube video id.", SocialFailureCodes.InvalidRequest);
        if (request.ContentType is not ("image/jpeg" or "image/png"))
            return Result<SocialThumbnailRequest>.Failure("YouTube takes a JPEG or PNG picture as a thumbnail.", SocialFailureCodes.InvalidRequest);
        return request.FileBytes is > 0 and <= MaxThumbnailBytes
            ? Result<SocialThumbnailRequest>.Success(request)
            : Result<SocialThumbnailRequest>.Failure("YouTube takes a thumbnail of at most 50 MB.", SocialFailureCodes.InvalidRequest);
    }

    /// <summary>A plain id: nothing in it can change the address it is put in.</summary>
    public static bool IsVideoId(string? id) =>
        id is { Length: >= 6 and <= 32 }
        && id.AsSpan().IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-") < 0;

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
        if (!SocialVideoPrivacies.All.Contains(request.Privacy))
            return Refuse("Choose who can see the video: public, unlisted or private.");
        if (request.PublishAt is { } at && (at.Kind != DateTimeKind.Utc || request.Privacy != SocialVideoPrivacies.Public))
            return Refuse("Only a public video takes a time, and the time is in UTC.");

        return Result<SocialVideoUploadRequest>.Success(new SocialVideoUploadRequest
        {
            Title = title,
            Description = description,
            FileBytes = request.FileBytes,
            ContentType = request.ContentType,
            MadeForKids = request.MadeForKids,
            SyntheticMedia = request.SyntheticMedia,
            Privacy = request.Privacy,
            PublishAt = request.PublishAt,
            ApprovedLink = request.ApprovedLink,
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

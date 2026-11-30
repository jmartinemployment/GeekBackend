namespace GeekAPI.Services.Social.Media;

/// <summary>What a post's picture or video may be: the types a network takes and its size in bytes.</summary>
public sealed record MediaRules(string What, IReadOnlyList<string> ContentTypes, long MinBytes, long MaxBytes)
{
    /// <summary>
    /// The most a post's picture or video may be: 4,194,304 bytes (4 MB). A post is short-form content and never needs
    /// more, and it is exactly one of LinkedIn's video parts (Videos API: "Split the file into 4 MB each"), so a video is
    /// always sent in a single part.
    /// </summary>
    public const long PostMaxBytes = 4L * 1024 * 1024;

    /// <summary>LinkedIn takes JPG, GIF and PNG (Images API).</summary>
    public static readonly MediaRules Picture = new("picture", new[] { "image/jpeg", "image/png", "image/gif" }, 1, PostMaxBytes);

    /// <summary>LinkedIn takes MP4 of at least 75 KB (Videos API).</summary>
    public static readonly MediaRules Video = new("video", new[] { "video/mp4" }, 75L * 1024, PostMaxBytes);
}

/// <summary>
/// A picture or video held in memory and never written to disk: GeekAPI runs on Railway, and no GeekSocial file is kept
/// there in any form, not even for the length of a send. It is at most <see cref="MediaRules.PostMaxBytes"/>, so holding
/// it in memory is bounded. Each read is a fresh read-only view of the same bytes.
/// </summary>
public sealed class MediaBytes
{
    private readonly byte[] _bytes;

    public MediaBytes(byte[] bytes, string contentType)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        _bytes = bytes;
        ContentType = contentType;
    }

    /// <summary>The size in bytes.</summary>
    public long Length => _bytes.Length;

    /// <summary>The media type, lower case, for example <c>image/png</c>.</summary>
    public string ContentType { get; }

    /// <summary>All the bytes, from the first.</summary>
    public Stream OpenAll() => new MemoryStream(_bytes, writable: false);

    /// <summary>The bytes from <paramref name="first"/> to <paramref name="last"/>, inclusive.</summary>
    public Stream OpenRange(long first, long last)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(first);
        ArgumentOutOfRangeException.ThrowIfLessThan(last, first);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(last, Length);
        return new MemoryStream(_bytes, (int)first, (int)(last - first + 1), writable: false);
    }
}

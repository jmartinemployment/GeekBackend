namespace GeekApplication.Models.Workspaces;

/// <summary>
/// Where a workspace's Media Library is (geek_workspaces.media_libraries): the folder as the person chose it, and the identity of the
/// drive it is on (macOS's Volume UUID, Windows' volume GUID). Every computer the person signs in on uses this one location; the app
/// writes into it only on the drive with this identity. <see cref="LogosFolder"/> is the folder inside it the person chose for their
/// logos ("Images/Logos"), null until chosen (Jeff, 8 Dec 2026).
/// </summary>
public sealed record MediaLibrary(Guid WorkspaceId, string Location, string VolumeId, DateTimeOffset SetAt, string? LogosFolder = null);

/// <summary>The folder inside the library the person chose for their logos.</summary>
public sealed record SetLogosFolderCommand(string? Folder);

/// <summary>The library's location as the app chose it. Both are required; a second one replaces the first.</summary>
public sealed record SetMediaLibraryCommand(string? Location, string? VolumeId);

/// <summary>
/// One file staged on the media server (content_creator.media), of any kind. <see cref="StoredAt"/> is when the media server had the
/// whole file; <see cref="LibraryName"/> and <see cref="SavedToLibraryAt"/> are set together when the app has saved it into the library;
/// <see cref="StagingDeletedAt"/> is when GeekAPI deleted the staged copy, only ever after it was stored and saved.
/// </summary>
public sealed record StagedMedia(
    Guid Id,
    Guid WorkspaceId,
    string Kind,
    string Origin,
    Guid? RunId,
    string Name,
    string ContentType,
    DateTimeOffset RecordedAt,
    DateTimeOffset? StoredAt,
    string? LibraryName,
    DateTimeOffset? SavedToLibraryAt,
    DateTimeOffset? StagingDeletedAt);

/// <summary>
/// A person's file, recorded as its upload token is issued. When the app staged it from the library, <see cref="LibraryName"/> is its
/// path there and the row is saved at once.
/// </summary>
public sealed record RecordUploadCommand(Guid MediaId, string Kind, string Name, string ContentType, string? LibraryName);

/// <summary>Files AI made and the media server already holds, each recorded as stored now; <see cref="RunId"/> is the run they came from.</summary>
public sealed record RecordMadeMediaCommand(Guid? RunId, IReadOnlyList<MadeMedia> Files);

/// <summary>One AI-made file: its id on the media server, its kind, and its name and content type as the media server lists them.</summary>
public sealed record MadeMedia(Guid MediaId, string Kind, string Name, string ContentType);

/// <summary>
/// A file GeekAPI drew itself (a carousel's PDF), recorded before GeekAPI uploads it and not yet stored: it is marked stored only in the
/// same write that has its draft name it, so the app never saves, and the staging rule never clears, a file no draft names yet.
/// <see cref="RunId"/> is the run it was drawn for, null for a draft whose run no longer exists.
/// </summary>
public sealed record RecordDrawnMediaCommand(Guid MediaId, Guid? RunId, string Kind, string Name, string ContentType);

/// <summary>The app saved the file into the library under <see cref="LibraryName"/>, a path relative to the library's location.</summary>
public sealed record MarkSavedCommand(string? LibraryName);

/// <summary>Updates the file's display name in <c>content_creator.media</c> without moving or re-uploading the staged file.</summary>
public sealed record RenameMediaCommand(string? Name);

/// <summary>What a staged file is. Every rule about staging holds for every kind alike; the kind says only which folder it goes in.</summary>
public static class MediaFileKinds
{
    public const string Video = "video";
    public const string Image = "image";
    public const string Pdf = "pdf";

    public static readonly IReadOnlyList<string> All = [Video, Image, Pdf];
}

/// <summary>Who made a staged file: a person, or AI (with the run it came from).</summary>
public static class MediaOrigins
{
    public const string Person = "person";
    public const string Ai = "ai";

    public static readonly IReadOnlyList<string> All = [Person, Ai];
}

/// <summary>
/// The library folders, below its location, that the app saves a staged file into. What AI made for posts goes in its own folder below
/// its kind's (video/shorts, Images/Post graphics, Documents/Carousels), so the person's own files are not buried under it. The app joins them to the location by its own
/// computer's rules, so a folder here is written with forward slashes. (The library's <c>Ads</c> folder is the person's own: nothing
/// staged is saved there.)
/// </summary>
public static class MediaLibraryFolders
{
    public const string Video = "video";
    public const string Shorts = "video/shorts";
    public const string Images = "Images";
    public const string PostGraphics = "Images/Post graphics";
    public const string Documents = "Documents";
    public const string Carousels = "Documents/Carousels";

    /// <summary>Where the app puts a file of <paramref name="kind"/> made by <paramref name="origin"/>.</summary>
    public static string For(string kind, string origin) => kind switch
    {
        MediaFileKinds.Video => origin == MediaOrigins.Ai ? Shorts : Video,
        MediaFileKinds.Image => origin == MediaOrigins.Ai ? PostGraphics : Images,
        MediaFileKinds.Pdf => origin == MediaOrigins.Ai ? Carousels : Documents,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a kind of staged file."),
    };
}

/// <summary>
/// The limits on the library's location and the names in it, held by GeekAPI's routes before they ask the store and by the store before
/// it touches the database. Each answers why a value is refused, or null when it may be stored.
/// </summary>
public static class MediaLibraryLimits
{
    public const int MaxLocationCharacters = 1024;
    public const int MaxVolumeIdCharacters = 64;
    public const int MaxLibraryNameCharacters = 1024;
    public const int MaxNameCharacters = 255;
    public const int MaxContentTypeCharacters = 127;

    public static string? LocationProblem(string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return "The library's location is the folder's path.";
        if (location.Length > MaxLocationCharacters) return $"The library's location is at most {MaxLocationCharacters} characters.";
        return location.Any(char.IsControl) ? "The library's location cannot hold control characters." : null;
    }

    public static string? VolumeIdProblem(string? volumeId)
    {
        if (string.IsNullOrWhiteSpace(volumeId)) return "The drive's identity is required.";
        if (volumeId.Length > MaxVolumeIdCharacters) return $"The drive's identity is at most {MaxVolumeIdCharacters} characters.";
        return volumeId.Any(char.IsControl) ? "The drive's identity cannot hold control characters." : null;
    }

    /// <summary>
    /// A file's name in the library: a path relative to the location, with no drive and no leading separator, never stepping out of the
    /// library (no <c>..</c>, nor a segment of dots and spaces that Windows reads as one), with no control characters, at most
    /// <see cref="MaxLibraryNameCharacters"/> characters, and naming a file rather than a folder.
    /// </summary>
    public static string? LibraryNameProblem(string? libraryName)
    {
        if (string.IsNullOrWhiteSpace(libraryName)) return "A library name is the file's path inside the library.";
        if (libraryName.Length > MaxLibraryNameCharacters) return $"A library name is at most {MaxLibraryNameCharacters} characters.";
        if (libraryName.Any(char.IsControl)) return "A library name cannot hold control characters.";
        if (libraryName[0] is '/' or '\\') return "A library name is relative to the library's location, so it cannot start with a separator.";
        if (libraryName.Length >= 2 && char.IsAsciiLetter(libraryName[0]) && libraryName[1] == ':')
            return "A library name is relative to the library's location, so it cannot name a drive.";
        if (libraryName[^1] is '/' or '\\') return "A library name names a file, not a folder.";
        if (libraryName.Split('/', '\\').Any(SteppingOut)) return "A library name cannot step out of the library (\"..\").";
        return null;
    }

    /// <summary>The folders at the top of the library a logos folder may be in, or be: the ones the app reads.</summary>
    public static IReadOnlyList<string> ReadFolders { get; } = ["video", "Images", "Documents", "Ads", "Logos"];

    /// <summary>
    /// A folder inside the library, as the logos folder: a "/"-separated path relative to the location, in one of the folders the app
    /// reads (<see cref="ReadFolders"/>, never Post-History), with no hidden folder (a name starting with a dot), never stepping out of the
    /// library, with no control characters, at most <see cref="MaxLibraryNameCharacters"/> characters.
    /// </summary>
    public static string? FolderProblem(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return "The logos folder is a folder inside your library.";
        if (folder.Length > MaxLibraryNameCharacters) return $"The logos folder's path is at most {MaxLibraryNameCharacters} characters.";
        if (folder.Any(char.IsControl) || folder.Contains('\\')) return "The logos folder's path cannot hold control characters or backslashes.";
        var parts = folder.Split('/');
        if (parts.Any(part => part.Length == 0 || part.Trim() != part)) return "The logos folder's path is folder names joined by \"/\", with no empty name.";
        if (parts.Any(SteppingOut)) return "The logos folder cannot be outside the library (\"..\").";
        if (parts.Any(part => part.StartsWith('.'))) return "The logos folder cannot be a hidden folder.";
        return ReadFolders.Contains(parts[0])
            ? null
            : $"The logos folder must be inside one of your library's folders: {string.Join(", ", ReadFolders)}.";
    }

    /// <summary>A segment of dots and spaces with two dots or more: <c>..</c>, and what Windows trims to it (<c>...</c>, <c>.. </c>).</summary>
    private static bool SteppingOut(string segment) =>
        segment.Count(c => c == '.') >= 2 && segment.All(c => c is '.' or ' ');

    /// <summary>A file's own name, or its content type: present, within <paramref name="max"/> characters, and plain text.</summary>
    public static string? TextProblem(string? value, string what, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return $"{what} is required.";
        if (value.Length > max) return $"{what} is at most {max} characters.";
        return value.Any(char.IsControl) ? $"{what} cannot hold control characters." : null;
    }
}

using System.Text;
using System.Text.RegularExpressions;

namespace GeekApplication.Models.Workspaces;

/// <summary>
/// One of the workspace's logos: which stored file (in the Media Library's Logos folder, sent to the media server) is its white or its
/// black logo (Jeff, 7 Dec 2026: "white, black, i prefer the svg's"). The file stays in the library and on the media server; only
/// which one it is is kept. Ads carry the one for their background.
/// </summary>
public sealed record WorkspaceLogo(Guid WorkspaceId, string Colour, Guid MediaId, string FileName, string ContentType, DateTimeOffset ChosenAt);

/// <summary>A stored file chosen as one colour's logo, in place of the colour's last one.</summary>
public sealed record ChooseWorkspaceLogoCommand(Guid MediaId, string FileName, string ContentType);

/// <summary>The two colours a logo comes in.</summary>
public static class WorkspaceLogoColours
{
    /// <summary>For dark backgrounds: today's Ads are navy.</summary>
    public const string White = "white";

    /// <summary>For light backgrounds.</summary>
    public const string Black = "black";

    public static IReadOnlyList<string> All { get; } = [White, Black];
}

/// <summary>What a logo may be: the kinds of file the Logos folder holds, and what a kept file must look like.</summary>
public static class WorkspaceLogoLimits
{
    public const string Svg = "image/svg+xml";
    public const string Png = "image/png";
    public const string Jpeg = "image/jpeg";
    public const string WebP = "image/webp";
    public const string Avif = "image/avif";

    /// <summary>SVG first, as Jeff prefers; then the pictures the drawing reads (AVIF is turned into PNG to be drawn).</summary>
    public static IReadOnlyList<string> ContentTypes { get; } = [Svg, Png, Jpeg, WebP, Avif];

    /// <summary>The most a logo file is: a logo is small, and every Ad reads it.</summary>
    public const int MaxBytes = 5 * 1024 * 1024;

    public const int MaxFileNameCharacters = 255;

    /// <summary>Why the choice cannot be kept, before its file is read; null when it can.</summary>
    public static string? Problem(string? colour, ChooseWorkspaceLogoCommand? command)
    {
        if (colour is null || !WorkspaceLogoColours.All.Contains(colour)) return "A logo is white or black.";
        if (command is null) return "Which stored file is the logo is required.";
        if (command.MediaId == Guid.Empty) return "Which stored file is the logo is required.";
        if (string.IsNullOrWhiteSpace(command.FileName)) return "The logo's file name is required.";
        if (command.FileName.Trim().Length > MaxFileNameCharacters) return $"The logo's file name is at most {MaxFileNameCharacters} characters.";
        if (command.FileName.Any(char.IsControl)) return "The logo's file name cannot hold control characters.";
        return ContentTypes.Contains(command.ContentType) ? null : "A logo is an SVG, PNG, JPEG, WebP or AVIF file.";
    }

    /// <summary>Why the file's bytes are not the logo they are said to be; null when they are.</summary>
    public static string? FileProblem(string contentType, byte[] bytes)
    {
        if (bytes.Length == 0) return "The logo's file is empty.";
        if (bytes.Length > MaxBytes) return $"The logo's file is more than {MaxBytes / (1024 * 1024)} MB.";
        return contentType switch
        {
            Svg => SvgProblem(bytes),
            Png => StartsWith(bytes, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? null : "That file is not a PNG.",
            Jpeg => StartsWith(bytes, [0xFF, 0xD8, 0xFF]) ? null : "That file is not a JPEG.",
            WebP => bytes.Length > 12 && StartsWith(bytes, "RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8) ? null : "That file is not a WebP.",
            Avif => bytes.Length > 12 && bytes.AsSpan(4, 4).SequenceEqual("ftyp"u8)
                    && (bytes.AsSpan(8, 4).SequenceEqual("avif"u8) || bytes.AsSpan(8, 4).SequenceEqual("avis"u8))
                ? null
                : "That file is not an AVIF.",
            _ => "A logo is an SVG, PNG, JPEG, WebP or AVIF file.",
        };
    }

    /// <summary>
    /// An SVG is drawn on GeekAPI's server, so one that runs script, embeds a page, declares entities, or reaches outside itself for
    /// anything is refused: every reference must be to its own parts (#…) or a data: address.
    /// </summary>
    public static string? SvgProblem(byte[] bytes)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return "That SVG is not UTF-8 text.";
        }
        if (!text.Contains("<svg", StringComparison.OrdinalIgnoreCase)) return "That file is not an SVG.";
        if (text.Contains("<script", StringComparison.OrdinalIgnoreCase) || text.Contains("<foreignObject", StringComparison.OrdinalIgnoreCase))
            return "That SVG holds a script or an embedded page. Save it as a plain drawing and choose it again.";
        if (text.Contains("<!ENTITY", StringComparison.OrdinalIgnoreCase))
            return "That SVG declares entities. Save it as a plain drawing and choose it again.";
        foreach (Match reference in Reference().Matches(text))
        {
            var target = reference.Groups[1].Value.Trim();
            if (target.Length > 0 && !target.StartsWith('#') && !target.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return "That SVG reaches for a file outside itself. Save it with everything inside it and choose it again.";
        }
        return OutsideUrl().IsMatch(text)
            ? "That SVG reaches for a file outside itself. Save it with everything inside it and choose it again."
            : null;
    }

    private static bool StartsWith(byte[] bytes, ReadOnlySpan<byte> start) => bytes.AsSpan().StartsWith(start);

    private static Regex Reference() => new(@"(?:href|src)\s*=\s*[""']\s*([^""']*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static Regex OutsideUrl() => new(@"url\(\s*[""']?\s*(?!#|data:)[^)\s]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}

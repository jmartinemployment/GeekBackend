using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Social.Graphics;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>
/// The fixed art on every daily graphic: the workspace's chosen white logo (Media Library settings, read from the media server) and the
/// robot mascot, the plan's chosen file on the media server or, when it names none, the robot GeekAPI holds (robot-cartoon.jpg, Jeff's
/// own art from geekatyourspot public/images, the same file every Ad's picture is made from).
/// </summary>
public sealed record DailyPostArt(SocialGraphicMark Logo, string LogoName, byte[] Mascot, string MascotName);

/// <summary>
/// Draws each daily post's graphic with the house renderer (<see cref="SocialGraphicRenderer"/>), the one Ads are drawn with: the logo
/// at the head, the headline in Sora, the orange starburst (the "attention focuser") with its words beside the robot, the line in
/// Figtree, then "Get Your Free AI Assessment" in orange and geekatyourspot.com as plain text, on navy. No AI picture is made: the art is
/// fixed. Each place gets its own size (<see cref="SizeOf"/>). A drawing is staged on the media server like every drawn file
/// (<see cref="DrawnMedia"/>): recorded, uploaded, and marked stored only by the write that saves its draft.
/// </summary>
public sealed class DailyPostGraphics(IWorkspaceLogoStore logos, DrawnMedia drawn)
{
    /// <summary>
    /// The size of each place's graphic: Facebook Page 1080 by 1080 (square, Meta's feed size), Instagram 1080 by 1350 (4:5 portrait,
    /// the largest Instagram's feed shows uncut), LinkedIn Page 1200 by 1200 (LinkedIn's square image post), Google Business Profile 1200
    /// by 900 (the 4:3 Google recommends for a post's photo).
    /// </summary>
    public static SocialGraphicSize SizeOf(string place) => place switch
    {
        PostPlatforms.Facebook => new SocialGraphicSize(1080, 1080),
        PostPlatforms.Instagram => new SocialGraphicSize(1080, 1350),
        PostPlatforms.LinkedIn => new SocialGraphicSize(1200, 1200),
        PostPlatforms.GoogleBusiness => new SocialGraphicSize(1200, 900),
        _ => throw new ArgumentException($"\"{place}\" is not a place a daily post is written for.", nameof(place)),
    };

    public const string Shape = "starburst";

    /// <summary>What a post's graphic is made of, for the renderer.</summary>
    public static SocialGraphicContent ContentOf(DailyPostWords words) => new()
    {
        Headline = words.Headline,
        Line = words.Line,
        Shape = Shape,
        ShapeWords = words.Burst,
        Target = DailyPostCopyRules.CallToAction,
        Address = DailyPostCopyRules.SiteAddress,
        FigtreeBody = true,
    };

    /// <summary>Why a post's words cannot be drawn at its place's size, before any art is read; null when they can be.</summary>
    public static string? Refusal(DailyPostWords words) => SocialGraphicRenderer.Refusal(ContentOf(words), [SizeOf(words.Place)]);

    /// <summary>The graphic as a JPEG at its place's size, or why it cannot be drawn.</summary>
    public static Result<byte[]> Draw(DailyPostWords words, DailyPostArt art) =>
        SocialGraphicRenderer.Render(ContentOf(words), art.Mascot, art.Logo, SizeOf(words.Place), SocialGraphicRenderer.Jpeg);

    /// <summary>The logo and the mascot, read before anything is written, so a day without its art is refused before the writer is paid.</summary>
    public async Task<DailyPostArt> ArtAsync(Guid workspaceId, DailyPostPlan plan, CancellationToken ct)
    {
        var chosen = await logos.ListLogosAsync(workspaceId, ct).ConfigureAwait(false);
        if (!chosen.IsSuccess) throw new DailyPostRefusal($"Your logos could not be read: {chosen.Error}");
        var white = chosen.Value!.FirstOrDefault(logo => logo.Colour == WorkspaceLogoColours.White)
            ?? throw new DailyPostRefusal("Every daily graphic carries your white logo, and none is chosen. Choose it in Media Library settings, then write the day again.");
        var file = await drawn.ReadAsync(workspaceId, white.MediaId, MediaFileKinds.Image, ct).ConfigureAwait(false);
        if (!file.IsSuccess) throw new DailyPostRefusal($"Your white logo ({white.FileName}) could not be read from the media server: {file.Error}");
        if (WorkspaceLogoLimits.FileProblem(white.ContentType, file.Value!) is { } problem)
            throw new DailyPostRefusal($"Your white logo ({white.FileName}) cannot be drawn: {problem} Choose it again in Media Library settings.");

        SocialGraphicMark logo;
        try
        {
            logo = RunGraphics.MarkOf(white.ContentType, white.FileName, file.Value!);
        }
        catch (RepurposeStepException ex)
        {
            throw new DailyPostRefusal(ex.Message, ex);
        }

        if (plan.MascotMediaId is not { } mascotId) return new DailyPostArt(logo, white.FileName, SocialGraphicRenderer.Robot, "robot-cartoon.jpg (held by GeekAPI)");
        var mascot = await drawn.ReadAsync(workspaceId, mascotId, MediaFileKinds.Image, ct).ConfigureAwait(false);
        if (!mascot.IsSuccess) throw new DailyPostRefusal($"The plan's robot ({mascotId}) could not be read from the media server: {mascot.Error}");
        return new DailyPostArt(logo, white.FileName, mascot.Value!, $"media {mascotId}");
    }

    /// <summary>Draws a post's graphic and stages it on the media server for no run; answers its id there, or refuses naming why.</summary>
    public async Task<Guid> StageAsync(Guid workspaceId, DailyPostWords words, DailyPostArt art, DateOnly day, CancellationToken ct)
    {
        var place = DailyPostWriter.PlaceWords(words.Place);
        var image = Draw(words, art);
        if (!image.IsSuccess) throw new DailyPostRefusal($"The {place} graphic could not be drawn: {image.Error}");

        var size = SizeOf(words.Place);
        var staged = await drawn.StageAsync(
            workspaceId, null, MediaFileKinds.Image, RunGraphics.ContentType,
            $"{day:yyyy-MM-dd} {RunGraphics.FileNameStem(words.Headline)} {words.Place} {size.Name}.jpg",
            image.Value!, $"The {place} graphic for {day:yyyy-MM-dd}", ct).ConfigureAwait(false);
        if (!staged.IsSuccess) throw new DailyPostRefusal(staged.Error!);
        return staged.Value;
    }

    public Task AbandonAsync(Guid workspaceId, Guid mediaId) => drawn.AbandonAsync(workspaceId, mediaId, CancellationToken.None);
}

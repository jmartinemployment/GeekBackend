using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Social.Graphics;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using ImageMagick;
using QuestPDF.Drawing.Exceptions;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>
/// The fixed art on every daily graphic: the workspace's chosen white logo (Media Library settings, read from the media server) and the
/// robot, cut out of the plan's chosen art on the media server (<see cref="MascotCutout"/>) or, when the plan names none, the robot
/// GeekAPI holds (robot-cartoon.jpg, Jeff's own art from geekatyourspot public/images).
/// </summary>
public sealed record DailyPostArt(SocialGraphicMark Logo, string LogoName, MascotArt Mascot, string MascotName);

/// <summary>A drawn daily graphic, and the share of its height the robot takes.</summary>
public sealed record DailyPostDrawing(byte[] Jpeg, double HeroShare);

/// <summary>
/// Draws each daily post's graphic to Jeff's sample ads (8 Dec 2026: "AI for South Florida" over "Small Business", "Work Smarter. Grow
/// Faster.", the starburst "PUT AI TO WORK FOR YOUR BUSINESS" on the left and the robot with its laptop on the right, the address in orange
/// at the foot), on navy, with the house's faces and shapes (<see cref="SocialGraphicRenderer"/>): at the top the white logo, the headline
/// in white Sora and the tagline in white Figtree (Jeff, 10 Dec 2026: no orange line under the headline; the orange line is still named and
/// kept on the draft, never drawn); in the middle band one burnt orange starburst with
/// the day's words in large white capitals, never a word broken across lines, beside the robot drawn large, 40 to 50 percent of the
/// graphic's height; at the foot the address. The stack is centred, so what room is left is shared above and below it, never left between
/// its parts. Each place gets its own size (<see cref="SizeOf"/>). A drawing is staged on the media server like every drawn file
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

    /// <summary>Jeff's own tagline, as his sample ad carries it.</summary>
    public const string Tagline = "Work Smarter. Grow Faster.";

    /// <summary>The site's address as Jeff's sample ad prints it, in orange. Drawn as plain text: a picture holds no link.</summary>
    public const string Address = "https://geekatyourspot.com";

    /// <summary>The link printed at a graphic's foot: its own (a campaign tool's page), or the site's address.</summary>
    public static string AddressOf(DailyPostWords words) => words.Address ?? Address;

    /// <summary>The site's own address is drawn at this share of the width (the approved size), or smaller only when it would not fit.</summary>
    public const float AddressShare = 0.034f;

    /// <summary>A tool page's address is drawn at this share of the width: 20 px on a 1080 wide graphic, 22.2 px on a 1200 wide one.</summary>
    public const float PageAddressShare = 20f / 1080f;

    /// <summary>The smallest a link at the foot is drawn: 18 px on a 1080 wide graphic, 20 px on a 1200 wide one; smaller is refused.</summary>
    public const float MinAddressShare = 18f / 1080f;

    /// <summary>The width a line at the foot may take: the page inside its side margins, less a little so a line never touches them.</summary>
    private static float FootRoom(SocialGraphicSize size) => size.Width * (1 - 2 * SideMargin) * 0.97f;

    /// <summary>
    /// The link at the foot as it is drawn. The site's own address keeps the approved size. A tool page's full address (Jeff, 10 Dec 2026:
    /// the full page, smaller) is drawn at <see cref="PageAddressShare"/> of the width, on one line when it measures no wider than the
    /// room there; otherwise on two lines, split at the slash that keeps the longer line shortest, each part whole, at that size or, only
    /// if the longer part is still too wide, at the largest size it fits. Measured with the face it is drawn in.
    /// </summary>
    public static (IReadOnlyList<string> Lines, float Size) AddressLines(string address, SocialGraphicSize size)
    {
        var room = FootRoom(size);
        if (address == Address) return ([address], Math.Min(size.Width * AddressShare, room / SocialGraphicRenderer.TextEms(address)));

        var chosen = size.Width * PageAddressShare;
        if (SocialGraphicRenderer.TextEms(address) * chosen <= room) return ([address], chosen);

        var best = (Lines: (IReadOnlyList<string>)[address], Ems: SocialGraphicRenderer.TextEms(address));
        for (var at = address.IndexOf('/', StringComparison.Ordinal); at > 0; at = address.IndexOf('/', at + 1))
        {
            var (first, second) = (address[..at], address[at..]);
            var ems = Math.Max(SocialGraphicRenderer.TextEms(first), SocialGraphicRenderer.TextEms(second));
            if (ems < best.Ems) best = ([first, second], ems);
        }

        return (best.Lines, Math.Min(chosen, room / best.Ems));
    }

    /// <summary>
    /// The headline's lines as the graphic sets them: the size the layout picks for the place (the stand-in art, as <see cref="Refusal"/>
    /// measures), and the words laid out one after another while they fit the width inside the side margins, measured in the headline's
    /// face. Null when the words do not fit at all.
    /// </summary>
    public static IReadOnlyList<string>? HeadlineLines(DailyPostWords words)
    {
        if (Fit(words, StandInLogo, StandInMascot.Value) is not { } chosen) return null;
        var width = SizeOf(words.Place).Width * (1 - 2 * SideMargin);
        var lines = new List<string>();
        foreach (var word in (words.Headline ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (lines.Count > 0 && SocialGraphicRenderer.TextEms($"{lines[^1]} {word}") * chosen.Headline <= width) lines[^1] = $"{lines[^1]} {word}";
            else lines.Add(word);
        }

        return lines;
    }

    /// <summary>The starburst's words are at most this many, in capitals.</summary>
    public const int MaxBurstWords = 7;

    /// <summary>The shares of the graphic's height the robot is drawn at, largest first; the first at which everything fits is used.</summary>
    public static readonly IReadOnlyList<double> HeroShares = [0.50, 0.48, 0.46, 0.44, 0.42, 0.40];

    /// <summary>The headline's sizes on a 1080 wide graphic, largest first; other widths scale them.</summary>
    private static readonly float[] HeadlineSteps = [88, 80, 72, 66, 60, 54, 48];

    private const string White = "#FFFFFF";

    /// <summary>
    /// The orange line named for the day's kind and its partner, kept on the draft as its record. It is no longer drawn (Jeff, 10 Dec 2026:
    /// "Remove the Fix, Win... orange text after headline").
    /// </summary>
    public static string OrangeLine(string kind, string partner) => kind switch
    {
        DailyPostKinds.Problem => $"Fix It With {partner}",
        DailyPostKinds.Prize => $"Win With {partner}",
        _ => "AI News You Can Use",
    };

    /// <summary>The starburst's words as drawn: capitals, at most <see cref="MaxBurstWords"/> words.</summary>
    public static string BurstWords(string burst) =>
        string.Join(' ', (burst ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(MaxBurstWords)).ToUpperInvariant();

    /// <summary>
    /// The size the starburst's words are set at: as large as the starburst allows, and never so large that its longest word is wider than
    /// the room inside it, so no word is ever broken across lines.
    /// </summary>
    public static float BurstWordSize(string words, float roomWidth, float largest) =>
        Math.Min(largest, roomWidth * 0.96f / SocialGraphicRenderer.LongestWordEms(words));

    /// <summary>Why a post's words cannot be drawn at its place's size, before any art is read; null when they can be.</summary>
    public static string? Refusal(DailyPostWords words) =>
        WordProblems(words) ?? (Fit(words, StandInLogo, StandInMascot.Value) is null ? DoNotFit(words.Place) : null);

    /// <summary>The graphic as a JPEG at its place's size, with the share of its height the robot takes, or why it cannot be drawn.</summary>
    public static Result<DailyPostDrawing> Draw(DailyPostWords words, DailyPostArt art)
    {
        if (WordProblems(words) is { } problem) return Result<DailyPostDrawing>.Failure(problem, SocialFailureCodes.InvalidRequest);
        if (Fit(words, art.Logo, art.Mascot) is not { } chosen)
            return Result<DailyPostDrawing>.Failure(DoNotFit(words.Place), SocialFailureCodes.InvalidRequest);
        var jpeg = OnOnePage(words, art.Logo, art.Mascot, chosen.Share, chosen.Headline, Drawn);
        return jpeg is null
            ? Result<DailyPostDrawing>.Failure("The graphic could not be drawn at the size its layout was measured at.", SocialFailureCodes.InvalidRequest)
            : Result<DailyPostDrawing>.Success(new DailyPostDrawing(jpeg, chosen.HeroShare));
    }

    private static string DoNotFit(string place) => $"The words do not fit on the {SizeOf(place).Width} by {SizeOf(place).Height} graphic. Use fewer.";

    /// <summary>
    /// What the words code adds to the graphic break of the copy rules (the tagline, the link at the foot), and any character the faces
    /// cannot draw; null when there is nothing.
    /// </summary>
    private static string? WordProblems(DailyPostWords words)
    {
        var parts = new List<(string, string)> { ("the tagline", Tagline) };
        if (words.Address is { } link) parts.Add(("the link at the foot", link));
        var drawn = parts.SelectMany(part => DailyPostCopyRules.CheckDrawnWords(part.Item1, part.Item2)).ToList();
        if (drawn.Count > 0) return string.Join(" ", drawn);
        var size = SizeOf(words.Place);
        if (size.Width > 0 && AddressLines(AddressOf(words), size).Size < size.Width * MinAddressShare)
            return $"The link at the foot, {AddressOf(words)}, is too long to print readably on the {size.Width} by {size.Height} graphic.";
        return SocialGraphicRenderer.Refusal(new SocialGraphicContent
        {
            Headline = words.Headline, Line = Tagline, Shape = "starburst", ShapeWords = BurstWords(words.Burst), Target = AddressOf(words),
        });
    }

    private readonly record struct Chosen(double Share, float Headline, double HeroShare);

    /// <summary>The largest robot, then the largest headline, at which everything fits on one page; null when nothing does.</summary>
    private static Chosen? Fit(DailyPostWords words, SocialGraphicMark logo, MascotArt mascot)
    {
        var size = SizeOf(words.Place);
        foreach (var share in HeroShares)
        {
            foreach (var step in HeadlineSteps)
            {
                var headline = step * size.Width / 1080f;
                if (OnOnePage(words, logo, mascot, share, headline, Measured) is not null)
                    return new Chosen(share, headline, Layout(size, mascot, share).HeroHeight / size.Height);
            }
        }

        return null;
    }

    /// <summary>The middle band's parts at a share of the height: the starburst's side, the robot's width and height, and the gap.</summary>
    internal static (float Burst, float RobotWidth, float HeroHeight, float Gap) Layout(SocialGraphicSize size, MascotArt mascot, double share)
    {
        var available = size.Width * (1 - 2 * SideMargin);
        var gap = size.Width * 0.03f;
        var hero = (float)(share * size.Height);
        var robot = (float)(hero * mascot.Aspect);
        // The robot keeps its height; the starburst gives way first, down to 70 percent of it, and only then do both shrink together.
        var burst = Math.Min(hero, available - gap - robot);
        if (burst < hero * 0.7f)
        {
            var k = (available - gap) / (hero * 0.7f + robot);
            hero *= k;
            robot *= k;
            burst = hero * 0.7f;
        }

        return (burst, robot, hero, gap);
    }

    private const float SideMargin = 0.05f;

    private static byte[]? OnOnePage(
        DailyPostWords words, SocialGraphicMark logo, MascotArt mascot, double share, float headline, ImageGenerationSettings settings)
    {
        // The house faces are registered (and QuestPDF's licence set) before any page is laid out, whichever check asks first.
        _ = GccLinkedInDocumentPdfRenderer.Faces;
        try
        {
            var pages = Document.Create(document => Page(document, words, logo, mascot, share, headline)).GenerateImages(settings).ToList();
            return pages.Count == 1 ? pages[0] : null;
        }
        catch (DocumentLayoutException)
        {
            return null;
        }
    }

    private static void Page(IDocumentContainer document, DailyPostWords words, SocialGraphicMark logo, MascotArt mascot, double share, float headline)
    {
        var size = SizeOf(words.Place);
        var (titleFace, textFace) = GccLinkedInDocumentPdfRenderer.Faces;
        var figtree = SocialGraphicRenderer.FigtreeFace;
        var gap = size.Height * 0.022f;
        var (burst, robotWidth, heroHeight, between) = Layout(size, mascot, share);
        var burstWords = BurstWords(words.Burst);
        var room = burst * 0.6f;
        var burstSize = BurstWordSize(burstWords, room, burst * 0.2f);

        document.Page(page =>
        {
            page.Size(size.Width, size.Height);
            page.Margin(0);
            page.PageColor(GccLinkedInDocumentPdfRenderer.Navy);
            page.DefaultTextStyle(style => style.FontFamily(textFace, titleFace).FontColor(White));

            page.Content().PaddingHorizontal(size.Width * SideMargin).PaddingVertical(size.Height * 0.035f).AlignMiddle().Column(column =>
            {
                column.Spacing(gap);
                column.Item().AlignCenter().Height(size.Height * 0.08f).Element(box => SocialGraphicRenderer.Mark(box, logo));
                column.Item().Column(block =>
                {
                    block.Spacing(gap * 0.2f);
                    // No orange line any more (Jeff, 10 Dec 2026): the tagline sits right under the headline, and the stack, centred, shares
                    // the room the line took above and below it, so no gap opens inside it.
                    block.Item().Text(SocialGraphicRenderer.Words(words.Headline)).FontFamily(titleFace, textFace).FontSize(headline).LineHeight(1.04f).AlignCenter();
                    block.Item().PaddingTop(gap * 0.3f).Text(SocialGraphicRenderer.Words(Tagline)).FontFamily(figtree, textFace, titleFace)
                        .FontSize(headline * 0.44f).AlignCenter();
                });
                column.Item().AlignCenter().Width(burst + between + robotWidth).Height(heroHeight).Row(row =>
                {
                    row.Spacing(between);
                    row.ConstantItem(burst).AlignMiddle().Height(burst).Layers(layers =>
                    {
                        layers.PrimaryLayer().Svg(BurntOrangeStarburst.Value).FitArea();
                        layers.Layer().AlignMiddle().AlignCenter().Width(room).Height(burst * 0.56f).AlignMiddle().AlignCenter().ScaleToFit()
                            .Text(SocialGraphicRenderer.Words(burstWords)).FontFamily(titleFace, textFace).FontSize(burstSize).LineHeight(1.04f).AlignCenter();
                    });
                    row.ConstantItem(robotWidth).Height(heroHeight).AlignBottom().Image(mascot.Png).FitArea();
                });
                var (addressLines, addressSize) = AddressLines(AddressOf(words), size);
                column.Item().Column(foot =>
                {
                    foreach (var addressLine in addressLines)
                        foot.Item().Text(SocialGraphicRenderer.Words(addressLine)).FontFamily(titleFace, textFace).FontSize(addressSize).LineHeight(1.1f)
                            .FontColor(GccLinkedInDocumentPdfRenderer.Orange).AlignCenter();
                });
            });
        });
    }

    /// <summary>The house starburst in the brand's burnt orange (#C83803), as Jeff's ads fill it; the Ads keep their own colour.</summary>
    private static readonly Lazy<string> BurntOrangeStarburst = new(() =>
        System.Text.RegularExpressions.Regex.Replace(SocialGraphicRenderer.ShapeSvg("starburst"), "fill=\"#[0-9A-Fa-f]{6}\"", $"fill=\"{GccLinkedInDocumentPdfRenderer.Orange}\""));

    private static readonly ImageGenerationSettings Drawn = new()
    {
        ImageFormat = ImageFormat.Jpeg, RasterDpi = 72, ImageCompressionQuality = ImageCompressionQuality.VeryHigh,
    };

    private static readonly ImageGenerationSettings Measured = new()
    {
        ImageFormat = ImageFormat.Jpeg, RasterDpi = 6, ImageCompressionQuality = ImageCompressionQuality.Low,
    };

    private static readonly SocialGraphicMark StandInLogo =
        SocialGraphicMark.OfSvg("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"300\" height=\"120\" viewBox=\"0 0 300 120\"><rect width=\"300\" height=\"120\" fill=\"#FFFFFF\"/></svg>");

    /// <summary>A robot's stand-in, as tall for its width as the cut-out robot, for laying words out before the art is read.</summary>
    private static readonly Lazy<MascotArt> StandInMascot = new(() =>
    {
        using var image = new MagickImage(MagickColors.Transparent, 60, 100);
        return new MascotArt(image.ToByteArray(MagickFormat.Png), 60, 100, 0);
    });

    /// <summary>The logo and the robot, read before anything is written, so a day without its art is refused before the writer is paid.</summary>
    public Task<DailyPostArt> ArtAsync(Guid workspaceId, DailyPostPlan plan, CancellationToken ct) => ArtAsync(workspaceId, plan.MascotMediaId, ct);

    /// <summary>The white logo and the robot <paramref name="mascotMediaId"/> names (GeekAPI's own robot when null).</summary>
    public async Task<DailyPostArt> ArtAsync(Guid workspaceId, Guid? mascotMediaId, CancellationToken ct)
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

        if (mascotMediaId is not { } mascotId)
            return new DailyPostArt(logo, white.FileName, MascotCutout.Prepare(SocialGraphicRenderer.Robot), "robot-cartoon.jpg (held by GeekAPI)");
        var mascot = await drawn.ReadAsync(workspaceId, mascotId, MediaFileKinds.Image, ct).ConfigureAwait(false);
        if (!mascot.IsSuccess) throw new DailyPostRefusal($"The plan's robot ({mascotId}) could not be read from the media server: {mascot.Error}");
        try
        {
            return new DailyPostArt(logo, white.FileName, MascotCutout.Prepare(mascot.Value!), $"media {mascotId}");
        }
        catch (Exception ex) when (ex is MagickException or InvalidOperationException)
        {
            throw new DailyPostRefusal($"The plan's robot ({mascotId}) could not be prepared: {ex.Message}", ex);
        }
    }

    /// <summary>Draws a post's graphic and stages it on the media server for no run; answers its id there, or refuses naming why.</summary>
    public async Task<(Guid MediaId, double HeroShare)> StageAsync(
        Guid workspaceId, DailyPostWords words, DailyPostArt art, DateOnly day, CancellationToken ct, string? variant = null)
    {
        var place = DailyPostWriter.PlaceWords(words.Place);
        var image = Draw(words, art);
        if (!image.IsSuccess) throw new DailyPostRefusal($"The {place} graphic could not be drawn: {image.Error}");

        var size = SizeOf(words.Place);
        var staged = await drawn.StageAsync(
            workspaceId, null, MediaFileKinds.Image, RunGraphics.ContentType,
            $"{day:yyyy-MM-dd} {RunGraphics.FileNameStem(words.Headline)} {words.Place}{(variant is null ? "" : $" {variant}")} {size.Name}.jpg",
            image.Value!.Jpeg, $"The {place} graphic for {day:yyyy-MM-dd}", ct).ConfigureAwait(false);
        if (!staged.IsSuccess) throw new DailyPostRefusal(staged.Error!);
        return (staged.Value, image.Value.HeroShare);
    }

    public Task AbandonAsync(Guid workspaceId, Guid mediaId) => drawn.AbandonAsync(workspaceId, mediaId, CancellationToken.None);
}

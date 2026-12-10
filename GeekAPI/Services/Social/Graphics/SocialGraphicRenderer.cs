using GeekAPI.Services.ContentCreator;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using QuestPDF.Drawing.Exceptions;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;

namespace GeekAPI.Services.Social.Graphics;

/// <summary>What a graphic is made of. The words are kept; the drawing never is.</summary>
public sealed record SocialGraphicContent
{
    /// <summary>The white words of the headline.</summary>
    public string Headline { get; init; } = string.Empty;

    /// <summary>The orange words under them.</summary>
    public string? OrangeWords { get; init; }

    /// <summary>The copy under the picture.</summary>
    public string? Line { get; init; }

    /// <summary>One of <see cref="SocialGraphicRenderer.Shapes"/>.</summary>
    public string Shape { get; init; } = SocialGraphicRenderer.NoShape;

    public string? ShapeWords { get; init; }

    /// <summary>The target as it is printed, at the foot.</summary>
    public string? Target { get; init; }

    /// <summary>The site's address as plain text, printed under the target in white (a daily post's geekatyourspot.com); null for none.</summary>
    public string? Address { get; init; }

    /// <summary>
    /// Whether the copy and the address are set in Figtree, the house's body face (the style guide: Sora carries every heading, Figtree
    /// everything else). The daily posts set it; every other graphic keeps Sora, as it has always been drawn.
    /// </summary>
    public bool FigtreeBody { get; init; }
}

/// <summary>
/// A size a graphic is drawn at, in pixels (Geek-Social-v2 plans/screens.md, Stage 2 item 3, drawing 1's sizes): 1080 by 1080 for
/// LinkedIn, Facebook, Instagram and Meta ads, 1080 by 1920 for Meta ads, and 1200 by 628 and 1200 by 1200 for Google ads.
/// </summary>
public sealed record SocialGraphicSize(int Width, int Height)
{
    public static readonly SocialGraphicSize Square = new(1080, 1080);
    public static readonly SocialGraphicSize Tall = new(1080, 1920);
    public static readonly SocialGraphicSize GoogleLandscape = new(1200, 628);
    public static readonly SocialGraphicSize GoogleSquare = new(1200, 1200);

    public static readonly IReadOnlyList<SocialGraphicSize> All = [Square, Tall, GoogleLandscape, GoogleSquare];

    /// <summary>A size much wider than it is tall, laid out with the words beside the picture rather than above and below it.</summary>
    public bool Wide => Width * 10 > Height * 14;

    /// <summary>A size much taller than it is wide, whose picture takes the whole width with the shape set over its corner.</summary>
    public bool Upright => Height * 10 > Width * 14;

    /// <summary>The size as the planner names it, such as 1080x1920.</summary>
    public string Name => $"{Width}x{Height}";

    /// <summary>The sizes a place takes a graphic at; a place that takes none has none.</summary>
    public static IReadOnlyList<SocialGraphicSize> For(string place) => place switch
    {
        PostPlatforms.LinkedIn or PostPlatforms.Facebook or PostPlatforms.Instagram => [Square],
        PostPlatforms.MetaAds => [Square, Tall],
        PostPlatforms.GoogleAds => [GoogleLandscape, GoogleSquare],
        _ => [],
    };
}

/// <summary>
/// The mark at the head of a graphic, the logo always: the workspace's chosen logo (Media Library settings), drawn as SVG, or as a
/// picture (PNG, JPEG or WebP; an AVIF is turned into PNG first).
/// </summary>
public sealed record SocialGraphicMark
{
    public string? Svg { get; private init; }
    public byte[]? Picture { get; private init; }

    public static SocialGraphicMark OfSvg(string svg) =>
        string.IsNullOrWhiteSpace(svg) ? throw new ArgumentException("A mark's SVG is required.", nameof(svg)) : new() { Svg = svg };

    public static SocialGraphicMark OfPicture(byte[] picture) =>
        picture is null || picture.Length == 0 ? throw new ArgumentException("A mark's picture is required.", nameof(picture)) : new() { Picture = picture };
}

/// <summary>
/// Draws a social graphic: the mark, a headline with its orange words, a shape with words on it beside a picture, the copy,
/// and the target. At each of <see cref="SocialGraphicSize.All"/>, as a JPEG, which every network takes. The same faces and navy as
/// Content Creator's PDF.
/// </summary>
/// <remarks>
/// Nothing is stored and nothing is fetched: it is given a picture's bytes and answers the drawing's. Words that do not fit
/// at the smallest size are refused and named; a word is never cut and a character that cannot be drawn is never dropped. Each size
/// refuses for itself: words that fit the square may not fit the wide one, and <see cref="Refusal(SocialGraphicContent, IReadOnlyList{SocialGraphicSize})"/>
/// lays them out at every size a graphic will be drawn at before anything is drawn.
/// </remarks>
public static class SocialGraphicRenderer
{
    public const int Size = 1080;
    public const string NoShape = "none";
    public const string CheckMark = "check-mark";

    /// <summary>The shapes words can be put on, by the name each is kept under.</summary>
    public static readonly IReadOnlyList<string> Shapes = ["starburst", "ribbon", "badge", "speech-bubble", "arrow", "check-mark", NoShape];

    /// <summary>Where on its shape the words go, as shares of it: left, top, right and bottom.</summary>
    private static readonly IReadOnlyDictionary<string, (float Left, float Top, float Right, float Bottom)> WordsOn =
        new Dictionary<string, (float, float, float, float)>(StringComparer.Ordinal)
        {
            ["starburst"] = (.2f, .22f, .2f, .22f),
            ["ribbon"] = (.06f, .33f, .18f, .33f),
            ["badge"] = (.2f, .12f, .2f, .32f),
            ["speech-bubble"] = (.08f, .16f, .08f, .28f),
            ["arrow"] = (.04f, .32f, .2f, .32f),
        };

    private const string White = "#FFFFFF";

    /// <summary>The sizes a 1080 graphic's words are tried at, largest first: its headline's, and its copy's. Other sizes scale them.</summary>
    private static readonly (float Headline, float Line)[] Steps =
        [(104, 36), (96, 36), (88, 34), (80, 34), (72, 32), (64, 30), (56, 28), (48, 28)];

    /// <summary>The shapes in the order graphics take turns through them (Jeff, 4 Dec 2026: "I want to alternate through the above violators").</summary>
    public static IReadOnlyList<string> Violators { get; } = Shapes.Where(shape => shape != NoShape).ToList();

    /// <summary>Whether a shape carries words: every violator but the check mark.</summary>
    public static bool CarriesWords(string shape) => WordsOn.ContainsKey(shape);

    /// <summary>
    /// The violator after <paramref name="last"/> in <see cref="Violators"/>' order, round again after the last; the first of them
    /// (the starburst) when there was none before.
    /// </summary>
    public static string ViolatorAfter(string? last)
    {
        var at = last is null ? -1 : Violators.ToList().IndexOf(last);
        return Violators[(at + 1) % Violators.Count];
    }

    private static readonly IReadOnlyDictionary<string, string> Drawings =
        Shapes.Where(shape => shape != NoShape).ToDictionary(shape => shape, Asset, StringComparer.Ordinal);

    /// <summary>The graphic as a 1080 by 1080 JPEG, or why it cannot be drawn.</summary>
    /// <param name="picture">The picture's bytes, or null for none.</param>
    /// <param name="logo">The logo as SVG, or null for none.</param>
    public static Result<byte[]> Render(SocialGraphicContent content, byte[]? picture, string? logo) =>
        Render(content, picture, logo is null ? null : SocialGraphicMark.OfSvg(logo), SocialGraphicSize.Square);

    /// <summary>The graphic as a JPEG of <paramref name="size"/>, or why it cannot be drawn at that size.</summary>
    /// <param name="picture">The picture's bytes (JPEG, PNG or WebP), or null for none.</param>
    /// <param name="mark">The mark at its head, or null for none.</param>
    public static Result<byte[]> Render(SocialGraphicContent content, byte[]? picture, SocialGraphicMark? mark, SocialGraphicSize size) =>
        Render(content, picture, mark, size, Jpeg);

    /// <summary>The graphic as a <paramref name="format"/> (<c>jpeg</c> or <c>png</c>) of <paramref name="size"/>, or why it cannot be drawn.</summary>
    public static Result<byte[]> Render(SocialGraphicContent content, byte[]? picture, SocialGraphicMark? mark, SocialGraphicSize size, string format)
    {
        ArgumentNullException.ThrowIfNull(size);
        var settings = format switch
        {
            Jpeg => Drawn,
            Png => DrawnPng,
            _ => throw new ArgumentException($"\"{format}\" is not a format a graphic is drawn in.", nameof(format)),
        };
        if (Refusal(content) is { } refusal) return Result<byte[]>.Failure(refusal, SocialFailureCodes.InvalidRequest);

        foreach (var (headline, line) in Steps)
        {
            if (OnOnePage(content, picture, mark, size, headline, line, settings) is { } drawn) return Result<byte[]>.Success(drawn);
        }

        return Result<byte[]>.Failure(DoNotFit(size), SocialFailureCodes.InvalidRequest);
    }

    /// <summary>
    /// Why this content cannot be drawn at every one of <paramref name="sizes"/>, before any picture exists; null when it can be. The
    /// words are laid out as they will be drawn, with room kept for a square picture and for the mark, so words this passes are words
    /// <see cref="Render(SocialGraphicContent, byte[], SocialGraphicMark, SocialGraphicSize)"/> draws.
    /// </summary>
    public static string? Refusal(SocialGraphicContent content, IReadOnlyList<SocialGraphicSize> sizes)
    {
        ArgumentNullException.ThrowIfNull(sizes);
        if (Refusal(content) is { } refusal) return refusal;
        foreach (var size in sizes)
        {
            if (!Steps.Any(step => OnOnePage(content, StandInPicture.Value, StandInMark, size, step.Headline, step.Line, Measured) is not null))
                return DoNotFit(size);
        }

        return null;
    }

    private static string DoNotFit(SocialGraphicSize size) => $"The words do not fit on the {size.Width} by {size.Height} graphic. Use fewer.";

    /// <summary>Why this content cannot be a graphic, before anything is drawn; null when it can be.</summary>
    public static string? Refusal(SocialGraphicContent content)
    {
        if (string.IsNullOrWhiteSpace(content.Headline)) return "A graphic needs a headline.";
        if (!Shapes.Contains(content.Shape)) return $"\"{content.Shape}\" is not one of the shapes: {string.Join(", ", Shapes)}.";
        if (!string.IsNullOrWhiteSpace(content.ShapeWords) && !WordsOn.ContainsKey(content.Shape))
            return content.Shape == NoShape ? "There is no shape for the words on it. Choose one or clear the words." : "A check mark carries no words. Clear them or choose another shape.";

        var notHeld = new[] { content.Headline, content.OrangeWords, content.Line, content.ShapeWords, content.Target, content.Address }
            .SelectMany(GccLinkedInDocumentPdfRenderer.NotHeldIn).Distinct().ToList();
        return notHeld.Count == 0 ? null : $"The graphic's lettering has no {string.Join(" ", notHeld)}. Take it out of the words.";
    }

    /// <summary>How a graphic is put to pixels: at full size to be kept, or at a sliver of it only to see whether it fits one page.</summary>
    private static readonly ImageGenerationSettings Drawn = new()
    {
        ImageFormat = ImageFormat.Jpeg, RasterDpi = 72, ImageCompressionQuality = ImageCompressionQuality.VeryHigh,
    };

    private static readonly ImageGenerationSettings DrawnPng = new() { ImageFormat = ImageFormat.Png, RasterDpi = 72 };

    /// <summary>The formats a graphic is drawn in, as an account's rule names them.</summary>
    public const string Jpeg = "jpeg";
    public const string Png = "png";

    private static readonly ImageGenerationSettings Measured = new()
    {
        ImageFormat = ImageFormat.Jpeg, RasterDpi = 6, ImageCompressionQuality = ImageCompressionQuality.Low,
    };

    /// <summary>A square picture's stand-in, for laying words out before the picture is made: a small navy square, drawn once.</summary>
    private static readonly Lazy<byte[]> StandInPicture = new(() =>
        Document.Create(document => document.Page(page =>
            {
                page.Size(8, 8);
                page.PageColor(GccLinkedInDocumentPdfRenderer.Navy);
                page.Content();
            }))
            .GenerateImages(new ImageGenerationSettings { ImageFormat = ImageFormat.Jpeg, RasterDpi = 72 })
            .Single());

    /// <summary>A mark's stand-in, keeping the mark's height, for laying words out before a project's mark is made.</summary>
    private static readonly SocialGraphicMark StandInMark =
        SocialGraphicMark.OfSvg("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"300\" height=\"92\" viewBox=\"0 0 300 92\"><rect width=\"300\" height=\"92\" fill=\"#FFFFFF\"/></svg>");

    private static byte[]? OnOnePage(
        SocialGraphicContent content, byte[]? picture, SocialGraphicMark? mark, SocialGraphicSize size, float headline, float line, ImageGenerationSettings settings)
    {
        try
        {
            var pages = Document.Create(document => Page(document, content, picture, mark, size, headline, line))
                .GenerateImages(settings)
                .ToList();
            return pages.Count == 1 ? pages[0] : null;
        }
        catch (DocumentLayoutException)
        {
            // Something cannot be placed at this size at all: it does not fit.
            return null;
        }
    }

    private static void Page(
        IDocumentContainer document, SocialGraphicContent content, byte[]? picture, SocialGraphicMark? mark, SocialGraphicSize size, float headline, float line)
    {
        if (size.Wide) WidePage(document, content, picture, mark, size, headline, line);
        else UprightPage(document, content, picture, mark, size, headline, line);
    }

    /// <summary>
    /// A square or tall graphic: the mark and the headline at the head, the shape beside the picture in the middle, the copy and the
    /// target at the foot. A 1080 by 1080 graphic is the house's own; a larger one scales it by its width. A tall one gives the middle the
    /// height it gains: the picture takes the whole width and the shape is set over its corner.
    /// </summary>
    private static void UprightPage(
        IDocumentContainer document, SocialGraphicContent content, byte[]? picture, SocialGraphicMark? mark, SocialGraphicSize size, float headline, float line)
    {
        var (titleFace, textFace) = GccLinkedInDocumentPdfRenderer.Faces;
        var scale = size.Width / (float)Size;
        document.Page(page =>
        {
            page.Size(size.Width, size.Height);
            page.MarginHorizontal(72 * scale);
            page.MarginVertical(64 * scale);
            page.PageColor(GccLinkedInDocumentPdfRenderer.Navy);
            page.DefaultTextStyle(style => style.FontFamily(textFace, titleFace).FontColor(White));

            page.Header().Column(column =>
            {
                column.Spacing(28 * scale);
                if (mark is not null) Mark(column.Item().AlignCenter().Height(92 * scale), mark);
                column.Item().AlignCenter().Text(text =>
                {
                    text.AlignCenter();
                    text.DefaultTextStyle(style => style.FontFamily(titleFace, textFace).FontSize(headline * scale).LineHeight(1.1f));
                    text.Line(Words(content.Headline));
                    if (!string.IsNullOrWhiteSpace(content.OrangeWords)) text.Span(Words(content.OrangeWords)).FontColor(GccLinkedInDocumentPdfRenderer.Orange);
                });
            });

            // At least this much is left for the shape and the picture; words that would leave less are set smaller.
            if (picture is not null || content.Shape != NoShape)
            {
                var middle = page.Content().MinHeight(340 * scale + (size.Height - size.Width) / 2f).PaddingVertical(26 * scale);
                if (size.Upright && picture is not null)
                {
                    middle.Layers(layers =>
                    {
                        layers.PrimaryLayer().AlignMiddle().AlignCenter().CornerRadius(22 * scale).Image(picture).FitArea();
                        if (content.Shape != NoShape)
                            layers.Layer().AlignTop().AlignLeft().Width(size.Width * 0.4f).Element(item => Shape(item, content, alone: false, scale * 0.8f));
                    });
                }
                else
                {
                    middle.Row(row =>
                    {
                        row.Spacing(48 * scale);
                        if (content.Shape != NoShape) row.RelativeItem().AlignMiddle().Element(item => Shape(item, content, picture is null, scale));
                        if (picture is not null) row.RelativeItem().AlignMiddle().AlignCenter().CornerRadius(22 * scale).Image(picture).FitArea();
                    });
                }
            }

            page.Footer().Column(column =>
            {
                column.Spacing(26 * scale);
                if (!string.IsNullOrWhiteSpace(content.Line))
                    column.Item().AlignCenter().Text(Words(content.Line)).FontFamily(BodyFaces(content)).FontSize(line * scale).LineHeight(1.3f).AlignCenter();
                if (!string.IsNullOrWhiteSpace(content.Target))
                    column.Item().AlignCenter().Text(Words(content.Target)).FontFamily(titleFace, textFace).FontSize(30 * scale).FontColor(GccLinkedInDocumentPdfRenderer.Orange).AlignCenter();
                if (!string.IsNullOrWhiteSpace(content.Address))
                    column.Item().AlignCenter().Text(Words(content.Address)).FontFamily(BodyFaces(content)).FontSize(26 * scale).AlignCenter();
            });
        });
    }

    /// <summary>
    /// A wide graphic (Google's 1200 by 628): the words down the left, the mark above them and the target under them, and the picture on
    /// the right with the shape set over its corner, as a violator breaks into a layout. Everything is set at the share of the house's
    /// sizes that its height is of 1080.
    /// </summary>
    private static void WidePage(
        IDocumentContainer document, SocialGraphicContent content, byte[]? picture, SocialGraphicMark? mark, SocialGraphicSize size, float headline, float line)
    {
        var (titleFace, textFace) = GccLinkedInDocumentPdfRenderer.Faces;
        var scale = size.Height / (float)Size;
        var margin = 64 * scale;
        var inner = size.Height - 2 * margin;
        document.Page(page =>
        {
            page.Size(size.Width, size.Height);
            page.Margin(margin);
            page.PageColor(GccLinkedInDocumentPdfRenderer.Navy);
            page.DefaultTextStyle(style => style.FontFamily(textFace, titleFace).FontColor(White));

            page.Content().Row(row =>
            {
                row.Spacing(48 * scale);
                row.RelativeItem(5).AlignMiddle().Column(column =>
                {
                    column.Spacing(22 * scale);
                    if (mark is not null) Mark(column.Item().AlignLeft().Height(92 * scale), mark);
                    column.Item().Text(text =>
                    {
                        text.DefaultTextStyle(style => style.FontFamily(titleFace, textFace).FontSize(headline * scale).LineHeight(1.1f));
                        text.Line(Words(content.Headline));
                        if (!string.IsNullOrWhiteSpace(content.OrangeWords)) text.Span(Words(content.OrangeWords)).FontColor(GccLinkedInDocumentPdfRenderer.Orange);
                    });
                    if (!string.IsNullOrWhiteSpace(content.Line))
                        column.Item().Text(Words(content.Line)).FontFamily(BodyFaces(content)).FontSize(line * scale).LineHeight(1.3f);
                    if (!string.IsNullOrWhiteSpace(content.Target))
                        column.Item().Text(Words(content.Target)).FontFamily(titleFace, textFace).FontSize(30 * scale).FontColor(GccLinkedInDocumentPdfRenderer.Orange);
                    if (!string.IsNullOrWhiteSpace(content.Address))
                        column.Item().Text(Words(content.Address)).FontFamily(BodyFaces(content)).FontSize(26 * scale);
                });

                if (picture is null && content.Shape == NoShape) return;
                row.RelativeItem(4).Height(inner).Layers(layers =>
                {
                    if (picture is not null) layers.PrimaryLayer().AlignMiddle().AlignCenter().CornerRadius(22 * scale).Image(picture).FitArea();
                    else layers.PrimaryLayer().AlignMiddle().AlignCenter().Element(item => Shape(item, content, alone: true, scale));
                    if (picture is not null && content.Shape != NoShape)
                        layers.Layer().AlignTop().AlignLeft().Width(inner * 0.46f).Element(item => Shape(item, content, alone: false, scale * 0.5f));
                });
            });
        });
    }

    internal static void Mark(IContainer box, SocialGraphicMark mark)
    {
        if (mark.Svg is { } svg) box.Svg(svg).FitHeight();
        else box.Image(mark.Picture!).FitHeight();
    }

    private static void Shape(IContainer item, SocialGraphicContent content, bool alone, float scale)
    {
        var (titleFace, textFace) = GccLinkedInDocumentPdfRenderer.Faces;
        var width = (alone ? 460 : 440) * scale;
        item.AlignCenter().MaxWidth(width).AspectRatio(1, AspectRatioOption.FitArea).Layers(layers =>
        {
            layers.PrimaryLayer().Svg(Drawings[content.Shape]).FitArea();
            if (string.IsNullOrWhiteSpace(content.ShapeWords) || !WordsOn.TryGetValue(content.Shape, out var at)) return;

            // The words are set in a box of the shape's full size and scaled with it, so a shape drawn smaller than its full size (a short
            // graphic leaves it less room) keeps its words in proportion rather than squeezing them into what its margins leave. Their
            // size is capped so the longest word fits one line of the box: a word is never broken across lines.
            var words = Words(content.ShapeWords).ToUpperInvariant();
            var boxWidth = width * (1 - at.Left - at.Right);
            var boxHeight = width * (1 - at.Top - at.Bottom);
            var size = Math.Min(46 * scale, boxWidth * 0.96f / LongestWordEms(words));
            layers.Layer().Column(column =>
            {
                column.Item().AspectRatio(1 / at.Top, AspectRatioOption.FitWidth);
                column.Item().AspectRatio(1 / (1 - at.Top - at.Bottom), AspectRatioOption.FitWidth).Row(row =>
                {
                    row.RelativeItem(at.Left);
                    row.RelativeItem(1 - at.Left - at.Right).AlignMiddle().AlignCenter().ScaleToFit()
                        .Width(boxWidth).Height(boxHeight).AlignMiddle().AlignCenter().ScaleToFit()
                        .Text(words)
                        .FontFamily(titleFace, textFace).FontSize(size).LineHeight(1.08f).FontColor(GccLinkedInDocumentPdfRenderer.Navy).AlignCenter();
                    row.RelativeItem(at.Right);
                });
            });
        });
    }

    /// <summary>The widest word of <paramref name="words"/>, in ems of Sora Bold, the face a shape's words are set in.</summary>
    internal static float LongestWordEms(string words) =>
        Math.Max(0.5f, words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(TextEms).DefaultIfEmpty(0.5f).Max());

    /// <summary>The width of <paramref name="text"/> as one line, spaces and all, in ems of Sora Bold (a headline's face too).</summary>
    internal static float TextEms(string text)
    {
        var (cmap, metrics, unitsPerEm) = ShapeFace.Value;
        return text.Sum(c => cmap.TryGetGlyphIndex(c, out var glyph) && glyph != 0
            ? metrics.GetAdvanceWidth(glyph) / (float)unitsPerEm
            : 0.75f);
    }

    private static readonly Lazy<(UglyToad.PdfPig.Fonts.TrueType.Tables.CMapTable Cmap, UglyToad.PdfPig.Fonts.TrueType.Tables.HorizontalMetricsTable Metrics, int UnitsPerEm)> ShapeFace = new(() =>
    {
        var font = UglyToad.PdfPig.Fonts.TrueType.Parser.TrueTypeFontParser.Parse(
            new UglyToad.PdfPig.Fonts.TrueType.TrueTypeDataBytes(Bytes("GeekAPI.Assets.Fonts.Sora-Bold.ttf")));
        return (font.TableRegister.CMapTable ?? throw new InvalidOperationException("Sora Bold lists no characters."),
            font.TableRegister.HorizontalMetricsTable ?? throw new InvalidOperationException("Sora Bold has no widths."),
            font.TableRegister.HeaderTable.UnitsPerEm);
    });

    /// <summary>The faces a graphic's copy and address are set in: Figtree first when the content asks for it, Sora as before otherwise.</summary>
    private static string[] BodyFaces(SocialGraphicContent content)
    {
        var (titleFace, textFace) = GccLinkedInDocumentPdfRenderer.Faces;
        return content.FigtreeBody ? [Figtree.Value, textFace, titleFace] : [textFace, titleFace];
    }

    /// <summary>
    /// Figtree Regular (Assets/Fonts), registered once under its own name after Sora (whose renderer turns the machine's fonts off), so
    /// only the faces inside GeekAPI are ever drawn with.
    /// </summary>
    private static readonly Lazy<string> Figtree = new(() =>
    {
        _ = GccLinkedInDocumentPdfRenderer.Faces;
        const string face = "Geek Figtree";
        using var stream = typeof(SocialGraphicRenderer).Assembly.GetManifestResourceStream("GeekAPI.Assets.Fonts.Figtree-Regular.ttf")
            ?? throw new InvalidOperationException("GeekAPI.Assets.Fonts.Figtree-Regular.ttf is not inside GeekAPI. A daily post's copy cannot be set without it.");
        QuestPDF.Drawing.FontManager.RegisterFontWithCustomName(face, stream);
        return face;
    });

    /// <summary>The Robot (geekatyourspot public/images/robot-cartoon.jpg), as the Image Generator is given it for every graphic's picture.</summary>
    public static byte[] Robot { get; } = Bytes("GeekAPI.Assets.Graphics.robot-cartoon.jpg");

    internal static string Words(string? text) => GccLinkedInDocumentPdfRenderer.Drawn(text?.Trim());

    /// <summary>A shape's drawing, as SVG, for a layout of its own (the daily posts' starburst).</summary>
    internal static string ShapeSvg(string shape) => Drawings[shape];

    /// <summary>The registered name of Figtree, the house's body face.</summary>
    internal static string FigtreeFace => Figtree.Value;

    private static byte[] Bytes(string resource)
    {
        using var stream = typeof(SocialGraphicRenderer).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"{resource} is not inside GeekAPI. A graphic's picture cannot be made without it.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static string Asset(string name)
    {
        var resource = $"GeekAPI.Assets.Graphics.{name}.svg";
        using var stream = typeof(SocialGraphicRenderer).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"{resource} is not inside GeekAPI. A graphic cannot be drawn without it.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

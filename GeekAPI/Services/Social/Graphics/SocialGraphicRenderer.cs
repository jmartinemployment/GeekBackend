using GeekAPI.Services.ContentCreator;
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
}

/// <summary>
/// Draws a social graphic: the logo, a headline with its orange words, a shape with words on it beside a picture, the copy,
/// and the target. 1080 by 1080, as a JPEG, which every network takes. The same faces and navy as Content Creator's PDF.
/// </summary>
/// <remarks>
/// Nothing is stored and nothing is fetched: it is given a picture's bytes and answers the drawing's. Words that do not fit
/// at the smallest size are refused and named; a word is never cut and a character that cannot be drawn is never dropped.
/// </remarks>
public static class SocialGraphicRenderer
{
    public const int Size = 1080;
    public const string NoShape = "none";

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

    /// <summary>The sizes a graphic is tried at, largest first: its headline's, and its copy's.</summary>
    private static readonly (float Headline, float Line)[] Steps =
        [(104, 36), (96, 36), (88, 34), (80, 34), (72, 32), (64, 30), (56, 28), (48, 28)];

    private static readonly IReadOnlyDictionary<string, string> Drawings =
        Shapes.Where(shape => shape != NoShape).ToDictionary(shape => shape, Asset, StringComparer.Ordinal);

    /// <summary>The logo of the site a project is for, as SVG; null for a site that has none here.</summary>
    public static string? LogoOf(string? siteUrl)
    {
        if (!Uri.TryCreate(siteUrl, UriKind.Absolute, out var site)) return null;
        var host = site.Host.StartsWith("www.", StringComparison.Ordinal) ? site.Host[4..] : site.Host;
        return host == "geekatyourspot.com" ? Asset("geekatyourspot-white") : null;
    }

    /// <summary>The graphic as a JPEG, or why it cannot be drawn.</summary>
    /// <param name="picture">The picture's bytes, or null for none.</param>
    /// <param name="logo">The logo as SVG, or null for none.</param>
    public static Result<byte[]> Render(SocialGraphicContent content, byte[]? picture, string? logo)
    {
        if (Refusal(content) is { } refusal) return Result<byte[]>.Failure(refusal, SocialFailureCodes.InvalidRequest);

        foreach (var (headline, line) in Steps)
        {
            if (OnOnePage(content, picture, logo, headline, line) is { } drawn) return Result<byte[]>.Success(drawn);
        }

        return Result<byte[]>.Failure("The words do not fit on the graphic. Use fewer.", SocialFailureCodes.InvalidRequest);
    }

    /// <summary>Why this content cannot be a graphic, before anything is drawn; null when it can be.</summary>
    public static string? Refusal(SocialGraphicContent content)
    {
        if (string.IsNullOrWhiteSpace(content.Headline)) return "A graphic needs a headline.";
        if (!Shapes.Contains(content.Shape)) return $"\"{content.Shape}\" is not one of the shapes: {string.Join(", ", Shapes)}.";
        if (!string.IsNullOrWhiteSpace(content.ShapeWords) && !WordsOn.ContainsKey(content.Shape))
            return content.Shape == NoShape ? "There is no shape for the words on it. Choose one or clear the words." : "A check mark carries no words. Clear them or choose another shape.";

        var notHeld = new[] { content.Headline, content.OrangeWords, content.Line, content.ShapeWords, content.Target }
            .SelectMany(GccLinkedInDocumentPdfRenderer.NotHeldIn).Distinct().ToList();
        return notHeld.Count == 0 ? null : $"The graphic's lettering has no {string.Join(" ", notHeld)}. Take it out of the words.";
    }

    private static byte[]? OnOnePage(SocialGraphicContent content, byte[]? picture, string? logo, float headline, float line)
    {
        try
        {
            var pages = Document.Create(document => Page(document, content, picture, logo, headline, line))
                .GenerateImages(new ImageGenerationSettings
                {
                    ImageFormat = ImageFormat.Jpeg, RasterDpi = 72, ImageCompressionQuality = ImageCompressionQuality.VeryHigh,
                })
                .ToList();
            return pages.Count == 1 ? pages[0] : null;
        }
        catch (DocumentLayoutException)
        {
            // Something cannot be placed at this size at all: it does not fit.
            return null;
        }
    }

    private static void Page(IDocumentContainer document, SocialGraphicContent content, byte[]? picture, string? logo, float headline, float line)
    {
        var (titleFace, textFace) = GccLinkedInDocumentPdfRenderer.Faces;
        document.Page(page =>
        {
            page.Size(Size, Size);
            page.MarginHorizontal(72);
            page.MarginVertical(64);
            page.PageColor(GccLinkedInDocumentPdfRenderer.Navy);
            page.DefaultTextStyle(style => style.FontFamily(textFace, titleFace).FontColor(White));

            page.Header().Column(column =>
            {
                column.Spacing(28);
                if (logo is not null) column.Item().AlignCenter().Height(92).Svg(logo).FitHeight();
                column.Item().AlignCenter().Text(text =>
                {
                    text.AlignCenter();
                    text.DefaultTextStyle(style => style.FontFamily(titleFace, textFace).FontSize(headline).LineHeight(1.1f));
                    text.Line(Words(content.Headline));
                    if (!string.IsNullOrWhiteSpace(content.OrangeWords)) text.Span(Words(content.OrangeWords)).FontColor(GccLinkedInDocumentPdfRenderer.Orange);
                });
            });

            // At least this much is left for the shape and the picture; words that would leave less are set smaller.
            if (picture is not null || content.Shape != NoShape)
            {
                page.Content().MinHeight(340).PaddingVertical(26).Row(row =>
                {
                    row.Spacing(48);
                    if (content.Shape != NoShape) row.RelativeItem().AlignMiddle().Element(item => Shape(item, content, picture is null));
                    if (picture is not null)
                    {
                        var place = row.RelativeItem().AlignMiddle();
                        (content.Shape == NoShape ? place.AlignCenter() : place.AlignCenter()).CornerRadius(22).Image(picture).FitArea();
                    }
                });
            }

            page.Footer().Column(column =>
            {
                column.Spacing(26);
                if (!string.IsNullOrWhiteSpace(content.Line))
                    column.Item().AlignCenter().Text(Words(content.Line)).FontSize(line).LineHeight(1.3f).AlignCenter();
                if (!string.IsNullOrWhiteSpace(content.Target))
                    column.Item().AlignCenter().Text(Words(content.Target)).FontFamily(titleFace, textFace).FontSize(30).FontColor(GccLinkedInDocumentPdfRenderer.Orange).AlignCenter();
            });
        });
    }

    private static void Shape(IContainer item, SocialGraphicContent content, bool alone)
    {
        var (titleFace, textFace) = GccLinkedInDocumentPdfRenderer.Faces;
        item.AlignCenter().MaxWidth(alone ? 460 : 440).AspectRatio(1, AspectRatioOption.FitArea).Layers(layers =>
        {
            layers.PrimaryLayer().Svg(Drawings[content.Shape]).FitArea();
            if (string.IsNullOrWhiteSpace(content.ShapeWords) || !WordsOn.TryGetValue(content.Shape, out var at)) return;
            layers.Layer().Column(column => column.Item().Extend().Element(area => area
                .PaddingLeft(440 * at.Left).PaddingRight(440 * at.Right).PaddingTop(440 * at.Top).PaddingBottom(440 * at.Bottom)
                .AlignMiddle().AlignCenter().ScaleToFit()
                .Text(Words(content.ShapeWords).ToUpperInvariant())
                .FontFamily(titleFace, textFace).FontSize(46).LineHeight(1.08f).FontColor(GccLinkedInDocumentPdfRenderer.Navy).AlignCenter()));
        });
    }

    private static string Words(string? text) => GccLinkedInDocumentPdfRenderer.Drawn(text?.Trim());

    private static string Asset(string name)
    {
        var resource = $"GeekAPI.Assets.Graphics.{name}.svg";
        using var stream = typeof(SocialGraphicRenderer).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"{resource} is not inside GeekAPI. A graphic cannot be drawn without it.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

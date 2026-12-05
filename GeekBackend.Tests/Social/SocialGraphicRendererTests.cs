using GeekAPI.Services.Social.Graphics;
using GeekApplication.Models.Social;
using Xunit;

namespace GeekBackend.Tests.Social;

/// <summary>A graphic is one JPEG of 1080 by 1080 with every word on it, or a refusal that says why.</summary>
public sealed class SocialGraphicRendererTests
{
    private static readonly SocialGraphicContent Payroll = new()
    {
        Headline = "Payroll on", OrangeWords = "Autopilot", Shape = "starburst", ShapeWords = "Put AI to work for your business",
        Line = "Rippling automates payroll tax calculations and worker classification, reducing compliance risks for South Florida small businesses.",
        Target = "Rippling · geekatyourspot.com",
    };

    private static string? Logo => SocialGraphicRenderer.LogoOf("https://geekatyourspot.com/");

    [Fact]
    public void Every_shape_is_drawn_at_1080_by_1080_as_a_jpeg()
    {
        foreach (var shape in SocialGraphicRenderer.Shapes)
        {
            var drawn = SocialGraphicRenderer.Render(Payroll with { Shape = shape, ShapeWords = shape is "check-mark" or "none" ? null : Payroll.ShapeWords }, null, Logo);

            Assert.True(drawn.IsSuccess, $"{shape}: {drawn.Error}");
            Assert.Equal((1080, 1080), SizeOfJpeg(drawn.Value!));
            Keep(shape, drawn.Value!);
        }
    }

    [Fact]
    public void A_picture_and_the_logo_change_what_is_drawn()
    {
        var picture = Environment.GetEnvironmentVariable("GRAPHIC_PICTURE") is { } path ? File.ReadAllBytes(path) : SmallJpeg();

        var with = SocialGraphicRenderer.Render(Payroll, picture, Logo);
        var without = SocialGraphicRenderer.Render(Payroll, null, null);

        Assert.True(with.IsSuccess, with.Error);
        Assert.Equal((1080, 1080), SizeOfJpeg(with.Value!));
        Assert.NotEqual(without.Value, with.Value);
        Keep("with-picture", with.Value!);
        Keep("no-shape", SocialGraphicRenderer.Render(Payroll with { Shape = "none", ShapeWords = null }, picture, Logo).Value!);
        Keep("long", SocialGraphicRenderer.Render(Payroll with { Headline = "Payroll tax done by hand costs", OrangeWords = "South Florida owners their weekends" }, picture, Logo).Value!);
    }

    [Fact]
    public void Words_that_do_not_fit_are_refused_and_never_cut()
    {
        var refused = SocialGraphicRenderer.Render(Payroll with { Headline = string.Join(' ', Enumerable.Repeat("compliance", 80)) }, null, Logo);

        Assert.Equal(SocialFailureCodes.InvalidRequest, refused.ErrorCode);
        Assert.Contains("do not fit", refused.Error);
    }

    [Theory]
    [InlineData("", "starburst", "x", "needs a headline")]
    [InlineData("Payroll", "hexagon", null, "not one of the shapes")]
    [InlineData("Payroll", "none", "words", "no shape for the words")]
    [InlineData("Payroll", "check-mark", "words", "carries no words")]
    [InlineData("Payroll \U0001F916", "none", null, "no \U0001F916")]
    public void What_cannot_be_a_graphic_says_why(string headline, string shape, string? words, string why)
    {
        var refused = SocialGraphicRenderer.Render(new SocialGraphicContent { Headline = headline, Shape = shape, ShapeWords = words }, null, null);

        Assert.Equal(SocialFailureCodes.InvalidRequest, refused.ErrorCode);
        Assert.Contains(why, refused.Error);
    }

    [Theory]
    [InlineData("https://geekatyourspot.com/blog", true)]
    [InlineData("https://www.geekatyourspot.com", true)]
    [InlineData("https://example.test", false)]
    [InlineData("https://geekatyourspot.com.example.test", false)]
    [InlineData(null, false)]
    public void Only_a_project_on_its_own_site_carries_the_logo(string? site, bool has) =>
        Assert.Equal(has, SocialGraphicRenderer.LogoOf(site) is not null);

    /// <summary>A 1 by 1 WebP, as the Image Generator answers a picture in WebP.</summary>
    internal static readonly byte[] WebpPicture = Convert.FromBase64String("UklGRiIAAABXRUJQVlA4IBYAAAAwAQCdASoBAAEADsD+JaQAA3AAAAAA");

    [Fact]
    public void Every_size_is_drawn_around_a_webp_picture_with_a_raster_mark()
    {
        var mark = SocialGraphicMark.OfPicture(WebpPicture);
        foreach (var size in SocialGraphicRenderer.Violators.SelectMany(shape => SocialGraphicSize.All.Select(size => (shape, size))))
        {
            var content = Payroll with { Shape = size.shape, ShapeWords = SocialGraphicRenderer.CarriesWords(size.shape) ? "Free audit" : null };
            var drawn = SocialGraphicRenderer.Render(content, WebpPicture, mark, size.size);

            Assert.True(drawn.IsSuccess, $"{size.shape} at {size.size.Name}: {drawn.Error}");
            Assert.Equal((size.size.Width, size.size.Height), SizeOfJpeg(drawn.Value!));
            Keep($"{size.shape}-{size.size.Name}", drawn.Value!);
        }

        // The house's logo as SVG still heads every size.
        foreach (var size in SocialGraphicSize.All)
            Assert.True(SocialGraphicRenderer.Render(Payroll, WebpPicture, SocialGraphicMark.OfSvg(Logo!), size).IsSuccess, size.Name);
    }

    [Fact]
    public void Words_are_measured_at_every_size_they_will_be_drawn_at_before_any_picture_exists()
    {
        Assert.Null(SocialGraphicRenderer.Refusal(Payroll, SocialGraphicSize.All));

        // Words that fit the tall size can be too many for a square one: that size refuses them, and names itself.
        var crowded = Payroll with { Line = string.Join(' ', Enumerable.Repeat("Rippling automates payroll tax calculations for small businesses.", 9)) };
        Assert.Null(SocialGraphicRenderer.Refusal(crowded, [SocialGraphicSize.Tall, SocialGraphicSize.GoogleLandscape]));
        Assert.Equal("The words do not fit on the 1200 by 1200 graphic. Use fewer.",
            SocialGraphicRenderer.Refusal(crowded, [SocialGraphicSize.Tall, SocialGraphicSize.GoogleSquare]));
        Assert.True(SocialGraphicRenderer.Render(crowded, WebpPicture, SocialGraphicMark.OfPicture(WebpPicture), SocialGraphicSize.Tall).IsSuccess);
        Assert.False(SocialGraphicRenderer.Render(crowded, WebpPicture, SocialGraphicMark.OfPicture(WebpPicture), SocialGraphicSize.GoogleSquare).IsSuccess);

        // A shape's rule is the same rule Render keeps.
        Assert.Equal("A check mark carries no words. Clear them or choose another shape.",
            SocialGraphicRenderer.Refusal(Payroll with { Shape = SocialGraphicRenderer.CheckMark }, SocialGraphicSize.All));
    }

    [Fact]
    public void The_violators_take_turns_in_the_shapes_order_and_leave_out_none()
    {
        Assert.Equal(["starburst", "ribbon", "badge", "speech-bubble", "arrow", "check-mark"], SocialGraphicRenderer.Violators);
        Assert.Equal("starburst", SocialGraphicRenderer.ViolatorAfter(null));
        Assert.Equal("ribbon", SocialGraphicRenderer.ViolatorAfter("starburst"));
        Assert.Equal("starburst", SocialGraphicRenderer.ViolatorAfter("check-mark"));
        Assert.False(SocialGraphicRenderer.CarriesWords("check-mark"));
        Assert.True(SocialGraphicRenderer.CarriesWords("arrow"));
    }

    [Fact]
    public void The_robot_is_inside_geekapi()
    {
        Assert.Equal(256_918, SocialGraphicRenderer.Robot.Length);
        Assert.Equal([0xFF, 0xD8], SocialGraphicRenderer.Robot[..2]);
    }

    /// <summary>The width and height a JPEG says it is.</summary>
    internal static (int Width, int Height) SizeOfJpeg(byte[] jpeg)
    {
        Assert.Equal([0xFF, 0xD8], jpeg[..2]);
        for (var i = 2; i < jpeg.Length - 8;)
        {
            var marker = jpeg[i + 1];
            if (marker is >= 0xC0 and <= 0xC3) return ((jpeg[i + 7] << 8) | jpeg[i + 8], (jpeg[i + 5] << 8) | jpeg[i + 6]);
            i += 2 + ((jpeg[i + 2] << 8) | jpeg[i + 3]);
        }

        throw new InvalidOperationException("The JPEG carries no size.");
    }

    /// <summary>A real picture: a graphic of one word.</summary>
    private static byte[] SmallJpeg() => SocialGraphicRenderer.Render(new SocialGraphicContent { Headline = "Robot" }, null, null).Value!;

    /// <summary>Keeps a drawing to look at, when a person asks for it.</summary>
    private static void Keep(string name, byte[] jpeg)
    {
        if (Environment.GetEnvironmentVariable("GRAPHIC_OUT") is { } folder) File.WriteAllBytes(Path.Combine(folder, $"{name}.jpg"), jpeg);
    }
}

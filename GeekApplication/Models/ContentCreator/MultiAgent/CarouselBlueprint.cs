using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekApplication.Models.Publishing;

namespace GeekApplication.Models.ContentCreator.MultiAgent;

public static class CarouselLayoutTypes
{
    public const string Cover = "cover";
    public const string StatCallout = "stat_callout";
    public const string Comparison = "comparison";
    public const string BulletList = "bullet_list";
    public const string Quote = "quote";
    public const string Cta = "cta";

    public static IReadOnlyList<string> All { get; } =
    [
        Cover,
        StatCallout,
        Comparison,
        BulletList,
        Quote,
        Cta,
    ];
}

public static class CarouselAspectRatios
{
    public const string FourByFive = "4:5";
    public const string Square = "1:1";

    public static IReadOnlyList<string> All { get; } = [FourByFive, Square];
}

public static class CarouselLogoPlacements
{
    public const string TopLeft = "top_left";
    public const string TopRight = "top_right";
    public const string BottomLeft = "bottom_left";
    public const string BottomRight = "bottom_right";

    public static IReadOnlyList<string> All { get; } = [TopLeft, TopRight, BottomLeft, BottomRight];
}

public static class CarouselViolationCodes
{
    public const string InvalidDesignTokens = "INVALID_DESIGN_TOKENS";
    public const string InvalidHexColor = "INVALID_HEX_COLOR";
    public const string InvalidSafeMargin = "INVALID_SAFE_MARGIN";
    public const string InvalidAspectRatio = "INVALID_ASPECT_RATIO";
    public const string InvalidLogoPlacement = "INVALID_LOGO_PLACEMENT";
    public const string ContrastBodyBelowAA = "CONTRAST_BODY_BELOW_AA";
    public const string ContrastHeadlineBelowAA = "CONTRAST_HEADLINE_BELOW_AA";
    public const string SlideCountOutOfRange = "SLIDE_COUNT_OUT_OF_RANGE";
    public const string InvalidLayoutType = "INVALID_LAYOUT_TYPE";
    public const string HeadlineRequired = "HEADLINE_REQUIRED";
    public const string HeadlineTooLong = "HEADLINE_TOO_LONG";
    public const string BodyTooLong = "BODY_TOO_LONG";
    public const string StatValueRequired = "STAT_VALUE_REQUIRED";
    public const string StatValueTooLong = "STAT_VALUE_TOO_LONG";
    public const string StatLabelRequired = "STAT_LABEL_REQUIRED";
    public const string StatLabelTooLong = "STAT_LABEL_TOO_LONG";
    public const string BulletCountExceeded = "BULLET_COUNT_EXCEEDED";
    public const string BulletTooLong = "BULLET_TOO_LONG";
    public const string BulletsRequired = "BULLETS_REQUIRED";
    public const string ComparisonRowsRequired = "COMPARISON_ROWS_REQUIRED";
    public const string ComparisonRowsExceeded = "COMPARISON_ROWS_EXCEEDED";
    public const string ComparisonLabelTooLong = "COMPARISON_LABEL_TOO_LONG";
    public const string ComparisonItemTooLong = "COMPARISON_ITEM_TOO_LONG";
    public const string QuoteRequired = "QUOTE_REQUIRED";
    public const string QuoteTooLong = "QUOTE_TOO_LONG";
    public const string QuoteAttributionRequired = "QUOTE_ATTRIBUTION_REQUIRED";
    public const string QuoteAttributionTooLong = "QUOTE_ATTRIBUTION_TOO_LONG";
    public const string CtaLabelTooLong = "CTA_LABEL_TOO_LONG";
    public const string AltTextRequired = "ALT_TEXT_REQUIRED";
    public const string AltTextTooLong = "ALT_TEXT_TOO_LONG";
    public const string SlideOverflow = "SLIDE_OVERFLOW";
    public const string OutputSizeExceeded = "OUTPUT_SIZE_EXCEEDED";
    public const string PageCountExceeded = "PAGE_COUNT_EXCEEDED";
    public const string CopyGuardrailViolation = "COPY_GUARDRAIL_VIOLATION";
}

/// <summary>Workspace visual design tokens persisted in <c>geek_workspaces.brand_profiles.brand_design_tokens_json</c>.</summary>
public sealed record BrandDesignTokens(
    string PrimaryHex,
    string SecondaryHex,
    string AccentHex,
    string BackgroundHex,
    string TextHex,
    int SafeMarginPx,
    string DefaultCarouselAspectRatio,
    string LogoPlacement)
{
    public const int MinSafeMarginPx = 48;
    public const int MaxSafeMarginPx = 160;

    public static BrandDesignTokens OperatorDefault { get; } = new(
        PrimaryHex: "#0B162A",
        SecondaryHex: "#1E293B",
        AccentHex: "#C83803",
        BackgroundHex: "#FFFFFF",
        TextHex: "#0B162A",
        SafeMarginPx: 88,
        DefaultCarouselAspectRatio: CarouselAspectRatios.FourByFive,
        LogoPlacement: CarouselLogoPlacements.BottomLeft);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Parses design tokens from a JSON element. Returns <see cref="OperatorDefault"/> only when the element is null,
    /// undefined, or an empty JSON object (<c>{}</c>); fails with a clear error when partial/malformed tokens are present.
    /// </summary>
    public static bool TryParse(JsonElement? json, out BrandDesignTokens? tokens, out string? error)
    {
        if (json is null || json.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            tokens = OperatorDefault;
            error = null;
            return true;
        }

        if (json.Value.ValueKind != JsonValueKind.Object)
        {
            tokens = null;
            error = "Brand design tokens must be a JSON object.";
            return false;
        }

        if (!json.Value.EnumerateObject().MoveNext())
        {
            tokens = OperatorDefault;
            error = null;
            return true;
        }

        try
        {
            var parsed = json.Value.Deserialize<BrandDesignTokens>(Web);
            if (parsed is null)
            {
                tokens = null;
                error = "Brand design tokens could not be parsed.";
                return false;
            }

            tokens = parsed with
            {
                PrimaryHex = NormalizeHex(parsed.PrimaryHex),
                SecondaryHex = NormalizeHex(parsed.SecondaryHex),
                AccentHex = NormalizeHex(parsed.AccentHex),
                BackgroundHex = NormalizeHex(parsed.BackgroundHex),
                TextHex = NormalizeHex(parsed.TextHex),
                DefaultCarouselAspectRatio = (parsed.DefaultCarouselAspectRatio ?? string.Empty).Trim(),
                LogoPlacement = (parsed.LogoPlacement ?? string.Empty).Trim(),
            };
            error = null;
            return true;
        }
        catch (JsonException ex)
        {
            tokens = null;
            error = $"Brand design tokens are malformed: {ex.Message}";
            return false;
        }
    }

    public JsonElement ToJsonElement() => JsonSerializer.SerializeToElement(this, Web);

    private static string NormalizeHex(string? value) => (value ?? string.Empty).Trim().ToUpperInvariant();
}

/// <summary>Pure deterministic W3C WCAG 2.1 contrast calculation and brand design token verification.</summary>
public static partial class WcagContrast
{
    public const double BodyMinimumRatio = 4.5;
    public const double HeadlineMinimumRatio = 3.0;

    [GeneratedRegex(@"\A#[0-9A-Fa-f]{6}\z")]
    private static partial Regex HexPattern();

    public static bool TryParseHex(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var trimmed = hex.Trim();
        if (!HexPattern().IsMatch(trimmed)) return false;

        r = byte.Parse(trimmed.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        g = byte.Parse(trimmed.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        b = byte.Parse(trimmed.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return true;
    }

    public static double RelativeLuminance(byte r, byte g, byte b)
    {
        static double Channel(byte c)
        {
            var s = c / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(r)) + (0.7152 * Channel(g)) + (0.0722 * Channel(b));
    }

    public static double ContrastRatio(string foregroundHex, string backgroundHex)
    {
        if (!TryParseHex(foregroundHex, out var fr, out var fg, out var fb))
            throw new ArgumentException($"Invalid hex color '{foregroundHex}'.", nameof(foregroundHex));
        if (!TryParseHex(backgroundHex, out var br, out var bg, out var bb))
            throw new ArgumentException($"Invalid hex color '{backgroundHex}'.", nameof(backgroundHex));

        var l1 = RelativeLuminance(fr, fg, fb);
        var l2 = RelativeLuminance(br, bg, bb);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    public static bool MeetsBodyAA(double ratio) => ratio >= BodyMinimumRatio;

    public static bool MeetsHeadlineAA(double ratio) => ratio >= HeadlineMinimumRatio;

    /// <summary>Returns the best contrasting ink (#FFFFFF or #0B162A) on <paramref name="surfaceHex"/>.</summary>
    public static string BestInkOn(string surfaceHex)
    {
        var whiteRatio = ContrastRatio("#FFFFFF", surfaceHex);
        var darkRatio = ContrastRatio("#0B162A", surfaceHex);
        return whiteRatio >= darkRatio ? "#FFFFFF" : "#0B162A";
    }

    public static IReadOnlyList<CarouselSlideViolation> ValidateDesignTokens(BrandDesignTokens? tokens)
    {
        var violations = new List<CarouselSlideViolation>();
        if (tokens is null)
        {
            violations.Add(new(null, CarouselViolationCodes.InvalidDesignTokens, "Brand design tokens are required."));
            return violations;
        }

        var hexes = new (string Name, string Value)[]
        {
            ("primaryHex", tokens.PrimaryHex),
            ("secondaryHex", tokens.SecondaryHex),
            ("accentHex", tokens.AccentHex),
            ("backgroundHex", tokens.BackgroundHex),
            ("textHex", tokens.TextHex),
        };

        var allHexValid = true;
        foreach (var (name, value) in hexes)
        {
            if (!TryParseHex(value, out _, out _, out _))
            {
                allHexValid = false;
                violations.Add(new(null, CarouselViolationCodes.InvalidHexColor, $"{name} must be a 6-digit hex color like #0B162A."));
            }
        }

        if (tokens.SafeMarginPx is < BrandDesignTokens.MinSafeMarginPx or > BrandDesignTokens.MaxSafeMarginPx)
        {
            violations.Add(new(
                null,
                CarouselViolationCodes.InvalidSafeMargin,
                $"safeMarginPx must be between {BrandDesignTokens.MinSafeMarginPx} and {BrandDesignTokens.MaxSafeMarginPx}."));
        }

        if (!CarouselAspectRatios.All.Contains(tokens.DefaultCarouselAspectRatio))
        {
            violations.Add(new(
                null,
                CarouselViolationCodes.InvalidAspectRatio,
                $"defaultCarouselAspectRatio must be one of: {string.Join(", ", CarouselAspectRatios.All)}."));
        }

        if (!CarouselLogoPlacements.All.Contains(tokens.LogoPlacement))
        {
            violations.Add(new(
                null,
                CarouselViolationCodes.InvalidLogoPlacement,
                $"logoPlacement must be one of: {string.Join(", ", CarouselLogoPlacements.All)}."));
        }

        if (allHexValid)
        {
            var bodyRatio = ContrastRatio(tokens.TextHex, tokens.BackgroundHex);
            if (!MeetsBodyAA(bodyRatio))
            {
                violations.Add(new(
                    null,
                    CarouselViolationCodes.ContrastBodyBelowAA,
                    $"Body text contrast ({tokens.TextHex} on {tokens.BackgroundHex}) is {bodyRatio:0.00}:1, below WCAG AA 4.50:1."));
            }

            var headlineRatio = ContrastRatio(tokens.PrimaryHex, tokens.BackgroundHex);
            if (!MeetsHeadlineAA(headlineRatio))
            {
                violations.Add(new(
                    null,
                    CarouselViolationCodes.ContrastHeadlineBelowAA,
                    $"Headline contrast ({tokens.PrimaryHex} on {tokens.BackgroundHex}) is {headlineRatio:0.00}:1, below WCAG AA 3.00:1."));
            }

            var coverInk = BestInkOn(tokens.PrimaryHex);
            var coverRatio = ContrastRatio(coverInk, tokens.PrimaryHex);
            if (!MeetsBodyAA(coverRatio))
            {
                violations.Add(new(
                    null,
                    CarouselViolationCodes.ContrastBodyBelowAA,
                    $"Primary surface contrast ({coverInk} on {tokens.PrimaryHex}) is {coverRatio:0.00}:1, below WCAG AA 4.50:1."));
            }

            var accentInk = BestInkOn(tokens.AccentHex);
            var accentRatio = ContrastRatio(accentInk, tokens.AccentHex);
            if (!MeetsHeadlineAA(accentRatio))
            {
                violations.Add(new(
                    null,
                    CarouselViolationCodes.ContrastHeadlineBelowAA,
                    $"Accent callout contrast ({accentInk} on {tokens.AccentHex}) is {accentRatio:0.00}:1, below WCAG AA 3.00:1."));
            }
        }

        return violations;
    }
}

public sealed record CarouselComparisonRow(string Left, string Right);

public sealed record CarouselBlueprintSlide(
    string LayoutType,
    string Headline,
    string? Body = null,
    IReadOnlyList<string>? Bullets = null,
    string? StatValue = null,
    string? StatLabel = null,
    string? ComparisonLeftLabel = null,
    string? ComparisonRightLabel = null,
    IReadOnlyList<CarouselComparisonRow>? ComparisonRows = null,
    string? QuoteText = null,
    string? QuoteAttribution = null,
    string? CtaLabel = null,
    string AltText = "")
{
    /// <summary>Flattens every visible text slot on this slide for UnifiedCopyGuardrail verification.</summary>
    public IEnumerable<string> AllTextSlots()
    {
        if (!string.IsNullOrWhiteSpace(Headline)) yield return Headline;
        if (!string.IsNullOrWhiteSpace(Body)) yield return Body;
        if (Bullets is not null)
        {
            foreach (var bullet in Bullets)
            {
                if (!string.IsNullOrWhiteSpace(bullet)) yield return bullet;
            }
        }
        if (!string.IsNullOrWhiteSpace(StatValue)) yield return StatValue;
        if (!string.IsNullOrWhiteSpace(StatLabel)) yield return StatLabel;
        if (!string.IsNullOrWhiteSpace(ComparisonLeftLabel)) yield return ComparisonLeftLabel;
        if (!string.IsNullOrWhiteSpace(ComparisonRightLabel)) yield return ComparisonRightLabel;
        if (ComparisonRows is not null)
        {
            foreach (var row in ComparisonRows)
            {
                if (!string.IsNullOrWhiteSpace(row.Left)) yield return row.Left;
                if (!string.IsNullOrWhiteSpace(row.Right)) yield return row.Right;
            }
        }
        if (!string.IsNullOrWhiteSpace(QuoteText)) yield return QuoteText;
        if (!string.IsNullOrWhiteSpace(QuoteAttribution)) yield return QuoteAttribution;
        if (!string.IsNullOrWhiteSpace(CtaLabel)) yield return CtaLabel;
        if (!string.IsNullOrWhiteSpace(AltText)) yield return AltText;
    }

    /// <summary>Builds a plain body string for legacy carousel_slides compatibility.</summary>
    public string ToLegacyBody() => LayoutType switch
    {
        CarouselLayoutTypes.StatCallout => string.Join(" ", new[] { StatValue, StatLabel, Body }.Where(s => !string.IsNullOrWhiteSpace(s))),
        CarouselLayoutTypes.BulletList => Bullets is { Count: > 0 } ? string.Join("\n", Bullets.Where(b => !string.IsNullOrWhiteSpace(b))) : (Body ?? string.Empty),
        CarouselLayoutTypes.Comparison => ComparisonRows is { Count: > 0 }
            ? string.Join("\n", ComparisonRows.Select(r => $"{r.Left} vs {r.Right}"))
            : (Body ?? string.Empty),
        CarouselLayoutTypes.Quote => string.IsNullOrWhiteSpace(QuoteAttribution)
            ? (QuoteText ?? Body ?? string.Empty)
            : $"\"{QuoteText}\" ({QuoteAttribution})",
        CarouselLayoutTypes.Cta => string.Join("\n", new[] { Body, CtaLabel }.Where(s => !string.IsNullOrWhiteSpace(s))),
        _ => Body ?? string.Empty,
    };
}

public sealed record CarouselBlueprint(
    string Title,
    string AspectRatio,
    IReadOnlyList<CarouselBlueprintSlide> Slides,
    string? FooterBrandName = null)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public JsonElement ToSpecJsonElement() => JsonSerializer.SerializeToElement(this, Web);

    /// <summary>Serializes slides into backward-compatible <c>carousel_slides</c> array JSON.</summary>
    public JsonElement ToLegacySlidesJsonElement()
    {
        var items = Slides.Select(s => new
        {
            heading = s.Headline,
            body = s.ToLegacyBody(),
            layoutType = s.LayoutType,
            altText = s.AltText,
            bullets = s.Bullets,
            statValue = s.StatValue,
            statLabel = s.StatLabel,
            comparisonLeftLabel = s.ComparisonLeftLabel,
            comparisonRightLabel = s.ComparisonRightLabel,
            comparisonRows = s.ComparisonRows,
            quoteText = s.QuoteText,
            quoteAttribution = s.QuoteAttribution,
            ctaLabel = s.CtaLabel,
        }).ToList();
        return JsonSerializer.SerializeToElement(items, Web);
    }
}

public sealed record CarouselSlideViolation(int? SlideIndex, string Code, string Message);

public sealed record CarouselRenderPreflightReport(
    bool Passed,
    string Format,
    string AspectRatio,
    int SlideCount,
    long TotalBytes,
    long MaxSlideBytes,
    double BodyContrastRatio,
    double HeadlineContrastRatio,
    bool ZeroOverflow,
    IReadOnlyList<CarouselSlideViolation> Violations,
    DateTimeOffset CheckedAtUtc,
    IReadOnlyList<Guid>? StagedSlideMediaIds = null);

/// <summary>
/// Deterministic carousel slide-slot and count limits pinned identically to <c>contracts/carousel-layout/v1.json</c>.
/// </summary>
public static class CarouselBlueprintLimits
{
    public const int InstagramMinSlides = 2;
    public const int InstagramMaxSlides = 10;
    public const int LinkedInMinSlides = 3;
    public const int LinkedInMaxSlides = 15;

    public const int AltTextMaxChars = 250;
    public const int CoverHeadlineMaxChars = 55;
    public const int CoverSubtitleMaxChars = 140;

    public const int StatValueMaxChars = 16;
    public const int StatLabelMaxChars = 60;
    public const int StatBodyMaxChars = 140;

    public const int ComparisonHeadlineMaxChars = 55;
    public const int ComparisonLabelMaxChars = 30;
    public const int ComparisonMaxRows = 4;
    public const int ComparisonRowItemMaxChars = 65;

    public const int BulletHeadlineMaxChars = 55;
    public const int BulletMaxCount = 4;
    public const int BulletMaxChars = 80;

    public const int QuoteMaxChars = 180;
    public const int QuoteAttributionMaxChars = 80;

    public const int CtaHeadlineMaxChars = 55;
    public const int CtaBodyMaxChars = 140;
    public const int CtaLabelMaxChars = 45;

    public const float MinFontPt = 28f;
    public const long LinkedInMaxPdfBytes = 100L * 1024 * 1024;
    public const int LinkedInMaxPages = 300;
    public const long InstagramMaxSlideBytes = 8L * 1024 * 1024;

    public static (int Min, int Max) SlideRangeForPlatform(string? platform) =>
        string.Equals(platform, PostPlatforms.Instagram, StringComparison.OrdinalIgnoreCase)
            ? (InstagramMinSlides, InstagramMaxSlides)
            : (LinkedInMinSlides, LinkedInMaxSlides);

    public static IReadOnlyList<CarouselSlideViolation> ValidateSlide(CarouselBlueprintSlide? slide, int slideIndex)
    {
        var violations = new List<CarouselSlideViolation>();
        if (slide is null)
        {
            violations.Add(new(slideIndex, CarouselViolationCodes.InvalidLayoutType, $"Slide {slideIndex + 1} is missing."));
            return violations;
        }

        if (!CarouselLayoutTypes.All.Contains(slide.LayoutType))
        {
            violations.Add(new(
                slideIndex,
                CarouselViolationCodes.InvalidLayoutType,
                $"Slide {slideIndex + 1} layout_type '{slide.LayoutType}' must be one of: {string.Join(", ", CarouselLayoutTypes.All)}."));
            return violations;
        }

        var altText = (slide.AltText ?? string.Empty).Trim();
        if (altText.Length == 0)
            violations.Add(new(slideIndex, CarouselViolationCodes.AltTextRequired, $"Slide {slideIndex + 1} requires non-empty alt_text."));
        else if (altText.Length > AltTextMaxChars)
            violations.Add(new(slideIndex, CarouselViolationCodes.AltTextTooLong, $"Slide {slideIndex + 1} alt_text is {altText.Length} chars (max {AltTextMaxChars})."));

        var headline = (slide.Headline ?? string.Empty).Trim();
        var body = (slide.Body ?? string.Empty).Trim();

        switch (slide.LayoutType)
        {
            case CarouselLayoutTypes.Cover:
                if (headline.Length == 0)
                    violations.Add(new(slideIndex, CarouselViolationCodes.HeadlineRequired, $"Slide {slideIndex + 1} cover headline is required."));
                else if (headline.Length > CoverHeadlineMaxChars)
                    violations.Add(new(slideIndex, CarouselViolationCodes.HeadlineTooLong, $"Slide {slideIndex + 1} cover headline is {headline.Length} chars (max {CoverHeadlineMaxChars})."));
                if (body.Length > CoverSubtitleMaxChars)
                    violations.Add(new(slideIndex, CarouselViolationCodes.BodyTooLong, $"Slide {slideIndex + 1} cover subtitle is {body.Length} chars (max {CoverSubtitleMaxChars})."));
                break;

            case CarouselLayoutTypes.StatCallout:
                var statValue = (slide.StatValue ?? string.Empty).Trim();
                var statLabel = (slide.StatLabel ?? string.Empty).Trim();
                if (statValue.Length == 0)
                    violations.Add(new(slideIndex, CarouselViolationCodes.StatValueRequired, $"Slide {slideIndex + 1} stat_callout value is required."));
                else if (statValue.Length > StatValueMaxChars)
                    violations.Add(new(slideIndex, CarouselViolationCodes.StatValueTooLong, $"Slide {slideIndex + 1} stat_callout value is {statValue.Length} chars (max {StatValueMaxChars})."));
                if (statLabel.Length == 0)
                    violations.Add(new(slideIndex, CarouselViolationCodes.StatLabelRequired, $"Slide {slideIndex + 1} stat_callout label is required."));
                else if (statLabel.Length > StatLabelMaxChars)
                    violations.Add(new(slideIndex, CarouselViolationCodes.StatLabelTooLong, $"Slide {slideIndex + 1} stat_callout label is {statLabel.Length} chars (max {StatLabelMaxChars})."));
                if (body.Length > StatBodyMaxChars)
                    violations.Add(new(slideIndex, CarouselViolationCodes.BodyTooLong, $"Slide {slideIndex + 1} stat_callout body is {body.Length} chars (max {StatBodyMaxChars})."));
                break;

            case CarouselLayoutTypes.Comparison:
                if (headline.Length == 0)
                    violations.Add(new(slideIndex, CarouselViolationCodes.HeadlineRequired, $"Slide {slideIndex + 1} comparison headline is required."));
                else if (headline.Length > ComparisonHeadlineMaxChars)
                    violations.Add(new(slideIndex, CarouselViolationCodes.HeadlineTooLong, $"Slide {slideIndex + 1} comparison headline is {headline.Length} chars (max {ComparisonHeadlineMaxChars})."));
                if ((slide.ComparisonLeftLabel ?? string.Empty).Trim().Length > ComparisonLabelMaxChars
                    || (slide.ComparisonRightLabel ?? string.Empty).Trim().Length > ComparisonLabelMaxChars)
                {
                    violations.Add(new(slideIndex, CarouselViolationCodes.ComparisonLabelTooLong, $"Slide {slideIndex + 1} comparison column labels are max {ComparisonLabelMaxChars} chars each."));
                }
                var rows = slide.ComparisonRows ?? [];
                if (rows.Count == 0)
                    violations.Add(new(slideIndex, CarouselViolationCodes.ComparisonRowsRequired, $"Slide {slideIndex + 1} comparison requires at least 1 row."));
                else if (rows.Count > ComparisonMaxRows)
                    violations.Add(new(slideIndex, CarouselViolationCodes.ComparisonRowsExceeded, $"Slide {slideIndex + 1} comparison has {rows.Count} rows (max {ComparisonMaxRows})."));
                if (rows.Any(r => (r.Left ?? string.Empty).Trim().Length > ComparisonRowItemMaxChars
                                  || (r.Right ?? string.Empty).Trim().Length > ComparisonRowItemMaxChars))
                {
                    violations.Add(new(slideIndex, CarouselViolationCodes.ComparisonItemTooLong, $"Slide {slideIndex + 1} comparison row entries are max {ComparisonRowItemMaxChars} chars each."));
                }
                break;

            case CarouselLayoutTypes.BulletList:
                if (headline.Length == 0)
                    violations.Add(new(slideIndex, CarouselViolationCodes.HeadlineRequired, $"Slide {slideIndex + 1} bullet_list headline is required."));
                else if (headline.Length > BulletHeadlineMaxChars)
                    violations.Add(new(slideIndex, CarouselViolationCodes.HeadlineTooLong, $"Slide {slideIndex + 1} bullet_list headline is {headline.Length} chars (max {BulletHeadlineMaxChars})."));
                var bullets = (slide.Bullets ?? []).Where(b => !string.IsNullOrWhiteSpace(b)).Select(b => b.Trim()).ToList();
                if (bullets.Count == 0)
                    violations.Add(new(slideIndex, CarouselViolationCodes.BulletsRequired, $"Slide {slideIndex + 1} bullet_list requires at least 1 bullet."));
                else if (bullets.Count > BulletMaxCount)
                    violations.Add(new(slideIndex, CarouselViolationCodes.BulletCountExceeded, $"Slide {slideIndex + 1} bullet_list has {bullets.Count} bullets (max {BulletMaxCount})."));
                if (bullets.Any(b => b.Length > BulletMaxChars))
                    violations.Add(new(slideIndex, CarouselViolationCodes.BulletTooLong, $"Slide {slideIndex + 1} has a bullet exceeding {BulletMaxChars} chars."));
                break;

            case CarouselLayoutTypes.Quote:
                var quoteText = (slide.QuoteText ?? body).Trim();
                var attribution = (slide.QuoteAttribution ?? string.Empty).Trim();
                if (quoteText.Length == 0)
                    violations.Add(new(slideIndex, CarouselViolationCodes.QuoteRequired, $"Slide {slideIndex + 1} quote text is required."));
                else if (quoteText.Length > QuoteMaxChars)
                    violations.Add(new(slideIndex, CarouselViolationCodes.QuoteTooLong, $"Slide {slideIndex + 1} quote text is {quoteText.Length} chars (max {QuoteMaxChars})."));
                if (attribution.Length == 0)
                    violations.Add(new(slideIndex, CarouselViolationCodes.QuoteAttributionRequired, $"Slide {slideIndex + 1} quote requires verified citation attribution."));
                else if (attribution.Length > QuoteAttributionMaxChars)
                    violations.Add(new(slideIndex, CarouselViolationCodes.QuoteAttributionTooLong, $"Slide {slideIndex + 1} quote attribution is {attribution.Length} chars (max {QuoteAttributionMaxChars})."));
                break;

            case CarouselLayoutTypes.Cta:
                if (headline.Length == 0)
                    violations.Add(new(slideIndex, CarouselViolationCodes.HeadlineRequired, $"Slide {slideIndex + 1} cta headline is required."));
                else if (headline.Length > CtaHeadlineMaxChars)
                    violations.Add(new(slideIndex, CarouselViolationCodes.HeadlineTooLong, $"Slide {slideIndex + 1} cta headline is {headline.Length} chars (max {CtaHeadlineMaxChars})."));
                if (body.Length > CtaBodyMaxChars)
                    violations.Add(new(slideIndex, CarouselViolationCodes.BodyTooLong, $"Slide {slideIndex + 1} cta body is {body.Length} chars (max {CtaBodyMaxChars})."));
                if ((slide.CtaLabel ?? string.Empty).Trim().Length > CtaLabelMaxChars)
                    violations.Add(new(slideIndex, CarouselViolationCodes.CtaLabelTooLong, $"Slide {slideIndex + 1} cta label is max {CtaLabelMaxChars} chars."));
                break;
        }

        return violations;
    }

    public static IReadOnlyList<CarouselSlideViolation> Validate(
        CarouselBlueprint? blueprint,
        string? platform,
        BrandDesignTokens? tokens = null)
    {
        var violations = new List<CarouselSlideViolation>();
        if (tokens is not null)
            violations.AddRange(WcagContrast.ValidateDesignTokens(tokens));

        if (blueprint is null)
        {
            violations.Add(new(null, CarouselViolationCodes.SlideCountOutOfRange, "A carousel blueprint is required."));
            return violations;
        }

        if (!CarouselAspectRatios.All.Contains(blueprint.AspectRatio))
        {
            violations.Add(new(
                null,
                CarouselViolationCodes.InvalidAspectRatio,
                $"Carousel aspect ratio must be one of: {string.Join(", ", CarouselAspectRatios.All)}."));
        }

        var slides = blueprint.Slides ?? [];
        var (minSlides, maxSlides) = SlideRangeForPlatform(platform);
        if (slides.Count < minSlides || slides.Count > maxSlides)
        {
            violations.Add(new(
                null,
                CarouselViolationCodes.SlideCountOutOfRange,
                $"Slide count is {slides.Count}; {platform ?? "linkedin"} requires between {minSlides} and {maxSlides} slides."));
        }

        for (var i = 0; i < slides.Count; i++)
        {
            violations.AddRange(ValidateSlide(slides[i], i));
        }

        return violations;
    }
}

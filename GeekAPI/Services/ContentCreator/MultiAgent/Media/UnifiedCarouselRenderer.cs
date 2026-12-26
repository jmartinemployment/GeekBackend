using System.Text.Json;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;
using UglyToad.PdfPig;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>Optional white and black workspace logo bytes used on dark vs light carousel slides.</summary>
public sealed record CarouselLogoAssets(byte[]? WhiteLogoBytes = null, byte[]? BlackLogoBytes = null);

/// <summary>Deterministic rendered carousel bytes and preflight report.</summary>
public sealed record UnifiedCarouselRenderOutput(
    CarouselRenderPreflightReport Preflight,
    byte[]? PdfBytes = null,
    IReadOnlyList<byte[]>? JpegSlides = null);

/// <summary>Result of rendering and staging a carousel draft onto the VPS media server.</summary>
public sealed record StagedCarouselRender(
    Guid PrimaryMediaId,
    IReadOnlyList<Guid> SlideMediaIds,
    CarouselRenderPreflightReport Preflight);

/// <summary>
/// Pure deterministic carousel layout renderer (zero LLM text-in-image) consuming <see cref="CarouselBlueprint"/>,
/// workspace <see cref="BrandDesignTokens"/>, and optional workspace white/black logos.
/// Renders both LinkedIn PDF carousels (QuestPDF, >= 28pt floor, <= 100 MB, <= 300 pages) and Instagram
/// multi-image JPEG carousels (4:5 1080x1350 or 1:1 1080x1080, <= 8 MB/slide).
/// Fails closed with exact slide indices and violation codes when any slide overflows at 28pt or violates
/// WCAG AA contrast, slot caps, or UnifiedCopyGuardrail rules.
/// </summary>
public sealed class UnifiedCarouselRenderer(
    DrawnMedia? drawn = null,
    IBrandBrainStore? brandStore = null,
    IWorkspaceLogoStore? logoStore = null,
    TimeProvider? clock = null)
{
    public const float CanvasWidth = 1080f;
    public const float CanvasHeightFourByFive = 1350f;
    public const float CanvasHeightSquare = 1080f;
    public const string JpegContentType = "image/jpeg";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record TypographyStep(float HeadlinePt, float BodyPt);

    private static readonly TypographyStep[] CoverSteps =
    [
        new(84f, 40f), new(74f, 36f), new(64f, 32f), new(54f, CarouselBlueprintLimits.MinFontPt),
    ];

    private static readonly TypographyStep[] InteriorSteps =
    [
        new(64f, 38f), new(56f, 34f), new(48f, 30f), new(42f, CarouselBlueprintLimits.MinFontPt),
    ];

    private static readonly TypographyStep[] CtaSteps =
    [
        new(68f, 38f), new(58f, 34f), new(50f, 30f), new(44f, CarouselBlueprintLimits.MinFontPt),
    ];

    /// <summary>
    /// Validates design tokens, blueprint limits, copy guardrails, >= 28pt single-page fit, and output byte/page limits,
    /// then deterministically renders PDF (LinkedIn) or multi-image JPEGs (Instagram).
    /// </summary>
    public UnifiedCarouselRenderOutput RenderAndValidate(
        CarouselBlueprint blueprint,
        string platform,
        string postType,
        BrandDesignTokens tokens,
        CarouselLogoAssets? logos = null,
        IReadOnlyList<BrandPolicyRule>? policyRules = null,
        string? canonicalBrandName = null)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var isInstagramImages = string.Equals(postType, PostTypes.CarouselImages, StringComparison.Ordinal)
            || string.Equals(platform, PostPlatforms.Instagram, StringComparison.OrdinalIgnoreCase);
        var format = isInstagramImages ? "instagram_jpeg" : "linkedin_pdf";

        // Ensure QuestPDF license and embedded Sora fonts are initialized via GccLinkedInDocumentPdfRenderer's static ctor.
        var (titleFace, textFace) = GccLinkedInDocumentPdfRenderer.Faces;

        var violations = new List<CarouselSlideViolation>();
        violations.AddRange(CarouselBlueprintLimits.Validate(blueprint, platform, tokens));

        double bodyContrast = 0;
        double headlineContrast = 0;
        if (WcagContrast.TryParseHex(tokens.TextHex, out _, out _, out _)
            && WcagContrast.TryParseHex(tokens.BackgroundHex, out _, out _, out _))
        {
            bodyContrast = Math.Round(WcagContrast.ContrastRatio(tokens.TextHex, tokens.BackgroundHex), 2);
        }
        if (WcagContrast.TryParseHex(tokens.PrimaryHex, out _, out _, out _)
            && WcagContrast.TryParseHex(tokens.BackgroundHex, out _, out _, out _))
        {
            headlineContrast = Math.Round(WcagContrast.ContrastRatio(tokens.PrimaryHex, tokens.BackgroundHex), 2);
        }

        // Run UnifiedCopyGuardrail across title and every slide's text slots.
        var rules = policyRules ?? [];
        var brand = string.IsNullOrWhiteSpace(canonicalBrandName) ? null : canonicalBrandName.Trim();
        var policy = new WorkspaceBrandPolicy(brand, rules);

        void CheckCopy(int? slideIndex, string fieldLabel, string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var evaluation = UnifiedCopyGuardrail.Evaluate(
                new CopyGuardrailInput(platform, fieldLabel, text),
                policy,
                now);
            foreach (var v in evaluation.Violations.Where(x => x.Severity == BrandPolicySeverities.Blocker))
            {
                violations.Add(new(
                    slideIndex,
                    CarouselViolationCodes.CopyGuardrailViolation,
                    slideIndex is { } idx
                        ? $"Slide {idx + 1} ({fieldLabel}): {v.Message}"
                        : $"{fieldLabel}: {v.Message}"));
            }
        }

        CheckCopy(null, "title", blueprint?.Title);
        if (blueprint?.Slides is not null)
        {
            for (var i = 0; i < blueprint.Slides.Count; i++)
            {
                foreach (var slotText in blueprint.Slides[i].AllTextSlots())
                {
                    CheckCopy(i, "slide", slotText);
                }
            }
        }

        if (violations.Count > 0 || blueprint is null)
        {
            return new UnifiedCarouselRenderOutput(new CarouselRenderPreflightReport(
                Passed: false,
                Format: format,
                AspectRatio: blueprint?.AspectRatio ?? tokens.DefaultCarouselAspectRatio,
                SlideCount: blueprint?.Slides?.Count ?? 0,
                TotalBytes: 0,
                MaxSlideBytes: 0,
                BodyContrastRatio: bodyContrast,
                HeadlineContrastRatio: headlineContrast,
                ZeroOverflow: false,
                Violations: violations,
                CheckedAtUtc: now));
        }

        // Determine page size from blueprint aspect ratio (1080x1350 for 4:5, 1080x1080 for 1:1).
        var pageHeight = string.Equals(blueprint.AspectRatio, CarouselAspectRatios.Square, StringComparison.Ordinal)
            ? CanvasHeightSquare
            : CanvasHeightFourByFive;
        var footerName = string.IsNullOrWhiteSpace(blueprint.FooterBrandName)
            ? (brand ?? string.Empty)
            : blueprint.FooterBrandName.Trim();

        // Measure every slide individually at >= 28pt to enforce zero overflow deterministically.
        var chosenSteps = new TypographyStep[blueprint.Slides.Count];
        for (var i = 0; i < blueprint.Slides.Count; i++)
        {
            var slide = blueprint.Slides[i];
            var steps = StepsFor(slide.LayoutType);
            TypographyStep? fitted = null;
            foreach (var step in steps)
            {
                if (FitsOnSinglePage(slide, i + 1, blueprint.Slides.Count, pageHeight, tokens, footerName, logos, step, titleFace, textFace))
                {
                    fitted = step;
                    break;
                }
            }

            if (fitted is null)
            {
                violations.Add(new(
                    i,
                    CarouselViolationCodes.SlideOverflow,
                    $"Slide {i + 1} overflows the {blueprint.AspectRatio} canvas at the {CarouselBlueprintLimits.MinFontPt:0}pt minimum legible text size."));
            }
            else
            {
                chosenSteps[i] = fitted;
            }
        }

        if (violations.Count > 0)
        {
            return new UnifiedCarouselRenderOutput(new CarouselRenderPreflightReport(
                Passed: false,
                Format: format,
                AspectRatio: blueprint.AspectRatio,
                SlideCount: blueprint.Slides.Count,
                TotalBytes: 0,
                MaxSlideBytes: 0,
                BodyContrastRatio: bodyContrast,
                HeadlineContrastRatio: headlineContrast,
                ZeroOverflow: false,
                Violations: violations,
                CheckedAtUtc: now));
        }

        var document = Document.Create(container =>
        {
            for (var i = 0; i < blueprint.Slides.Count; i++)
            {
                ComposeSlide(
                    container,
                    blueprint.Slides[i],
                    i + 1,
                    blueprint.Slides.Count,
                    pageHeight,
                    tokens,
                    footerName,
                    logos,
                    chosenSteps[i],
                    titleFace,
                    textFace);
            }
        }).WithMetadata(new DocumentMetadata
        {
            Title = blueprint.Title,
            Author = footerName,
        });

        if (isInstagramImages)
        {
            var jpegs = document.GenerateImages(new ImageGenerationSettings
            {
                ImageFormat = ImageFormat.Jpeg,
                RasterDpi = 72,
                ImageCompressionQuality = ImageCompressionQuality.High,
            }).ToList();

            long totalBytes = 0;
            long maxSlideBytes = 0;
            for (var i = 0; i < jpegs.Count; i++)
            {
                var size = jpegs[i].LongLength;
                totalBytes += size;
                if (size > maxSlideBytes) maxSlideBytes = size;
                if (size == 0 || size > CarouselBlueprintLimits.InstagramMaxSlideBytes)
                {
                    violations.Add(new(
                        i,
                        CarouselViolationCodes.OutputSizeExceeded,
                        $"Instagram slide {i + 1} is {size:N0} bytes (max {CarouselBlueprintLimits.InstagramMaxSlideBytes:N0} bytes / 8 MB)."));
                }
            }

            var report = new CarouselRenderPreflightReport(
                Passed: violations.Count == 0,
                Format: format,
                AspectRatio: blueprint.AspectRatio,
                SlideCount: jpegs.Count,
                TotalBytes: totalBytes,
                MaxSlideBytes: maxSlideBytes,
                BodyContrastRatio: bodyContrast,
                HeadlineContrastRatio: headlineContrast,
                ZeroOverflow: true,
                Violations: violations,
                CheckedAtUtc: now);
            return new UnifiedCarouselRenderOutput(report, JpegSlides: violations.Count == 0 ? jpegs : null);
        }
        else
        {
            var pdfBytes = document.GeneratePdf();
            using var parsedPdf = PdfDocument.Open(pdfBytes);
            var pageCount = parsedPdf.NumberOfPages;
            if (pageCount > CarouselBlueprintLimits.LinkedInMaxPages)
            {
                violations.Add(new(
                    null,
                    CarouselViolationCodes.PageCountExceeded,
                    $"LinkedIn PDF has {pageCount} pages (max {CarouselBlueprintLimits.LinkedInMaxPages})."));
            }
            if (pageCount != blueprint.Slides.Count)
            {
                violations.Add(new(
                    null,
                    CarouselViolationCodes.SlideOverflow,
                    $"LinkedIn PDF rendered {pageCount} pages for {blueprint.Slides.Count} slides; a slide overflowed."));
            }
            if (pdfBytes.LongLength > CarouselBlueprintLimits.LinkedInMaxPdfBytes)
            {
                violations.Add(new(
                    null,
                    CarouselViolationCodes.OutputSizeExceeded,
                    $"LinkedIn PDF is {pdfBytes.LongLength:N0} bytes (max {CarouselBlueprintLimits.LinkedInMaxPdfBytes:N0} bytes / 100 MB)."));
            }

            var report = new CarouselRenderPreflightReport(
                Passed: violations.Count == 0,
                Format: format,
                AspectRatio: blueprint.AspectRatio,
                SlideCount: pageCount,
                TotalBytes: pdfBytes.LongLength,
                MaxSlideBytes: pdfBytes.LongLength,
                BodyContrastRatio: bodyContrast,
                HeadlineContrastRatio: headlineContrast,
                ZeroOverflow: pageCount == blueprint.Slides.Count,
                Violations: violations,
                CheckedAtUtc: now);
            return new UnifiedCarouselRenderOutput(report, PdfBytes: violations.Count == 0 ? pdfBytes : null);
        }
    }

    /// <summary>
    /// Loads workspace Brand Brain tokens and logos, validates and renders the carousel, and stages the PDF or slide JPEGs
    /// onto the VPS media server via <see cref="DrawnMedia"/>. Abandons any staged files if an upload fails partway.
    /// </summary>
    public async Task<Result<StagedCarouselRender>> RenderAndStageAsync(
        Guid workspaceId,
        Guid? runId,
        string platform,
        string postType,
        CarouselBlueprint blueprint,
        CancellationToken ct = default)
    {
        if (drawn is null)
            return Result<StagedCarouselRender>.Failure("DrawnMedia is not configured for carousel staging.", StoreFailureCodes.NotConfigured);

        var (tokens, rules, canonicalBrandName, profileError) = await LoadBrandContextAsync(workspaceId, ct).ConfigureAwait(false);
        if (profileError is not null)
            return Result<StagedCarouselRender>.Failure(profileError, StoreFailureCodes.InvalidRequest);

        var logos = await LoadWorkspaceLogosAsync(workspaceId, ct).ConfigureAwait(false);
        var rendered = RenderAndValidate(
            blueprint,
            platform,
            postType,
            tokens,
            logos,
            policyRules: rules,
            canonicalBrandName: canonicalBrandName);

        if (!rendered.Preflight.Passed)
        {
            var summary = string.Join(" ", rendered.Preflight.Violations.Select(v => v.Message));
            return Result<StagedCarouselRender>.Failure(
                string.IsNullOrWhiteSpace(summary) ? "Carousel preflight validation failed." : summary,
                StoreFailureCodes.InvalidRequest);
        }

        if (rendered.PdfBytes is { } pdfBytes)
        {
            var fileName = CarouselPdfs.FileNameOf(blueprint.Title);
            var stagedPdf = await drawn.StageAsync(
                workspaceId, runId, MediaFileKinds.Pdf, CarouselPdfs.ContentType, fileName, pdfBytes, "The carousel's PDF", ct).ConfigureAwait(false);
            if (!stagedPdf.IsSuccess)
                return Result<StagedCarouselRender>.Failure(stagedPdf.Error!, stagedPdf.ErrorCode!);

            return Result<StagedCarouselRender>.Success(new StagedCarouselRender(
                PrimaryMediaId: stagedPdf.Value,
                SlideMediaIds: [],
                Preflight: rendered.Preflight));
        }

        var slides = rendered.JpegSlides ?? [];
        if (slides.Count == 0)
            return Result<StagedCarouselRender>.Failure("Carousel renderer produced no slides.", StoreFailureCodes.InvalidRequest);

        var stagedIds = new List<Guid>(slides.Count);
        var baseName = Path.GetFileNameWithoutExtension(CarouselPdfs.FileNameOf(blueprint.Title));
        for (var i = 0; i < slides.Count; i++)
        {
            var slideFileName = $"{baseName}-slide-{i + 1}.jpg";
            var stagedSlide = await drawn.StageAsync(
                workspaceId, runId, MediaFileKinds.Image, JpegContentType, slideFileName, slides[i], $"Carousel slide {i + 1}", ct).ConfigureAwait(false);
            if (!stagedSlide.IsSuccess)
            {
                foreach (var previous in stagedIds)
                    await drawn.AbandonAsync(workspaceId, previous, CancellationToken.None).ConfigureAwait(false);
                return Result<StagedCarouselRender>.Failure(stagedSlide.Error!, stagedSlide.ErrorCode!);
            }

            stagedIds.Add(stagedSlide.Value);
        }

        var reportWithIds = rendered.Preflight with { StagedSlideMediaIds = stagedIds };
        return Result<StagedCarouselRender>.Success(new StagedCarouselRender(
            PrimaryMediaId: stagedIds[0],
            SlideMediaIds: stagedIds,
            Preflight: reportWithIds));
    }

    public async Task AbandonStagedAsync(Guid workspaceId, StagedCarouselRender staged, CancellationToken ct = default)
    {
        if (drawn is null) return;
        if (staged.SlideMediaIds.Count > 0)
        {
            foreach (var id in staged.SlideMediaIds)
                await drawn.AbandonAsync(workspaceId, id, ct).ConfigureAwait(false);
        }
        else if (staged.PrimaryMediaId != Guid.Empty)
        {
            await drawn.AbandonAsync(workspaceId, staged.PrimaryMediaId, ct).ConfigureAwait(false);
        }
    }

    public static JsonElement ToPreflightJson(CarouselRenderPreflightReport report) =>
        JsonSerializer.SerializeToElement(report, Web);

    private async Task<(BrandDesignTokens Tokens, IReadOnlyList<BrandPolicyRule> Rules, string? CanonicalBrandName, string? Error)> LoadBrandContextAsync(
        Guid workspaceId, CancellationToken ct)
    {
        if (brandStore is null)
            return (BrandDesignTokens.OperatorDefault, [], null, null);

        var profile = await brandStore.GetBaseProfileAsync(workspaceId, ct).ConfigureAwait(false);
        if (!profile.IsSuccess)
        {
            if (profile.ErrorCode == StoreFailureCodes.NotFound)
                return (BrandDesignTokens.OperatorDefault, [], null, null);
            return (BrandDesignTokens.OperatorDefault, [], null, $"Workspace brand profile could not be loaded: {profile.Error}");
        }

        if (!BrandDesignTokens.TryParse(profile.Value!.BrandDesignTokensJson, out var parsed, out var parseError) || parsed is null)
            return (BrandDesignTokens.OperatorDefault, [], null, parseError ?? "Workspace brand design tokens are invalid.");

        var rulesResult = await brandStore.ListPolicyRulesAsync(workspaceId, profile.Value.Id, activeOnly: true, ct).ConfigureAwait(false);
        var rules = rulesResult.IsSuccess && rulesResult.Value is not null ? rulesResult.Value : [];
        return (parsed, rules, profile.Value.CanonicalBrandName, null);
    }

    private async Task<CarouselLogoAssets?> LoadWorkspaceLogosAsync(Guid workspaceId, CancellationToken ct)
    {
        if (logoStore is null || drawn is null) return null;
        var listed = await logoStore.ListLogosAsync(workspaceId, ct).ConfigureAwait(false);
        if (!listed.IsSuccess || listed.Value is null || listed.Value.Count == 0) return null;

        byte[]? white = null;
        byte[]? black = null;
        foreach (var logo in listed.Value)
        {
            var bytes = await drawn.ReadAsync(workspaceId, logo.MediaId, MediaFileKinds.Image, ct).ConfigureAwait(false);
            if (!bytes.IsSuccess || bytes.Value is not { Length: > 0 }) continue;
            if (string.Equals(logo.Colour, WorkspaceLogoColours.White, StringComparison.OrdinalIgnoreCase)) white = bytes.Value;
            else if (string.Equals(logo.Colour, WorkspaceLogoColours.Black, StringComparison.OrdinalIgnoreCase)) black = bytes.Value;
        }

        return white is null && black is null ? null : new CarouselLogoAssets(white, black);
    }

    private static TypographyStep[] StepsFor(string layoutType) => layoutType switch
    {
        CarouselLayoutTypes.Cover => CoverSteps,
        CarouselLayoutTypes.Cta => CtaSteps,
        _ => InteriorSteps,
    };

    private static bool FitsOnSinglePage(
        CarouselBlueprintSlide slide,
        int slideNumber,
        int totalSlides,
        float pageHeight,
        BrandDesignTokens tokens,
        string footerName,
        CarouselLogoAssets? logos,
        TypographyStep step,
        string titleFace,
        string textFace)
    {
        try
        {
            var singlePagePdf = Document.Create(container =>
                ComposeSlide(container, slide, slideNumber, totalSlides, pageHeight, tokens, footerName, logos, step, titleFace, textFace))
                .GeneratePdf();
            using var parsed = PdfDocument.Open(singlePagePdf);
            return parsed.NumberOfPages == 1;
        }
        catch (QuestPDF.Drawing.Exceptions.DocumentLayoutException)
        {
            return false;
        }
    }

    private static readonly string[] GeekStyleGuideGrounds =
    [
        "#0B162A", // Navy
        "#023059", // Blue
        "#024059", // Teal
        "#025E73", // Ocean
        "#8C4E2A", // Teak
        "#BF5934", // Clay
    ];

    private static void ComposeSlide(
        IDocumentContainer document,
        CarouselBlueprintSlide slide,
        int slideNumber,
        int totalSlides,
        float pageHeight,
        BrandDesignTokens tokens,
        string footerName,
        CarouselLogoAssets? logos,
        TypographyStep step,
        string titleFace,
        string textFace)
    {
        var isGeekPalette = string.Equals(tokens.PrimaryHex, "#0B162A", StringComparison.OrdinalIgnoreCase);
        var darkSurface = isGeekPalette || slide.LayoutType is CarouselLayoutTypes.Cover or CarouselLayoutTypes.Cta;
        var bgHex = isGeekPalette
            ? GeekStyleGuideGrounds[(slideNumber - 1) % GeekStyleGuideGrounds.Length]
            : darkSurface
                ? tokens.PrimaryHex
                : tokens.BackgroundHex;
        var inkHex = darkSurface ? WcagContrast.BestInkOn(bgHex) : tokens.TextHex;
        var headingInk = isGeekPalette ? inkHex : tokens.PrimaryHex;
        var mutedInk = isGeekPalette ? inkHex : tokens.SecondaryHex;
        var accentInkHex = WcagContrast.BestInkOn(tokens.AccentHex);
        var margin = Math.Clamp(tokens.SafeMarginPx, BrandDesignTokens.MinSafeMarginPx, BrandDesignTokens.MaxSafeMarginPx);
        var logoBytes = darkSurface ? logos?.WhiteLogoBytes : logos?.BlackLogoBytes;
        var logoAtTop = tokens.LogoPlacement is CarouselLogoPlacements.TopLeft or CarouselLogoPlacements.TopRight;
        var logoAtRight = tokens.LogoPlacement is CarouselLogoPlacements.TopRight or CarouselLogoPlacements.BottomRight;

        document.Page(page =>
        {
            page.Size(CanvasWidth, pageHeight);
            page.MarginHorizontal(margin);
            page.MarginVertical(margin);
            page.PageColor(bgHex);
            page.DefaultTextStyle(s => s.FontFamily(textFace, titleFace).FontSize(step.BodyPt).FontColor(inkHex).LineHeight(1.25f));

            if (logoAtTop && logoBytes is { Length: > 0 })
            {
                page.Header().PaddingBottom(20).Row(row =>
                {
                    if (logoAtRight) row.RelativeItem();
                    row.ConstantItem(180).MaxHeight(52).Image(logoBytes).FitArea();
                    if (!logoAtRight) row.RelativeItem();
                });
            }

            page.Content().PaddingBottom(24).AlignMiddle().Column(col =>
            {
                col.Spacing(28);
                switch (slide.LayoutType)
                {
                    case CarouselLayoutTypes.Cover:
                        col.Item().Width(110).Height(10).Background(tokens.AccentHex);
                        col.Item().Text(slide.Headline).FontFamily(titleFace, textFace).FontSize(step.HeadlinePt).FontColor(inkHex).LineHeight(1.08f);
                        if (!string.IsNullOrWhiteSpace(slide.Body))
                            col.Item().Text(slide.Body).FontSize(step.BodyPt).FontColor(inkHex);
                        break;

                    case CarouselLayoutTypes.StatCallout:
                        if (!string.IsNullOrWhiteSpace(slide.Headline))
                            col.Item().Text(slide.Headline).FontFamily(titleFace, textFace).FontSize(Math.Max(CarouselBlueprintLimits.MinFontPt, step.BodyPt)).FontColor(mutedInk);
                        col.Item().Text(slide.StatValue ?? string.Empty).FontFamily(titleFace, textFace).FontSize(step.HeadlinePt * 1.45f).FontColor(tokens.AccentHex).LineHeight(1.0f);
                        col.Item().Width(120).Height(8).Background(isGeekPalette ? inkHex : tokens.PrimaryHex);
                        col.Item().Text(slide.StatLabel ?? string.Empty).FontFamily(titleFace, textFace).FontSize(step.BodyPt * 1.05f).FontColor(inkHex);
                        if (!string.IsNullOrWhiteSpace(slide.Body))
                            col.Item().Text(slide.Body).FontSize(step.BodyPt).FontColor(inkHex);
                        break;

                    case CarouselLayoutTypes.Comparison:
                        col.Item().Text(slide.Headline).FontFamily(titleFace, textFace).FontSize(step.HeadlinePt).FontColor(headingInk).LineHeight(1.1f);
                        col.Item().Table(table =>
                        {
                            table.ColumnsDefinition(columns =>
                            {
                                columns.RelativeColumn();
                                columns.RelativeColumn();
                            });

                            var leftTitle = string.IsNullOrWhiteSpace(slide.ComparisonLeftLabel) ? "Before" : slide.ComparisonLeftLabel.Trim();
                            var rightTitle = string.IsNullOrWhiteSpace(slide.ComparisonRightLabel) ? "After" : slide.ComparisonRightLabel.Trim();
                            var primaryInk = WcagContrast.BestInkOn(tokens.PrimaryHex);
                            table.Cell().Background(tokens.PrimaryHex).Padding(16).Text(leftTitle).FontFamily(titleFace, textFace).FontSize(CarouselBlueprintLimits.MinFontPt).FontColor(primaryInk);
                            table.Cell().Background(tokens.AccentHex).Padding(16).Text(rightTitle).FontFamily(titleFace, textFace).FontSize(CarouselBlueprintLimits.MinFontPt).FontColor(accentInkHex);

                            foreach (var row in slide.ComparisonRows ?? [])
                            {
                                table.Cell().Border(1).BorderColor(mutedInk).Padding(16).Text(row.Left).FontSize(step.BodyPt).FontColor(inkHex);
                                table.Cell().Border(1).BorderColor(mutedInk).Padding(16).Text(row.Right).FontSize(step.BodyPt).FontColor(inkHex);
                            }
                        });
                        break;

                    case CarouselLayoutTypes.BulletList:
                        col.Item().Text(slide.Headline).FontFamily(titleFace, textFace).FontSize(step.HeadlinePt).FontColor(headingInk).LineHeight(1.1f);
                        col.Item().Width(120).Height(8).Background(tokens.AccentHex);
                        foreach (var bullet in (slide.Bullets ?? []).Where(b => !string.IsNullOrWhiteSpace(b)))
                        {
                            col.Item().Row(row =>
                            {
                                var marker = step.BodyPt * 0.36f;
                                row.ConstantItem(marker + 24).PaddingTop(step.BodyPt * 0.42f).Width(marker).Height(marker).Background(tokens.AccentHex);
                                row.RelativeItem().Text(bullet.Trim()).FontSize(step.BodyPt).FontColor(inkHex);
                            });
                        }
                        break;

                    case CarouselLayoutTypes.Quote:
                        if (!string.IsNullOrWhiteSpace(slide.Headline))
                            col.Item().Text(slide.Headline).FontFamily(titleFace, textFace).FontSize(CarouselBlueprintLimits.MinFontPt).FontColor(mutedInk);
                        col.Item().BorderLeft(10).BorderColor(tokens.AccentHex).PaddingLeft(28).Column(q =>
                        {
                            q.Spacing(20);
                            var quote = (slide.QuoteText ?? slide.Body ?? string.Empty).Trim();
                            q.Item().Text($"\"{quote}\"").FontFamily(titleFace, textFace).FontSize(step.BodyPt * 1.15f).FontColor(inkHex).LineHeight(1.22f);
                            q.Item().Text(slide.QuoteAttribution ?? string.Empty).FontSize(CarouselBlueprintLimits.MinFontPt).FontColor(mutedInk);
                        });
                        break;

                    case CarouselLayoutTypes.Cta:
                        col.Item().Text(slide.Headline).FontFamily(titleFace, textFace).FontSize(step.HeadlinePt).FontColor(inkHex).LineHeight(1.1f);
                        if (!string.IsNullOrWhiteSpace(slide.Body))
                            col.Item().Text(slide.Body).FontSize(step.BodyPt).FontColor(inkHex);
                        if (!string.IsNullOrWhiteSpace(slide.CtaLabel))
                        {
                            col.Item().Background(tokens.AccentHex).PaddingVertical(26).PaddingHorizontal(36)
                                .Text(slide.CtaLabel.Trim()).FontFamily(titleFace, textFace).FontSize(Math.Max(CarouselBlueprintLimits.MinFontPt, step.BodyPt)).FontColor(accentInkHex);
                        }
                        break;
                }
            });

            page.Footer().Row(row =>
            {
                if (!logoAtTop && !logoAtRight && logoBytes is { Length: > 0 })
                {
                    row.ConstantItem(170).MaxHeight(48).AlignLeft().Image(logoBytes).FitArea();
                    row.RelativeItem();
                    row.ConstantItem(180).AlignRight().AlignMiddle().Text($"{slideNumber} / {totalSlides}")
                        .FontFamily(textFace, titleFace).FontSize(CarouselBlueprintLimits.MinFontPt).FontColor(inkHex);
                }
                else if (!logoAtTop && logoAtRight && logoBytes is { Length: > 0 })
                {
                    row.RelativeItem().AlignLeft().AlignMiddle().Text($"{slideNumber} / {totalSlides}")
                        .FontFamily(textFace, titleFace).FontSize(CarouselBlueprintLimits.MinFontPt).FontColor(inkHex);
                    row.ConstantItem(170).MaxHeight(48).AlignRight().Image(logoBytes).FitArea();
                }
                else
                {
                    row.RelativeItem().AlignLeft().Text(footerName)
                        .FontFamily(titleFace, textFace).FontSize(CarouselBlueprintLimits.MinFontPt).FontColor(inkHex);
                    row.ConstantItem(180).AlignRight().Text($"{slideNumber} / {totalSlides}")
                        .FontFamily(textFace, titleFace).FontSize(CarouselBlueprintLimits.MinFontPt).FontColor(inkHex);
                }
            });
        });
    }
}

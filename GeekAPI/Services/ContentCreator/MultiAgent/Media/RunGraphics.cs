using System.Text;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.Gcw;
using GeekAPI.Services.Social.Graphics;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>A graphic as drawn for its drafts: the file on the media server for each place it goes and each size that place takes.</summary>
public sealed record DrawnGraphic(IReadOnlyDictionary<(string Place, SocialGraphicSize Size), Guid> Files);

/// <summary>
/// A run's graphics, drawn at planner insertion after QA has passed, so a run that fails QA buys no pictures (Geek-Social-v2
/// plans/screens.md, Stage 2 item 3). For each graphic: one picture, made by the Image Generator from the graphic's prompt with the Robot as
/// its one reference image, by the provider <c>REPURPOSING_IMAGE_PROVIDER</c> names, at 1024 by 1024, its WebP answer drawn; then the
/// graphic drawn by <see cref="SocialGraphicRenderer"/> at each size its places take, with the mark at its head and what it links to at
/// its foot, each staged as a JPEG like a carousel's PDF (<see cref="DrawnMedia"/>: kind image, origin ai).
/// <para>
/// The mark is the logo always: a site with a logo here uses it (<see cref="SocialGraphicRenderer.LogoOf"/>); any other project's is made
/// once by the Image Generator, as a wordmark of the business's name in a face like Geek @ Your Spot's, kept with the project
/// (<see cref="IProjectMarkStore"/>) and reused. A mark, a picture or a file that cannot be made fails the step: each file staged is put in
/// the caller's list the moment it is staged, so the caller takes every one back.
/// </para>
/// </summary>
public sealed class RunGraphics(
    HttpImageGeneratorClient images,
    RepurposingImageSettings settings,
    IProjectMarkStore marks,
    DrawnMedia drawn,
    ILogger<RunGraphics> logger)
{
    public const string ContentType = "image/jpeg";

    /// <summary>The size every picture is made at: the Image Generator's square, which OpenAI draws at 1024 by 1024.</summary>
    public const int PictureSize = 1024;

    /// <summary>The size a made mark is asked for: OpenAI's landscape, so a name on one line fills it.</summary>
    public const int MarkWidth = 1536;
    public const int MarkHeight = 1024;

    /// <summary>What each picture's prompt is held to around the agent's own words: the Robot, in its style, and no lettering.</summary>
    internal static string PicturePrompt(string prompt) =>
        "Make a picture with the robot in the reference image as its main character, drawn in the same cartoon style and colours. "
        + prompt.Trim()
        + " Square picture. No words, letters, numbers, signs or logos anywhere in it.";

    /// <summary>The wordmark prompt for a business that has no logo here (Jeff, 4 Dec 2026: "Would prefer similar to Geek @ Your Spot font").</summary>
    internal static string MarkPrompt(string name) =>
        $"A wordmark logo that spells exactly \"{name.Trim()}\" and nothing else, in white letters on a transparent background. A bold, "
        + "rounded geometric sans-serif face like Sora Bold, the face of the Geek @ Your Spot wordmark. The letters are on one line, centred, "
        + "and fill the width of the picture. Flat: no icon, no tagline, no shadow, no outline, no other words.";

    /// <summary>
    /// Draws each graphic at each size each of its places takes and stages every file, in the graphics' order. <paramref name="staged"/>
    /// receives each file's id as it is staged, so the caller can take all of them back whatever fails after.
    /// </summary>
    public async Task<IReadOnlyList<DrawnGraphic>> DrawAsync(
        AgentRun workflow, RunPieces pieces, RepurposeOutputs outputs, ICollection<Guid> staged, CancellationToken ct)
    {
        var graphics = outputs.Graphics ?? throw new RepurposeStepException("The run has no graphics to draw.");
        var provider = settings.Provider
            ?? throw new RepurposeStepException(settings.Unconfigured);
        var brand = outputs.Brand ?? throw new RepurposeStepException("Whose mark the graphics carry was not kept with the run's brief.");
        var social = pieces.GraphicSocialPlaces;
        var ads = pieces.GraphicAdPlaces;
        if (ads.Count > 0 && outputs.AdsCta is null) throw new RepurposeStepException("The ads' CTA was not kept with the run's brief.");
        var socialTarget = GraphicTargets.Printed(outputs.Link);
        var adsTarget = GraphicTargets.Printed(outputs.AdsCta?.TargetUrl);

        var mark = await MarkAsync(workflow.WorkspaceId, brand, provider, ct).ConfigureAwait(false);
        var robot = Convert.ToBase64String(SocialGraphicRenderer.Robot);
        var result = new List<DrawnGraphic>(graphics.Count);
        for (var i = 0; i < graphics.Count; i++)
        {
            var graphic = graphics[i];
            var number = i + 1;
            var picture = await PictureAsync($"Graphic {number}'s picture", PicturePrompt(graphic.PicturePrompt), provider, PictureSize, PictureSize, robot, null, ct)
                .ConfigureAwait(false);
            var content = new SocialGraphicContent
            {
                Headline = graphic.Headline,
                OrangeWords = graphic.OrangeWords,
                Line = graphic.Line,
                Shape = graphic.Violator ?? throw new RepurposeStepException($"Graphic {number} has no violator."),
                ShapeWords = graphic.ViolatorWords,
            };

            // One file for each size and foot the graphic is drawn with; places that share both share the file.
            var files = new Dictionary<(string, SocialGraphicSize), Guid>();
            var made = new Dictionary<(SocialGraphicSize, string?), Guid>();
            foreach (var place in social.Concat(ads))
            {
                var target = ads.Contains(place) ? adsTarget : socialTarget;
                foreach (var size in SocialGraphicSize.For(place))
                {
                    if (!made.TryGetValue((size, target), out var mediaId))
                    {
                        var jpeg = SocialGraphicRenderer.Render(content with { Target = target }, picture, mark, size);
                        if (!jpeg.IsSuccess) throw new RepurposeStepException($"Graphic {number} could not be drawn at {size.Width} by {size.Height}: {jpeg.Error}");
                        var stored = await drawn.StageAsync(workflow.WorkspaceId, workflow.Id, MediaFileKinds.Image, ContentType,
                            FileNameOf(graphic.Headline, size), jpeg.Value!, $"Graphic {number} at {size.Width} by {size.Height}", ct).ConfigureAwait(false);
                        if (!stored.IsSuccess) throw new RepurposeStepException(stored.Error!);
                        staged.Add(stored.Value);
                        mediaId = stored.Value;
                        made[(size, target)] = mediaId;
                    }

                    files[(place, size)] = mediaId;
                }
            }

            result.Add(new DrawnGraphic(files));
        }

        return result;
    }

    /// <summary>
    /// The mark at the head of the run's graphics: the site's own logo when it has one here; else the project's kept mark; else one made
    /// now and kept (or the one kept first by a run that made one at the same moment). A run with no project and no logo has none, and
    /// fails.
    /// </summary>
    private async Task<SocialGraphicMark> MarkAsync(Guid workspaceId, RunBrand brand, string provider, CancellationToken ct)
    {
        if (SocialGraphicRenderer.LogoOf(brand.SiteUrl) is { } logo) return SocialGraphicMark.OfSvg(logo);
        var projectId = brand.ProjectId
            ?? throw new RepurposeStepException($"{brand.Name} has no logo here and no project to keep a mark with, so its graphics cannot carry one.");

        var kept = await marks.GetAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (kept.IsSuccess) return SocialGraphicMark.OfPicture(kept.Value!.Image);
        if (kept.ErrorCode != StoreFailureCodes.NotFound)
            throw new RepurposeStepException($"The project's mark could not be read: {kept.Error}", kept.ErrorCode == StoreFailureCodes.LockLost);

        var prompt = MarkPrompt(brand.Name);
        var (image, contentType) = await WebpAsync($"{brand.Name}'s mark", prompt, provider, MarkWidth, MarkHeight, null, true, ct).ConfigureAwait(false);
        var saved = await marks.SaveAsync(workspaceId, projectId, new SaveProjectMarkCommand(image, contentType, prompt), ct).ConfigureAwait(false);
        if (!saved.IsSuccess) throw new RepurposeStepException($"{brand.Name}'s mark was made but could not be kept: {saved.Error}");
        logger.LogInformation("A mark was made for project {ProjectId} of workspace {WorkspaceId}.", projectId, workspaceId);
        return SocialGraphicMark.OfPicture(saved.Value!.Image);
    }

    private async Task<byte[]> PictureAsync(
        string what, string prompt, string provider, int width, int height, string? reference, bool? transparent, CancellationToken ct) =>
        (await WebpAsync(what, prompt, provider, width, height, reference, transparent, ct).ConfigureAwait(false)).Image;

    /// <summary>
    /// One picture from the Image Generator, from the one provider named, as its WebP answer. A failure, an answer from another provider,
    /// or one with no WebP fails the step naming what it was for.
    /// </summary>
    private async Task<(byte[] Image, string ContentType)> WebpAsync(
        string what, string prompt, string provider, int width, int height, string? reference, bool? transparent, CancellationToken ct)
    {
        ImageGeneratorResponse answer;
        try
        {
            answer = await images.GenerateAsync(prompt, null, provider, null, null, ct, width, height, reference, transparent).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or System.Text.Json.JsonException
                                       || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new RepurposeStepException($"{what} could not be made by the Image Generator: {ex.Message}", inner: ex);
        }

        var image = answer.Images.FirstOrDefault(i => string.Equals(i.Provider, provider, StringComparison.Ordinal))
            ?? throw new RepurposeStepException($"{what} could not be made: the Image Generator answered no picture from {provider}"
                + (answer.Errors is { Count: > 0 } errors ? $" ({string.Join("; ", errors.Select(e => $"{e.Provider}: {e.Error}"))})." : "."));
        if (image.Formats.Webp is not { BytesBase64.Length: > 0 } webp)
            throw new RepurposeStepException($"{what} could not be made: the Image Generator answered no WebP.");
        try
        {
            return (Convert.FromBase64String(webp.BytesBase64), string.IsNullOrWhiteSpace(webp.ContentType) ? "image/webp" : webp.ContentType);
        }
        catch (FormatException ex)
        {
            throw new RepurposeStepException($"{what} could not be made: the Image Generator's WebP is not base64.", inner: ex);
        }
    }

    /// <summary>
    /// A graphic's file name, as the app saves it into the library's Pictures folder: its headline with no character a file name cannot
    /// hold, at most 100 characters, and its size, such as <c>Payroll on 1080x1920.jpg</c>.
    /// </summary>
    internal static string FileNameOf(string? headline, SocialGraphicSize size)
    {
        var kept = new StringBuilder();
        foreach (var c in headline ?? "") kept.Append(char.IsControl(c) || "/\\:*?\"<>|".Contains(c) ? ' ' : c);
        var name = string.Join(' ', kept.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        if (name.Length > 100) name = name[..(char.IsHighSurrogate(name[99]) ? 99 : 100)].TrimEnd('.', ' ');
        return $"{(name.Length == 0 ? "Graphic" : name)} {size.Name}.jpg";
    }
}

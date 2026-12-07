using System.Text;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.Gcw;
using GeekAPI.Services.Social.Graphics;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>A graphic as drawn for its drafts: the file on the media server for each place it goes and each size that place takes.</summary>
/// <summary>
/// One Ad as drawn: its files by place and size; and, when it goes to a social place, its picture as a stored file and the content its
/// social drafts keep, so it is drawn again to each account's rules when it is posted (plans/workflow-ready-to-test.md Step 2a, Phase E).
/// </summary>
public sealed record DrawnGraphic(
    IReadOnlyDictionary<(string Place, SocialGraphicSize Size), Guid> Files, Guid? PictureMediaId = null, SocialGraphicContent? SocialContent = null);

/// <summary>
/// A run's graphics, drawn at planner insertion after QA has passed, so a run that fails QA buys no pictures (Geek-Social-v2
/// plans/screens.md, Stage 2 item 3). For each graphic: one picture, made by the Image Generator from the graphic's prompt with the Robot as
/// its one reference image, by the provider <c>REPURPOSING_IMAGE_PROVIDER</c> names, at 1024 by 1024, its WebP answer drawn; then the
/// graphic drawn by <see cref="SocialGraphicRenderer"/> at each size its places take, with the mark at its head and what it links to at
/// its foot, each staged as a JPEG like a carousel's PDF (<see cref="DrawnMedia"/>: kind image, origin ai).
/// <para>
/// The mark is the workspace's white logo (Ads are navy): a file the person keeps in their Media Library's Logos folder and chose in
/// its settings, read from the media server (<see cref="IWorkspaceLogoStore"/>, Geek-Social-v2 plans/workflow-ready-to-test.md Step 2a,
/// Phase D). Nothing is built in and nothing is made. A mark, a picture or a file that cannot be read or made fails the step: each file
/// staged is put in the caller's list the moment it is staged, so the caller takes every one back.
/// </para>
/// </summary>
public sealed class RunGraphics(
    HttpImageGeneratorClient images,
    RepurposingImageSettings settings,
    IWorkspaceLogoStore logos,
    DrawnMedia drawn,
    ILogger<RunGraphics> logger)
{
    public const string ContentType = "image/jpeg";

    /// <summary>The picture is kept as the Image Generator answered it.</summary>
    public const string PictureContentType = "image/webp";

    /// <summary>The size every picture is made at: the Image Generator's square, which OpenAI draws at 1024 by 1024.</summary>
    public const int PictureSize = 1024;

    /// <summary>What each picture's prompt is held to around the agent's own words: the Robot, in its style, and no lettering.</summary>
    internal static string PicturePrompt(string prompt) =>
        "Make a picture with the robot in the reference image as its main character, drawn in the same cartoon style and colours. "
        + prompt.Trim()
        + " Square picture. No words, letters, numbers, signs or logos anywhere in it.";


    /// <summary>
    /// Draws each graphic at each size each of its places takes and stages every file, in the graphics' order. <paramref name="staged"/>
    /// receives each file's id as it is staged, so the caller can take all of them back whatever fails after.
    /// </summary>
    public async Task<IReadOnlyList<DrawnGraphic>> DrawAsync(
        AgentRun workflow, RunPieces pieces, RepurposeOutputs outputs, ICollection<Guid> staged, CancellationToken ct)
    {
        var graphics = outputs.Graphics ?? throw new RepurposeStepException("The batch has no ads to draw.");
        var provider = settings.Provider
            ?? throw new RepurposeStepException(settings.Unconfigured);
        var social = pieces.GraphicSocialPlaces;
        var ads = pieces.GraphicAdPlaces;
        if (ads.Count > 0 && outputs.AdsCta is null) throw new RepurposeStepException("The ads' CTA was not kept with the run's brief.");
        var socialTarget = GraphicTargets.Printed(outputs.Link);
        var adsTarget = GraphicTargets.Printed(outputs.AdsCta?.TargetUrl);

        var mark = await MarkAsync(workflow.WorkspaceId, ct).ConfigureAwait(false);
        var robot = Convert.ToBase64String(SocialGraphicRenderer.Robot);
        var result = new List<DrawnGraphic>(graphics.Count);
        for (var i = 0; i < graphics.Count; i++)
        {
            var graphic = graphics[i];
            var number = i + 1;
            var picture = await PictureAsync($"Ad {number}'s picture", PicturePrompt(graphic.PicturePrompt), provider, PictureSize, PictureSize, robot, null, ct)
                .ConfigureAwait(false);
            var content = new SocialGraphicContent
            {
                Headline = graphic.Headline,
                OrangeWords = graphic.OrangeWords,
                Line = graphic.Line,
                Shape = graphic.Violator ?? throw new RepurposeStepException($"Ad {number} has no violator."),
                ShapeWords = graphic.ViolatorWords,
            };

            // The picture, kept as a stored file when the Ad goes to a social place: it is drawn again there to each account's rules.
            Guid? pictureId = null;
            if (social.Count > 0)
            {
                var kept = await drawn.StageAsync(workflow.WorkspaceId, workflow.Id, MediaFileKinds.Image, PictureContentType,
                    $"{FileNameStem(graphic.Headline)} picture.webp", picture, $"Ad {number}'s picture", ct).ConfigureAwait(false);
                if (!kept.IsSuccess) throw new RepurposeStepException(kept.Error!);
                staged.Add(kept.Value);
                pictureId = kept.Value;
            }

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

            result.Add(new DrawnGraphic(files, pictureId, social.Count > 0 ? content with { Target = socialTarget } : null));
        }

        return result;
    }

    /// <summary>
    /// The white logo at the head of every Ad, read from the media server. SVG is drawn as SVG; WebP, PNG and JPEG as they are; an AVIF is
    /// turned into PNG first, since the drawing cannot read AVIF. No white logo chosen, or a file that cannot be read, fails the step.
    /// </summary>
    private async Task<SocialGraphicMark> MarkAsync(Guid workspaceId, CancellationToken ct)
    {
        var chosen = await logos.ListLogosAsync(workspaceId, ct).ConfigureAwait(false);
        if (!chosen.IsSuccess)
            throw new RepurposeStepException($"Your logos could not be read: {chosen.Error}", chosen.ErrorCode == StoreFailureCodes.LockLost);
        var white = chosen.Value!.FirstOrDefault(logo => logo.Colour == WorkspaceLogoColours.White)
            ?? throw new RepurposeStepException("Ads carry your white logo, and none is chosen. Choose it in Media Library settings, then write the pieces again.");
        var file = await drawn.ReadAsync(workspaceId, white.MediaId, MediaFileKinds.Image, ct).ConfigureAwait(false);
        if (!file.IsSuccess)
            throw new RepurposeStepException($"Your white logo ({white.FileName}) could not be read from the media server: {file.Error}");
        if (WorkspaceLogoLimits.FileProblem(white.ContentType, file.Value!) is { } problem)
            throw new RepurposeStepException($"Your white logo ({white.FileName}) cannot be drawn: {problem} Choose it again in Media Library settings.");
        return MarkOf(white.ContentType, white.FileName, file.Value!);
    }

    /// <summary>A logo file as the drawing takes it.</summary>
    internal static SocialGraphicMark MarkOf(string contentType, string fileName, byte[] bytes)
    {
        if (contentType == WorkspaceLogoLimits.Svg) return SocialGraphicMark.OfSvg(System.Text.Encoding.UTF8.GetString(bytes));
        if (contentType != WorkspaceLogoLimits.Avif) return SocialGraphicMark.OfPicture(bytes);
        try
        {
            using var avif = new ImageMagick.MagickImage(bytes);
            return SocialGraphicMark.OfPicture(avif.ToByteArray(ImageMagick.MagickFormat.Png));
        }
        catch (ImageMagick.MagickException ex)
        {
            throw new RepurposeStepException($"Your logo ({fileName}) is an AVIF that could not be read. Choose it again in Media Library settings.", inner: ex);
        }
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
    internal static string FileNameOf(string? headline, SocialGraphicSize size, string ending = ".jpg") => $"{FileNameStem(headline)} {size.Name}{ending}";

    /// <summary>The headline as a file name: no character a file name cannot hold, at most 100 characters, "Graphic" when none is left.</summary>
    internal static string FileNameStem(string? headline)
    {
        var kept = new StringBuilder();
        foreach (var c in headline ?? "") kept.Append(char.IsControl(c) || "/\\:*?\"<>|".Contains(c) ? ' ' : c);
        var name = string.Join(' ', kept.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        if (name.Length > 100) name = name[..(char.IsHighSurrogate(name[99]) ? 99 : 100)].TrimEnd('.', ' ');
        return name.Length == 0 ? "Graphic" : name;
    }
}

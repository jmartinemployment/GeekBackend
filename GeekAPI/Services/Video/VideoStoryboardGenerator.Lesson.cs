using System.Globalization;
using System.Text;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.Generation;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.Video;

/// <summary>
/// Writes software tutorials (<see cref="VideoContentAngles.SoftwareTutorial"/>): a lesson of screenshot scenes and
/// teaching cards, plus a description of every picture a person has to supply. The scenes use the
/// <see cref="VideoVisualPresets.ScreenClip"/> preset with the render worker's <c>screen_image</c>,
/// <c>lesson_card</c>, and <c>lesson_image</c> layers.
/// </summary>
public sealed partial class VideoStoryboardGenerator
{
    public const string LessonSchemaName = "video_lesson_v1";
    public const string ScreenImageLayerKind = "screen_image";
    public const string LessonCardLayerKind = "lesson_card";
    public const string LessonImageLayerKind = "lesson_image";
    public const int MaxLessonLabelWords = 6;
    private const int MaxLessonScenes = 80;
    private const int LessonMaxOutputTokens = 16_000;
    private const int MaxLessonListItems = 5;

    private static readonly string[] LessonSceneKinds =
        ["screenshot", "title", "chapter", "list", "columns", "drag_to_target", "connect_nodes"];

    private static bool IsLesson(VideoProjectDto project) =>
        string.Equals(project.ContentAngle, VideoContentAngles.SoftwareTutorial, StringComparison.Ordinal);

    private async Task<Result<VideoStoryboardDto>> GenerateLessonAsync(
        Guid workspaceId,
        VideoProjectDto project,
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        IReadOnlyList<BrandPolicyRule> policyRules,
        GroundedSource? source,
        string? scriptText,
        CancellationToken ct)
    {
        if (!TryResolveLlmProvider(out var provider))
            return Fail("Storyboard LLM generation is not configured on GeekAPI.", VideoFailureCodes.NotConfigured);

        var script = scriptText is null ? null : NumberScript(scriptText);
        if (script is { Lines.Count: 0 })
            return Fail("scriptText must contain usable spoken text.", VideoFailureCodes.InvalidRequest);

        var userPrompt = script is null
            ? BuildUserPrompt(project, tenantBrand, brandProfile, policyRules, source!)
            : BuildScriptUserPrompt(project, tenantBrand, brandProfile, policyRules, script.Prompt);

        GeneratedLessonOutput generated;
        try
        {
            var completion = await schemaGenerator!.CompleteAsync<GeneratedLessonOutput>(
                new GccSchemaConstrainedRequest(
                    SystemPrompt: BuildLessonSystemPrompt(tenantBrand, brandProfile, policyRules, script is not null),
                    UserPrompt: userPrompt,
                    JsonSchema: GccAdHocJsonSchema.For<GeneratedLessonOutput>(SchemaJsonOpts),
                    SchemaName: LessonSchemaName,
                    Temperature: 0.3,
                    MaxOutputTokens: LessonMaxOutputTokens,
                    TaskClass: LlmTaskClass.Writing),
                provider!,
                SchemaJsonOpts,
                ct).ConfigureAwait(false);
            generated = completion.Value;
        }
        catch (ContentGenerationException ex)
        {
            logger?.LogWarning(ex, "Lesson generation LLM call failed for project {ProjectId}.", project.Id);
            var code = ex.Message.Contains("not configured", StringComparison.OrdinalIgnoreCase)
                ? VideoFailureCodes.NotConfigured
                : VideoFailureCodes.StoreUnavailable;
            return Fail($"Storyboard generation failed: {ex.Message}", code);
        }

        var scenes = BuildLessonScenes(generated.Scenes ?? [], script?.Lines);
        if (scenes.Count == 0)
            return Fail("Model returned a lesson without usable scenes.", VideoFailureCodes.StoreUnavailable);

        var title = ClampText(SanitizeGeneratedCopy(CleanText(generated.Title, project.SourceTitle)), 300);
        var description = SanitizeGeneratedCopy(generated.Description);
        if (description.Length == 0)
            return Fail("Model returned an empty YouTube description.", VideoFailureCodes.StoreUnavailable);

        var tags = (generated.Tags ?? [])
            .Select(t => SanitizeGeneratedCopy(CleanTag(t)))
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(15)
            .ToList();

        if (ContainsMarkup(title) || ContainsMarkup(description) || tags.Any(ContainsMarkup)
            || scenes.Any(s => ContainsMarkup(s.NarrationText) || ContainsMarkup(s.ChapterTitle)
                || (s.Layers?.Any(l => ContainsMarkup(l.Text)) ?? false)))
        {
            return Fail(
                "Generated storyboard contained HTML or Markdown markup instead of structured plain text.",
                VideoFailureCodes.StoreUnavailable);
        }

        return await PersistDeterministicStoryboardAsync(
            workspaceId, project, tenantBrand, title, description, tags, scenes, ct).ConfigureAwait(false);
    }

    private static string BuildLessonSystemPrompt(
        TenantBrandDto tenantBrand,
        BrandProfile? brandProfile,
        IReadOnlyList<BrandPolicyRule> policyRules,
        bool fromScript)
    {
        var brandName = !string.IsNullOrWhiteSpace(brandProfile?.CanonicalBrandName)
            ? brandProfile.CanonicalBrandName.Trim()
            : (!string.IsNullOrWhiteSpace(tenantBrand.AppName) ? tenantBrand.AppName.Trim() : "the brand");

        var sb = new StringBuilder();
        sb.AppendLine($"You write software tutorials for {brandName}. Each lesson is a narrated 16:9 video made of screenshots and simple cards.");
        sb.AppendLine("The viewer runs a small business, does not write code, and is seeing this software for the first time. Teach one person, in plain English, how to do it themselves.");
        sb.AppendLine("Return structured JSON matching the provided schema. Never return Markdown or HTML inside any text field. Use an empty string, an empty list, or 0 for any field a scene does not use.");
        sb.AppendLine();
        sb.AppendLine("How the lesson runs:");
        sb.AppendLine("- Open with a title card that says what this is, then show the finished result the viewer will be able to get, then start step 1.");
        sb.AppendLine("- Divide the work into 3 to 6 steps. Open each step with a chapter scene whose heading names the step in a few words.");
        sb.AppendLine("- Follow the order the viewer works in. Installing and signing in come first. Plans and prices come after that, never before.");
        sb.AppendLine("- One scene holds one action or one idea, in one to three short sentences. Say where to look, then what to do, then what the viewer should see.");
        sb.AppendLine("- Explain a new term the first time it is used, in everyday words. Leave out anything the viewer does not need for this task.");
        sb.AppendLine("- Say plainly when an action is risky or cannot be undone, and what the safe choice is.");
        sb.AppendLine("- End with a list scene of 2 to 4 things to practice, headed Your turn, then a list scene of what the viewer has done.");
        sb.AppendLine("- Speak to the viewer as you. No hype, no jokes, no background stories. Never invent a business, a customer, or a person.");
        sb.AppendLine();
        sb.AppendLine("Scene kinds (the kind field):");
        sb.AppendLine("- screenshot: shows a real screen. Prefer it whenever the viewer has to find or click something.");
        sb.AppendLine("  screenshotRequest tells a person exactly which screen to capture and what must be visible. You have not seen the screen: describe only what the source says is there, and never make up buttons or menus.");
        sb.AppendLine("  One screenshot is one screen at one moment. When the narration moves to another screen, window, menu, or web page, start a new scene with its own screenshot. Never ask for two screens, a before and after, or a sequence in one request.");
        sb.AppendLine("  A finished result shown in stages, such as a question, its answer, and what comes next, is one scene per stage.");
        sb.AppendLine("  Never ask for a screen that only exists to carry a message, such as a warning box you have not been told about. Use a list scene for advice that has no screen.");
        sb.AppendLine($"  parts holds 1 to 3 labels, shown one after another. Each text is at most {MaxLessonLabelWords} words and says what to do or notice, such as Click Continue.");
        sb.AppendLine("- title: heading is the subject. subheading is an optional second line, with subheadingCue.");
        sb.AppendLine("- chapter: opens a step. heading names the step. Do not number it; numbers are added for you.");
        sb.AppendLine($"- list: heading, and 2 to {MaxLessonListItems} parts. marker is number for steps, check for things that are done or allowed, cross for things that are not.");
        sb.AppendLine("- columns: compares exactly two things. Each part's text is a column heading and its lines are the points under it.");
        sb.AppendLine("- drag_to_target: one thing moves onto another, such as a file into a folder. Use it, not a screenshot, whenever the narration says to drag. itemLabel, targetLabel, and motionCue for when it moves.");
        sb.AppendLine("- connect_nodes: two things become connected. Use it to explain an idea about two things joining, such as a plug. itemLabel, targetLabel, and motionCue for when they connect.");
        sb.AppendLine("- pictures describes the pictures a card needs, such as an app's icon: for drag_to_target and connect_nodes the item's picture then the target's, for title and list at most one. Use the same words each time you ask for the same picture. Leave it empty when the words are enough.");
        sb.AppendLine();
        sb.AppendLine("Cues:");
        sb.AppendLine("- A cue is the phrase in this scene's narration at which the part appears. Copy 2 to 5 words in a row, exactly as they are in the narration of the same scene. Cues follow the order of the narration, and no two parts share one.");
        sb.AppendLine("- Never show a full sentence the narration is also reading out. Labels and list items are short versions of what is said.");
        sb.AppendLine();
        sb.AppendLine("Grounding and copy rules:");
        if (fromScript)
        {
            sb.AppendLine("- <operator_script> is numbered, one spoken sentence per line. The wording is final. In scriptLines, give the numbers of the lines each scene speaks, in order. Use every line once, in the script's order, and never repeat one. Leave narrationText empty: it is filled in from the lines.");
            sb.AppendLine("- Every scene, cards included, needs at least one line. When the script's order differs from the lesson order above, keep the script's order.");
            sb.AppendLine("- Lines marked as headings are not spoken. Use them as chapter headings.");
        }
        else
        {
            sb.AppendLine("- Leave scriptLines empty and write narrationText for every scene.");
            sb.AppendLine("- Ground EVERY step, screen, feature, price, and limit strictly in <source_page>, <project_brief>, and <rag_evidence>. Never invent facts. If the source does not explain a step, leave that step out.");
        }
        sb.AppendLine("- NEVER use em dashes, en dashes, or hyphens as dashes. Use commas, colons, or periods.");
        sb.AppendLine("- Always say \"small businesses\"; never write \"SMB\" or \"SMBs\".");
        if (!string.IsNullOrWhiteSpace(brandProfile?.CanonicalBrandName))
            sb.AppendLine($"- Always spell the brand name exactly as \"{brandProfile.CanonicalBrandName.Trim()}\".");
        foreach (var rule in policyRules.Where(r => r.IsActive && (r.PlatformScope is null || string.Equals(r.PlatformScope, PostPlatforms.YouTube, StringComparison.OrdinalIgnoreCase))))
        {
            var hint = string.IsNullOrWhiteSpace(rule.ReplacementOrHint) ? rule.Pattern : rule.ReplacementOrHint;
            sb.AppendLine($"- Brand policy ({rule.RuleType}, {rule.Severity}): {hint}");
        }

        return sb.ToString();
    }

    internal sealed record NumberedScript(string Prompt, IReadOnlyList<string> Lines);

    /// <summary>Numbers every spoken sentence of a script, so scenes can refer to sentences and never retype them.</summary>
    internal static NumberedScript NumberScript(string scriptText)
    {
        var lines = new List<string>();
        var prompt = new StringBuilder();
        string? lastHeading = null;
        foreach (var segment in ParseScriptSegments(scriptText))
        {
            if (segment.Heading is { } heading && !string.Equals(heading, lastHeading, StringComparison.Ordinal))
            {
                prompt.AppendLine(CultureInfo.InvariantCulture, $"(heading, not spoken) {heading}");
                lastHeading = heading;
                if (string.Equals(heading, segment.Body, StringComparison.Ordinal)) continue;
            }

            foreach (var sentence in SentenceBoundaryPattern().Split(segment.Body).Select(SanitizeGeneratedCopy).Where(s => s.Length > 0))
            {
                lines.Add(sentence);
                prompt.AppendLine(CultureInfo.InvariantCulture, $"{lines.Count}. {sentence}");
            }
        }

        return new NumberedScript(prompt.ToString().TrimEnd(), lines);
    }

    /// <summary>
    /// The sentences each scene speaks, as script line numbers. Every line is spoken exactly once and in order,
    /// whatever the model returned: a line it skipped goes to the scene before it, and a repeat is ignored.
    /// </summary>
    internal static IReadOnlyList<IReadOnlyList<int>> AssignScriptLines(
        IReadOnlyList<IReadOnlyList<int>?> requested,
        int lineCount)
    {
        var assigned = requested.Select(_ => new List<int>()).ToList();
        if (assigned.Count == 0) return assigned;

        var next = 1;
        var last = 0;
        for (var scene = 0; scene < requested.Count; scene++)
        {
            foreach (var line in (requested[scene] ?? []).Where(l => l <= lineCount).Order())
            {
                if (line < next) continue;
                while (next < line) assigned[last].Add(next++);
                assigned[scene].Add(next++);
                last = scene;
            }
        }

        while (next <= lineCount) assigned[last].Add(next++);
        return assigned;
    }

    internal static List<VideoSceneDto> BuildLessonScenes(
        IReadOnlyList<GeneratedLessonScene> generated,
        IReadOnlyList<string>? scriptLines)
    {
        var raw = generated.Where(s => s is not null).Take(MaxLessonScenes).ToList();
        var narrations = scriptLines is null
            ? raw.Select(s => SanitizeGeneratedCopy(s.NarrationText)).ToList()
            : AssignScriptLines([.. raw.Select(s => (IReadOnlyList<int>?)s.ScriptLines)], scriptLines.Count)
                .Select(numbers => string.Join(" ", numbers.Select(n => scriptLines[n - 1])))
                .ToList();

        var spoken = raw.Select((scene, i) => (Scene: scene, Narration: narrations[i]))
            .Where(x => x.Narration.Length > 0)
            .ToList();
        var stepCount = spoken.Count(x => KindOf(x.Scene) == "chapter");

        var scenes = new List<VideoSceneDto>(spoken.Count);
        var step = 0;
        var chapterTitle = "Welcome";
        for (var i = 0; i < spoken.Count; i++)
        {
            var (scene, narration) = spoken[i];
            var kind = KindOf(scene);
            var heading = SanitizeGeneratedCopy(CleanText(scene.Heading, CleanText(scene.ChapterTitle, $"Scene {i + 1}")));
            if (kind == "chapter")
            {
                step++;
                chapterTitle = heading;
            }
            else if (!string.IsNullOrWhiteSpace(scene.ChapterTitle))
            {
                chapterTitle = SanitizeGeneratedCopy(scene.ChapterTitle);
            }

            scenes.Add(new VideoSceneDto(
                SceneId: $"scene-{i + 1}",
                ChapterTitle: chapterTitle,
                NarrationText: narration,
                VisualPreset: VideoVisualPresets.ScreenClip,
                Layers: kind == "screenshot" ? [ScreenshotLayer(scene)] : CardLayers(scene, kind, heading, step, stepCount, i == 0),
                ShortCandidate: false,
                EstimatedDurationMs: EstimateDurationMs(narration)));
        }

        return scenes;
    }

    private static string KindOf(GeneratedLessonScene scene)
    {
        var kind = (scene.Kind ?? string.Empty).Trim().ToLowerInvariant();
        if (kind == "columns" && Parts(scene).Count != 2) return "list";
        if (kind is "drag_to_target" or "connect_nodes"
            && (string.IsNullOrWhiteSpace(scene.ItemLabel) || string.IsNullOrWhiteSpace(scene.TargetLabel)))
        {
            return "list";
        }

        return LessonSceneKinds.Contains(kind, StringComparer.Ordinal) ? kind : "screenshot";
    }

    private static List<GeneratedLessonPart> Parts(GeneratedLessonScene scene) =>
        (scene.Parts ?? []).Where(p => p is not null && SanitizeGeneratedCopy(p.Text).Length > 0).ToList();

    private static VideoSceneLayerDto ScreenshotLayer(GeneratedLessonScene scene)
    {
        var props = new Dictionary<string, object>
        {
            ["request"] = SanitizeGeneratedCopy(CleanText(scene.ScreenshotRequest, CleanText(scene.Heading, "The screen this scene describes."))),
            ["callouts"] = Parts(scene).Take(3).Select(p => WithCue(new() { ["label"] = SanitizeGeneratedCopy(p.Text) }, p.Cue)).ToList(),
        };
        return new VideoSceneLayerDto(Kind: ScreenImageLayerKind, Props: JsonSerializer.SerializeToElement(props, SchemaJsonOpts));
    }

    private static List<VideoSceneLayerDto> CardLayers(
        GeneratedLessonScene scene,
        string kind,
        string heading,
        int step,
        int stepCount,
        bool first)
    {
        var pictures = (scene.Pictures ?? []).Select(SanitizeGeneratedCopy).Where(p => p.Length > 0)
            .Take(kind is "drag_to_target" or "connect_nodes" ? 2 : kind is "title" or "list" ? 1 : 0)
            .ToList();
        var parts = Parts(scene);
        var props = new Dictionary<string, object> { ["template"] = kind };
        if (first) props["music"] = true;

        switch (kind)
        {
            case "title":
                if (SanitizeGeneratedCopy(scene.Subheading) is { Length: > 0 } subheading)
                {
                    props["subheading"] = subheading;
                    if (TrimOrNull(scene.SubheadingCue) is { } subheadingCue) props["subheadingCue"] = subheadingCue;
                }
                break;
            case "chapter":
                props["step"] = step;
                props["stepCount"] = stepCount;
                break;
            case "columns":
                props["columns"] = parts.Select(p => WithCue(
                    new()
                    {
                        ["heading"] = SanitizeGeneratedCopy(p.Text),
                        ["items"] = (p.Lines ?? []).Select(SanitizeGeneratedCopy).Where(l => l.Length > 0).Take(MaxLessonListItems).ToList(),
                    },
                    p.Cue)).ToList();
                break;
            case "drag_to_target":
            case "connect_nodes":
                props["item"] = Node(scene.ItemLabel, pictures.Count > 0 ? 0 : null);
                props["target"] = Node(scene.TargetLabel, pictures.Count > 1 ? 1 : null);
                WithCue(props, scene.MotionCue);
                break;
            default:
                props["items"] = (parts.Count > 0 ? parts : [new GeneratedLessonPart(heading, string.Empty, string.Empty, [])])
                    .Take(MaxLessonListItems)
                    .Select(p => WithCue(
                        new()
                        {
                            ["text"] = SanitizeGeneratedCopy(p.Text),
                            ["marker"] = p.Marker is "check" or "cross" ? p.Marker : "number",
                        },
                        p.Cue)).ToList();
                break;
        }

        if (kind is "title" or "list" && pictures.Count > 0) props["image"] = 0;

        return
        [
            new VideoSceneLayerDto(Kind: LessonCardLayerKind, Text: heading, Props: JsonSerializer.SerializeToElement(props, SchemaJsonOpts)),
            .. pictures.Select(request => new VideoSceneLayerDto(
                Kind: LessonImageLayerKind,
                Props: JsonSerializer.SerializeToElement(new { request }, SchemaJsonOpts))),
        ];
    }

    private static Dictionary<string, object> Node(string label, int? picture)
    {
        var node = new Dictionary<string, object> { ["label"] = SanitizeGeneratedCopy(label) };
        if (picture is { } index) node["image"] = index;
        return node;
    }

    /// <summary>The same cleanup as the narration, so a cue copied from it still matches.</summary>
    private static Dictionary<string, object> WithCue(Dictionary<string, object> part, string? cue)
    {
        if (SanitizeGeneratedCopy(cue) is { Length: > 0 } clean) part["cue"] = clean;
        return part;
    }

    internal sealed record GeneratedLessonOutput(
        string Title,
        string Description,
        List<string> Tags,
        List<GeneratedLessonScene> Scenes);

    internal sealed record GeneratedLessonScene(
        string Kind,
        string ChapterTitle,
        List<int> ScriptLines,
        string NarrationText,
        string Heading,
        string Subheading,
        string SubheadingCue,
        string ScreenshotRequest,
        List<GeneratedLessonPart> Parts,
        string ItemLabel,
        string TargetLabel,
        string MotionCue,
        List<string> Pictures);

    internal sealed record GeneratedLessonPart(string Text, string Cue, string Marker, List<string> Lines);
}

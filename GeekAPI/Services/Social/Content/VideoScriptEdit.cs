using System.Text.Json;
using System.Text.Json.Nodes;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.ContentCreator.Guardrail;

namespace GeekAPI.Services.Social.Content;

/// <summary>A person's own changes to a saved video script, as the browser sends them.</summary>
/// <param name="VersionId">The version they were looking at. A save over a newer one is refused.</param>
public sealed record VideoScriptEdit(
    Guid VersionId, string? Title, IReadOnlyList<VideoScriptSceneEdit>? Scenes, string? Caption);

/// <summary>One scene as a person left it. <see cref="From"/> is a source the script already named, or "You".</summary>
public sealed record VideoScriptSceneEdit(string? Say, string? OnScreen, string? Show, string? From);

/// <summary>
/// Puts a person's changes into a saved script. What a person cannot change stays as it was saved: the length,
/// shape and camera it was written for, the target, the warnings it was written with and any image prompt. The
/// times, the words and the seconds are worked out again from what is said.
/// </summary>
public static class VideoScriptEdits
{
    /// <summary>What a scene a person wrote themselves is from.</summary>
    public const string FromYou = "You";

    internal const int MaxScenes = 60;
    internal const int MaxText = 2000;
    internal const int MaxTitle = 200;

    /// <summary>The script with the changes in it, or why they cannot be saved.</summary>
    public static (string? BodyJson, string? Refusal) Apply(string savedBodyJson, VideoScriptEdit edit)
    {
        if (JsonNode.Parse(savedBodyJson) is not JsonObject saved || saved["scenes"] is not JsonArray savedScenes)
            return (null, "The saved script could not be read, so nothing was saved over it.");

        var title = edit.Title?.Trim() ?? string.Empty;
        if (title.Length == 0) return (null, "A script needs a title.");
        if (title.Length > MaxTitle) return (null, $"The title is longer than {MaxTitle} characters.");

        var scenes = edit.Scenes ?? [];
        if (scenes.Count == 0) return (null, "A script needs at least one scene.");
        if (scenes.Count > MaxScenes) return (null, $"A script has at most {MaxScenes} scenes.");

        var caption = edit.Caption?.Trim() ?? string.Empty;
        if (caption.Length > MaxText) return (null, $"The caption is longer than {MaxText} characters.");

        var named = savedScenes
            .Select(scene => scene?["from"]?.GetValue<string>())
            .OfType<string>()
            .Append(FromYou)
            .ToHashSet(StringComparer.Ordinal);

        var kept = new JsonArray();
        var words = 0;
        var number = 0;
        foreach (var scene in scenes)
        {
            number++;
            var say = scene.Say?.Trim() ?? string.Empty;
            if (say.Length == 0) return (null, $"Scene {number} says nothing.");
            var onScreen = scene.OnScreen?.Trim() ?? string.Empty;
            var show = scene.Show?.Trim() ?? string.Empty;
            if (say.Length > MaxText || onScreen.Length > MaxText || show.Length > MaxText)
                return (null, $"Scene {number} has a part longer than {MaxText} characters.");
            if (scene.From is not { } from || !named.Contains(from))
                return (null, $"Scene {number} is marked as from something this script was not written from.");

            kept.Add(new JsonObject
            {
                ["startSeconds"] = GccVideoScript.SecondsFor(words),
                ["say"] = say,
                ["onScreen"] = onScreen,
                ["show"] = show,
                ["from"] = from,
            });
            words += GccDraftGuard.WordCount(say);
        }

        saved["title"] = title;
        saved["hook"] = kept[0]!["say"]!.GetValue<string>();
        saved["scenes"] = kept;
        saved["caption"] = caption;
        saved["words"] = words;
        saved["seconds"] = GccVideoScript.SecondsFor(words);
        return (saved.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web)), null);
    }
}

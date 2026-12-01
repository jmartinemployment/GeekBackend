namespace GeekAPI.Services.ContentCreator;

/// <summary>How a person asked for a video script to be written, as a browser sends it.</summary>
/// <param name="Length">"short" or "long".</param>
/// <param name="Shape">"tall" or "wide".</param>
/// <param name="OnCamera">"me" or "voiceOnly".</param>
/// <param name="Research">The sites it may read, by address or host. Omitted is all the research behind the
/// page; empty is none.</param>
public sealed record GccVideoScriptRequest(
    string? Length, string? Shape, string? OnCamera, IReadOnlyList<string>? Research = null)
{
    /// <summary>
    /// What was asked for, or why it cannot be written. Null and null when nothing was asked for, which is
    /// what Content Creator writes. A choice that is left out is refused: a script of a length nobody chose
    /// is not a default, it is a guess.
    /// </summary>
    public static (GccVideoScriptOptions? Options, string? Refusal) Read(
        GccVideoScriptRequest? request, IReadOnlyList<string> requestedTypes)
    {
        if (request is null) return (null, null);
        if (!requestedTypes.Any(GccVideoScript.IsType))
            return (null, "Refused: choices were sent for a video script, and no video script was asked for. Nothing was written.");

        if (Chosen<GccVideoLength>(request.Length) is not { } length)
            return (null, "Refused: choose the video script's length, short or long. Nothing was written.");
        if (Chosen<GccVideoShape>(request.Shape) is not { } shape)
            return (null, "Refused: choose the video script's shape, tall or wide. Nothing was written.");
        if (Chosen<GccVideoOnCamera>(request.OnCamera) is not { } onCamera)
            return (null, "Refused: choose who is on camera in the video script, me or voiceOnly. Nothing was written.");

        return (new GccVideoScriptOptions(length, shape, onCamera, request.Research), null);
    }

    /// <summary>The choice by its name, in any case. Never by its number, which Enum.TryParse would also take.</summary>
    private static T? Chosen<T>(string? name) where T : struct, Enum =>
        Enum.GetNames<T>().FirstOrDefault(known => string.Equals(known, name?.Trim(), StringComparison.OrdinalIgnoreCase)) is { } found
            ? Enum.Parse<T>(found)
            : null;
}

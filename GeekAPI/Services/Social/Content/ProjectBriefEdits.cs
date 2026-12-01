using System.Text.Json;
using System.Text.Json.Nodes;

namespace GeekAPI.Services.Social.Content;

/// <summary>A person's changes to a project's Brief: the version they were looking at, and only the fields they changed.</summary>
public sealed record ProjectBriefEdit(int Version, IReadOnlyDictionary<string, string?>? Changes);

/// <summary>
/// Puts a person's changes into a project's Brief. Only the named fields are written; everything else in the Brief,
/// the parts GeekSocial does not show among them, stays exactly as Content Creator saved it. A choice is one of
/// Content Creator's own, or blank.
/// </summary>
public static class ProjectBriefEdits
{
    internal const int MaxText = 4000;

    /// <summary>The fields GeekSocial shows, each with the values its list has, or null for a person's own words.</summary>
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>?> Fields =
        new Dictionary<string, IReadOnlyList<string>?>(StringComparer.Ordinal)
        {
            ["primaryIntent"] = ["informational", "navigational", "commercial_investigation", "transactional"],
            ["secondaryIntent"] = ["local", "freebies", "comparison"],
            ["buyingStage"] = ["awareness", "consideration", "action"],
            ["audienceSegment"] = ["affinity", "in_market", "life_events", "detailed_demographics", "your_data", "custom"],
            ["angle"] = ["comparative", "problem_solution", "case_study_data", "ultimate_guide"],
            ["toneOfVoice"] = ["consultant_professional", "informational_instructional", "commercial_balanced"],
            ["audienceNotes"] = null,
            ["coreProblem"] = null,
            ["automationToPitch"] = null,
        };

    /// <summary>The two that are saved inside the Brief's niche framing, for the whole category.</summary>
    private static readonly IReadOnlySet<string> Framing =
        new HashSet<string>(StringComparer.Ordinal) { "coreProblem", "automationToPitch" };

    /// <summary>The Brief with the changes in it, or why they cannot be saved.</summary>
    public static (string? BriefJson, string? Refusal) Apply(string? savedBriefJson, IReadOnlyDictionary<string, string?>? changes)
    {
        if (changes is null || changes.Count == 0) return (null, "Nothing was changed, so nothing was saved.");

        if (string.IsNullOrWhiteSpace(savedBriefJson))
            return (null, "This project has no saved Brief yet. Write it in Content Creator first.");
        if (JsonNode.Parse(savedBriefJson) is not JsonObject brief)
            return (null, "The saved Brief could not be read, so nothing was saved over it.");

        foreach (var (field, sent) in changes)
        {
            if (!Fields.TryGetValue(field, out var allowed)) return (null, $"The Brief has no field called {field} here.");
            var value = sent?.Trim() ?? string.Empty;
            if (value.Length > MaxText) return (null, $"{field} is longer than {MaxText} characters.");
            if (allowed is not null && value.Length > 0 && !allowed.Contains(value, StringComparer.Ordinal))
                return (null, $"{value} is not one of the choices for {field}.");

            var target = brief;
            if (Framing.Contains(field))
            {
                if (brief["nicheFraming"] is null) brief["nicheFraming"] = new JsonObject();
                if (brief["nicheFraming"] is not JsonObject framing)
                    return (null, "The saved Brief's framing could not be read, so nothing was saved over it.");
                target = framing;
            }

            target[field] = value;
            // The names older Briefs used, read before these when they are still there.
            if (field == "primaryIntent") brief.Remove("intent");
            if (field == "audienceSegment") brief.Remove("audiencePrimary");
            if (field == "audienceNotes")
            {
                brief.Remove("audienceDetail");
                brief.Remove("audienceExclude");
            }
        }

        return (brief.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web)), null);
    }
}

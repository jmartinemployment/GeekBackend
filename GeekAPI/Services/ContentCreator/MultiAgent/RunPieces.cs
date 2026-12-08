using System.Text.Json;
using System.Text.Json.Serialization;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekApplication.Models.ContentCreator.MultiAgent;

namespace GeekAPI.Services.ContentCreator.MultiAgent;

/// <summary>
/// What a run is asked to make and where it goes (Geek-Social-v2 plans/screens.md, Stage 2 item 1): each short kind ticked with its count,
/// the places ticked, the published page its short pieces link to when the run does not start from one, and the CTA its ads point to.
/// Checked by <see cref="Check"/> before a run is written, kept on the run as <c>agent_runs.pieces</c>, and read back by
/// <see cref="Of"/> for every phase. A run written before the choice existed (<c>pieces</c> null) reads as what its source fixed:
/// one LinkedIn text post, one carousel, and a script, or a video's 3 to 5 Shorts for YouTube (<see cref="Fixed"/>).
/// </summary>
public sealed record RunPieces(IReadOnlyDictionary<string, int> Counts, IReadOnlyList<string> Places, Guid? LinkPageId, Guid? CtaId)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>A run written before 0116, which makes what its source fixed and lets the Shorts agent choose 3 to 5 Shorts.</summary>
    public bool FixedBySource { get; private init; }

    public int CountOf(string kind) => Counts.TryGetValue(kind, out var count) ? count : 0;

    public bool Makes(string kind) => CountOf(kind) > 0;

    public bool GoesTo(string place) => Places.Contains(place);

    /// <summary>The ticked places that take <paramref name="kind"/>, in the order <see cref="AgentRunPlaces.Taking"/> lists them.</summary>
    public IReadOnlyList<string> PlacesOf(string kind) => AgentRunPlaces.Taking(kind).Where(Places.Contains).ToList();

    /// <summary>The ticked social places a graphic is posted to, each with its caption.</summary>
    public IReadOnlyList<string> GraphicSocialPlaces => PlacesOf(AgentRunPieceKinds.Graphic).Where(AgentRunPlaces.Social.Contains).ToList();

    /// <summary>The ticked ad places a graphic is the ad on, each with its ad words.</summary>
    public IReadOnlyList<string> GraphicAdPlaces => PlacesOf(AgentRunPieceKinds.Graphic).Where(AgentRunPlaces.Ads.Contains).ToList();

    /// <summary>How many Shorts the Shorts agent cuts: the count asked, or 3 to 5 of its choosing on a run fixed by its source.</summary>
    public (int Min, int Max) ShortsWanted =>
        FixedBySource ? (RepurposingOutputLimits.MinShorts, RepurposingOutputLimits.MaxShorts) : (CountOf(AgentRunPieceKinds.ShortVideo), CountOf(AgentRunPieceKinds.ShortVideo));

    /// <summary>The run's choices as <c>agent_runs.pieces</c> keeps them and <c>GET agent-runs/{id}</c> answers them.</summary>
    /// <summary>
    /// The address the short pieces link to when the run starts from a page of the person's site (Step 2c): the page itself, as its crawl
    /// read it. Null otherwise.
    /// </summary>
    public string? LinkUrl { get; init; }

    public JsonElement ToJson() => JsonSerializer.SerializeToElement(new Stored(
        AgentRunPieceKinds.All.Where(Makes).ToDictionary(kind => kind, CountOf), Places, LinkPageId, CtaId, LinkUrl), Web);

    /// <summary>What a run was asked to make, or a <see cref="RepurposeStepException"/> when what it keeps cannot be read.</summary>
    public static RunPieces Of(AgentRun run)
    {
        if (run.Pieces is not { ValueKind: JsonValueKind.Object } pieces) return Fixed(run.SourceType);
        Stored? stored;
        try
        {
            stored = pieces.Deserialize<Stored>(Web);
        }
        catch (JsonException ex)
        {
            throw new RepurposeStepException($"Workflow {run.Id}'s pieces cannot be read: {ex.Message}", inner: ex);
        }

        if (stored?.Counts is null || stored.Places is null)
            throw new RepurposeStepException($"Workflow {run.Id}'s pieces name no counts or no places.");
        var (checkedPieces, refusal) = Check(run.SourceType, stored.Counts, stored.Places, stored.LinkPageId, stored.CtaId);
        return checkedPieces is null
            ? throw new RepurposeStepException($"Workflow {run.Id}'s pieces are not a run's: {refusal}")
            : checkedPieces with { LinkUrl = stored.LinkUrl };
    }

    /// <summary>What a run written before 0116 makes: what its source fixed then.</summary>
    public static RunPieces Fixed(string sourceType) =>
        new(sourceType == AgentRunSourceTypes.Video
                ? new Dictionary<string, int> { [AgentRunPieceKinds.TextPost] = 1, [AgentRunPieceKinds.Carousel] = 1, [AgentRunPieceKinds.ShortVideo] = RepurposingOutputLimits.MinShorts }
                : new Dictionary<string, int> { [AgentRunPieceKinds.TextPost] = 1, [AgentRunPieceKinds.Carousel] = 1, [AgentRunPieceKinds.VideoScript] = 1 },
            sourceType == AgentRunSourceTypes.Video ? [AgentRunPlaces.LinkedIn, AgentRunPlaces.YouTube] : [AgentRunPlaces.LinkedIn], null, null)
        {
            FixedBySource = true,
        };

    /// <summary>
    /// The pieces a run of <paramref name="sourceType"/> is asked for, or the refusal, naming the field: a count outside 1 to 10, a Short
    /// video outside 3 to 5 or on any start but a video, no short piece at all, a ticked kind no ticked place takes (the script aside, since
    /// it goes nowhere), and a ticked place nothing ticked goes to. A CTA is checked against the library by the starter, which reads it.
    /// </summary>
    public static (RunPieces? Pieces, string? Refusal) Check(
        string sourceType, IReadOnlyDictionary<string, int>? counts, IReadOnlyList<string>? places, Guid? linkPageId, Guid? ctaId)
    {
        if (counts is null || counts.Count == 0)
            return Refused($"counts names no short piece; tick at least one of {Listed(AgentRunPieceKinds.All)}.");
        foreach (var (kind, count) in counts)
        {
            if (!AgentRunPieceKinds.All.Contains(kind))
                return Refused($"counts.{kind} is not a kind of short piece; the kinds are {Listed(AgentRunPieceKinds.All)}.");
            if (kind == AgentRunPieceKinds.ShortVideo)
            {
                if (sourceType != AgentRunSourceTypes.Video)
                    return Refused("counts.short_video is for a run that starts from a video: Shorts are cut from the video, and this run has none.");
                if (count is < RepurposingOutputLimits.MinShorts or > RepurposingOutputLimits.MaxShorts)
                    return Refused($"counts.short_video is {count}; a video is cut into {RepurposingOutputLimits.MinShorts} to {RepurposingOutputLimits.MaxShorts} Shorts.");
            }
            else if (count is < AgentRunPieceKinds.MinCount or > AgentRunPieceKinds.MaxCount)
            {
                return Refused($"counts.{kind} is {count}; a count is {AgentRunPieceKinds.MinCount} to {AgentRunPieceKinds.MaxCount}.");
            }
        }

        var ticked = places ?? [];
        foreach (var place in ticked)
        {
            if (!AgentRunPlaces.All.Contains(place))
                return Refused($"places holds \"{place}\", which is not a place; the places are {Listed(AgentRunPlaces.All)}.");
        }
        if (ticked.GroupBy(p => p, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice)
            return Refused($"places names {twice.Key} twice.");

        foreach (var kind in AgentRunPieceKinds.All.Where(counts.ContainsKey))
        {
            var takers = AgentRunPlaces.Taking(kind);
            if (takers.Count > 0 && !takers.Any(ticked.Contains))
                return Refused($"counts.{kind} is ticked, but places ticks none of the places that take it: {Listed(takers.Select(AgentRunPlaces.NameOf))}.");
        }
        foreach (var place in ticked)
        {
            if (!counts.Keys.Any(kind => AgentRunPlaces.Takes(place, kind)))
            {
                var takes = AgentRunPieceKinds.All.Where(kind => AgentRunPlaces.Takes(place, kind)).Select(KindName);
                return Refused($"places.{place} is ticked, but nothing ticked goes there: {AgentRunPlaces.NameOf(place)} takes {Listed(takes)}.");
            }
        }

        if (linkPageId == Guid.Empty) return Refused("linkPageId cannot be empty.");
        if (ctaId == Guid.Empty) return Refused("ctaId cannot be empty.");
        var ads = counts.ContainsKey(AgentRunPieceKinds.Graphic) && ticked.Any(AgentRunPlaces.Ads.Contains);
        if (ads && ctaId is null)
            return Refused("ctaId is required: graphics go to Meta ads or Google ads, and an ad points to a CTA. Choose an active CTA for the ads.");
        if (!ads && ctaId is not null)
            return Refused("ctaId is for the ads, and no graphic goes to Meta ads or Google ads in this run.");

        return (new RunPieces(new Dictionary<string, int>(counts, StringComparer.Ordinal), ticked.ToList(), linkPageId, ctaId), null);
    }

    /// <summary>A kind as the screens name it.</summary>
    public static string KindName(string kind) => kind switch
    {
        AgentRunPieceKinds.TextPost => "text posts",
        AgentRunPieceKinds.Graphic => "graphics",
        AgentRunPieceKinds.Carousel => "carousels",
        AgentRunPieceKinds.VideoScript => "video scripts",
        AgentRunPieceKinds.ShortVideo => "Short videos",
        _ => kind,
    };

    private static string Listed(IEnumerable<string> items)
    {
        var all = items.ToList();
        return all.Count <= 1 ? string.Concat(all) : $"{string.Join(", ", all.Take(all.Count - 1))} and {all[^1]}";
    }

    private static (RunPieces?, string?) Refused(string refusal) => (null, refusal);

    private sealed record Stored(
        [property: JsonPropertyName("counts")] IReadOnlyDictionary<string, int>? Counts,
        [property: JsonPropertyName("places")] IReadOnlyList<string>? Places,
        [property: JsonPropertyName("linkPageId")] Guid? LinkPageId,
        [property: JsonPropertyName("ctaId")] Guid? CtaId,
        [property: JsonPropertyName("linkUrl"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LinkUrl = null);
}

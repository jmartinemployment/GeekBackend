using System.Text.Json;
using System.Text.Json.Nodes;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Sending;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>
/// The Planner's edit of a daily or campaign draft (Jeff, 10 Dec 2026: "Can we change the Calendar to allow edits"). Every field is
/// optional, and one left out (or null) is left as it is: <see cref="BodyText"/> is the caption, <see cref="Headline"/> the headline
/// drawn on the graphic (the draft's <c>title</c>), and <see cref="Callout"/> the words on the starburst (a campaign draft's
/// <c>callout</c>; a daily draft's starburst words, kept in its <c>graphic.burst</c>).
/// </summary>
public sealed record DraftEditRequest(string? BodyText = null, string? Headline = null, string? Callout = null);

/// <summary>A draft's graphic drawn again and staged on the media server, recorded and not yet stored, and what it is made of now.</summary>
public sealed record RedrawnGraphic(Guid MediaId, JsonElement Graphic);

/// <summary>
/// One draft's graphic drawn again, as a day is drawn again (<see cref="CampaignDays.RedrawAsync"/>, <see cref="DailyPostDays.RedrawAsync"/>):
/// the same renderer, the same art, the same file naming. Kept behind an interface so the edit's rules are tested without a media server.
/// </summary>
public interface IDraftGraphics
{
    /// <summary>The link a campaign graphic prints at its foot: the tool page in full when it answers there, otherwise null (the site's address).</summary>
    Task<string?> FootAddressAsync(string toolPageUrl, CancellationToken ct);

    /// <summary>Draws <paramref name="draft"/>'s graphic with <paramref name="words"/> and stages it, or says why it could not.</summary>
    Task<Result<RedrawnGraphic>> DrawAsync(Guid workspaceId, AgentRunDraft draft, DailyPostWords words, CancellationToken ct);

    /// <summary>Takes back a graphic staged for an edit that was not written. A graphic a written draft names is kept.</summary>
    Task AbandonAsync(Guid workspaceId, Guid mediaId);
}

/// <summary>What an edit comes to before anything is drawn or written: the words the draft will carry, and whether they change what is drawn.</summary>
public sealed record PlannedEdit(DailyPostWords Words, string? Callout, string? ToolPage, bool Changed, bool Redraws);

/// <summary>
/// A daily or campaign draft's words changed in the Planner (Jeff, 10 Dec 2026), held to the same copy rules its writer is held to
/// (<see cref="DailyPostWriter.CampaignProblems"/> for a campaign draft, with its day's three callouts and its tool page;
/// <see cref="DailyPostWriter.ProblemsOf"/> for a daily one), the new words adding no figure the draft's own words do not hold. A new
/// headline or callout draws the graphic again (<see cref="IDraftGraphics"/>), a new file on the media server, the old one left there.
/// GeekRepository then writes the draft, and its post when it is scheduled, in one locked write (<see cref="IDailyDraftStore.EditAsync"/>,
/// <see cref="EditLimits"/>): the draft keeps its time, its day, its review and its approval, and its scheduled post publishes the edited
/// words and graphic. A missed or past draft's words change and it stays where it is: a move to a time ahead revives it. Nothing is
/// changed when a rule refuses, the graphic cannot be drawn, or the write is refused, and a graphic drawn for it is taken back.
/// </summary>
public sealed partial class EditedDrafts(
    IAgentRunDraftStore drafts,
    IDailyDraftStore daily,
    IDraftGraphics graphics,
    IPublishingNotifier postNotifier,
    IAgentRunNotifier notifier,
    ILogger<EditedDrafts> logger,
    DraftCopyValidator? validator = null,
    IPublishSchedule? schedule = null)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Edits the draft and answers it as it then stands, or why nothing was changed.</summary>
    public Task<Result<AgentRunDraft>> EditAsync(Guid workspaceId, Guid draftId, DraftEditRequest? request, CancellationToken ct) =>
        EditAsync(workspaceId, draftId, request, null, null, ct);

    /// <summary>
    /// Edits the draft, re-running UnifiedCopyGuardrail and enforcing the deterministic edit-invalidates-approval invariant:
    /// editing an approved draft reverts it to waiting, records approval_events, and cancels any linked un-sent scheduled post.
    /// </summary>
    public async Task<Result<AgentRunDraft>> EditAsync(
        Guid workspaceId, Guid draftId, DraftEditRequest? request, Guid? actorUserId, string? actorLabel, CancellationToken ct)
    {
        if (RequestProblem(request) is { } asked) return Refused(asked, StoreFailureCodes.InvalidRequest);
        var read = await drafts.GetAsync(workspaceId, draftId, ct).ConfigureAwait(false);
        if (!read.IsSuccess) return Refused(read.Error, read.ErrorCode);
        var draft = read.Value!;
        if (EditLimits.DraftRefusal(draft) is { } refusal) return Refused(refusal.Words, refusal.Code);

        var (edit, wordsProblem) = Plan(draft, request!);
        if (wordsProblem is not null) return Refused(wordsProblem, StoreFailureCodes.InvalidRequest);
        if (!edit!.Changed) return Result<AgentRunDraft>.Success(draft);

        // The link at the graphic's foot is checked live when the graphic is drawn again, as a day's redraw checks it; otherwise the words
        // are laid out with the link the graphic carries now.
        var address = draft.Method == AgentRunDraftMethods.CampaignPost
            ? edit.Redraws && edit.ToolPage is { } page ? await graphics.FootAddressAsync(page, ct).ConfigureAwait(false) : StoredAddress(draft)
            : null;
        var words = edit.Words with { Address = address };
        var problems = Problems(draft, edit with { Words = words });
        if (problems.Count > 0) return Refused(string.Join(" ", problems), StoreFailureCodes.InvalidRequest);

        RedrawnGraphic? drawn = null;
        if (edit.Redraws)
        {
            var made = await graphics.DrawAsync(workspaceId, draft, words, ct).ConfigureAwait(false);
            if (!made.IsSuccess)
                return Refused($"The new graphic could not be drawn and put on the media server, so nothing was changed: {made.Error}",
                    made.ErrorCode ?? StoreFailureCodes.MediaUnavailable);
            drawn = made.Value!;
        }

        var copyValidator = validator ?? new DraftCopyValidator();
        var validated = await copyValidator.ValidateAsync(
            workspaceId,
            draft.Platform,
            words.Headline,
            words.Caption,
            edit.Callout ?? draft.Callout,
            drawn?.MediaId ?? draft.MediaId,
            draft.CarouselSlides,
            draft.LinkUrl,
            ct).ConfigureAwait(false);
        if (!validated.IsSuccess)
        {
            if (drawn is not null) await graphics.AbandonAsync(workspaceId, drawn.MediaId).ConfigureAwait(false);
            return Refused(validated.Error, validated.ErrorCode);
        }

        var report = validated.Value!;
        var command = new EditDraftCommand(
            draft.UpdatedAt,
            words.Caption,
            words.Headline,
            edit.Callout,
            drawn?.MediaId,
            drawn?.Graphic,
            DraftCopyValidator.ToJson(report),
            report.ContentHash,
            actorUserId,
            actorLabel);
        var saved = await daily.EditAsync(workspaceId, draftId, command, ct).ConfigureAwait(false);
        if (!saved.IsSuccess)
        {
            // Nothing was written, so the graphic drawn for it is taken back; one a write that did land names is kept by the media rule.
            if (drawn is not null) await graphics.AbandonAsync(workspaceId, drawn.MediaId).ConfigureAwait(false);
            return Refused(saved.Error, saved.ErrorCode);
        }

        var removedIds = saved.Value!.RemovedPostIds is { Count: > 0 } many
            ? many
            : saved.Value.RemovedPostId is { } single ? [single] : Array.Empty<Guid>();
        foreach (var removedPostId in removedIds)
        {
            schedule?.Forget(removedPostId);
            await postNotifier.PostRemovedAsync(workspaceId, removedPostId, CancellationToken.None).ConfigureAwait(false);
        }

        if (saved.Value.EditedPost is { } post)
            await postNotifier.PostUpdatedAsync(workspaceId, post.Id, post.Status, CancellationToken.None).ConfigureAwait(false);
        await notifier.DraftUpdatedAsync(workspaceId, draftId, CancellationToken.None).ConfigureAwait(false);
        LogEdited(draftId, draft.Platform, words.Caption != draft.BodyText, words.Headline != draft.Title, drawn?.MediaId, saved.Value.EditedPost?.Id ?? saved.Value.RemovedPostId);
        return Result<AgentRunDraft>.Success(saved.Value.Draft);
    }

    /// <summary>Why the request cannot be followed as it is asked: nothing to change, or a part given empty.</summary>
    public static string? RequestProblem(DraftEditRequest? request)
    {
        if (request is null || (request.BodyText is null && request.Headline is null && request.Callout is null))
            return "An edit gives at least one of bodyText, headline and callout.";
        if (request.BodyText is { } caption && string.IsNullOrWhiteSpace(caption)) return "A caption cannot be empty.";
        if (request.Headline is { } headline && string.IsNullOrWhiteSpace(headline)) return "A headline cannot be empty.";
        if (request.Callout is { } callout && string.IsNullOrWhiteSpace(callout)) return "A callout cannot be empty.";
        return null;
    }

    /// <summary>
    /// The words the draft will carry once <paramref name="request"/> is followed, or why they cannot be read: the caption as the Planner
    /// shows it, given back whole or without its last lines (its Learn more line and closing lines are put back by code, as the writer's
    /// are); the headline; and the callout (a campaign draft's) or starburst words (a daily draft's). The line under the picture is kept.
    /// </summary>
    public static (PlannedEdit? Edit, string? Problem) Plan(AgentRunDraft draft, DraftEditRequest request)
    {
        var campaign = draft.Method == AgentRunDraftMethods.CampaignPost;
        var line = Field(draft, "line");
        if (line is null) return (null, $"The {DailyPostWriter.PlaceWords(draft.Platform)} draft keeps no record of its graphic's line, so it was not edited.");
        var burstNow = campaign ? draft.Callout ?? Field(draft, "burst") : Field(draft, "burst");
        if (burstNow is null) return (null, $"The {DailyPostWriter.PlaceWords(draft.Platform)} draft keeps no record of its starburst's words, so it was not edited.");

        var toolPage = CampaignDays.LandingOf(draft.BodyText);
        var caption = request.BodyText is { } given
            ? CaptionOf(given, toolPage)
            : toolPage is not null && draft.BodyText.Contains("https://", StringComparison.OrdinalIgnoreCase)
                ? CaptionOf(draft.BodyText, toolPage)
                : draft.BodyText;
        var headline = request.Headline?.Trim() ?? draft.Title ?? "";
        var burst = request.Callout?.Trim() ?? burstNow;
        var redraws = headline != (draft.Title ?? "") || burst != burstNow;
        var changed = redraws || caption != draft.BodyText;
        return (new PlannedEdit(new DailyPostWords(draft.Platform, headline, burst, line, caption), campaign ? burst : null, toolPage, changed, redraws), null);
    }

    /// <summary>The one line <see cref="DailyPostWriter.CampaignProblems"/> says of a day given one callout, which an edit of one draft is.</summary>
    internal static readonly string OneCalloutOfThree = $"Write exactly {CampaignVariants.All.Count} callouts, A, B and C.";

    /// <summary>
    /// Every rule the edited words break, as the writer of that kind of draft is held to them. A campaign draft: its place's words with its
    /// own callout, through <see cref="DailyPostWriter.CampaignProblems"/> (the copy rules with its tool page as the landing line, the
    /// caption's four blocks, the day's kind and tool, the callout's voice and length, and the graphic's layout with that callout), and its
    /// callout different from the day's other two. The other two drafts of its slot keep their own callouts and are not judged by this
    /// edit. A daily draft: <see cref="DailyPostWriter.ProblemsOf"/> with the landing line it carries. Figures are checked against the
    /// draft's own words as they stand, so an edit adds no figure.
    /// </summary>
    public static IReadOnlyList<string> Problems(AgentRunDraft draft, PlannedEdit edit)
    {
        var words = edit.Words;
        var line = Field(draft, "line") ?? "";
        if (draft.Method != AgentRunDraftMethods.CampaignPost)
        {
            var figures = $"{draft.BodyText}\n{draft.Title}\n{Field(draft, "burst")}\n{line}";
            return DailyPostWriter.ProblemsOf(words, figures, edit.ToolPage);
        }

        if (edit.ToolPage is not { } toolPage)
            return ["The campaign draft's caption names no tool page on its Learn more line, so its words cannot be checked."];
        if (draft.Tool is { } tool && CampaignDays.ToolPageProblem(tool, toolPage) is { } wrongPage) return [wrongPage];

        var callouts = DayCallouts(draft, words.Burst) ?? [];
        var figureSource = $"{draft.BodyText}\n{draft.Title}\n{line}\n{draft.Callout}\n{string.Join("\n", callouts)}";
        var day = new CampaignDayWords([new CampaignPlaceWords(draft.Platform, words.Headline, words.Line, words.Caption)], [words.Burst]);
        var variant = draft.Variant ?? CampaignVariants.A;
        var problems = DailyPostWriter.CampaignProblems(day, figureSource, toolPage, words.Address, draft.PostKind, draft.Tool)
            .Where(p => p != OneCalloutOfThree)
            .Select(p => p.Replace($"Callout {CampaignVariants.A} (", $"Callout {variant} (", StringComparison.Ordinal))
            .ToList();
        var own = DailyPostGraphics.BurstWords(words.Burst);
        for (var i = 0; i < callouts.Count; i++)
            if (CampaignVariants.All[i] != variant && string.Equals(DailyPostGraphics.BurstWords(callouts[i]), own, StringComparison.OrdinalIgnoreCase))
                problems.Add($"Callout {variant} (\"{words.Burst}\") is the same as callout {CampaignVariants.All[i]}; each is different.");
        return problems.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The caption as it is saved from the words the Planner gives back: its closing lines and its Learn more line taken off if they are
    /// there, then put back by code (<see cref="DailyPostCopyRules.WithClosing"/>), so the operator never types them and never loses them.
    /// </summary>
    public static string CaptionOf(string text, string? landingUrl)
    {
        var body = (text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var closing = DailyPostCopyRules.Closing.TrimStart('\n');
        if (body.EndsWith(closing, StringComparison.Ordinal)) body = body[..^closing.Length].TrimEnd();
        return DailyPostCopyRules.WithClosing(body, landingUrl);
    }

    /// <summary>
    /// The campaign day's three callouts, A, B and C, as the draft's graphic records them, with this draft's own replaced by
    /// <paramref name="callout"/>; null when the draft keeps no record of three.
    /// </summary>
    public static IReadOnlyList<string>? DayCallouts(AgentRunDraft draft, string callout)
    {
        var index = CampaignVariants.All.ToList().IndexOf(draft.Variant ?? "");
        if (index < 0 || draft.Graphic is not { ValueKind: JsonValueKind.Object } graphic || !graphic.TryGetProperty("callouts", out var recorded)
            || recorded.ValueKind != JsonValueKind.Array || recorded.GetArrayLength() != CampaignVariants.All.Count)
            return null;
        var callouts = recorded.EnumerateArray().Select(c => c.GetString() ?? "").ToList();
        callouts[index] = callout;
        return callouts;
    }

    /// <summary>
    /// What the draft's graphic is made of once drawn again with <paramref name="words"/>: its record as it was, with the headline, the
    /// starburst's words (and, on a campaign draft, its own place in the day's callouts), the link at its foot and the art replaced.
    /// </summary>
    public static JsonElement GraphicAfter(AgentRunDraft draft, DailyPostWords words, double heroShare, string logo, string mascot)
    {
        var graphic = draft.Graphic is { ValueKind: JsonValueKind.Object } kept && JsonNode.Parse(kept.GetRawText()) is JsonObject held ? held : new JsonObject();
        graphic["headline"] = words.Headline;
        graphic["burst"] = words.Burst;
        graphic["address"] = DailyPostGraphics.AddressOf(words);
        graphic["heroShare"] = Math.Round(heroShare, 3);
        graphic["logo"] = logo;
        graphic["mascot"] = mascot;
        var index = CampaignVariants.All.ToList().IndexOf(draft.Variant ?? "");
        if (draft.Method == AgentRunDraftMethods.CampaignPost && index >= 0 && graphic["callouts"] is JsonArray callouts && callouts.Count == CampaignVariants.All.Count)
            callouts[index] = words.Burst;
        return JsonSerializer.SerializeToElement(graphic, Web);
    }

    /// <summary>The link a campaign graphic prints at its foot now, as its record keeps it; null when it is the site's own address.</summary>
    private static string? StoredAddress(AgentRunDraft draft) =>
        Field(draft, "address") is { } stored && stored != DailyPostGraphics.Address ? stored : null;

    private static string? Field(AgentRunDraft draft, string name) =>
        draft.Graphic is { ValueKind: JsonValueKind.Object } graphic && graphic.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static Result<AgentRunDraft> Refused(string? error, string? code) => Result<AgentRunDraft>.Failure(
        string.IsNullOrWhiteSpace(error) ? "The draft could not be edited, and nothing said why." : error,
        code ?? StoreFailureCodes.StoreUnavailable);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Draft {DraftId} ({Platform}) edited: caption changed {Caption}, headline changed {Headline}, new graphic {MediaId}, post edited with it {PostId}.")]
    private partial void LogEdited(Guid draftId, string platform, bool caption, bool headline, Guid? mediaId, Guid? postId);
}

/// <summary>
/// <see cref="IDraftGraphics"/> over the daily posts' own renderer (<see cref="DailyPostGraphics"/>): the workspace's white logo and the
/// daily plan's robot, the same layout, the graphic's file named for the day the draft was written for, staged for no run.
/// </summary>
public sealed class DraftGraphics(DailyPostGraphics graphics, IDailyPostPlanStore plans, ToolPageLinks links) : IDraftGraphics
{
    public Task<string?> FootAddressAsync(string toolPageUrl, CancellationToken ct) => links.VerifiedAsync(toolPageUrl, ct);

    public async Task<Result<RedrawnGraphic>> DrawAsync(Guid workspaceId, AgentRunDraft draft, DailyPostWords words, CancellationToken ct)
    {
        // The robot is the daily plan's, as every daily and campaign graphic draws it; a plan that cannot be read is not guessed at.
        var listed = await plans.ListAsync(workspaceId, ct).ConfigureAwait(false);
        if (!listed.IsSuccess)
            return Result<RedrawnGraphic>.Failure($"The daily plan could not be read ({listed.Error}), so the robot to draw is not known.", listed.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
        var mascot = listed.Value!.OrderByDescending(p => p.Enabled).Select(p => p.MascotMediaId).FirstOrDefault(m => m is not null);
        if ((draft.WrittenFor ?? draft.PlannedFor) is not { } day)
            return Result<RedrawnGraphic>.Failure("The draft has no day, so its graphic was not drawn.", StoreFailureCodes.InvalidRequest);

        try
        {
            var art = await graphics.ArtAsync(workspaceId, mascot, ct).ConfigureAwait(false);
            var (mediaId, heroShare) = await graphics.StageAsync(workspaceId, words, art, day, ct, draft.Variant).ConfigureAwait(false);
            return Result<RedrawnGraphic>.Success(new RedrawnGraphic(mediaId, EditedDrafts.GraphicAfter(draft, words, heroShare, art.LogoName, art.MascotName)));
        }
        catch (DailyPostRefusal ex)
        {
            return Result<RedrawnGraphic>.Failure(ex.Message, StoreFailureCodes.MediaUnavailable);
        }
    }

    public Task AbandonAsync(Guid workspaceId, Guid mediaId) => graphics.AbandonAsync(workspaceId, mediaId);
}

using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.Social.Graphics;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>
/// An Ad drawn for the account it is posted to (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2a, Phase E; Jeff, 7 Dec 2026: the
/// rules make "the correct sized Ads when its posted"). Drawn from what its draft keeps (its words, shape and link, and its picture) at
/// the size and in the format the rule for the account's kind names, carrying the logo it names, and staged on the media server like
/// every file GeekAPI draws. It is drawn before the post's write, so that write holds only fast SQL, and that write marks it stored. An
/// Ad drafted before drafts kept what an Ad is made of is posted with the file it was drawn with.
/// </summary>
public sealed class AccountAds(ISocialAccountStore accounts, IAccountRuleStore rules, IWorkspaceLogoStore logos, DrawnMedia drawn)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Whether a draft is an Ad drawn for each account it is posted to: one that keeps its picture and what it is made of.
    /// Google Business Profile takes the daily graphic as already drawn (see <c>AccountRuleLimits.RuledKinds</c>).
    /// </summary>
    public static bool DrawnPerAccount(AgentRunDraft draft) =>
        draft.PostType == PostTypes.Graphic
        && draft.Platform != PostPlatforms.GoogleBusiness
        && draft.PictureMediaId is not null
        && draft.Graphic is not null;

    /// <summary>
    /// Draws the draft's Ad for the account and stages it; answers the file's id. Refused, with nothing drawn, for an account that is not
    /// the workspace's, a kind with no rule or one that takes no Ads, or a logo colour with no logo chosen; a file that cannot be read,
    /// drawn or staged is a failure in words.
    /// </summary>
    public async Task<Result<Guid>> DrawAsync(Guid workspaceId, AgentRunDraft draft, Guid accountId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (!DrawnPerAccount(draft)) throw new ArgumentException("Only an Ad that keeps what it is made of is drawn for its account.", nameof(draft));

        var listed = await accounts.ListAsync(workspaceId, ct).ConfigureAwait(false);
        if (!listed.IsSuccess) return Failed($"Your accounts could not be read: {listed.Error}", listed.ErrorCode);
        var account = listed.Value!.FirstOrDefault(a => a.Id == accountId);
        if (account is null) return Failed("No connected account has that id.", StoreFailureCodes.NotFound);

        var read = await rules.ListRulesAsync(workspaceId, ct).ConfigureAwait(false);
        if (!read.IsSuccess) return Failed($"What each account takes could not be read: {read.Error}", read.ErrorCode);
        var rule = read.Value!.FirstOrDefault(r => r.AccountKind == account.Platform);
        if (rule is null)
            return Refused($"Nothing says what a {account.Platform} account takes, so the Ad cannot be drawn for {account.DisplayName}. Set it on the Accounts page.");
        if (rule is not { AdWidth: { } width, AdHeight: { } height, AdFormat: { } format, AdLogo: { } colour })
            return Refused($"{account.DisplayName} takes no Ads, as the Accounts page says. Change that there to post Ads to it.");

        var mark = await MarkAsync(workspaceId, colour, account.DisplayName, ct).ConfigureAwait(false);
        if (!mark.IsSuccess) return Failed(mark.Error!, mark.ErrorCode);

        var picture = await drawn.ReadAsync(workspaceId, draft.PictureMediaId!.Value, MediaFileKinds.Image, ct).ConfigureAwait(false);
        if (!picture.IsSuccess) return Failed($"The Ad's picture could not be read from the media server: {picture.Error}", picture.ErrorCode);

        SocialGraphicContent? content;
        try
        {
            content = draft.Graphic!.Value.Deserialize<SocialGraphicContent>(Web);
        }
        catch (JsonException)
        {
            content = null;
        }

        if (content is null) return Refused("The Ad's draft does not say what the Ad is made of, so it cannot be drawn.");

        var size = new SocialGraphicSize(width, height);
        var image = SocialGraphicRenderer.Render(content, picture.Value, mark.Value, size, format);
        if (!image.IsSuccess)
            return Refused($"The Ad cannot be drawn for {account.DisplayName} at {size.Width} by {size.Height}: {image.Error} Change the size on the Accounts page, or the Ad's words.");

        var png = format == SocialGraphicRenderer.Png;
        return await drawn.StageAsync(
            workspaceId, draft.RunId, MediaFileKinds.Image, png ? "image/png" : RunGraphics.ContentType,
            $"{RunGraphics.FileNameStem(content.Headline)} {account.Platform} {size.Name}{(png ? ".png" : ".jpg")}",
            image.Value!, $"The Ad for {account.DisplayName}", ct).ConfigureAwait(false);
    }

    /// <summary>Takes back an Ad drawn for a post that was not written.</summary>
    public Task AbandonAsync(Guid workspaceId, Guid mediaId) => drawn.AbandonAsync(workspaceId, mediaId, CancellationToken.None);

    /// <summary>The logo of <paramref name="colour"/> as the drawing takes it, read from the media server.</summary>
    private async Task<Result<SocialGraphicMark>> MarkAsync(Guid workspaceId, string colour, string account, CancellationToken ct)
    {
        var chosen = await logos.ListLogosAsync(workspaceId, ct).ConfigureAwait(false);
        if (!chosen.IsSuccess) return Result<SocialGraphicMark>.Failure($"Your logos could not be read: {chosen.Error}", chosen.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
        var logo = chosen.Value!.FirstOrDefault(l => l.Colour == colour);
        if (logo is null)
            return Result<SocialGraphicMark>.Failure(
                $"Ads to {account} carry your {colour} logo, and none is chosen. Choose it in Media Library settings.", StoreFailureCodes.InvalidRequest);

        var file = await drawn.ReadAsync(workspaceId, logo.MediaId, MediaFileKinds.Image, ct).ConfigureAwait(false);
        if (!file.IsSuccess)
            return Result<SocialGraphicMark>.Failure(
                $"Your {colour} logo ({logo.FileName}) could not be read from the media server: {file.Error}", file.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
        if (WorkspaceLogoLimits.FileProblem(logo.ContentType, file.Value!) is { } problem)
            return Result<SocialGraphicMark>.Failure(
                $"Your {colour} logo ({logo.FileName}) cannot be drawn: {problem} Choose it again in Media Library settings.", StoreFailureCodes.InvalidRequest);
        try
        {
            return Result<SocialGraphicMark>.Success(RunGraphics.MarkOf(logo.ContentType, logo.FileName, file.Value!));
        }
        catch (RepurposeStepException ex)
        {
            return Result<SocialGraphicMark>.Failure(ex.Message, StoreFailureCodes.InvalidRequest);
        }
    }

    private static Result<Guid> Failed(string error, string? code) => Result<Guid>.Failure(error, code ?? StoreFailureCodes.StoreUnavailable);
    private static Result<Guid> Refused(string error) => Result<Guid>.Failure(error, StoreFailureCodes.InvalidRequest);
}

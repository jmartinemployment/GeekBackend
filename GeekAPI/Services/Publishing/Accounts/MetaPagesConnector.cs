using System.Globalization;
using System.Text.Json;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using static GeekAPI.Services.Publishing.Accounts.PlatformAnswers;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// Connects Facebook Pages, or the Instagram professional accounts linked to them, copied from GeekSocial's <c>MetaAccountConnector</c>
/// (its code exchange, its Page listing and a Page's Instagram account) and changed for Geek-Social-v2:
/// <list type="bullet">
/// <item><b>No business is required.</b> GeekSocial's login configuration issues a business's system-user token and refuses a login
/// without <c>client_business_id</c>. Here the login is the person's own (Geek-Social-v2's configuration,
/// <c>PUBLISHING_META_LOGIN_CONFIG_ID</c>, issues a user access token), traded for a long-lived one, and the Pages are read from
/// <c>/me/accounts</c>. A Page token made from a long-lived user token does not expire, so nothing is renewed.</item>
/// <item><b>Publishing permissions only.</b> No comment, engagement or webhook permission is asked for or checked.</item>
/// <item>Every Page (or Instagram account) is offered, and the person picks which to connect. A Page on which the person cannot
/// create content is left out and said so.</item>
/// </list>
/// One instance connects Facebook Pages and another Instagram accounts; both use the same Meta app and login configuration.
/// </summary>
public sealed class MetaPagesConnector : IPlatformConnector
{
    /// <summary>Listing the Pages and publishing a post or a Reel to one.</summary>
    public static readonly IReadOnlyList<string> PagePermissions = ["pages_show_list", "pages_read_engagement", "pages_manage_posts"];

    /// <summary>Listing the Pages, reading each one's Instagram account, and publishing a Reel to it.</summary>
    public static readonly IReadOnlyList<string> InstagramPermissions =
        ["pages_show_list", "pages_read_engagement", "instagram_basic", "instagram_content_publish"];

    /// <summary>The Page task publishing needs. A Page listed with tasks that do not include it is left out.</summary>
    public const string CreateContentTask = "CREATE_CONTENT";

    private const int PagesPerRead = 100;
    private const int MaxPageReads = 10;

    private readonly PublishingPlatformSettings _settings;
    private readonly MetaGraphClient _graph;

    public MetaPagesConnector(string platform, PublishingPlatformSettings settings, MetaGraphClient graph)
    {
        if (platform is not (SocialAccountPlatforms.Facebook or SocialAccountPlatforms.Instagram))
            throw new ArgumentException($"Meta connects {SocialAccountPlatforms.Facebook} and {SocialAccountPlatforms.Instagram} accounts, not {platform}.", nameof(platform));

        Platform = platform;
        _settings = settings;
        _graph = graph;
    }

    public string Platform { get; }

    public bool UsesPkce => false;

    private bool ForInstagram => Platform == SocialAccountPlatforms.Instagram;

    private IReadOnlyList<string> Required => ForInstagram ? InstagramPermissions : PagePermissions;

    public string? Missing() => _settings.MetaMissing();

    public Result<Uri> AuthorizationUrl(string state, Uri redirectUri, string? codeChallenge)
    {
        if (_settings.MetaMissing() is { } missing)
            return Result<Uri>.Failure(missing, SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(state))
            return Result<Uri>.Failure("A state value is required.", SocialFailureCodes.InvalidRequest);
        if (!IsRedirect(redirectUri))
            return Result<Uri>.Failure("The redirect address must be an absolute https address.", SocialFailureCodes.InvalidRequest);

        var query = string.Join('&', new[]
        {
            Pair("client_id", _settings.Meta.AppId!),
            Pair("redirect_uri", redirectUri.ToString()),
            Pair("state", state),
            Pair("config_id", _settings.MetaLoginConfigId!),
            Pair("response_type", "code"),
            Pair("override_default_response_type", "true"),
        });
        return Result<Uri>.Success(new Uri($"https://www.facebook.com/{MetaOptions.GraphVersion}/dialog/oauth?{query}"));
    }

    public async Task<Result<ConnectOffers>> ExchangeAsync(string code, Uri redirectUri, string? codeVerifier, CancellationToken ct)
    {
        if (_settings.MetaMissing() is { } missing)
            return Result<ConnectOffers>.Failure(missing, SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(code))
            return Result<ConnectOffers>.Failure("The code Meta sent back is missing.", SocialFailureCodes.InvalidRequest);

        var traded = await _graph.PostAsAppAsync("oauth/access_token", new[]
        {
            new KeyValuePair<string, string>("client_id", _settings.Meta.AppId!),
            new("client_secret", _settings.Meta.AppSecret!),
            new("redirect_uri", redirectUri.ToString()),
            new("code", code),
        }, ct).ConfigureAwait(false);
        if (!traded.IsSuccess)
            return Result<ConnectOffers>.Failure($"Meta did not accept the login code. {traded.Error}", traded.ErrorCode!);
        if (StringOf(traded.Value, "access_token") is not { } shortLived)
            return Result<ConnectOffers>.Failure("Meta answered the login without a token.", SocialFailureCodes.PlatformRejected);

        // The Page tokens /me/accounts gives are lasting only when the user token they are read with is a long-lived one.
        var longLived = await _graph.PostAsAppAsync("oauth/access_token", new[]
        {
            new KeyValuePair<string, string>("grant_type", "fb_exchange_token"),
            new("client_id", _settings.Meta.AppId!),
            new("client_secret", _settings.Meta.AppSecret!),
            new("fb_exchange_token", shortLived),
        }, ct).ConfigureAwait(false);
        if (!longLived.IsSuccess)
            return Result<ConnectOffers>.Failure($"Meta did not give a lasting login. {longLived.Error}", longLived.ErrorCode!);
        if (StringOf(longLived.Value, "access_token") is not { } userTokenText)
            return Result<ConnectOffers>.Failure("Meta answered the lasting login without a token.", SocialFailureCodes.PlatformRejected);

        var user = new SocialToken(userTokenText);
        var granted = await GrantedPermissionsAsync(user, ct).ConfigureAwait(false);
        if (!granted.IsSuccess)
            return Result<ConnectOffers>.Failure(granted.Error!, granted.ErrorCode!);

        var lacking = Required.Where(p => !granted.Value!.Contains(p)).ToList();
        if (lacking.Count > 0)
        {
            return Result<ConnectOffers>.Failure(
                $"The Meta login did not grant {string.Join(", ", lacking)}, so nothing was connected. Connect again and allow {(lacking.Count == 1 ? "it" : "them")}, "
                + "or add them to the Facebook Login for Business configuration.",
                SocialFailureCodes.Forbidden);
        }

        var userId = await AuthorizingUserIdAsync(user, ct).ConfigureAwait(false);
        if (!userId.IsSuccess)
            return Result<ConnectOffers>.Failure(userId.Error!, userId.ErrorCode!);

        var pages = await PagesAsync(user, ct).ConfigureAwait(false);
        if (!pages.IsSuccess)
            return Result<ConnectOffers>.Failure(pages.Error!, pages.ErrorCode!);

        var (usable, notices) = pages.Value;
        if (usable.Count == 0)
        {
            return Result<ConnectOffers>.Failure(
                $"The Meta login granted no Page you can publish to, so nothing was connected. Choose at least one Page on Meta's screen. {string.Join(" ", notices)}".TrimEnd(),
                SocialFailureCodes.InvalidRequest);
        }

        if (!ForInstagram)
        {
            var pageOffers = usable.Select(page => new ConnectOffer(Platform, page.Id, page.Name, page.Token, null, userId.Value)).ToList();
            return Result<ConnectOffers>.Success(new ConnectOffers(pageOffers, notices));
        }

        var offers = new List<ConnectOffer>();
        foreach (var page in usable)
        {
            var instagram = await InstagramOfPageAsync(page, userId.Value, ct).ConfigureAwait(false);
            if (instagram.Offer is { } offer && !offers.Any(o => o.PlatformAccountId == offer.PlatformAccountId))
                offers.Add(offer);
            if (instagram.Notice is not null)
                notices.Add(instagram.Notice);
        }

        if (offers.Count == 0)
        {
            return Result<ConnectOffers>.Failure(
                $"None of the Pages this Meta login granted links an Instagram professional account, so nothing was connected. {string.Join(" ", notices)}",
                SocialFailureCodes.InvalidRequest);
        }

        return Result<ConnectOffers>.Success(new ConnectOffers(offers, notices));
    }

    /// <summary>The permissions the login holds now, read with the token in the Authorization header.</summary>
    private async Task<Result<HashSet<string>>> GrantedPermissionsAsync(SocialToken user, CancellationToken ct)
    {
        var answer = await _graph.GetAsync("me/permissions", user, Array.Empty<KeyValuePair<string, string>>(), ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return Result<HashSet<string>>.Failure($"Meta did not list the login's permissions. {answer.Error}", answer.ErrorCode!);

        if (!answer.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return Result<HashSet<string>>.Failure("Meta listed the permissions without a data list.", SocialFailureCodes.PlatformRejected);

        var granted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            if (StringOf(item, "status") == "granted" && StringOf(item, "permission") is { } permission)
                granted.Add(permission);
        }

        return Result<HashSet<string>>.Success(granted);
    }

    /// <summary>The app-scoped id of the authorizing Meta user, from <c>GET /me?fields=id</c>, for Meta Data Deletion and Deauthorize callbacks.</summary>
    private async Task<Result<string>> AuthorizingUserIdAsync(SocialToken user, CancellationToken ct)
    {
        var answer = await _graph.GetAsync("me", user, [new KeyValuePair<string, string>("fields", "id")], ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return Result<string>.Failure($"Meta did not say who authorized the login. {answer.Error}", answer.ErrorCode!);

        var id = StringOf(answer.Value, "id");
        return id is null
            ? Result<string>.Failure("Meta answered the login without an authorizing user id.", SocialFailureCodes.PlatformRejected)
            : Result<string>.Success(id.Trim());
    }

    private sealed record Page(string Id, string Name, SocialToken Token);

    /// <summary>
    /// The Pages the login granted, from <c>/me/accounts</c>, each with its own token. A Page listed without its id, name or token stops
    /// the connect; a Page whose tasks leave out creating content is left out, and a sentence names it.
    /// </summary>
    private async Task<Result<(List<Page> Pages, List<string> Notices)>> PagesAsync(SocialToken user, CancellationToken ct)
    {
        var pages = new List<Page>();
        var notices = new List<string>();
        string? after = null;
        for (var read = 0; read < MaxPageReads; read++)
        {
            var query = new List<KeyValuePair<string, string>>
            {
                new("fields", "id,name,access_token,tasks"),
                new("limit", PagesPerRead.ToString(CultureInfo.InvariantCulture)),
            };
            if (after is not null)
                query.Add(new("after", after));

            var answer = await _graph.GetAsync("me/accounts", user, query, ct).ConfigureAwait(false);
            if (!answer.IsSuccess)
                return Refused($"Meta did not list the Pages. {answer.Error}", answer.ErrorCode!);

            if (!answer.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return Refused("Meta listed the Pages without a data list.", SocialFailureCodes.PlatformRejected);

            foreach (var item in data.EnumerateArray())
            {
                var id = StringOf(item, "id");
                var name = StringOf(item, "name");
                var token = StringOf(item, "access_token");
                if (id is null || name is null || token is null)
                    return Refused("Meta listed a Page without its id, name or token. Check you have a task on that Page.", SocialFailureCodes.PlatformRejected);

                // Fail closed: a Page must explicitly carry the CREATE_CONTENT task (missing, empty, or other tasks are excluded).
                if (!HasCreateContentTask(item))
                {
                    notices.Add($"You cannot create content on the Page {name}, so it was left out. Ask its admin for that task, then connect again.");
                    continue;
                }

                if (!pages.Any(p => p.Id == id))
                    pages.Add(new Page(id, name.Trim(), new SocialToken(token)));
            }

            after = answer.Value.TryGetProperty("paging", out var paging)
                && paging.TryGetProperty("next", out _)
                && paging.TryGetProperty("cursors", out var cursors)
                    ? StringOf(cursors, "after")
                    : null;
            if (after is null)
                return Result<(List<Page>, List<string>)>.Success((pages, notices));
        }

        return Refused($"The Meta login granted more than {PagesPerRead * MaxPageReads} Pages. Choose fewer on Meta's screen.", SocialFailureCodes.InvalidRequest);

        static Result<(List<Page>, List<string>)> Refused(string error, string code) => Result<(List<Page>, List<string>)>.Failure(error, code);
    }

    internal static bool HasCreateContentTask(JsonElement page) =>
        page.ValueKind == JsonValueKind.Object
        && page.TryGetProperty("tasks", out var tasks)
        && tasks.ValueKind == JsonValueKind.Array
        && tasks.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && string.Equals(t.GetString(), CreateContentTask, StringComparison.Ordinal));

    /// <summary>
    /// The Instagram professional account a Page links, read with the Page's token: <c>GET /{page-id}?fields=instagram_business_account</c>.
    /// A Page with no linked account, a read Meta refuses, or an answer without the account's id gives no account and a notice in words,
    /// so the person sees which Page's Instagram was left out and why. The account is kept with the Page's token, which is what
    /// publishing to it uses.
    /// </summary>
    private async Task<(ConnectOffer? Offer, string? Notice)> InstagramOfPageAsync(Page page, string platformUserId, CancellationToken ct)
    {
        var answer = await _graph.GetAsync(Uri.EscapeDataString(page.Id), page.Token,
            new[] { new KeyValuePair<string, string>("fields", "instagram_business_account{id,username}") }, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return (null, $"The Instagram account linked to the Page {page.Name} could not be read, so it was not offered. {answer.Error}");

        if (!answer.Value.TryGetProperty("instagram_business_account", out var linked) || linked.ValueKind != JsonValueKind.Object)
        {
            return (null, $"The Page {page.Name} has no linked Instagram professional account, so none was offered for it. "
                + "Link the account to the Page in Meta, then connect again.");
        }

        if (StringOf(linked, "id") is not { } instagramId)
            return (null, $"Meta listed the Instagram account linked to the Page {page.Name} without its id, so it was not offered.");

        var name = StringOf(linked, "username") is { } username ? $"@{username.Trim()}" : $"Instagram account of {page.Name}";
        return (new ConnectOffer(Platform, instagramId, name, page.Token, null, platformUserId), null);
    }
}

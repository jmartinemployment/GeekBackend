using System.Text.RegularExpressions;
using GeekApplication.Models.Publishing;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.YouTube;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// What Geek-Social-v2 needs to connect a workspace's own accounts, read once from the environment at start:
/// <list type="bullet">
/// <item><c>PUBLISHING_ENCRYPTION_KEY</c>: the keys the platforms' tokens are sealed with, as <c>id:base64</c> entries separated by
/// commas, each key 32 bytes. The first seals every new token; every entry opens a token sealed with its id, so a key is rotated by
/// putting the new one first and keeping the old one after it until every account has been connected or renewed again.</item>
/// <item><c>PUBLISHING_STATE_KEY</c>: base64, at least 32 bytes. It signs the connect state, so a connect started before a restart
/// still completes, and seals the accounts a login offers while the person chooses.</item>
/// <item><c>GEEK_SOCIAL_V2_APP_URL</c>: the web app's address (https, or http to a loopback address while developing). Each
/// platform returns to <c>{address}/connect/{callback}/callback</c> (<see cref="CallbackOf"/>), the addresses the first GeekSocial app
/// registered with the platforms' apps.</item>
/// </list>
/// All three unset is a GeekAPI where nothing can be connected: the account routes answer not_configured. Some set and not others, or
/// one that cannot be read, stops the service from starting, because a typo would otherwise read as "not set up".
/// <para>
/// The platforms' apps are GeekSocial's, read from GeekSocial's own variables (plan, "Platform apps"); only Meta's login configuration
/// is Geek-Social-v2's (<c>PUBLISHING_META_LOGIN_CONFIG_ID</c>), because GeekSocial's issues a business's system-user token and this
/// connect needs the person's own. A platform whose app is not set answers not_configured on its routes alone. Once the three above
/// are set, an app with its id and not its secret (or the reverse), or Meta's configuration without Meta's app, stops the start.
/// </para>
/// <para>
/// Until 3 Dec 2026 (46c681c1) the three <c>PUBLISHING_*</c> settings were named <c>REPURPOSING_*</c>. A Railway service still holding
/// only an old name would read as "not set up", so each old name is read when its new name is not set, and the start warns
/// (<see cref="LegacyVariables"/>). When both token-key settings are set, the old one's keys whose ids the new one lacks still open the
/// tokens they sealed; the new one's first key seals.
/// </para>
/// <para>
/// Since 8 Dec 2026, when neither <c>PUBLISHING_META_LOGIN_CONFIG_ID</c> nor its old name is set, GeekSocial's own
/// <c>GEEK_SOCIAL_META_LOGIN_CONFIG_ID</c> is read in their place (<see cref="GeekSocialFallbackNames"/>), and the start warns. GeekSocial
/// still reads that name, so it is never reported as left over. It is read only when the start works with it; otherwise (the three
/// above unset, or Meta's app unset) it is left unread and reported. It serves this connect only if GeekSocial's configuration issues
/// the person's own user access token (see above); the start cannot tell, so the warning says so.
/// </para>
/// </summary>
public sealed partial class PublishingPlatformSettings
{
    public const string EncryptionKeyVariable = "PUBLISHING_ENCRYPTION_KEY";
    public const string StateKeyVariable = "PUBLISHING_STATE_KEY";
    public const string AppUrlVariable = "GEEK_SOCIAL_V2_APP_URL";
    public const string MetaLoginConfigVariable = "PUBLISHING_META_LOGIN_CONFIG_ID";

    /// <summary>Each setting's name before 3 Dec 2026 (46c681c1), read only as a fallback.</summary>
    public static readonly IReadOnlyDictionary<string, string> LegacyNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [EncryptionKeyVariable] = "REPURPOSING_ENCRYPTION_KEY",
        [StateKeyVariable] = "REPURPOSING_STATE_KEY",
        [MetaLoginConfigVariable] = "REPURPOSING_META_LOGIN_CONFIG_ID",
    };

    /// <summary>
    /// GeekSocial's own setting, read for a setting only when neither its name nor its old name (<see cref="LegacyNames"/>) is set: Meta's
    /// login configuration alone (8 Dec 2026). GeekSocial still reads it, so it is reported only when read or left unread, never as left
    /// over beside the new name.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> GeekSocialFallbackNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [MetaLoginConfigVariable] = MetaOptions.LoginConfigIdVariable,
    };

    public const int EncryptionKeyBytes = 32;
    public const int MinimumStateKeyBytes = 32;

    /// <summary>The web app's address, or null when nothing can be connected.</summary>
    public Uri? AppUrl { get; }

    /// <summary>The token keys, the one that seals first. Empty when nothing can be connected.</summary>
    public IReadOnlyList<SealingKey> EncryptionKeys { get; }

    /// <summary>The state key's bytes, or null when nothing can be connected.</summary>
    public byte[]? StateKey { get; }

    /// <summary>GeekSocial's Meta app (its id and secret). Its webhook settings are GeekSocial's and are not used here.</summary>
    public MetaOptions Meta { get; }

    /// <summary>Geek-Social-v2's own Facebook Login for Business configuration, one that issues the person's user access token.</summary>
    public string? MetaLoginConfigId { get; }

    public LinkedInPagesApp LinkedInPages { get; }

    public LinkedInProfileApp LinkedInProfile { get; }

    public YouTubeOptions YouTube { get; }

    public ThreadsOptions Threads { get; }

    public InstagramDirectOptions InstagramDirect { get; }

    /// <summary>The old names found set at start and what was done with each, for the start's warnings. Never a value.</summary>
    public IReadOnlyList<LegacyVariable> LegacyVariables { get; }

    public bool Configured => AppUrl is not null;

    public static string Unconfigured =>
        $"Connected accounts are not set up yet: GeekAPI needs {EncryptionKeyVariable}, {StateKeyVariable} and {AppUrlVariable}.";

    private PublishingPlatformSettings(
        Uri? appUrl, IReadOnlyList<SealingKey> encryptionKeys, byte[]? stateKey, MetaOptions meta, string? metaLoginConfigId,
        LinkedInPagesApp linkedInPages, LinkedInProfileApp linkedInProfile, YouTubeOptions youTube, ThreadsOptions threads,
        InstagramDirectOptions instagramDirect, IReadOnlyList<LegacyVariable> legacy)
    {
        AppUrl = appUrl;
        EncryptionKeys = encryptionKeys;
        StateKey = stateKey;
        Meta = meta;
        MetaLoginConfigId = metaLoginConfigId;
        LinkedInPages = linkedInPages;
        LinkedInProfile = linkedInProfile;
        YouTube = youTube;
        Threads = threads;
        InstagramDirect = instagramDirect;
        LegacyVariables = legacy;
    }

    /// <summary>
    /// The callback each platform returns to, as named in its address <c>{GEEK_SOCIAL_V2_APP_URL}/connect/{callback}/callback</c>. These
    /// are the redirect addresses the first GeekSocial app registered with each platform's app (Meta's Valid OAuth Redirect URIs, the two
    /// LinkedIn apps' Authorized redirect URLs, the Google OAuth client's Authorized redirect URIs), and those registrations are kept as
    /// they are (8 Dec 2026), so Geek-Social-v2 returns to the same addresses. Meta has one callback for Facebook and Instagram, as
    /// GeekSocial's had: a sign-in returning there is told apart by the platform in its signed state (<see cref="ConnectStateSigner.PlatformOf"/>).
    /// Google Business Profile signs in through the same Google OAuth client as YouTube (<see cref="GoogleBusinessConnector"/>), so it
    /// returns to that client's registered address, YouTube's callback, and is told apart the same way (9 Dec 2026).
    /// Threads uses its own Meta Threads API app and callback (<c>/connect/threads/callback</c>), and direct Instagram Login uses
    /// <c>/connect/instagram/callback</c>.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> CallbackOf = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [SocialAccountPlatforms.Facebook] = "meta",
        [SocialAccountPlatforms.Instagram] = "meta",
        [SocialAccountPlatforms.InstagramDirect] = "instagram",
        [SocialAccountPlatforms.Threads] = "threads",
        [SocialAccountPlatforms.LinkedInOrganization] = "linkedin",
        [SocialAccountPlatforms.LinkedInMember] = "linkedin-profile",
        [SocialAccountPlatforms.YouTube] = "youtube",
        [SocialAccountPlatforms.GoogleBusiness] = "youtube",
    };

    /// <summary>The callbacks, each once, in the order of <see cref="CallbackOf"/>.</summary>
    public static IReadOnlyList<string> Callbacks { get; } = CallbackOf.Values.Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// Where <paramref name="platform"/> sends the person back to: the web app's callback page for it (<see cref="CallbackOf"/>). The
    /// sign-in address and the code's exchange both take it from here, so the two always send the same address.
    /// </summary>
    public Uri RedirectFor(string platform)
    {
        if (AppUrl is null)
            throw new InvalidOperationException($"No callback address exists while {AppUrlVariable} is not set.");
        if (!CallbackOf.TryGetValue(platform, out var callback))
            throw new InvalidOperationException($"No callback address is registered for {platform}.");
        return new Uri($"{AppUrl.AbsoluteUri.TrimEnd('/')}/connect/{callback}/callback");
    }

    /// <summary>Why Meta's connect cannot start, naming the variables that are not set, or null when it can.</summary>
    public string? MetaMissing()
    {
        var names = new List<string>();
        if (Meta.AppId is null) names.Add(MetaOptions.AppIdVariable);
        if (Meta.AppSecret is null) names.Add(MetaOptions.AppSecretVariable);
        if (MetaLoginConfigId is null) names.Add(MetaLoginConfigVariable);
        return names.Count == 0
            ? null
            : $"Meta is not set up for connecting accounts: {string.Join(", ", names)} {(names.Count == 1 ? "is" : "are")} not set on GeekAPI.";
    }

    /// <summary>
    /// The settings, reading an old name (<see cref="LegacyNames"/>) where its new name is not set, and GeekSocial's own name
    /// (<see cref="GeekSocialFallbackNames"/>) where neither is. Neither ever stops a start that the names before it alone would allow:
    /// when reading GeekSocial's name would, it is left unread and the settings are read exactly as without it; when reading the old names
    /// would, they are left unread too and the settings are read from the new names alone, exactly as before the fallback existed. Each
    /// name left unread is recorded as <see cref="LegacyUse.NotUsable"/>.
    /// </summary>
    public static PublishingPlatformSettings From(Func<string, string?> readEnvironment)
    {
        var geekSocial = GeekSocialFallbackNames
            .Where(pair => Clean(readEnvironment(pair.Key)) is null
                && (!LegacyNames.TryGetValue(pair.Key, out var oldName) || Clean(readEnvironment(oldName)) is null)
                && Clean(readEnvironment(pair.Value)) is not null)
            .ToList();
        if (geekSocial.Count == 0) return FromOwnNames(readEnvironment);

        try
        {
            return Build(readEnvironment, readLegacy: true, readGeekSocial: true);
        }
        catch (InvalidOperationException)
        {
            // Read exactly as without GeekSocial's name. When that stops the start too, it stops with its own reason, as it did before.
            var settings = FromOwnNames(readEnvironment);
            return settings.WithLegacy([
                .. settings.LegacyVariables,
                .. geekSocial.Select(pair => new LegacyVariable(pair.Value, pair.Key, LegacyUse.NotUsable, GeekSocials: true)),
            ]);
        }
    }

    /// <summary>The settings from Geek-Social-v2's own names, new and old, read as before GeekSocial's name was a fallback.</summary>
    private static PublishingPlatformSettings FromOwnNames(Func<string, string?> readEnvironment)
    {
        try
        {
            return Build(readEnvironment, readLegacy: true, readGeekSocial: false);
        }
        catch (InvalidOperationException) when (LegacyNames.Any(pair => Clean(readEnvironment(pair.Key)) is null && Clean(readEnvironment(pair.Value)) is not null))
        {
            var settings = Build(readEnvironment, readLegacy: false, readGeekSocial: false);
            var unusable = LegacyNames
                .Where(pair => Clean(readEnvironment(pair.Key)) is null && Clean(readEnvironment(pair.Value)) is not null)
                .Select(pair => new LegacyVariable(pair.Value, pair.Key, LegacyUse.NotUsable));
            return settings.WithLegacy([.. settings.LegacyVariables, .. unusable]);
        }
    }

    private PublishingPlatformSettings WithLegacy(IReadOnlyList<LegacyVariable> legacy) =>
        new(AppUrl, EncryptionKeys, StateKey, Meta, MetaLoginConfigId, LinkedInPages, LinkedInProfile, YouTube, Threads, InstagramDirect, legacy);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static PublishingPlatformSettings Build(Func<string, string?> readEnvironment, bool readLegacy, bool readGeekSocial)
    {
        // A setting's new name first; its old name (LegacyNames) only when the new one is not set; GeekSocial's own name
        // (GeekSocialFallbackNames) only when neither is.
        var legacy = new List<LegacyVariable>();
        var shadowedKeys = (string?)null;

        // GeekSocial still reads its own name, so it is recorded only when read here, never as left over beside the new name.
        string? ReadGeekSocials(string name)
        {
            if (!readGeekSocial || !GeekSocialFallbackNames.TryGetValue(name, out var geekSocialName)
                || Clean(readEnvironment(geekSocialName)) is not { } value) return null;
            legacy.Add(new LegacyVariable(geekSocialName, name, LegacyUse.Read, GeekSocials: true));
            return value;
        }

        string? Read(string name)
        {
            var value = Clean(readEnvironment(name));
            if (!LegacyNames.TryGetValue(name, out var oldName) || Clean(readEnvironment(oldName)) is not { } old) return value ?? ReadGeekSocials(name);
            if (value is null)
            {
                if (!readLegacy) return null;
                legacy.Add(new LegacyVariable(oldName, name, LegacyUse.Read));
                return old;
            }

            var same = string.Equals(old, value, StringComparison.Ordinal);
            legacy.Add(new LegacyVariable(oldName, name, same ? LegacyUse.SameAsNew : LegacyUse.DiffersFromNew));
            if (name == EncryptionKeyVariable && !same) shadowedKeys = old;
            return value;
        }

        var meta = MetaOptions.From(readEnvironment);
        var metaLoginConfig = Read(MetaLoginConfigVariable);
        var linkedInPages = LinkedInPagesApp.From(readEnvironment);
        var linkedInProfile = LinkedInProfileApp.From(readEnvironment);
        var youTube = YouTubeOptions.From(readEnvironment);
        var threads = ThreadsOptions.From(readEnvironment);
        var instagramDirect = InstagramDirectOptions.From(readEnvironment);

        var encryption = Read(EncryptionKeyVariable);
        var state = Read(StateKeyVariable);
        var url = Read(AppUrlVariable);
        if (encryption is null && state is null && url is null)
        {
            if (metaLoginConfig is not null)
            {
                throw new InvalidOperationException(
                    $"{MetaLoginConfigVariable} is set while {EncryptionKeyVariable}, {StateKeyVariable} and {AppUrlVariable} are not. "
                    + "Set all three, or unset it.");
            }

            return new PublishingPlatformSettings(null, [], null, meta, null, linkedInPages, linkedInProfile, youTube, threads, instagramDirect, legacy);
        }

        var missing = new[] { (EncryptionKeyVariable, encryption), (StateKeyVariable, state), (AppUrlVariable, url) }
            .Where(setting => setting.Item2 is null)
            .Select(setting => setting.Item1)
            .ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Connected accounts are half set up: {string.Join(" and ", missing)} {(missing.Count == 1 ? "is" : "are")} not set. "
                + $"Set all of {EncryptionKeyVariable}, {StateKeyVariable} and {AppUrlVariable}, or none.");
        }

        var appUrl = AppUrlOf(url!);
        var keys = EncryptionKeysOf(encryption!);
        if (shadowedKeys is not null) keys.AddRange(OpeningOnlyKeys(shadowedKeys, keys));
        var stateKey = StateKeyOf(state!);

        HalfSet(readEnvironment, MetaOptions.AppIdVariable, MetaOptions.AppSecretVariable);
        HalfSet(readEnvironment, LinkedInOptions.ClientIdVariable, LinkedInOptions.ClientSecretVariable);
        HalfSet(readEnvironment, LinkedInMemberOptions.ClientIdVariable, LinkedInMemberOptions.ClientSecretVariable);
        HalfSet(readEnvironment, YouTubeOptions.ClientIdVariable, YouTubeOptions.ClientSecretVariable);
        HalfSet(readEnvironment, ThreadsOptions.AppIdVariable, ThreadsOptions.AppSecretVariable);
        HalfSet(readEnvironment, InstagramDirectOptions.AppIdVariable, InstagramDirectOptions.AppSecretVariable);
        if (metaLoginConfig is not null && (meta.AppId is null || meta.AppSecret is null))
        {
            throw new InvalidOperationException(
                $"{MetaLoginConfigVariable} is set while Meta's app is not ({MetaOptions.AppIdVariable} and {MetaOptions.AppSecretVariable}). "
                + "Set Meta's app, or unset it.");
        }

        return new PublishingPlatformSettings(appUrl, keys, stateKey, meta, metaLoginConfig, linkedInPages, linkedInProfile, youTube, threads, instagramDirect, legacy);
    }

    /// <summary>
    /// The old token-key setting's keys whose ids the new one does not hold, so tokens they sealed still open. Only the new setting's first
    /// key seals. The old setting is not trusted to be well formed, because it was not read before: one that cannot be read adds nothing.
    /// </summary>
    private static List<SealingKey> OpeningOnlyKeys(string oldKeys, IReadOnlyList<SealingKey> keys)
    {
        try
        {
            return EncryptionKeysOf(oldKeys).Where(old => keys.All(k => k.Id != old.Id)).ToList();
        }
        catch (InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>Stops the start when one of an app's two variables is set and the other is not.</summary>
    private static void HalfSet(Func<string, string?> readEnvironment, string idVariable, string secretVariable)
    {
        var id = !string.IsNullOrWhiteSpace(readEnvironment(idVariable));
        var secret = !string.IsNullOrWhiteSpace(readEnvironment(secretVariable));
        if (id != secret)
        {
            throw new InvalidOperationException(
                $"{(id ? idVariable : secretVariable)} is set and {(id ? secretVariable : idVariable)} is not. Set both, or neither.");
        }
    }

    private static Uri AppUrlOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address)
            || !(address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback))
            || address.Query.Length > 0
            || address.Fragment.Length > 0
            || address.UserInfo.Length > 0)
        {
            throw new InvalidOperationException(
                $"{AppUrlVariable} is not the web app's https address (http only to a loopback address), with no query, fragment or user.");
        }

        return address;
    }

    private static List<SealingKey> EncryptionKeysOf(string text)
    {
        var keys = new List<SealingKey>();
        foreach (var entry in text.Split(',', StringSplitOptions.TrimEntries))
        {
            var colon = entry.IndexOf(':', StringComparison.Ordinal);
            var id = colon > 0 ? entry[..colon] : string.Empty;
            if (!KeyId().IsMatch(id))
            {
                throw new InvalidOperationException(
                    $"{EncryptionKeyVariable} holds an entry that is not id:base64, with an id of 1 to 32 letters, digits, - or _.");
            }

            byte[] key;
            try
            {
                key = Convert.FromBase64String(entry[(colon + 1)..]);
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException($"{EncryptionKeyVariable}'s key {id} is not base64.", ex);
            }

            if (key.Length != EncryptionKeyBytes)
                throw new InvalidOperationException($"{EncryptionKeyVariable}'s key {id} is {key.Length} bytes; each key is exactly {EncryptionKeyBytes}.");

            if (keys.Any(k => k.Id == id))
                throw new InvalidOperationException($"{EncryptionKeyVariable} names key {id} twice.");
            keys.Add(new SealingKey(id, key));
        }

        return keys;
    }

    private static byte[] StateKeyOf(string text)
    {
        byte[] key;
        try
        {
            key = Convert.FromBase64String(text);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException($"{StateKeyVariable} is not base64.", ex);
        }

        if (key.Length < MinimumStateKeyBytes)
            throw new InvalidOperationException($"{StateKeyVariable} is {key.Length} bytes; it is at least {MinimumStateKeyBytes}.");
        return key;
    }

    /// <summary>A key id: written in front of every token it seals, so it is short and plain.</summary>
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,32}\z")]
    internal static partial Regex KeyId();
}

/// <summary>
/// What was done with an old setting name found set at start (<see cref="PublishingPlatformSettings.LegacyNames"/>), or with GeekSocial's
/// own name read as the last fallback (<see cref="PublishingPlatformSettings.GeekSocialFallbackNames"/>).
/// </summary>
public enum LegacyUse
{
    /// <summary>Its new name was not set (and, for GeekSocial's name, nor was the old name), so its value was used.</summary>
    Read,

    /// <summary>Its new name is set to the same value; the old name is only left over.</summary>
    SameAsNew,

    /// <summary>
    /// Its new name is set to another value, which is used. For the token keys, the old setting's keys whose ids the new one lacks still
    /// open the tokens they sealed.
    /// </summary>
    DiffersFromNew,

    /// <summary>Its new name was not set, but using it would have left the settings half set and stopped the start, so it was not read.</summary>
    NotUsable,
}

/// <summary>
/// An old setting name found set at start, the name that replaced it, and what was done with it. Never a value. <c>GeekSocials</c> marks
/// GeekSocial's own setting in <c>OldName</c>'s place (<see cref="PublishingPlatformSettings.GeekSocialFallbackNames"/>): GeekSocial still
/// reads it, so it is not an old name, is only ever <see cref="LegacyUse.Read"/> or <see cref="LegacyUse.NotUsable"/>, and is never to be
/// removed.
/// </summary>
public sealed record LegacyVariable(string OldName, string NewName, LegacyUse Use, bool GeekSocials = false);

/// <summary>One token key and the id written in front of every token it seals.</summary>
public sealed record SealingKey(string Id, byte[] Key)
{
    public override string ToString() => $"SealingKey {{ Id = {Id} }}";
}

/// <summary>
/// Geek-Social-v2's sign-in for LinkedIn company Pages: GeekSocial's LinkedIn app and its credential variables, asking for publishing
/// as the Page (<c>w_organization_social</c>), listing and naming the Pages the person administers (<c>rw_organization_admin</c>),
/// and reading and writing comments as the Page (<c>r_organization_social_feed</c> and <c>w_organization_social_feed</c>, required by
/// the social inbox resync/reply endpoints and chained first comments).
/// </summary>
public sealed class LinkedInPagesApp : LinkedInApp
{
    public static readonly IReadOnlyList<string> Scopes =
    [
        "w_organization_social",
        "rw_organization_admin",
        "r_organization_social_feed",
        "w_organization_social_feed",
    ];

    public override IReadOnlyList<string> AskedScopes => Scopes;

    protected override string Name => "LinkedIn Pages";

    protected override string IdVariable => LinkedInOptions.ClientIdVariable;

    protected override string SecretVariable => LinkedInOptions.ClientSecretVariable;

    public static LinkedInPagesApp From(Func<string, string?> read) => new()
    {
        ClientId = Clean(read(LinkedInOptions.ClientIdVariable)),
        ClientSecret = Clean(read(LinkedInOptions.ClientSecretVariable)),
    };
}

/// <summary>
/// Geek-Social-v2's sign-in for a person's own LinkedIn profile: GeekSocial's profile app and its credential variables, asking who
/// the person is (<c>openid profile</c>, for the profile's id and name) and for posting as them (<c>w_member_social</c>).
/// </summary>
public sealed class LinkedInProfileApp : LinkedInApp
{
    public static readonly IReadOnlyList<string> Scopes = ["openid", "profile", LinkedInMemberOptions.PostScope];

    public override IReadOnlyList<string> AskedScopes => Scopes;

    protected override string Name => "LinkedIn profile sign-in";

    protected override string IdVariable => LinkedInMemberOptions.ClientIdVariable;

    protected override string SecretVariable => LinkedInMemberOptions.ClientSecretVariable;

    public static LinkedInProfileApp From(Func<string, string?> read) => new()
    {
        ClientId = Clean(read(LinkedInMemberOptions.ClientIdVariable)),
        ClientSecret = Clean(read(LinkedInMemberOptions.ClientSecretVariable)),
    };
}

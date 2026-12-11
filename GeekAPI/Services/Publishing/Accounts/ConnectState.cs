using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>A started connect: the state the platform hands back, and the PKCE challenge to send when the platform takes one.</summary>
public sealed record IssuedConnectState(string State, string? CodeChallenge);

/// <summary>
/// The connect state, copied from GeekSocial's <c>SocialConnectService</c> and changed where it could not serve: it is signed with
/// HMAC-SHA256 under a key derived from <c>PUBLISHING_STATE_KEY</c>, not with Data Protection's default keys, so a connect started
/// before a restart, or on the other instance during a deploy, still completes. It carries the workspace, the platform, a nonce, when it
/// was issued and when it expires (<see cref="Lifetime"/>), as <c>base64url(payload).base64url(mac)</c>. The platform in it is what tells
/// a callback that several platforms return to which one is finishing (<see cref="PlatformOf"/>), read only once the state is verified.
/// <para>
/// The PKCE verifier is carried without being written into the state: it is an HMAC of the state's nonce under a second derived key,
/// so GeekAPI alone can work it out again at completion, while the state itself goes through the browser and the platform's redirect
/// in the clear. Writing the verifier into the state would hand it to anyone who saw the redirect, which is what PKCE guards against.
/// </para>
/// </summary>
public sealed class ConnectStateSigner
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    /// <summary>How far ahead of this clock a state may say it was issued (another instance's clock), and still be read.</summary>
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(1);

    private readonly byte[]? _macKey;
    private readonly byte[]? _pkceKey;
    private readonly TimeProvider _clock;

    public ConnectStateSigner(PublishingPlatformSettings settings, TimeProvider clock)
    {
        _clock = clock;
        if (settings.StateKey is { } key)
        {
            _macKey = ConnectKeys.Derive(key, "geek-repurposing connect state");
            _pkceKey = ConnectKeys.Derive(key, "geek-repurposing connect pkce");
        }
    }

    public Result<IssuedConnectState> Issue(Guid workspaceId, string platform, bool pkce)
    {
        if (_macKey is null || _pkceKey is null)
            return Result<IssuedConnectState>.Failure(PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        if (workspaceId == Guid.Empty || string.IsNullOrWhiteSpace(platform))
            return Result<IssuedConnectState>.Failure("A workspace and a platform are required.", StoreFailureCodes.InvalidRequest);

        var now = _clock.GetUtcNow();
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var payload = new StatePayload(workspaceId, platform, nonce, now.UtcTicks, (now + Lifetime).UtcTicks);
        var body = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(payload));
        var state = $"{body}.{Base64Url.EncodeToString(HMACSHA256.HashData(_macKey, Encoding.ASCII.GetBytes(body)))}";
        return Result<IssuedConnectState>.Success(new IssuedConnectState(state, pkce ? ChallengeOf(VerifierOf(nonce)) : null));
    }

    /// <summary>
    /// Reads a state handed back for <paramref name="workspaceId"/>'s connect of <paramref name="platform"/>, answering the PKCE verifier
    /// when the platform takes one. Refused, with the reason: a state GeekAPI did not sign or that was altered, one past its lifetime,
    /// one started from another workspace, or one started for another platform.
    /// </summary>
    public Result<string?> Open(string? state, Guid workspaceId, string platform, bool pkce)
    {
        var read = Read(state, workspaceId);
        if (!read.IsSuccess)
            return Result<string?>.Failure(read.Error!, read.ErrorCode!);

        var payload = read.Value!;
        if (!string.Equals(payload.Platform, platform, StringComparison.Ordinal))
        {
            return Result<string?>.Failure(
                $"This connection was started for {payload.Platform}, not {platform}. Start it again.", StoreFailureCodes.InvalidRequest);
        }

        return Result<string?>.Success(pkce ? VerifierOf(payload.Nonce) : null);
    }

    /// <summary>
    /// The platform a state handed back for <paramref name="workspaceId"/> was started for, for a callback that more than one platform
    /// returns to (Meta's, for Facebook and Instagram). It is answered only from a state that passes every check <see cref="Open"/> makes
    /// before the platform: one GeekAPI signed and nobody altered, within its lifetime, started from this workspace. The platform is
    /// therefore GeekAPI's own word, never the browser's; <see cref="Open"/> then reads the same state again for that platform.
    /// </summary>
    public Result<string> PlatformOf(string? state, Guid workspaceId)
    {
        var read = Read(state, workspaceId);
        return read.IsSuccess
            ? Result<string>.Success(read.Value!.Platform)
            : Result<string>.Failure(read.Error!, read.ErrorCode!);
    }

    /// <summary>
    /// A state's payload, once it is known to be GeekAPI's, unaltered, within its lifetime and started from
    /// <paramref name="workspaceId"/>. Refused otherwise, with the reason.
    /// </summary>
    private Result<StatePayload> Read(string? state, Guid workspaceId)
    {
        if (_macKey is null || _pkceKey is null)
            return Result<StatePayload>.Failure(PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);

        const string Altered = "This connection link is not one GeekAPI started, or it was altered. Start the connection again.";
        var dot = state?.IndexOf('.', StringComparison.Ordinal) ?? -1;
        if (dot <= 0 || dot == state!.Length - 1)
            return Result<StatePayload>.Failure(Altered, StoreFailureCodes.InvalidRequest);

        var body = state[..dot];
        byte[] mac;
        try
        {
            mac = Base64Url.DecodeFromChars(state.AsSpan(dot + 1));
        }
        catch (FormatException)
        {
            return Result<StatePayload>.Failure(Altered, StoreFailureCodes.InvalidRequest);
        }

        if (!CryptographicOperations.FixedTimeEquals(mac, HMACSHA256.HashData(_macKey, Encoding.ASCII.GetBytes(body))))
            return Result<StatePayload>.Failure(Altered, StoreFailureCodes.InvalidRequest);

        StatePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<StatePayload>(Base64Url.DecodeFromChars(body));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            // Signed by this key and still unreadable: a state written by code that no longer matches this reader.
            return Result<StatePayload>.Failure(Altered, StoreFailureCodes.InvalidRequest);
        }

        if (payload is null || payload.WorkspaceId == Guid.Empty || string.IsNullOrWhiteSpace(payload.Platform) || string.IsNullOrWhiteSpace(payload.Nonce))
            return Result<StatePayload>.Failure(Altered, StoreFailureCodes.InvalidRequest);

        var now = _clock.GetUtcNow().UtcTicks;
        if (payload.IssuedTicks > now + Skew.Ticks)
            return Result<StatePayload>.Failure(Altered, StoreFailureCodes.InvalidRequest);
        if (now > payload.ExpiresTicks)
        {
            return Result<StatePayload>.Failure(
                $"This connection link expired: a connection is finished within {Lifetime.TotalMinutes:0} minutes of starting it. Start it again.",
                StoreFailureCodes.InvalidRequest);
        }

        if (payload.WorkspaceId != workspaceId)
        {
            return Result<StatePayload>.Failure(
                "This connection was started from another workspace, so it cannot finish in yours. Start it again from yours.",
                StoreFailureCodes.Forbidden);
        }

        return Result<StatePayload>.Success(payload);
    }

    /// <summary>The PKCE verifier for a state's nonce: 43 characters of base64url (RFC 7636 asks for 43 to 128 unreserved characters).</summary>
    private string VerifierOf(string nonce) => Base64Url.EncodeToString(HMACSHA256.HashData(_pkceKey!, Encoding.ASCII.GetBytes(nonce)));

    /// <summary>The S256 challenge for a verifier: base64url of its SHA-256.</summary>
    internal static string ChallengeOf(string verifier) => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private sealed record StatePayload(
        [property: JsonPropertyName("t")] Guid WorkspaceId,
        [property: JsonPropertyName("p")] string Platform,
        [property: JsonPropertyName("n")] string Nonce,
        [property: JsonPropertyName("i")] long IssuedTicks,
        [property: JsonPropertyName("e")] long ExpiresTicks);
}

/// <summary>Accounts a login offered, sealed for the person to choose from, and until when the choice can be made.</summary>
public sealed record SealedChoice(string Ticket, DateTimeOffset ExpiresAt);

/// <summary>
/// Seals a login's accounts for the time between "complete" and "choose": the offers, their tokens included, are sealed with
/// AES-256-GCM under a key derived from <c>PUBLISHING_STATE_KEY</c>, bound to the workspace and the platform as associated data, and
/// expire after <see cref="Lifetime"/>. GeekRepository holds the ciphertext (geek_publishing.connect_choices), which it cannot read,
/// and the browser is given only the held choice's id. Held in the database rather than in GeekAPI's memory, a choice made after a
/// restart, or on the other instance during a deploy, still finds its offer.
/// </summary>
public sealed class ConnectChoiceSealer
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    private readonly byte[]? _key;
    private readonly TimeProvider _clock;

    public ConnectChoiceSealer(PublishingPlatformSettings settings, TimeProvider clock)
    {
        _clock = clock;
        if (settings.StateKey is { } key)
            _key = ConnectKeys.Derive(key, "geek-repurposing connect choice");
    }

    public Result<SealedChoice> Seal(Guid workspaceId, string platform, IReadOnlyList<ConnectOffer> offers)
    {
        if (_key is null)
            return Result<SealedChoice>.Failure(PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        if (workspaceId == Guid.Empty || string.IsNullOrWhiteSpace(platform) || offers is null || offers.Count == 0)
            return Result<SealedChoice>.Failure("A workspace, a platform and the accounts offered are required.", StoreFailureCodes.InvalidRequest);

        var expiresAt = _clock.GetUtcNow() + Lifetime;
        var payload = new ChoicePayload(expiresAt.UtcTicks, offers.Select(OfferPayload.Of).ToList());
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload);
        var sealedBytes = new byte[NonceBytes + plain.Length + TagBytes];
        try
        {
            var nonce = sealedBytes.AsSpan(0, NonceBytes);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(_key, TagBytes);
            aes.Encrypt(nonce, plain, sealedBytes.AsSpan(NonceBytes, plain.Length), sealedBytes.AsSpan(NonceBytes + plain.Length, TagBytes),
                AssociatedData(workspaceId, platform));
            return Result<SealedChoice>.Success(new SealedChoice(Base64Url.EncodeToString(sealedBytes), expiresAt));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>
    /// The offers in a ticket sealed for <paramref name="workspaceId"/>'s connect of <paramref name="platform"/>. Refused, with the reason,
    /// when it was sealed for another workspace or platform or altered (the two cannot be told apart, by design), or has expired.
    /// </summary>
    public Result<IReadOnlyList<ConnectOffer>> Open(string? ticket, Guid workspaceId, string platform)
    {
        if (_key is null)
            return Result<IReadOnlyList<ConnectOffer>>.Failure(PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);

        const string NotOurs =
            "This choice of accounts is not one GeekAPI offered to your workspace for this platform, or it was altered. Connect again.";
        if (string.IsNullOrWhiteSpace(ticket))
            return Result<IReadOnlyList<ConnectOffer>>.Failure("The choice of accounts is required.", StoreFailureCodes.InvalidRequest);

        byte[] sealedBytes;
        try
        {
            sealedBytes = Base64Url.DecodeFromChars(ticket.Trim());
        }
        catch (FormatException)
        {
            return Result<IReadOnlyList<ConnectOffer>>.Failure(NotOurs, StoreFailureCodes.InvalidRequest);
        }

        if (sealedBytes.Length <= NonceBytes + TagBytes)
            return Result<IReadOnlyList<ConnectOffer>>.Failure(NotOurs, StoreFailureCodes.InvalidRequest);

        var cipherLength = sealedBytes.Length - NonceBytes - TagBytes;
        var plain = new byte[cipherLength];
        ChoicePayload? payload;
        try
        {
            using var aes = new AesGcm(_key, TagBytes);
            aes.Decrypt(sealedBytes.AsSpan(0, NonceBytes), sealedBytes.AsSpan(NonceBytes, cipherLength),
                sealedBytes.AsSpan(NonceBytes + cipherLength, TagBytes), plain, AssociatedData(workspaceId, platform));
            payload = JsonSerializer.Deserialize<ChoicePayload>(plain);
        }
        catch (AuthenticationTagMismatchException)
        {
            return Result<IReadOnlyList<ConnectOffer>>.Failure(NotOurs, StoreFailureCodes.InvalidRequest);
        }
        catch (JsonException)
        {
            // Sealed by this key for this workspace and still unreadable: written by code that no longer matches this reader.
            return Result<IReadOnlyList<ConnectOffer>>.Failure(NotOurs, StoreFailureCodes.InvalidRequest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        if (payload?.Offers is not { Count: > 0 } offers)
            return Result<IReadOnlyList<ConnectOffer>>.Failure(NotOurs, StoreFailureCodes.InvalidRequest);
        if (_clock.GetUtcNow().UtcTicks > payload.ExpiresTicks)
        {
            return Result<IReadOnlyList<ConnectOffer>>.Failure(
                $"The choice of accounts expired: it is made within {Lifetime.TotalMinutes:0} minutes of signing in. Connect again.",
                StoreFailureCodes.InvalidRequest);
        }

        var opened = new List<ConnectOffer>();
        foreach (var offer in offers)
        {
            if (offer.ToOffer(platform) is not { } read)
                return Result<IReadOnlyList<ConnectOffer>>.Failure(NotOurs, StoreFailureCodes.InvalidRequest);
            opened.Add(read);
        }

        return Result<IReadOnlyList<ConnectOffer>>.Success(opened);
    }

    private static byte[] AssociatedData(Guid workspaceId, string platform) => Encoding.UTF8.GetBytes($"choice|{workspaceId:D}|{platform}");

    private sealed record ChoicePayload(
        [property: JsonPropertyName("e")] long ExpiresTicks,
        [property: JsonPropertyName("o")] List<OfferPayload>? Offers);

    /// <summary>One offer as sealed. Tokens travel here as plain strings, inside the ciphertext only; a SocialToken never serializes its value.</summary>
    private sealed record OfferPayload(
        [property: JsonPropertyName("id")] string? PlatformAccountId,
        [property: JsonPropertyName("name")] string? DisplayName,
        [property: JsonPropertyName("a")] string? AccessToken,
        [property: JsonPropertyName("ae")] long? AccessExpiresTicks,
        [property: JsonPropertyName("r")] string? RefreshToken,
        [property: JsonPropertyName("re")] long? RefreshExpiresTicks,
        [property: JsonPropertyName("u")] string? PlatformUserId = null)
    {
        public static OfferPayload Of(ConnectOffer offer) => new(
            offer.PlatformAccountId,
            offer.DisplayName,
            offer.AccessToken.Reveal(),
            offer.AccessToken.ExpiresAt?.Ticks,
            offer.RefreshToken?.Reveal(),
            offer.RefreshToken?.ExpiresAt?.Ticks,
            offer.PlatformUserId);

        public ConnectOffer? ToOffer(string platform)
        {
            if (string.IsNullOrWhiteSpace(PlatformAccountId) || string.IsNullOrWhiteSpace(DisplayName) || string.IsNullOrWhiteSpace(AccessToken))
                return null;
            if (RefreshToken is not null && string.IsNullOrWhiteSpace(RefreshToken))
                return null;

            return new ConnectOffer(
                platform,
                PlatformAccountId,
                DisplayName,
                new SocialToken(AccessToken, Utc(AccessExpiresTicks)),
                RefreshToken is null ? null : new SocialToken(RefreshToken, Utc(RefreshExpiresTicks)),
                string.IsNullOrWhiteSpace(PlatformUserId) ? null : PlatformUserId.Trim());
        }

        private static DateTime? Utc(long? ticks) => ticks is { } value ? new DateTime(value, DateTimeKind.Utc) : null;
    }
}

/// <summary>The keys the connect derives from <c>PUBLISHING_STATE_KEY</c>, one per purpose, so no key does two jobs.</summary>
internal static class ConnectKeys
{
    public static byte[] Derive(byte[] stateKey, string purpose) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, stateKey, 32, salt: [], info: Encoding.ASCII.GetBytes(purpose));
}

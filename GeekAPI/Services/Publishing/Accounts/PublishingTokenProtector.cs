using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// Whose a sealed token is: the workspace, the platform and the platform's id for the account. That is what identifies an account's row
/// before the row's own id exists (one platform account belongs to one workspace), so it is what each ciphertext is bound to.
/// </summary>
public sealed record TokenOwner(Guid WorkspaceId, string Platform, string PlatformAccountId)
{
    /// <summary>The associated data every seal and open of this owner's tokens carries: <c>workspaceId|platform|platformAccountId</c>.</summary>
    internal byte[] AssociatedData() => Encoding.UTF8.GetBytes($"{WorkspaceId:D}|{Platform}|{PlatformAccountId}");

    public static TokenOwner Of(SocialAccountTokens account) => new(account.WorkspaceId, account.Platform, account.PlatformAccountId);
}

/// <summary>
/// AES-256-GCM for the platform tokens Geek-Social-v2 keeps, copied from GeekSocial's <c>SocialCredentialProtector</c> and changed
/// where GeekSocial's could not serve: its own keys (<c>PUBLISHING_ENCRYPTION_KEY</c>, read once at start); each ciphertext bound to
/// its workspace and its platform account as associated data, so a token moved to another row, another workspace or another account no
/// longer opens; and the key's id written in front of the ciphertext (<c>{keyId}.{base64url(nonce, ciphertext, tag)}</c>), so a new key
/// seals while the old one still opens what it sealed. GeekAPI seals before a token goes to repo/publishing/* and opens after one
/// comes back, so GeekRepository holds ciphertext only. No message here carries a token, a key or any part of either.
/// </summary>
public sealed class PublishingTokenProtector(PublishingPlatformSettings settings)
{
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    /// <summary>Seals <paramref name="token"/> for <paramref name="owner"/> under the first key. Its expiry is not sealed: a date is not a secret.</summary>
    public Result<string> Seal(SocialToken token, TokenOwner owner)
    {
        if (token is null || owner is null)
            return Result<string>.Failure("A token and its owner are required.", StoreFailureCodes.InvalidRequest);
        if (settings.EncryptionKeys.Count == 0)
            return Result<string>.Failure(PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);

        var key = settings.EncryptionKeys[0];
        var plain = Encoding.UTF8.GetBytes(token.Reveal());
        var sealedBytes = new byte[NonceBytes + plain.Length + TagBytes];
        try
        {
            var nonce = sealedBytes.AsSpan(0, NonceBytes);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(key.Key, TagBytes);
            aes.Encrypt(nonce, plain, sealedBytes.AsSpan(NonceBytes, plain.Length), sealedBytes.AsSpan(NonceBytes + plain.Length, TagBytes),
                owner.AssociatedData());
            return Result<string>.Success($"{key.Id}.{Base64Url.EncodeToString(sealedBytes)}");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>
    /// Opens a sealed token for <paramref name="owner"/>, giving it <paramref name="expiresAt"/>. A key id the settings do not hold, a
    /// ciphertext that does not open for this owner (another workspace's or account's, or altered), or text that is not a sealed token
    /// is a failure that says which; there is no token to return.
    /// </summary>
    public Result<SocialToken> Open(string? sealedText, TokenOwner owner, DateTimeOffset? expiresAt)
    {
        if (owner is null)
            return Result<SocialToken>.Failure("A token's owner is required.", StoreFailureCodes.InvalidRequest);
        if (settings.EncryptionKeys.Count == 0)
            return Result<SocialToken>.Failure(PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);

        var dot = sealedText?.IndexOf('.', StringComparison.Ordinal) ?? -1;
        if (dot <= 0)
            return Result<SocialToken>.Failure("The stored token is not one Geek-Social-v2 sealed.", SocialFailureCodes.EncryptionUnavailable);

        var keyId = sealedText![..dot];
        if (!PublishingPlatformSettings.KeyId().IsMatch(keyId))
            return Result<SocialToken>.Failure("The stored token is not one Geek-Social-v2 sealed.", SocialFailureCodes.EncryptionUnavailable);

        var key = settings.EncryptionKeys.FirstOrDefault(k => k.Id == keyId);
        if (key is null)
        {
            return Result<SocialToken>.Failure(
                $"The stored token was sealed with key {keyId}, which {PublishingPlatformSettings.EncryptionKeyVariable} does not hold. "
                + "Put that key back after the one that seals, or connect the account again.",
                SocialFailureCodes.EncryptionUnavailable);
        }

        byte[] sealedBytes;
        try
        {
            sealedBytes = Base64Url.DecodeFromChars(sealedText.AsSpan(dot + 1));
        }
        catch (FormatException)
        {
            return Result<SocialToken>.Failure("The stored token is not one Geek-Social-v2 sealed.", SocialFailureCodes.EncryptionUnavailable);
        }

        if (sealedBytes.Length <= NonceBytes + TagBytes)
            return Result<SocialToken>.Failure("The stored token is not one Geek-Social-v2 sealed.", SocialFailureCodes.EncryptionUnavailable);

        var cipherLength = sealedBytes.Length - NonceBytes - TagBytes;
        var plain = new byte[cipherLength];
        try
        {
            using var aes = new AesGcm(key.Key, TagBytes);
            aes.Decrypt(sealedBytes.AsSpan(0, NonceBytes), sealedBytes.AsSpan(NonceBytes, cipherLength),
                sealedBytes.AsSpan(NonceBytes + cipherLength, TagBytes), plain, owner.AssociatedData());

            var value = Encoding.UTF8.GetString(plain);
            return string.IsNullOrWhiteSpace(value)
                ? Result<SocialToken>.Failure("The stored token opened to nothing.", SocialFailureCodes.EncryptionUnavailable)
                : Result<SocialToken>.Success(new SocialToken(value, expiresAt?.UtcDateTime));
        }
        catch (AuthenticationTagMismatchException)
        {
            return Result<SocialToken>.Failure(
                "The stored token does not open for this workspace and account: it was sealed for another, or it was altered. Connect the account again.",
                SocialFailureCodes.EncryptionUnavailable);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }
}

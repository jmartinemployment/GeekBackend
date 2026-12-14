using System.Security.Cryptography;
using System.Text;

namespace GeekApplication.Models.Catering;

/// <summary>
/// Clients (the portal): a person who orders from a caterer signs in to the same Geek-Cater site as its staff, and sees the caterer's brand
/// and only their own account. GeekOAuth holds the catering.client role; this is the person's link to an account, and their request while
/// the caterer has not yet approved it.
/// </summary>
public static class CateringClientStatuses
{
    /// <summary>Signed up through the caterer's link; waiting for staff to approve and choose the account.</summary>
    public const string Pending = "pending";
    public const string Active = "active";
    public const string Declined = "declined";
    public const string Removed = "removed";

    public static bool IsKnown(string? status) => status is Pending or Active or Declined or Removed;
}

/// <summary>
/// A person's sign-in at a caterer: who they said they are, and the account staff linked them to once approved. PayLater: the account is a
/// house account, so the client may pay on invoice.
/// </summary>
public sealed record CateringClientLogin(
    string UserId,
    string Email,
    string Name,
    string? Company,
    string? Phone,
    string Status,
    string? CustomerId,
    string? ContactId,
    string? CustomerName,
    DateTime CreatedAt,
    DateTime? DecidedAt,
    string? DecidedBy,
    bool PayLater = false);

/// <summary>
/// Joining a caterer, signed in. With a valid invitation for the same email, the person is active on the invited account at once;
/// otherwise their request waits for approval.
/// </summary>
public sealed record CateringClientJoinCommand(string UserId, string Email, string Name, string? Company, string? Phone, string? InviteTokenHash);

public sealed record CateringClientJoinResult(CateringClientLogin Login, bool Activated);

/// <summary>Staff decide a request (or remove an active client): Active needs the account; Declined and Removed do not.</summary>
public sealed record CateringClientDecisionCommand(string Status, string? CustomerId, string? ContactId, string? By);

/// <summary>An invitation to sign in as a client of an account. Only the token's SHA-256 is stored; the token is emailed.</summary>
public sealed record CateringClientInviteCommand(string Email, string Name, string CustomerId, string? ContactId, string TokenHash, DateTime ExpiresAt, string? By);

public sealed record CateringClientInvite(Guid Id, string Email, string Name, string CustomerId, string? ContactId, string? CustomerName, DateTime ExpiresAt, DateTime CreatedAt);

/// <summary>What staff see on Clients: requests waiting, active clients, and invitations not yet used.</summary>
public sealed record CateringClientRoster(IReadOnlyList<CateringClientLogin> Logins, IReadOnlyList<CateringClientInvite> Invites);

public static class CateringClients
{
    public const int NameMax = 120;
    public const int CompanyMax = 160;
    public const int PhoneMax = 40;
    public const int InviteDays = 14;

    /// <summary>A random token for an invitation link: 32 bytes, URL-safe.</summary>
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string token) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static string? Email(string? raw)
    {
        var email = raw?.Trim().ToLowerInvariant();
        return email is { Length: > 3 and <= 254 } && email.Contains('@', StringComparison.Ordinal) && !email.Contains(' ', StringComparison.Ordinal) ? email : null;
    }

    /// <summary>Why a request to join can't be taken, or null.</summary>
    public static string? Check(CateringClientJoinCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.UserId)) return "Sign in first.";
        if (Email(command.Email) is null) return "Your sign-in has no email address. Add one to your account, then try again.";
        var name = command.Name?.Trim() ?? "";
        if (name.Length == 0) return "Enter your name.";
        if (name.Length > NameMax) return $"Your name is at most {NameMax} characters.";
        if ((command.Company?.Trim().Length ?? 0) > CompanyMax) return $"The company name is at most {CompanyMax} characters.";
        if ((command.Phone?.Trim().Length ?? 0) > PhoneMax) return $"The phone number is at most {PhoneMax} characters.";
        return null;
    }

    public static string? Check(CateringClientDecisionCommand command)
    {
        if (command.Status is not (CateringClientStatuses.Active or CateringClientStatuses.Declined or CateringClientStatuses.Removed))
            return "Approve, decline or remove.";
        if (command.Status == CateringClientStatuses.Active && string.IsNullOrWhiteSpace(command.CustomerId)) return "Choose the client's account.";
        return null;
    }

    public static string? Check(CateringClientInviteCommand command)
    {
        if (Email(command.Email) is null) return "Enter the email address to invite.";
        if (string.IsNullOrWhiteSpace(command.Name) || command.Name.Trim().Length > NameMax) return "Enter the person's name.";
        if (string.IsNullOrWhiteSpace(command.CustomerId)) return "Choose the account they sign in to.";
        if (string.IsNullOrWhiteSpace(command.TokenHash)) return "The invitation has no token.";
        return null;
    }
}

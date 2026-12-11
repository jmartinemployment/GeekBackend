namespace GeekApplication.Models.Social;

/// <summary>What removing an account deleted from the store, by kind. Counts only; no text.</summary>
public sealed class SocialDisconnectCounts
{
    public int ReplyDrafts { get; set; }
    public int Comments { get; set; }
    public int Posts { get; set; }
    public int ActionRows { get; set; }
}

/// <summary>
/// What disconnecting an account did. The account, its token and everything the platform gave GeekSocial about it are
/// gone from the store whenever this is returned. <see cref="SubscriptionRemoved"/> says whether the platform was also
/// told to stop sending events; when it was not, <see cref="SubscriptionNote"/> says why, and the caller shows it.
/// </summary>
public sealed class SocialDisconnectOutcome
{
    public Guid AccountId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    public bool SubscriptionRemoved { get; set; }

    /// <summary>Why the subscription was not removed, or, when it was never made, that there was nothing to stop. Null when the platform confirmed it.</summary>
    public string? SubscriptionNote { get; set; }

    /// <summary>
    /// Whether the platform confirmed GeekSocial's access is withdrawn, or null where the platform has nothing to withdraw
    /// beyond the deleted token (every platform but YouTube). False comes with <see cref="AccessNote"/> saying why.
    /// </summary>
    public bool? AccessRevoked { get; set; }
    public string? AccessNote { get; set; }
    public SocialDisconnectCounts Deleted { get; set; } = new();
}

/// <summary>The states of a platform's data-deletion request.</summary>
public static class SocialDeletionStatuses
{
    public const string Completed = "completed";
    public const string NothingFound = "nothing_found";
}

/// <summary>What the platform's status page for a deletion request shows. It carries no one's id, tenant or name.</summary>
public sealed class SocialDeletionRequest
{
    public string ConfirmationCode { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }

    /// <summary>A <see cref="SocialDeletionStatuses"/> value.</summary>
    public string Status { get; set; } = SocialDeletionStatuses.Completed;
    public int AccountsRemoved { get; set; }
}

/// <summary>The body GeekAPI sends GeekRepository to delete what a platform's person authorized.</summary>
public sealed class RemoveByPlatformUserBody
{
    /// <summary>The platforms whose accounts the person authorized and are to be deleted.</summary>
    public List<string> Platforms { get; set; } = new();
    public string PlatformUserId { get; set; } = string.Empty;
    public string? ConfirmationCode { get; set; }
    public DateTime At { get; set; }
    /// <summary>Additional accounts already removed from geek_publishing for the same platform user so the deletion status record reflects the total.</summary>
    public int AdditionalAccountsRemoved { get; set; }
}

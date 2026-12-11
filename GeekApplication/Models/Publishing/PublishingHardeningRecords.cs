namespace GeekApplication.Models.Publishing;

/// <summary>One ASP.NET Core Data Protection key XML element persisted in geek_publishing.data_protection_keys.</summary>
public sealed record DataProtectionKeyRecord(Guid Id, string FriendlyName, string Xml, DateTimeOffset CreatedAt);

/// <summary>Command to persist one ASP.NET Core Data Protection key XML element.</summary>
public sealed record StoreDataProtectionKeyCommand(string FriendlyName, string Xml);

/// <summary>One Publishing step failure kept for operators and purged after 30 days.</summary>
public sealed record PublishingStepFailure(Guid Id, Guid? WorkspaceId, string Step, string Code, DateTimeOffset OccurredAt);

/// <summary>Command to record a Publishing step failure (no token, comment body, or person's name).</summary>
public sealed record RecordPublishingStepFailureCommand(Guid? WorkspaceId, string Step, string Code, DateTimeOffset OccurredAt);

/// <summary>Deletes every connected account in geek_publishing authorized by a platform user (Meta deletion/deauthorize callbacks).</summary>
public sealed record RemovePublishingAccountsByPlatformUserCommand(IReadOnlyList<string> Platforms, string PlatformUserId);

/// <summary>What removing a platform user's geek_publishing accounts deleted.</summary>
public sealed record RemovedPublishingAccounts(int AccountsRemoved, IReadOnlyList<Guid> RemovedPostIds, IReadOnlyList<Guid> RemovedMediaIds);

/// <summary>Command to run Publishing's retention purge as of <see cref="AsOf"/>.</summary>
public sealed record PublishingPurgeCommand(DateTimeOffset AsOf);

/// <summary>Counts of rows removed or scrubbed by one Publishing retention purge pass.</summary>
public sealed record PublishingPurgeResult(
    int StepFailuresDeleted,
    int ConnectChoicesDeleted,
    int LinkedInMetricsDeleted,
    int InboxTextsPurged = 0,
    int InboxAuthorsPurged = 0,
    int InboxDraftsDeleted = 0,
    int InboxTriageDeleted = 0);

/// <summary>Retention windows enforced by the Publishing maintenance purge.</summary>
public static class PublishingRetentionWindows
{
    public static readonly TimeSpan StepFailures = TimeSpan.FromDays(30);
    public static readonly TimeSpan LinkedInMetrics = TimeSpan.FromHours(48);
}

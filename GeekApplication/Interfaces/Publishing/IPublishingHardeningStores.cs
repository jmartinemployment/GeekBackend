using GeekApplication.Models.Publishing;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Publishing;

/// <summary>geek_publishing.data_protection_keys: persistent ASP.NET Core Data Protection key ring through GeekRepository.</summary>
public interface IDataProtectionKeyStore
{
    Task<Result<IReadOnlyList<DataProtectionKeyRecord>>> ListAsync(CancellationToken ct = default);

    Task<Result<DataProtectionKeyRecord>> StoreAsync(StoreDataProtectionKeyCommand command, CancellationToken ct = default);
}

/// <summary>geek_publishing.step_failures: persistent operator-visible failures for Publishing workflows.</summary>
public interface IPublishingStepFailureStore
{
    Task<Result<PublishingStepFailure>> RecordAsync(RecordPublishingStepFailureCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<PublishingStepFailure>>> ListAsync(Guid? workspaceId, int limit, CancellationToken ct = default);
}

/// <summary>Maintenance operations for geek_publishing invoked on GeekAPI's Scheduler (never polled).</summary>
public interface IPublishingMaintenanceStore
{
    Task<Result<PublishingPurgeResult>> PurgeExpiredAsync(PublishingPurgeCommand command, CancellationToken ct = default);
}

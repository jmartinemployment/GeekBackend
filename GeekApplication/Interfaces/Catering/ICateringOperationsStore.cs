using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

public interface ICateringOperationsStore
{
    Task<Result<IReadOnlyList<CateringHaccpLog>>> ListHaccpLogsAsync(Guid jobId, CancellationToken ct = default);
    Task<Result<CateringHaccpLog>> RecordHaccpLogAsync(Guid jobId, RecordHaccpLogCommand command, CancellationToken ct = default);
    Task<Result<CateringReminderRules>> GetReminderRulesAsync(CancellationToken ct = default);
    Task<Result<CateringReminderRules>> SaveReminderRulesAsync(SaveCateringReminderRulesCommand command, CancellationToken ct = default);
}

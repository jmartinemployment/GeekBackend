using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

/// <summary>
/// The active business's file records and retention (P1.5). GeekRepository implements it. No retention keeps every file forever; a
/// retention period deletes delivery proof photos and signatures that much after they were uploaded, and never menu photos or logos.
/// </summary>
public interface ICateringFileStore
{
    /// <summary>Records a signed upload. A key outside the active business's prefix, or for an unknown purpose, is invalid.</summary>
    Task<Result<Guid>> RecordAsync(RecordCateringFileCommand command, CancellationToken ct = default);

    Task<Result<CateringFileRetention>> GetRetentionAsync(CancellationToken ct = default);

    /// <summary>Sets or clears the retention and moves every proof photo's and signature's deletion to match.</summary>
    Task<Result<CateringFileRetention>> SetRetentionAsync(CateringFileRetention retention, CancellationToken ct = default);
}

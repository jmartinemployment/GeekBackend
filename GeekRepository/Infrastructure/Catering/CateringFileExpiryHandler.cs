using System.Net;
using System.Text.Json;
using GeekApplication.Storage;
using GeekRepository.Data;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Infrastructure.Catering;

/// <summary>
/// Deletes one delivery proof photo or signature when its business's retention ends it (P1.5). Scheduled per file by
/// CateringFileRepository; the scheduler worker has already made the file's business active. A key outside that business's prefix,
/// or a menu photo or logo, is refused, so retention can never reach another business's file or a guest-visible one. Deleting an
/// object that is already gone counts as done. Unset storage settings fail the step, which then retries and finally goes dead.
/// </summary>
public sealed class CateringFileExpiryHandler(
    CateringDbContext db,
    IHttpClientFactory http,
    TimeProvider clock,
    CateringStorageSettings? settings = null) : ICateringScheduledJobHandler
{
    public const string JobKind = "file.expire";

    private readonly CateringStorageSettings? storage = settings ?? CateringStorageSettings.FromEnvironment();

    public sealed record Payload(string Key);

    public string Kind => JobKind;

    public async Task HandleAsync(CateringScheduledJob job, CancellationToken ct)
    {
        var key = JsonSerializer.Deserialize<Payload>(job.Payload)?.Key;
        if (!CateringFileKeys.Owns(job.BusinessId, key, out var purpose) || !CateringFileKeys.Expiring.Contains(purpose))
            throw new InvalidOperationException($"Retention does not apply to file key '{key}'.");
        if (storage is null)
            throw new InvalidOperationException("File storage is not set up (CATERING_STORAGE_*), so the file cannot be deleted.");

        var url = storage.PresignedUrl("DELETE", key!, clock.GetUtcNow(), TimeSpan.FromMinutes(5));
        using var response = await http.CreateClient(nameof(CateringFileExpiryHandler)).DeleteAsync(url, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
            throw new HttpRequestException($"The bucket answered {(int)response.StatusCode} when deleting the file.");

        var now = clock.GetUtcNow().UtcDateTime;
        await db.Files.Where(x => x.Key == key && x.DeletedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedAt, now), ct);
    }
}

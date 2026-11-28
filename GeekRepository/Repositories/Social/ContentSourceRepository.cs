using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Social;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Social;

/// <summary>Source Library persistence. A URL enters the library before extraction, never as fake extracted content.</summary>
public sealed class ContentSourceRepository : IContentSourceStore
{
    private const int MaxListLimit = 200;
    private readonly SocialDbContext _db;
    private readonly TimeProvider _time;

    public ContentSourceRepository(SocialDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<Result<ContentSource>> CreateAsync(Guid tenantId, CreateContentSourceCommand command, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) return Result<ContentSource>.Failure("A tenant is required.", SocialFailureCodes.InvalidRequest);
        if (command is null || string.IsNullOrWhiteSpace(command.Url)) return Result<ContentSource>.Failure("A source URL is required.", SocialFailureCodes.InvalidRequest);
        if (!Uri.TryCreate(command.Url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return Result<ContentSource>.Failure("A source URL must be an absolute https address.", SocialFailureCodes.InvalidRequest);

        var canonicalUrl = uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped).TrimEnd('/');
        if (canonicalUrl.Length > 2048) return Result<ContentSource>.Failure("A source URL is too long.", SocialFailureCodes.InvalidRequest);
        var existing = await _db.ContentSources.AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.CanonicalUrl == canonicalUrl, ct).ConfigureAwait(false);
        if (existing is not null) return Result<ContentSource>.Failure("That source is already in this library.", SocialFailureCodes.Conflict);

        var row = new ContentSourceRow
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Kind = ContentSourceKinds.Url,
            CanonicalUrl = canonicalUrl,
            Status = ContentSourceStatuses.PendingExtraction,
            CreatedAt = _time.GetUtcNow().UtcDateTime,
        };
        _db.ContentSources.Add(row);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Result<ContentSource>.Success(ToModel(row));
    }

    public async Task<Result<IReadOnlyList<ContentSource>>> ListAsync(Guid tenantId, int limit, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) return Result<IReadOnlyList<ContentSource>>.Failure("A tenant is required.", SocialFailureCodes.InvalidRequest);
        var safeLimit = limit is < 1 or > MaxListLimit ? 50 : limit;
        var rows = await _db.ContentSources.AsNoTracking().Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.CreatedAt).Take(safeLimit).ToListAsync(ct).ConfigureAwait(false);
        return Result<IReadOnlyList<ContentSource>>.Success(rows.Select(ToModel).ToList());
    }

    private static ContentSource ToModel(ContentSourceRow row) => new()
    {
        Id = row.Id, TenantId = row.TenantId, Kind = row.Kind, CanonicalUrl = row.CanonicalUrl,
        Status = row.Status, Title = row.Title, ExtractedText = row.ExtractedText,
        CreatedAt = row.CreatedAt, RetrievedAt = row.RetrievedAt,
    };
}

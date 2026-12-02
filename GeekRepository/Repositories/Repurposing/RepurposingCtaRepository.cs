using Dapper;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Repurposing.RepurposingDb;

namespace GeekRepository.Repositories.Repurposing;

/// <summary>
/// geek_repurposing.ctas over Dapper: one tenant's CTA library, the addresses a long-form article may link to. A CTA is
/// checked as v1's is (<c>ContentProfileRepository.CreateCtaAsync</c>): a label and a purpose, and an absolute https
/// address, stored in the form <see cref="Uri.ToString()"/> gives it so the judge compares like with like. Every read and
/// write names its tenant, and another tenant's CTA answers not found.
/// </summary>
public sealed class RepurposingCtaRepository(IDbConnectionFactory db, ILogger<RepurposingCtaRepository> logger) : IRepurposingCtaStore
{
    internal const string Columns = """
        id AS Id,
        tenant_id AS TenantId,
        label AS Label,
        purpose AS Purpose,
        target_url AS TargetUrl,
        is_active AS IsActive,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt
        """;

    public async Task<Result<IReadOnlyList<RepurposingCta>>> ListAsync(Guid tenantId, bool activeOnly, int limit, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) return Invalid<IReadOnlyList<RepurposingCta>>("A tenant is required.");
        if (LimitProblem(limit) is { } problem) return Invalid<IReadOnlyList<RepurposingCta>>(problem);

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<CtaRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM geek_repurposing.ctas
             WHERE tenant_id = @tenantId
               AND (NOT @activeOnly OR is_active)
             ORDER BY label, id
             LIMIT @limit;
            """, new { tenantId, activeOnly, limit }, cancellationToken: ct));
        return Result<IReadOnlyList<RepurposingCta>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<RepurposingCta>> GetAsync(Guid tenantId, Guid ctaId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || ctaId == Guid.Empty) return Invalid<RepurposingCta>("A tenant and a CTA are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<CtaRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_repurposing.ctas WHERE id = @ctaId AND tenant_id = @tenantId;",
            new { tenantId, ctaId }, cancellationToken: ct));
        return row is null ? NotFound<RepurposingCta>("No CTA has that id.") : Result<RepurposingCta>.Success(row.ToModel());
    }

    public async Task<Result<RepurposingCta>> CreateAsync(Guid tenantId, SaveRepurposingCtaCommand command, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) return Invalid<RepurposingCta>("A tenant is required.");
        if (Checked(command, out var cta) is { } problem) return Invalid<RepurposingCta>(problem);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<CtaRow>(new CommandDefinition($"""
                INSERT INTO geek_repurposing.ctas (tenant_id, label, purpose, target_url, is_active)
                VALUES (@tenantId, @Label, @Purpose, @TargetUrl, @IsActive)
                RETURNING {Columns};
                """,
                new { tenantId, cta.Label, cta.Purpose, cta.TargetUrl, cta.IsActive }, cancellationToken: ct));
            return Result<RepurposingCta>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            logger.LogWarning("A CTA was refused: tenant {TenantId} does not exist.", tenantId);
            return NotFound<RepurposingCta>("No tenant has that id.");
        }
    }

    public async Task<Result<RepurposingCta>> UpdateAsync(Guid tenantId, Guid ctaId, SaveRepurposingCtaCommand command, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || ctaId == Guid.Empty) return Invalid<RepurposingCta>("A tenant and a CTA are required.");
        if (Checked(command, out var cta) is { } problem) return Invalid<RepurposingCta>(problem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<CtaRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.ctas
               SET label = @Label,
                   purpose = @Purpose,
                   target_url = @TargetUrl,
                   is_active = @IsActive
             WHERE id = @ctaId
               AND tenant_id = @tenantId
            RETURNING {Columns};
            """,
            new { tenantId, ctaId, cta.Label, cta.Purpose, cta.TargetUrl, cta.IsActive }, cancellationToken: ct));
        return row is null ? NotFound<RepurposingCta>("No CTA has that id.") : Result<RepurposingCta>.Success(row.ToModel());
    }

    public async Task<Result<bool>> DeleteAsync(Guid tenantId, Guid ctaId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || ctaId == Guid.Empty) return Invalid<bool>("A tenant and a CTA are required.");

        await using var conn = await OpenAsync(db, ct);
        var deleted = await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM geek_repurposing.ctas WHERE id = @ctaId AND tenant_id = @tenantId;",
            new { tenantId, ctaId }, cancellationToken: ct));
        return deleted == 1 ? Result<bool>.Success(true) : NotFound<bool>("No CTA has that id.");
    }

    /// <summary>A CTA as it is stored: trimmed, with its address in <see cref="Uri"/>'s own form. Null when it may be stored.</summary>
    public static string? Checked(SaveRepurposingCtaCommand? command, out SaveRepurposingCtaCommand cta)
    {
        cta = null!;
        if (command is null) return "A CTA is required.";
        if (Blank(command.Label) || Blank(command.Purpose)) return "A CTA needs a label and a purpose.";

        var label = command.Label.Trim();
        var purpose = command.Purpose.Trim();
        if (label.Length > RepurposingLimits.MaxCtaLabelCharacters)
            return $"A label is at most {RepurposingLimits.MaxCtaLabelCharacters} characters.";
        if (HasControl(label)) return "A label cannot hold control characters.";
        if (purpose.Length > RepurposingLimits.MaxCtaPurposeCharacters)
            return $"A purpose is at most {RepurposingLimits.MaxCtaPurposeCharacters} characters.";
        if (purpose.Contains('\0')) return "A purpose cannot hold a NUL character.";

        if (Blank(command.TargetUrl)
            || !Uri.TryCreate(command.TargetUrl.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrEmpty(uri.Host))
        {
            return "A CTA's address must be an absolute https address.";
        }

        var address = uri.ToString();
        if (address.Length > RepurposingLimits.MaxCtaUrlCharacters)
            return $"A CTA's address is at most {RepurposingLimits.MaxCtaUrlCharacters} characters.";

        cta = new SaveRepurposingCtaCommand(label, purpose, address, command.IsActive);
        return null;
    }

    internal sealed class CtaRow
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        public string Label { get; init; } = "";
        public string Purpose { get; init; } = "";
        public string TargetUrl { get; init; } = "";
        public bool IsActive { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public RepurposingCta ToModel() => new(Id, TenantId, Label, Purpose, TargetUrl, IsActive, Utc(CreatedAt), Utc(UpdatedAt));
    }
}

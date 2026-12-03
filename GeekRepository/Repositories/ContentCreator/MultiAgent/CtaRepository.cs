using Dapper;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.ContentCreator.MultiAgent;

/// <summary>
/// content_creator.ctas over Dapper: one workspace's CTA library, the addresses a long-form article may link to. A CTA is
/// checked as v1's is (<c>ContentProfileRepository.CreateCtaAsync</c>): a label and a purpose, and an absolute https
/// address, stored in the form <see cref="Uri.ToString()"/> gives it so the judge compares like with like. Every read and
/// write names its workspace, and another workspace's CTA answers not found.
/// </summary>
public sealed class CtaRepository(IDbConnectionFactory db, ILogger<CtaRepository> logger) : ICtaStore
{
    internal const string Columns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        label AS Label,
        purpose AS Purpose,
        target_url AS TargetUrl,
        is_active AS IsActive,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt
        """;

    public async Task<Result<IReadOnlyList<Cta>>> ListAsync(Guid workspaceId, bool activeOnly, int limit, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<Cta>>("A workspace is required.");
        if (LimitProblem(limit) is { } problem) return Invalid<IReadOnlyList<Cta>>(problem);

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<CtaRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM content_creator.ctas
             WHERE workspace_id = @workspaceId
               AND (NOT @activeOnly OR is_active)
             ORDER BY label, id
             LIMIT @limit;
            """, new { workspaceId, activeOnly, limit }, cancellationToken: ct));
        return Result<IReadOnlyList<Cta>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<Cta>> GetAsync(Guid workspaceId, Guid ctaId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || ctaId == Guid.Empty) return Invalid<Cta>("A workspace and a CTA are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<CtaRow>(new CommandDefinition(
            $"SELECT {Columns} FROM content_creator.ctas WHERE id = @ctaId AND workspace_id = @workspaceId;",
            new { workspaceId, ctaId }, cancellationToken: ct));
        return row is null ? NotFound<Cta>("No CTA has that id.") : Result<Cta>.Success(row.ToModel());
    }

    public async Task<Result<Cta>> CreateAsync(Guid workspaceId, SaveCtaCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<Cta>("A workspace is required.");
        if (Checked(command, out var cta) is { } problem) return Invalid<Cta>(problem);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<CtaRow>(new CommandDefinition($"""
                INSERT INTO content_creator.ctas (workspace_id, label, purpose, target_url, is_active)
                VALUES (@workspaceId, @Label, @Purpose, @TargetUrl, @IsActive)
                RETURNING {Columns};
                """,
                new { workspaceId, cta.Label, cta.Purpose, cta.TargetUrl, cta.IsActive }, cancellationToken: ct));
            return Result<Cta>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            logger.LogWarning("A CTA was refused: workspace {WorkspaceId} does not exist.", workspaceId);
            return NotFound<Cta>("No workspace has that id.");
        }
    }

    public async Task<Result<Cta>> UpdateAsync(Guid workspaceId, Guid ctaId, SaveCtaCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || ctaId == Guid.Empty) return Invalid<Cta>("A workspace and a CTA are required.");
        if (Checked(command, out var cta) is { } problem) return Invalid<Cta>(problem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<CtaRow>(new CommandDefinition($"""
            UPDATE content_creator.ctas
               SET label = @Label,
                   purpose = @Purpose,
                   target_url = @TargetUrl,
                   is_active = @IsActive
             WHERE id = @ctaId
               AND workspace_id = @workspaceId
            RETURNING {Columns};
            """,
            new { workspaceId, ctaId, cta.Label, cta.Purpose, cta.TargetUrl, cta.IsActive }, cancellationToken: ct));
        return row is null ? NotFound<Cta>("No CTA has that id.") : Result<Cta>.Success(row.ToModel());
    }

    public async Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid ctaId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || ctaId == Guid.Empty) return Invalid<bool>("A workspace and a CTA are required.");

        await using var conn = await OpenAsync(db, ct);
        var deleted = await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM content_creator.ctas WHERE id = @ctaId AND workspace_id = @workspaceId;",
            new { workspaceId, ctaId }, cancellationToken: ct));
        return deleted == 1 ? Result<bool>.Success(true) : NotFound<bool>("No CTA has that id.");
    }

    /// <summary>A CTA as it is stored: trimmed, with its address in <see cref="Uri"/>'s own form. Null when it may be stored.</summary>
    public static string? Checked(SaveCtaCommand? command, out SaveCtaCommand cta)
    {
        cta = null!;
        if (command is null) return "A CTA is required.";
        if (Blank(command.Label) || Blank(command.Purpose)) return "A CTA needs a label and a purpose.";

        var label = command.Label.Trim();
        var purpose = command.Purpose.Trim();
        if (label.Length > CtaLimits.MaxLabelCharacters)
            return $"A label is at most {CtaLimits.MaxLabelCharacters} characters.";
        if (HasControl(label)) return "A label cannot hold control characters.";
        if (purpose.Length > CtaLimits.MaxPurposeCharacters)
            return $"A purpose is at most {CtaLimits.MaxPurposeCharacters} characters.";
        if (purpose.Contains('\0')) return "A purpose cannot hold a NUL character.";

        if (Blank(command.TargetUrl)
            || !Uri.TryCreate(command.TargetUrl.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrEmpty(uri.Host))
        {
            return "A CTA's address must be an absolute https address.";
        }

        var address = uri.ToString();
        if (address.Length > CtaLimits.MaxUrlCharacters)
            return $"A CTA's address is at most {CtaLimits.MaxUrlCharacters} characters.";

        cta = new SaveCtaCommand(label, purpose, address, command.IsActive);
        return null;
    }

    internal sealed class CtaRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public string Label { get; init; } = "";
        public string Purpose { get; init; } = "";
        public string TargetUrl { get; init; } = "";
        public bool IsActive { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public Cta ToModel() => new(Id, WorkspaceId, Label, Purpose, TargetUrl, IsActive, Utc(CreatedAt), Utc(UpdatedAt));
    }
}

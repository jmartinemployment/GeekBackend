using Dapper;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Workspaces;

/// <summary>
/// geek_workspaces.workspace_logos over Dapper: which stored file is the workspace's white logo and which its black. Choosing again
/// replaces the colour's. Logs carry ids and colours, never a file name.
/// </summary>
public sealed class WorkspaceLogoRepository(IDbConnectionFactory db, ILogger<WorkspaceLogoRepository> logger) : IWorkspaceLogoStore
{
    internal const string Columns = """
        workspace_id AS WorkspaceId,
        colour AS Colour,
        media_id AS MediaId,
        file_name AS FileName,
        content_type AS ContentType,
        chosen_at AS ChosenAt
        """;

    public async Task<Result<IReadOnlyList<WorkspaceLogo>>> ListLogosAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<WorkspaceLogo>>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<LogoRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_workspaces.workspace_logos WHERE workspace_id = @workspaceId ORDER BY CASE colour WHEN 'white' THEN 0 ELSE 1 END;",
            new { workspaceId }, cancellationToken: ct));
        IReadOnlyList<WorkspaceLogo> logos = rows.Select(row => row.ToModel()).ToList();
        return Result<IReadOnlyList<WorkspaceLogo>>.Success(logos);
    }

    public async Task<Result<WorkspaceLogo>> ChooseLogoAsync(Guid workspaceId, string colour, ChooseWorkspaceLogoCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<WorkspaceLogo>("A workspace is required.");
        if (WorkspaceLogoLimits.Problem(colour, command) is { } problem) return Invalid<WorkspaceLogo>(problem);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<LogoRow>(new CommandDefinition($"""
                INSERT INTO geek_workspaces.workspace_logos (workspace_id, colour, media_id, file_name, content_type)
                VALUES (@workspaceId, @colour, @MediaId, @FileName, @ContentType)
                ON CONFLICT (workspace_id, colour) DO UPDATE
                   SET media_id = EXCLUDED.media_id, file_name = EXCLUDED.file_name, content_type = EXCLUDED.content_type, chosen_at = now()
                RETURNING {Columns};
                """,
                new { workspaceId, colour, command.MediaId, FileName = command.FileName.Trim(), command.ContentType }, cancellationToken: ct));
            logger.LogInformation("Workspace {WorkspaceId} chose its {Colour} logo: file {MediaId}.", workspaceId, colour, command.MediaId);
            return Result<WorkspaceLogo>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            logger.LogWarning("A logo was refused: workspace {WorkspaceId} does not exist.", workspaceId);
            return NotFound<WorkspaceLogo>("No workspace has that id.");
        }
    }

    internal sealed class LogoRow
    {
        public Guid WorkspaceId { get; init; }
        public string Colour { get; init; } = "";
        public Guid MediaId { get; init; }
        public string FileName { get; init; } = "";
        public string ContentType { get; init; } = "";
        public DateTime ChosenAt { get; init; }

        public WorkspaceLogo ToModel() => new(WorkspaceId, Colour, MediaId, FileName, ContentType, Utc(ChosenAt));
    }
}

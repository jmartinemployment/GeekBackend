using Dapper;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.ContentCreator.MultiAgent;

/// <summary>
/// content_creator.project_marks over Dapper: each project's wordmark, made once by GeekAPI through the Image Generator and kept. A
/// project has one mark: the first one saved is kept, and a later save (another run that made one at the same moment) answers the one
/// kept, so every graphic of the project carries the same mark. Every read and write names its workspace, and another workspace's
/// project answers not found.
/// </summary>
public sealed class ProjectMarkRepository(IDbConnectionFactory db, ILogger<ProjectMarkRepository> logger) : IProjectMarkStore
{
    internal const string Columns = """
        project_id AS ProjectId,
        workspace_id AS WorkspaceId,
        image AS Image,
        content_type AS ContentType,
        prompt AS Prompt,
        made_at AS MadeAt
        """;

    public async Task<Result<ProjectMark>> GetAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || projectId == Guid.Empty) return Invalid<ProjectMark>("A workspace and a project are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await ReadAsync(conn, workspaceId, projectId, ct);
        return row is null ? NotFound<ProjectMark>("This project has no mark yet.") : Result<ProjectMark>.Success(row.ToModel());
    }

    public async Task<Result<ProjectMark>> SaveAsync(Guid workspaceId, Guid projectId, SaveProjectMarkCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || projectId == Guid.Empty) return Invalid<ProjectMark>("A workspace and a project are required.");
        if (ProjectMarkLimits.Problem(command) is { } problem) return Invalid<ProjectMark>(problem);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleOrDefaultAsync<MarkRow>(new CommandDefinition($"""
                INSERT INTO content_creator.project_marks (project_id, workspace_id, image, content_type, prompt)
                VALUES (@projectId, @workspaceId, @Image, @ContentType, @Prompt)
                ON CONFLICT (project_id) DO NOTHING
                RETURNING {Columns};
                """,
                new { workspaceId, projectId, command.Image, command.ContentType, Prompt = command.Prompt.Trim() }, cancellationToken: ct));
            if (row is not null) return Result<ProjectMark>.Success(row.ToModel());

            // Another save was first: its mark is the project's. One kept under another workspace is not this workspace's to read.
            var kept = await ReadAsync(conn, workspaceId, projectId, ct);
            if (kept is not null) return Result<ProjectMark>.Success(kept.ToModel());
            logger.LogWarning("A mark for project {ProjectId} was refused: the project's mark is kept under another workspace.", projectId);
            return Conflict<ProjectMark>("That project's mark is kept under another workspace. Nothing was written.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            logger.LogWarning("A mark was refused: workspace {WorkspaceId} does not exist.", workspaceId);
            return NotFound<ProjectMark>("No workspace has that id.");
        }
    }

    private static Task<MarkRow?> ReadAsync(NpgsqlConnection conn, Guid workspaceId, Guid projectId, CancellationToken ct) =>
        conn.QuerySingleOrDefaultAsync<MarkRow>(new CommandDefinition(
            $"SELECT {Columns} FROM content_creator.project_marks WHERE project_id = @projectId AND workspace_id = @workspaceId;",
            new { workspaceId, projectId }, cancellationToken: ct));

    internal sealed class MarkRow
    {
        public Guid ProjectId { get; init; }
        public Guid WorkspaceId { get; init; }
        public byte[] Image { get; init; } = [];
        public string ContentType { get; init; } = "";
        public string Prompt { get; init; } = "";
        public DateTime MadeAt { get; init; }

        public ProjectMark ToModel() => new(ProjectId, WorkspaceId, Image, ContentType, Prompt, Utc(MadeAt));
    }
}

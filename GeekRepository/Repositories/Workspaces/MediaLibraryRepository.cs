using Dapper;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Workspaces;

/// <summary>
/// geek_workspaces.media_libraries over Dapper: one location per workspace, replaced when it is set again. Logs carry ids and codes,
/// never a path.
/// </summary>
public sealed partial class MediaLibraryRepository(IDbConnectionFactory db, ILogger<MediaLibraryRepository> logger) : IMediaLibraryStore
{
    internal const string Columns = """
        workspace_id AS WorkspaceId,
        location AS Location,
        volume_id AS VolumeId,
        set_at AS SetAt,
        logos_folder AS LogosFolder
        """;

    public async Task<Result<MediaLibrary>> GetAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<MediaLibrary>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<LibraryRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_workspaces.media_libraries WHERE workspace_id = @workspaceId;",
            new { workspaceId }, cancellationToken: ct));
        return row is null
            ? NotFound<MediaLibrary>("No Media Library location is set for this workspace.")
            : Result<MediaLibrary>.Success(row.ToModel());
    }

    public async Task<Result<MediaLibrary>> SetAsync(Guid workspaceId, SetMediaLibraryCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<MediaLibrary>("A workspace is required.");
        if (command is null) return Invalid<MediaLibrary>("A location is required.");
        if (MediaLibraryLimits.LocationProblem(command.Location) is { } location) return Invalid<MediaLibrary>(location);
        if (MediaLibraryLimits.VolumeIdProblem(command.VolumeId) is { } volume) return Invalid<MediaLibrary>(volume);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<LibraryRow>(new CommandDefinition($"""
                INSERT INTO geek_workspaces.media_libraries (workspace_id, location, volume_id)
                VALUES (@workspaceId, @Location, @VolumeId)
                ON CONFLICT (workspace_id) DO UPDATE
                   SET location = EXCLUDED.location,
                       volume_id = EXCLUDED.volume_id,
                       set_at = now()
                RETURNING {Columns};
                """,
                new { workspaceId, command.Location, command.VolumeId }, cancellationToken: ct));
            return Result<MediaLibrary>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            LogNoWorkspace(workspaceId);
            return NotFound<MediaLibrary>("No workspace has that id.");
        }
    }

    public async Task<Result<MediaLibrary>> SetLogosFolderAsync(Guid workspaceId, SetLogosFolderCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<MediaLibrary>("A workspace is required.");
        if (MediaLibraryLimits.FolderProblem(command?.Folder) is { } problem) return Invalid<MediaLibrary>(problem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<LibraryRow>(new CommandDefinition($"""
            UPDATE geek_workspaces.media_libraries
               SET logos_folder = @Folder
             WHERE workspace_id = @workspaceId
            RETURNING {Columns};
            """, new { workspaceId, command!.Folder }, cancellationToken: ct));
        return row is null
            ? NotFound<MediaLibrary>("Choose your Media Library's folder first; the logos folder is a folder inside it.")
            : Result<MediaLibrary>.Success(row.ToModel());
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A Media Library location was refused: workspace {WorkspaceId} does not exist.")]
    private partial void LogNoWorkspace(Guid workspaceId);

    internal sealed class LibraryRow
    {
        public Guid WorkspaceId { get; init; }
        public string Location { get; init; } = "";
        public string VolumeId { get; init; } = "";
        public DateTime SetAt { get; init; }
        public string? LogosFolder { get; init; }

        public MediaLibrary ToModel() => new(WorkspaceId, Location, VolumeId, Utc(SetAt), LogosFolder);
    }
}

using Dapper;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Workspaces;

/// <summary>
/// content_creator.media over Dapper: one row per file staged on the media server. Each state is written once, by a guarded UPDATE
/// whose zero rows are read back to say why (not there, already so, or not allowed), so a write sent again changes nothing and a write
/// the row's state does not allow is refused rather than overwriting it. Logs carry ids and codes, never a name or a path.
/// </summary>
public sealed partial class StagedMediaRepository(IDbConnectionFactory db, ILogger<StagedMediaRepository> logger) : IStagedMediaStore
{
    /// <summary>The most files one report of AI-made files may record.</summary>
    public const int MaxMadeFiles = 50;

    internal const string Columns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        kind AS Kind,
        origin AS Origin,
        run_id AS RunId,
        name AS Name,
        content_type AS ContentType,
        recorded_at AS RecordedAt,
        stored_at AS StoredAt,
        library_name AS LibraryName,
        saved_to_library_at AS SavedToLibraryAt,
        staging_deleted_at AS StagingDeletedAt
        """;

    public async Task<Result<StagedMedia>> GetAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || mediaId == Guid.Empty) return Invalid<StagedMedia>("A workspace and a file are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await ReadAsync(conn, workspaceId, mediaId, ct);
        return row is null ? Missing() : Result<StagedMedia>.Success(row.ToModel());
    }

    public async Task<Result<StagedMedia>> RecordUploadAsync(Guid workspaceId, RecordUploadCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<StagedMedia>("A workspace is required.");
        if (command is null) return Invalid<StagedMedia>("A file is required.");
        if (command.MediaId == Guid.Empty) return Invalid<StagedMedia>("A file's id is required.");
        if (FileProblem(command.Kind, command.Name, command.ContentType) is { } problem) return Invalid<StagedMedia>(problem);
        if (command.LibraryName is not null && MediaLibraryLimits.LibraryNameProblem(command.LibraryName) is { } named)
            return Invalid<StagedMedia>(named);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<MediaRow>(new CommandDefinition($"""
                INSERT INTO content_creator.media (id, workspace_id, kind, origin, name, content_type, library_name, saved_to_library_at)
                VALUES (@MediaId, @workspaceId, @Kind, 'person', @Name, @ContentType, CAST(@LibraryName AS varchar),
                        CASE WHEN CAST(@LibraryName AS varchar) IS NULL THEN NULL ELSE now() END)
                RETURNING {Columns};
                """,
                new { workspaceId, command.MediaId, command.Kind, command.Name, command.ContentType, command.LibraryName }, cancellationToken: ct));
            return Result<StagedMedia>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            LogAlreadyRecorded(command.MediaId, workspaceId);
            return Conflict<StagedMedia>("A file with that id is already recorded.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return NotFound<StagedMedia>("No workspace has that id.");
        }
    }

    public async Task<Result<IReadOnlyList<StagedMedia>>> RecordMadeAsync(Guid workspaceId, RecordMadeMediaCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<StagedMedia>>("A workspace is required.");
        if (command?.Files is not { Count: > 0 } files || files.Count > MaxMadeFiles)
            return Invalid<IReadOnlyList<StagedMedia>>($"A report names 1 to {MaxMadeFiles} files.");
        if (command.RunId == Guid.Empty) return Invalid<IReadOnlyList<StagedMedia>>("A run's id cannot be empty.");
        if (files.Any(f => f is null || f.MediaId == Guid.Empty)) return Invalid<IReadOnlyList<StagedMedia>>("Every file names its id.");
        if (files.Select(f => f.MediaId).Distinct().Count() != files.Count) return Invalid<IReadOnlyList<StagedMedia>>("Each file is named once.");
        foreach (var file in files)
        {
            if (FileProblem(file.Kind, file.Name, file.ContentType) is { } problem) return Invalid<IReadOnlyList<StagedMedia>>(problem);
        }

        var ids = files.Select(f => f.MediaId).ToArray();
        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            // A report the media server sends again finds its files recorded; ON CONFLICT leaves them, and the read below says whether
            // each is this run's AI-made file or some other file that holds the id.
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO content_creator.media (id, workspace_id, kind, origin, run_id, name, content_type, stored_at)
                SELECT f.id, @workspaceId, f.kind, 'ai', @RunId, f.name, f.content_type, now()
                  FROM unnest(@Ids::uuid[], @Kinds::varchar[], @Names::varchar[], @ContentTypes::varchar[]) AS f (id, kind, name, content_type)
                ON CONFLICT (id) DO NOTHING;
                """,
                new
                {
                    workspaceId,
                    command.RunId,
                    Ids = ids,
                    Kinds = files.Select(f => f.Kind).ToArray(),
                    Names = files.Select(f => f.Name).ToArray(),
                    ContentTypes = files.Select(f => f.ContentType).ToArray(),
                },
                tx, cancellationToken: ct));

            var rows = (await conn.QueryAsync<MediaRow>(new CommandDefinition(
                $"SELECT {Columns} FROM content_creator.media WHERE workspace_id = @workspaceId AND id = ANY (@ids);",
                new { workspaceId, ids }, tx, cancellationToken: ct))).ToDictionary(r => r.Id);
            var mine = files.All(f => rows.TryGetValue(f.MediaId, out var row) && row.Origin == MediaOrigins.Ai && row.RunId == command.RunId);
            if (!mine)
            {
                LogMadeIdTaken(workspaceId);
                return Conflict<IReadOnlyList<StagedMedia>>("A file with one of those ids is already recorded as another file. Nothing was written.");
            }

            await tx.CommitAsync(ct);
            IReadOnlyList<StagedMedia> recorded = files.Select(f => rows[f.MediaId].ToModel()).ToList();
            return Result<IReadOnlyList<StagedMedia>>.Success(recorded);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return NotFound<IReadOnlyList<StagedMedia>>("No workspace, or no run of this workspace, has that id.");
        }
    }

    public async Task<Result<StagedMedia>> RecordDrawnAsync(Guid workspaceId, RecordDrawnMediaCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<StagedMedia>("A workspace is required.");
        if (command is null) return Invalid<StagedMedia>("A file is required.");
        if (command.MediaId == Guid.Empty) return Invalid<StagedMedia>("A file's id is required.");
        if (command.RunId == Guid.Empty) return Invalid<StagedMedia>("A run's id cannot be empty.");
        if (FileProblem(command.Kind, command.Name, command.ContentType) is { } problem) return Invalid<StagedMedia>(problem);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<MediaRow>(new CommandDefinition($"""
                INSERT INTO content_creator.media (id, workspace_id, kind, origin, run_id, name, content_type)
                VALUES (@MediaId, @workspaceId, @Kind, 'ai', @RunId, @Name, @ContentType)
                RETURNING {Columns};
                """,
                new { workspaceId, command.MediaId, command.RunId, command.Kind, command.Name, command.ContentType }, cancellationToken: ct));
            return Result<StagedMedia>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            LogAlreadyRecorded(command.MediaId, workspaceId);
            return Conflict<StagedMedia>("A file with that id is already recorded.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return NotFound<StagedMedia>("No workspace, or no run of this workspace, has that id.");
        }
    }

    public async Task<Result<StagedMedia>> DiscardDrawnAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || mediaId == Guid.Empty) return Invalid<StagedMedia>("A workspace and a file are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<MediaRow>(new CommandDefinition($"""
            DELETE FROM content_creator.media AS m
             WHERE m.workspace_id = @workspaceId AND m.id = @mediaId
               AND m.origin = 'ai'
               AND m.stored_at IS NULL
               AND NOT EXISTS (SELECT 1 FROM content_creator.agent_run_drafts d
                                WHERE d.workspace_id = m.workspace_id AND (d.media_id = m.id OR d.picture_media_id = m.id))
               AND NOT EXISTS (SELECT 1 FROM geek_publishing.posts p WHERE p.workspace_id = m.workspace_id AND p.media_id = m.id)
            RETURNING {Columns};
            """, new { workspaceId, mediaId }, cancellationToken: ct));
        if (row is not null) return Result<StagedMedia>.Success(row.ToModel());

        var existing = await ReadAsync(conn, workspaceId, mediaId, ct);
        if (existing is null) return Missing();
        LogDrawnKept(mediaId, workspaceId);
        return Conflict<StagedMedia>("That file is stored, a person's, or named by a draft or a post, so its record is kept.");
    }

    public async Task<Result<StagedMedia>> MarkStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || mediaId == Guid.Empty) return Invalid<StagedMedia>("A workspace and a file are required.");

        // Only a person's file: GeekAPI marks a file it drew stored itself, in the write that has its draft name it, so the media
        // server's report of that upload finds the row and changes nothing.
        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<MediaRow>(new CommandDefinition($"""
            UPDATE content_creator.media
               SET stored_at = now()
             WHERE workspace_id = @workspaceId AND id = @mediaId AND origin = 'person' AND stored_at IS NULL
            RETURNING {Columns};
            """, new { workspaceId, mediaId }, cancellationToken: ct));
        if (row is not null) return Result<StagedMedia>.Success(row.ToModel());

        var existing = await ReadAsync(conn, workspaceId, mediaId, ct);
        return existing is null ? Missing() : Result<StagedMedia>.Success(existing.ToModel());
    }

    public async Task<Result<StagedMedia>> MarkSavedAsync(Guid workspaceId, Guid mediaId, MarkSavedCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || mediaId == Guid.Empty) return Invalid<StagedMedia>("A workspace and a file are required.");
        if (command is null) return Invalid<StagedMedia>("A library name is required.");
        if (MediaLibraryLimits.LibraryNameProblem(command.LibraryName) is { } problem) return Invalid<StagedMedia>(problem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<MediaRow>(new CommandDefinition($"""
            UPDATE content_creator.media
               SET library_name = @LibraryName,
                   saved_to_library_at = now()
             WHERE workspace_id = @workspaceId AND id = @mediaId AND library_name IS NULL
            RETURNING {Columns};
            """, new { workspaceId, mediaId, command.LibraryName }, cancellationToken: ct));
        if (row is not null) return Result<StagedMedia>.Success(row.ToModel());

        var existing = await ReadAsync(conn, workspaceId, mediaId, ct);
        if (existing is null) return Missing();
        if (string.Equals(existing.LibraryName, command.LibraryName, StringComparison.Ordinal)) return Result<StagedMedia>.Success(existing.ToModel());
        LogSecondName(mediaId, workspaceId);
        return Conflict<StagedMedia>("That file is already saved in the library under another name.");
    }

    public async Task<Result<StagedMedia>> MarkStagingDeletedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || mediaId == Guid.Empty) return Invalid<StagedMedia>("A workspace and a file are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<MediaRow>(new CommandDefinition($"""
            UPDATE content_creator.media
               SET staging_deleted_at = now()
             WHERE workspace_id = @workspaceId AND id = @mediaId
               AND staging_deleted_at IS NULL
               AND stored_at IS NOT NULL
               AND saved_to_library_at IS NOT NULL
            RETURNING {Columns};
            """, new { workspaceId, mediaId }, cancellationToken: ct));
        if (row is not null) return Result<StagedMedia>.Success(row.ToModel());

        var existing = await ReadAsync(conn, workspaceId, mediaId, ct);
        if (existing is null) return Missing();
        if (existing.StagingDeletedAt is not null) return Result<StagedMedia>.Success(existing.ToModel());
        return Conflict<StagedMedia>(existing.StoredAt is null
            ? "That file has not reached the media server, so it is not deleted from it."
            : "That file is not in the Media Library yet, so its staged copy is kept.");
    }

    public async Task<Result<StagedMedia>> RenameAsync(Guid workspaceId, Guid mediaId, RenameMediaCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || mediaId == Guid.Empty) return Invalid<StagedMedia>("A workspace and a file are required.");
        var trimmed = command?.Name?.Trim();
        if (MediaLibraryLimits.TextProblem(trimmed, "A file's name", MediaLibraryLimits.MaxNameCharacters) is { } problem)
            return Invalid<StagedMedia>(problem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<MediaRow>(new CommandDefinition($"""
            UPDATE content_creator.media
               SET name = @name
             WHERE workspace_id = @workspaceId
               AND id = @mediaId
            RETURNING {Columns};
            """, new { workspaceId, mediaId, name = trimmed }, cancellationToken: ct));
        return row is null ? Missing() : Result<StagedMedia>.Success(row.ToModel());
    }

    public async Task<Result<IReadOnlyList<StagedMedia>>> ListUnsavedAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<StagedMedia>>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<MediaRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM content_creator.media
             WHERE workspace_id = @workspaceId
               AND stored_at IS NOT NULL
               AND saved_to_library_at IS NULL
             ORDER BY stored_at, id;
            """, new { workspaceId }, cancellationToken: ct));
        IReadOnlyList<StagedMedia> unsaved = rows.Select(r => r.ToModel()).ToList();
        return Result<IReadOnlyList<StagedMedia>>.Success(unsaved);
    }

    public async Task<Result<IReadOnlyList<StagedMedia>>> ListSavedOnStagingAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<MediaRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM content_creator.media
             WHERE saved_to_library_at IS NOT NULL
               AND stored_at IS NOT NULL
               AND staging_deleted_at IS NULL
             ORDER BY saved_to_library_at, id;
            """, cancellationToken: ct));
        IReadOnlyList<StagedMedia> staged = rows.Select(r => r.ToModel()).ToList();
        return Result<IReadOnlyList<StagedMedia>>.Success(staged);
    }

    /// <summary>Why a file's kind, name or content type cannot be stored, or null when they can.</summary>
    private static string? FileProblem(string? kind, string? name, string? contentType)
    {
        if (kind is null || !MediaFileKinds.All.Contains(kind)) return $"A file's kind is one of {string.Join(", ", MediaFileKinds.All)}.";
        return MediaLibraryLimits.TextProblem(name, "A file's name", MediaLibraryLimits.MaxNameCharacters)
            ?? MediaLibraryLimits.TextProblem(contentType, "A file's content type", MediaLibraryLimits.MaxContentTypeCharacters);
    }

    private static Result<StagedMedia> Missing() => NotFound<StagedMedia>("No file of this workspace's has that id.");

    private static Task<MediaRow?> ReadAsync(NpgsqlConnection conn, Guid workspaceId, Guid mediaId, CancellationToken ct) =>
        conn.QuerySingleOrDefaultAsync<MediaRow>(new CommandDefinition(
            $"SELECT {Columns} FROM content_creator.media WHERE workspace_id = @workspaceId AND id = @mediaId;",
            new { workspaceId, mediaId }, cancellationToken: ct));

    [LoggerMessage(Level = LogLevel.Warning, Message = "A file {MediaId} was not recorded for workspace {WorkspaceId}: its id is already recorded.")]
    private partial void LogAlreadyRecorded(Guid mediaId, Guid workspaceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "AI-made files were not recorded for workspace {WorkspaceId}: an id is already another file's.")]
    private partial void LogMadeIdTaken(Guid workspaceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File {MediaId} of workspace {WorkspaceId} was not discarded: it is stored, a person's, or named by a draft or a post.")]
    private partial void LogDrawnKept(Guid mediaId, Guid workspaceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File {MediaId} of workspace {WorkspaceId} was reported saved under a second name; the first is kept.")]
    private partial void LogSecondName(Guid mediaId, Guid workspaceId);

    internal sealed class MediaRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public string Kind { get; init; } = "";
        public string Origin { get; init; } = "";
        public Guid? RunId { get; init; }
        public string Name { get; init; } = "";
        public string ContentType { get; init; } = "";
        public DateTime RecordedAt { get; init; }
        public DateTime? StoredAt { get; init; }
        public string? LibraryName { get; init; }
        public DateTime? SavedToLibraryAt { get; init; }
        public DateTime? StagingDeletedAt { get; init; }

        public StagedMedia ToModel() => new(
            Id, WorkspaceId, Kind, Origin, RunId, Name, ContentType, Utc(RecordedAt), Utc(StoredAt), LibraryName, Utc(SavedToLibraryAt), Utc(StagingDeletedAt));
    }
}

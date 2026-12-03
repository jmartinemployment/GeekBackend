using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.Extensions.Logging;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// content_creator.media in memory, writing as GeekRepository's StagedMediaRepository does: each state once, a write sent again changing
/// nothing, and a write the row's state does not allow refused. A failure code set here answers that call instead.
/// </summary>
internal sealed class StagedFiles : IStagedMediaStore
{
    public static readonly DateTimeOffset Noon = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, StagedMedia> _rows = [];
    private readonly List<string> _calls = [];

    public string? ReadRefusal { get; set; }
    public string? WriteRefusal { get; set; }
    public string? ListRefusal { get; set; }

    /// <summary>Every call made, by name, in order.</summary>
    public IReadOnlyList<string> Calls
    {
        get { lock (_gate) return _calls.ToList(); }
    }

    public IReadOnlyList<StagedMedia> Rows
    {
        get { lock (_gate) return _rows.Values.ToList(); }
    }

    public StagedMedia? Row(Guid mediaId)
    {
        lock (_gate) return _rows.GetValueOrDefault(mediaId);
    }

    public StagedMedia Put(StagedMedia row)
    {
        lock (_gate) _rows[row.Id] = row;
        return row;
    }

    /// <summary>A file as a test needs it: stored or not, saved under a name or not, already gone from staging or not.</summary>
    public static StagedMedia File(
        Guid workspaceId, Guid? mediaId = null, string kind = MediaFileKinds.Video, string origin = MediaOrigins.Person, bool stored = true,
        string? savedAs = null, bool stagingDeleted = false, Guid? runId = null, string name = "talk.mp4", string contentType = "video/mp4") =>
        new(mediaId ?? Guid.NewGuid(), workspaceId, kind, origin, runId, name, contentType, Noon, stored ? Noon : null, savedAs,
            savedAs is null ? null : Noon, stagingDeleted ? Noon : null);

    private Result<T>? Refused<T>(string call, string? code)
    {
        _calls.Add(call);
        return code is null ? null : Result<T>.Failure($"{call} refused.", code);
    }

    private static Result<T> Missing<T>() => Result<T>.Failure("No file of this workspace's has that id.", StoreFailureCodes.NotFound);

    public Task<Result<StagedMedia>> GetAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (Refused<StagedMedia>("get", ReadRefusal) is { } refused) return Task.FromResult(refused);
            return Task.FromResult(_rows.TryGetValue(mediaId, out var row) && row.WorkspaceId == workspaceId
                ? Result<StagedMedia>.Success(row)
                : Missing<StagedMedia>());
        }
    }

    public Task<Result<StagedMedia>> RecordUploadAsync(Guid workspaceId, RecordUploadCommand command, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (Refused<StagedMedia>("record-upload", WriteRefusal) is { } refused) return Task.FromResult(refused);
            if (_rows.ContainsKey(command.MediaId))
                return Task.FromResult(Result<StagedMedia>.Failure("A file with that id is already recorded.", StoreFailureCodes.Conflict));
            var row = new StagedMedia(command.MediaId, workspaceId, command.Kind, MediaOrigins.Person, null, command.Name, command.ContentType, Noon,
                null, command.LibraryName, command.LibraryName is null ? null : Noon, null);
            _rows[row.Id] = row;
            return Task.FromResult(Result<StagedMedia>.Success(row));
        }
    }

    public Task<Result<IReadOnlyList<StagedMedia>>> RecordMadeAsync(Guid workspaceId, RecordMadeMediaCommand command, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (Refused<IReadOnlyList<StagedMedia>>("record-made", WriteRefusal) is { } refused) return Task.FromResult(refused);
            var made = new List<StagedMedia>();
            foreach (var file in command.Files)
            {
                if (_rows.TryGetValue(file.MediaId, out var existing))
                {
                    if (existing.WorkspaceId != workspaceId || existing.Origin != MediaOrigins.Ai || existing.RunId != command.RunId)
                        return Task.FromResult(Result<IReadOnlyList<StagedMedia>>.Failure("Already another file.", StoreFailureCodes.Conflict));
                    made.Add(existing);
                    continue;
                }

                made.Add(new StagedMedia(file.MediaId, workspaceId, file.Kind, MediaOrigins.Ai, command.RunId, file.Name, file.ContentType, Noon, Noon, null, null, null));
            }

            foreach (var row in made) _rows[row.Id] = row;
            return Task.FromResult(Result<IReadOnlyList<StagedMedia>>.Success(made));
        }
    }

    public Task<Result<StagedMedia>> MarkStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) =>
        Change("stored", workspaceId, mediaId, row => Result<StagedMedia>.Success(row.StoredAt is null ? row with { StoredAt = Noon } : row));

    public Task<Result<StagedMedia>> MarkSavedAsync(Guid workspaceId, Guid mediaId, MarkSavedCommand command, CancellationToken ct = default) =>
        Change("saved", workspaceId, mediaId, row => row.LibraryName is null
            ? Result<StagedMedia>.Success(row with { LibraryName = command.LibraryName, SavedToLibraryAt = Noon })
            : row.LibraryName == command.LibraryName
                ? Result<StagedMedia>.Success(row)
                : Result<StagedMedia>.Failure("That file is already saved in the library under another name.", StoreFailureCodes.Conflict));

    public Task<Result<StagedMedia>> MarkStagingDeletedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) =>
        Change("staging-deleted", workspaceId, mediaId, row => row.StagingDeletedAt is not null
            ? Result<StagedMedia>.Success(row)
            : row.StoredAt is null || row.SavedToLibraryAt is null
                ? Result<StagedMedia>.Failure("Not stored and saved.", StoreFailureCodes.Conflict)
                : Result<StagedMedia>.Success(row with { StagingDeletedAt = Noon }));

    public Task<Result<IReadOnlyList<StagedMedia>>> ListUnsavedAsync(Guid workspaceId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (Refused<IReadOnlyList<StagedMedia>>("unsaved", ListRefusal) is { } refused) return Task.FromResult(refused);
            IReadOnlyList<StagedMedia> unsaved = _rows.Values
                .Where(r => r.WorkspaceId == workspaceId && r.StoredAt is not null && r.SavedToLibraryAt is null)
                .OrderBy(r => r.StoredAt).ThenBy(r => r.Id).ToList();
            return Task.FromResult(Result<IReadOnlyList<StagedMedia>>.Success(unsaved));
        }
    }

    public Task<Result<IReadOnlyList<StagedMedia>>> ListSavedOnStagingAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (Refused<IReadOnlyList<StagedMedia>>("saved-on-staging", ListRefusal) is { } refused) return Task.FromResult(refused);
            IReadOnlyList<StagedMedia> staged = _rows.Values
                .Where(r => r.StoredAt is not null && r.SavedToLibraryAt is not null && r.StagingDeletedAt is null)
                .OrderBy(r => r.SavedToLibraryAt).ThenBy(r => r.Id).ToList();
            return Task.FromResult(Result<IReadOnlyList<StagedMedia>>.Success(staged));
        }
    }

    private Task<Result<StagedMedia>> Change(string call, Guid workspaceId, Guid mediaId, Func<StagedMedia, Result<StagedMedia>> change)
    {
        lock (_gate)
        {
            if (Refused<StagedMedia>(call, WriteRefusal) is { } refused) return Task.FromResult(refused);
            if (!_rows.TryGetValue(mediaId, out var row) || row.WorkspaceId != workspaceId) return Task.FromResult(Missing<StagedMedia>());
            var changed = change(row);
            if (changed.IsSuccess) _rows[mediaId] = changed.Value!;
            return Task.FromResult(changed);
        }
    }
}

/// <summary>geek_workspaces.media_libraries in memory: one location per workspace, replaced by each set; a failure code set here answers instead.</summary>
internal sealed class Libraries : IMediaLibraryStore
{
    private readonly Dictionary<Guid, MediaLibrary> _rows = [];

    public string? Refusal { get; set; }
    public int Gets { get; private set; }
    public int Sets { get; private set; }

    public Task<Result<MediaLibrary>> GetAsync(Guid workspaceId, CancellationToken ct = default)
    {
        Gets++;
        if (Refusal is { } refusal) return Task.FromResult(Result<MediaLibrary>.Failure("The store is down.", refusal));
        return Task.FromResult(_rows.TryGetValue(workspaceId, out var row)
            ? Result<MediaLibrary>.Success(row)
            : Result<MediaLibrary>.Failure("No Media Library location is set for this workspace.", StoreFailureCodes.NotFound));
    }

    public Task<Result<MediaLibrary>> SetAsync(Guid workspaceId, SetMediaLibraryCommand command, CancellationToken ct = default)
    {
        Sets++;
        if (Refusal is { } refusal) return Task.FromResult(Result<MediaLibrary>.Failure("The store is down.", refusal));
        var row = new MediaLibrary(workspaceId, command.Location!, command.VolumeId!, StagedFiles.Noon.AddMinutes(Sets));
        _rows[workspaceId] = row;
        return Task.FromResult(Result<MediaLibrary>.Success(row));
    }
}

/// <summary>The staging rule as the events see it: each file it was asked about, answered as the test says.</summary>
internal sealed class StagingCalls : IMediaStaging
{
    private readonly List<(Guid Workspace, Guid Media)> _asked = [];

    public MediaStagingOutcome Answer { get; set; } = MediaStagingOutcome.Kept;

    public IReadOnlyList<(Guid Workspace, Guid Media)> Asked
    {
        get { lock (_asked) return _asked.ToList(); }
    }

    public Task<MediaStagingOutcome> ClearIfDoneAsync(Guid workspaceId, Guid mediaId, CancellationToken ct)
    {
        lock (_asked) _asked.Add((workspaceId, mediaId));
        return Task.FromResult(Answer);
    }
}

/// <summary>
/// The media server as the staging rule and the media routes see it: the files it lists (or a failure), and every delete it was asked
/// for, answered with the failure code given or done.
/// </summary>
internal sealed class StagingServer(IReadOnlyList<MediaItem>? files = null) : IVpsMediaClient
{
    private readonly List<(Guid Workspace, Guid Media)> _deleted = [];
    private readonly List<Guid> _listed = [];

    public string? ListFailure { get; set; }
    public string? DeleteFailure { get; set; }

    /// <summary>The deletes the server was asked for, those it refused included.</summary>
    public IReadOnlyList<(Guid Workspace, Guid Media)> Deleted
    {
        get { lock (_deleted) return _deleted.ToList(); }
    }

    public IReadOnlyList<Guid> Listed
    {
        get { lock (_listed) return _listed.ToList(); }
    }

    public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct)
    {
        lock (_listed) _listed.Add(workspaceId);
        var listed = files ?? [];
        return Task.FromResult(ListFailure is null
            ? Result<WorkspaceMedia>.Success(new WorkspaceMedia(listed, listed.Sum(f => f.Bytes)))
            : Result<WorkspaceMedia>.Failure("The media server could not be reached just now.", ListFailure));
    }

    public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct)
    {
        lock (_deleted) _deleted.Add((workspaceId, mediaId));
        return Task.FromResult(DeleteFailure is null
            ? Result<bool>.Success(true)
            : Result<bool>.Failure("The media server did not delete the file.", DeleteFailure));
    }

    public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) =>
        throw new NotSupportedException();
}

/// <summary>
/// Whether a file is still needed and whether it has been used, by file, as GeekRepository's one query answers: a file in
/// <see cref="Needed"/> is needed now (and so used); one in <see cref="Used"/> was named by a run, a draft or a post that no longer
/// needs it. A test moves a file between them as its run and posts move on. Or a failure for every file.
/// </summary>
internal sealed class NeededFiles(params Guid[] needed) : IMediaReferenceStore
{
    private readonly List<Guid> _asked = [];

    public string? Failure { get; set; }

    public HashSet<Guid> Needed { get; } = [.. needed];
    public HashSet<Guid> Used { get; } = [];

    public IReadOnlyList<Guid> Asked
    {
        get { lock (_asked) return _asked.ToList(); }
    }

    /// <summary>The file's run finished, or its posts were published: it was used, and nothing needs it now.</summary>
    public void Done(Guid mediaId)
    {
        Needed.Remove(mediaId);
        Used.Add(mediaId);
    }

    public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default)
    {
        lock (_asked) _asked.Add(mediaId);
        var isNeeded = Needed.Contains(mediaId);
        return Task.FromResult(Failure is null
            ? Result<MediaReference>.Success(new MediaReference(mediaId, isNeeded, isNeeded || Used.Contains(mediaId)))
            : Result<MediaReference>.Failure("The store is down.", Failure));
    }
}

/// <summary>A logger that keeps each line with its level, for a test that a failure is said.</summary>
internal sealed class LoggedLines<T> : ILogger<T>
{
    private readonly List<(LogLevel Level, string Text)> _lines = [];

    public IReadOnlyList<(LogLevel Level, string Text)> Lines
    {
        get { lock (_lines) return _lines.ToList(); }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_lines) _lines.Add((logLevel, formatter(state, exception)));
    }
}

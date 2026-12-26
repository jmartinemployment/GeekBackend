using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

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

    /// <summary>Said with each call's name as it is made, for a test of the order of calls across several fakes.</summary>
    public Action<string>? Timeline { get; set; }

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
        Timeline?.Invoke(call);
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

    public Task<Result<StagedMedia>> RecordDrawnAsync(Guid workspaceId, RecordDrawnMediaCommand command, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (Refused<StagedMedia>("record-drawn", WriteRefusal) is { } refused) return Task.FromResult(refused);
            if (_rows.ContainsKey(command.MediaId))
                return Task.FromResult(Result<StagedMedia>.Failure("A file with that id is already recorded.", StoreFailureCodes.Conflict));
            var row = new StagedMedia(command.MediaId, workspaceId, command.Kind, MediaOrigins.Ai, command.RunId, command.Name, command.ContentType, Noon,
                null, null, null, null);
            _rows[row.Id] = row;
            return Task.FromResult(Result<StagedMedia>.Success(row));
        }
    }

    /// <summary>As the repository: only an AI-made file not yet stored goes (this store cannot see drafts; a stored row stands for one named).</summary>
    public Task<Result<StagedMedia>> DiscardDrawnAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (Refused<StagedMedia>("discard-drawn", WriteRefusal) is { } refused) return Task.FromResult(refused);
            if (!_rows.TryGetValue(mediaId, out var row) || row.WorkspaceId != workspaceId) return Task.FromResult(Missing<StagedMedia>());
            if (row.Origin != MediaOrigins.Ai || row.StoredAt is not null)
                return Task.FromResult(Result<StagedMedia>.Failure("That file is stored, a person's, or named by a draft or a post.", StoreFailureCodes.Conflict));
            _rows.Remove(mediaId);
            return Task.FromResult(Result<StagedMedia>.Success(row));
        }
    }

    /// <summary>
    /// What the draft write does inside its transaction for a carousel's PDF (AgentRunDraftRepository.MarkDrawnPdfStoredAsync): marks
    /// stored a PDF GeekAPI drew for that run, recorded and not yet stored. False when no such row is waiting.
    /// </summary>
    /// <summary>A drawn file (a carousel's PDF, or a graphic's picture) marked stored by its draft's write, as GeekRepository does.</summary>
    public bool MarkDrawnStored(Guid workspaceId, Guid mediaId, Guid? runId, string kind = MediaFileKinds.Pdf)
    {
        lock (_gate)
        {
            _calls.Add("drawn-stored");
            Timeline?.Invoke("drawn-stored");
            if (!_rows.TryGetValue(mediaId, out var row) || row.WorkspaceId != workspaceId || row.Origin != MediaOrigins.Ai
                || row.Kind != kind || row.StoredAt is not null || row.RunId != runId)
                return false;
            _rows[mediaId] = row with { StoredAt = Noon };
            return true;
        }
    }

    /// <summary>As the repository: only a person's file is marked stored; a file GeekAPI drew comes back as it is.</summary>
    public Task<Result<StagedMedia>> MarkStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) =>
        Change("stored", workspaceId, mediaId, row =>
            Result<StagedMedia>.Success(row.StoredAt is null && row.Origin == MediaOrigins.Person ? row with { StoredAt = Noon } : row));

    public Task<Result<StagedMedia>> MarkSavedAsync(Guid workspaceId, Guid mediaId, MarkSavedCommand command, CancellationToken ct = default) =>
        Change("saved", workspaceId, mediaId, row => row.LibraryName is null
            ? Result<StagedMedia>.Success(row with { LibraryName = command.LibraryName, SavedToLibraryAt = Noon })
            : row.LibraryName == command.LibraryName
                ? Result<StagedMedia>.Success(row)
                : Result<StagedMedia>.Failure("That file is already saved in the library under another name.", StoreFailureCodes.Conflict));

    public Task<Result<StagedMedia>> RenameAsync(Guid workspaceId, Guid mediaId, RenameMediaCommand command, CancellationToken ct = default) =>
        Change("rename", workspaceId, mediaId, row =>
            string.IsNullOrWhiteSpace(command?.Name)
                ? Result<StagedMedia>.Failure("A file's name is required.", StoreFailureCodes.InvalidRequest)
                : Result<StagedMedia>.Success(row with { Name = command.Name.Trim() }));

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
        // As GeekRepository's upsert: the logos folder chosen inside the library stays.
        var row = new MediaLibrary(workspaceId, command.Location!, command.VolumeId!, StagedFiles.Noon.AddMinutes(Sets),
            _rows.TryGetValue(workspaceId, out var was) ? was.LogosFolder : null);
        _rows[workspaceId] = row;
        return Task.FromResult(Result<MediaLibrary>.Success(row));
    }

    public Task<Result<MediaLibrary>> SetLogosFolderAsync(Guid workspaceId, SetLogosFolderCommand command, CancellationToken ct = default)
    {
        if (Refusal is { } refusal) return Task.FromResult(Result<MediaLibrary>.Failure("The store is down.", refusal));
        if (!_rows.TryGetValue(workspaceId, out var row))
            return Task.FromResult(Result<MediaLibrary>.Failure("Choose your Media Library's folder first; the logos folder is a folder inside it.", StoreFailureCodes.NotFound));
        _rows[workspaceId] = row with { LogosFolder = command.Folder };
        return Task.FromResult(Result<MediaLibrary>.Success(_rows[workspaceId]));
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
    private readonly Dictionary<Guid, byte[]> _stored = [];
    private readonly List<(Guid Workspace, Guid Media, string ContentType, string Name, long QuotaBytes)> _uploads = [];
    private readonly List<(Guid Workspace, Guid Media)> _fetched = [];

    public string? ListFailure { get; set; }
    public string? DeleteFailure { get; set; }
    public string? UploadFailure { get; set; }
    public string? FetchFailure { get; set; }

    /// <summary>Said with each upload, fetch and delete as it is made, for a test of the order of calls across several fakes.</summary>
    public Action<string>? Timeline { get; set; }

    /// <summary>Run once a file is stored, before the upload answers: the media server's own report, sent as it stores the file.</summary>
    public Func<Guid, Guid, Task>? Stored { get; set; }

    /// <summary>Each upload, those refused included: what it was, under which name, and the quota its token carried.</summary>
    public IReadOnlyList<(Guid Workspace, Guid Media, string ContentType, string Name, long QuotaBytes)> Uploads
    {
        get { lock (_uploads) return _uploads.ToList(); }
    }

    public IReadOnlyList<(Guid Workspace, Guid Media)> Fetched
    {
        get { lock (_fetched) return _fetched.ToList(); }
    }

    /// <summary>The bytes the server holds for a file, or null.</summary>
    public byte[]? Bytes(Guid mediaId)
    {
        lock (_stored) return _stored.GetValueOrDefault(mediaId);
    }

    /// <summary>A file the server holds, as a test puts it there.</summary>
    public void Hold(Guid mediaId, byte[] bytes)
    {
        lock (_stored) _stored[mediaId] = bytes;
    }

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
        Timeline?.Invoke("delete");
        if (DeleteFailure is { } failure) return Task.FromResult(Result<bool>.Failure("The media server did not delete the file.", failure));
        lock (_stored) _stored.Remove(mediaId);
        return Task.FromResult(Result<bool>.Success(true));
    }

    public async Task<Result<bool>> UploadAsync(
        Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct)
    {
        lock (_uploads) _uploads.Add((workspaceId, mediaId, contentType, name, quotaBytes));
        Timeline?.Invoke("upload");
        if (UploadFailure is { } failure) return Result<bool>.Failure("The media server did not store the file (HTTP 507).", failure);
        lock (_stored) _stored[mediaId] = bytes.ToArray();
        if (Stored is { } report) await report(workspaceId, mediaId);
        return Result<bool>.Success(true);
    }

    /// <summary>Holds a file as stored, without an upload: one the person sent earlier, such as a chosen logo.</summary>
    public void Keep(Guid mediaId, byte[] bytes)
    {
        lock (_stored) _stored[mediaId] = bytes.ToArray();
    }

    public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct)
    {
        lock (_fetched) _fetched.Add((workspaceId, mediaId));
        Timeline?.Invoke("fetch");
        if (FetchFailure is { } failure) return Task.FromResult(Result<byte[]>.Failure("The media server could not be reached just now. Nothing was changed.", failure));
        lock (_stored)
        {
            return Task.FromResult(_stored.TryGetValue(mediaId, out var bytes)
                ? Result<byte[]>.Success(bytes.ToArray())
                : Result<byte[]>.Failure("The file is no longer on the media server.", StoreFailureCodes.NotFound));
        }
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

    /// <summary>What the staged list answers, as a test sets it, and the workspaces it was asked for.</summary>
    public List<StagedMediaUse> Staged { get; } = [];

    public List<Guid> StagedAskedFor { get; } = [];

    public Task<Result<IReadOnlyList<StagedMediaUse>>> ListStagedUsesAsync(Guid workspaceId, CancellationToken ct = default)
    {
        StagedAskedFor.Add(workspaceId);
        return Task.FromResult(Failure is null
            ? Result<IReadOnlyList<StagedMediaUse>>.Success(Staged.ToList())
            : Result<IReadOnlyList<StagedMediaUse>>.Failure("The store is down.", Failure));
    }
}

/// <summary>
/// A run's drawn files (a carousel's PDF, a graphic's pictures) over the in-memory store and media server, with the media server set up
/// as GeekAPI's settings say; and the carousel's PDF service over them.
/// </summary>
internal static class CarouselPdfKit
{
    public static DrawnMedia Drawn(StagedFiles staged, IVpsMediaClient media, ILogger<DrawnMedia>? logger = null, QuotaWorkspaces? workspaces = null) =>
        new(staged, workspaces ?? new QuotaWorkspaces(), media, PublisherTestKit.Media(), logger ?? NullLogger<DrawnMedia>.Instance);

    public static CarouselPdfs Pdfs(StagedFiles staged, IVpsMediaClient media, ILogger<DrawnMedia>? logger = null, QuotaWorkspaces? workspaces = null) =>
        Pdfs(Drawn(staged, media, logger, workspaces));

    public static CarouselPdfs Pdfs(DrawnMedia drawn) =>
        new(drawn, Options.Create(new CompanyProfileOptions()), NullLogger<CarouselPdfs>.Instance);
}

/// <summary>Any workspace, read by id, with the default storage quota; or a failure code for every read.</summary>
internal sealed class QuotaWorkspaces : IWorkspaceStore
{
    public string? Refusal { get; set; }

    public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
        Task.FromResult(Refusal is { } code
            ? Result<Workspace>.Failure("GeekRepository did not answer.", code)
            : Result<Workspace>.Success(new Workspace(workspaceId, Guid.Empty, "Geek", StoreLimits.DefaultStorageQuotaBytes, StagedFiles.Noon, false)));

    public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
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

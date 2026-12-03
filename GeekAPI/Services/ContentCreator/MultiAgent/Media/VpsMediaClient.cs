using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>What a stored file is: an upload (<see cref="Source"/>) or a clip the server cut from one (<see cref="Derived"/>).</summary>
public static class MediaKinds
{
    public const string Source = "source";
    public const string Derived = "derived";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { Source, Derived };
}

/// <summary>
/// One of a workspace's files on the media server, as its sidecar records it. The server keeps it until the person deletes it; nothing
/// deletes media by itself.
/// </summary>
public sealed record MediaItem(Guid MediaId, string Kind, string ContentType, long Bytes, string Name, DateTimeOffset CreatedAt);

/// <summary>One clip to cut from an upload: where it starts and ends in the video, read off the transcript by code.</summary>
public sealed record ClipCut(int StartMs, int EndMs);

/// <summary>A workspace's files and the bytes they take, the figure its quota is held to.</summary>
public sealed record WorkspaceMedia(IReadOnlyList<MediaItem> Media, long UsedBytes);

/// <summary>The media server's internal routes, as GeekAPI calls them.</summary>
public interface IVpsMediaClient
{
    /// <summary>The workspace's files, newest first, with the bytes they take. A workspace with no files answers an empty list.</summary>
    Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct);

    /// <summary>Deletes one of the workspace's files and its sidecar. not_found when the workspace has no such file.</summary>
    Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct);

    /// <summary>
    /// Queues a transcription of one of the workspace's uploads for one run's step. The server answers at once and reports the result
    /// later, naming the step's log. not_found when the workspace has no such upload; the same step queued twice is one job.
    /// </summary>
    Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct);

    /// <summary>
    /// Queues the cutting of a run's Shorts from one of the workspace's uploads, each clip vertical, in the order given. The server
    /// answers at once and reports the clips' ids later, in the same order. not_found when the workspace has no such upload.
    /// </summary>
    Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct);

    /// <summary>
    /// Tells the media server GeekAPI is up (<c>POST /internal/geekapi-ready</c>): the server then sends the reports its outbox holds.
    /// True once the server has taken it (202).
    /// </summary>
    Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct);
}

/// <summary>
/// <c>GET</c> and <c>DELETE /internal/media/{workspaceId}[/{mediaId}]</c>, and <c>POST /internal/transcriptions</c>, <c>/internal/slices</c>
/// and <c>/internal/geekapi-ready</c>, on the media server, with <c>X-API-Key</c>. A server that cannot
/// be reached, answers late, answers a status it should not, or answers a body that does not read is media_unavailable and logged with
/// the status and the route, never the body. Nothing here turns a failure into an empty list.
/// </summary>
public sealed class VpsMediaClient(HttpClient http, RepurposingMediaSettings settings, ILogger<VpsMediaClient> logger) : IVpsMediaClient
{
    public const string ApiKeyHeader = "X-API-Key";

    /// <summary>How long one call to the server may take. Its internal routes read sidecars and delete files; none streams media.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record ListBody(List<MediaItem>? Media, long? UsedBytes);

    public async Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct)
    {
        if (!settings.Configured) return NotConfigured<WorkspaceMedia>();
        var route = $"internal/media/{workspaceId:D}";
        try
        {
            using var response = await http.GetAsync(route, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK) return Unavailable<WorkspaceMedia>(route, $"answered {(int)response.StatusCode}");

            var body = await response.Content.ReadFromJsonAsync<ListBody>(Json, ct).ConfigureAwait(false);
            if (body?.Media is not { } media || body.UsedBytes is not { } used || used < 0)
                return Unavailable<WorkspaceMedia>(route, "answered a list without its files or their size");
            if (media.Any(item => !IsReadable(item)))
                return Unavailable<WorkspaceMedia>(route, "answered a file it could not describe");

            return Result<WorkspaceMedia>.Success(new WorkspaceMedia(media.OrderByDescending(item => item.CreatedAt).ToList(), used));
        }
        catch (Exception ex) when (IsTransportFailure(ex, ct))
        {
            return Unavailable<WorkspaceMedia>(route, ex.GetType().Name);
        }
    }

    public async Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct)
    {
        if (!settings.Configured) return NotConfigured<bool>();
        var route = $"internal/media/{workspaceId:D}/{mediaId:D}";
        try
        {
            using var response = await http.DeleteAsync(route, ct).ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.NoContent => Result<bool>.Success(true),
                HttpStatusCode.NotFound => Result<bool>.Failure("Your workspace has no file with that id.", StoreFailureCodes.NotFound),
                _ => Unavailable<bool>(route, $"answered {(int)response.StatusCode}"),
            };
        }
        catch (Exception ex) when (IsTransportFailure(ex, ct))
        {
            return Unavailable<bool>(route, ex.GetType().Name);
        }
    }

    public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct) =>
        QueueAsync("internal/transcriptions", new { workspaceId, runId, stepLogId, mediaId }, ct);

    public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) =>
        QueueAsync("internal/slices", new { workspaceId, runId, stepLogId, mediaId, cuts }, ct);

    public const string ReadyRoute = "internal/geekapi-ready";

    public async Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct)
    {
        if (!settings.Configured) return NotConfigured<bool>();
        try
        {
            using var response = await http.PostAsync(ReadyRoute, content: null, ct).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.Accepted
                ? Result<bool>.Success(true)
                : Unavailable<bool>(ReadyRoute, $"answered {(int)response.StatusCode}");
        }
        catch (Exception ex) when (IsTransportFailure(ex, ct))
        {
            return Unavailable<bool>(ReadyRoute, ex.GetType().Name);
        }
    }

    /// <summary>A job for the server's queue: 202 is taken, 404 is an upload the workspace no longer has, anything else is media_unavailable.</summary>
    private async Task<Result<bool>> QueueAsync(string route, object job, CancellationToken ct)
    {
        if (!settings.Configured) return NotConfigured<bool>();
        try
        {
            using var response = await http.PostAsJsonAsync(route, job, Json, ct).ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.Accepted => Result<bool>.Success(true),
                HttpStatusCode.NotFound => Result<bool>.Failure("The upload is no longer on the media server.", StoreFailureCodes.NotFound),
                _ => Unavailable<bool>(route, $"answered {(int)response.StatusCode}"),
            };
        }
        catch (Exception ex) when (IsTransportFailure(ex, ct))
        {
            return Unavailable<bool>(route, ex.GetType().Name);
        }
    }

    private static bool IsReadable(MediaItem? item) =>
        item is not null
        && item.MediaId != Guid.Empty
        && item.Kind is not null && MediaKinds.All.Contains(item.Kind)
        && !string.IsNullOrWhiteSpace(item.ContentType)
        && item.Bytes >= 0
        && item.Name is not null
        && item.CreatedAt != default;

    /// <summary>The failures that mean the server's answer is unknown. The caller's own cancellation is not one of them and is raised.</summary>
    private static bool IsTransportFailure(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or JsonException or NotSupportedException
        || (ex is TaskCanceledException && !ct.IsCancellationRequested);

    private Result<T> Unavailable<T>(string route, string what)
    {
        logger.LogError("The media server {What} on {Route}.", what, route);
        return Result<T>.Failure("The media server could not be reached just now. Nothing was changed.", StoreFailureCodes.MediaUnavailable);
    }

    private static Result<T> NotConfigured<T>() =>
        Result<T>.Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
}

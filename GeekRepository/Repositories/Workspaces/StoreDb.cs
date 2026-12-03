using System.Text.Json;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

namespace GeekRepository.Repositories.Workspaces;

/// <summary>
/// What the workspace, Content Creator run and Publishing repositories share: opening a connection, the refusals they answer with (written once so they
/// carry the same codes), and the conversions between the database's values and the models'. JSON columns are read as text and
/// parsed here, because Dapper has no mapping for jsonb; timestamps are read as UTC and returned as offsets.
/// </summary>
internal static class StoreDb
{
    public static async Task<NpgsqlConnection> OpenAsync(IDbConnectionFactory db, CancellationToken ct)
    {
        var created = db.CreateConnection();
        if (created is not NpgsqlConnection connection)
        {
            created.Dispose();
            throw new InvalidOperationException("The workspace, run and publishing stores need a PostgreSQL connection.");
        }

        try
        {
            await connection.OpenAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public static Result<T> Invalid<T>(string message) => Result<T>.Failure(message, StoreFailureCodes.InvalidRequest);

    public static Result<T> NotFound<T>(string message) => Result<T>.Failure(message, StoreFailureCodes.NotFound);

    public static Result<T> Conflict<T>(string message) => Result<T>.Failure(message, StoreFailureCodes.Conflict);

    public static Result<T> LockLost<T>() => Result<T>.Failure(
        "This worker no longer holds the run: its lease lapsed and another worker claimed it, or it was released. Nothing was written.",
        StoreFailureCodes.LockLost);

    /// <summary>A JSON value as text for a jsonb parameter, or null when there is none.</summary>
    public static string? JsonText(JsonElement? value) =>
        value is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } element ? element.GetRawText() : null;

    /// <summary>Whether a value is a JSON value at all, as opposed to one that was left out.</summary>
    public static bool IsJson(JsonElement value) => value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    public static bool IsJsonArray(JsonElement? value) => value is { ValueKind: JsonValueKind.Array };

    public static JsonElement? ParseJson(string? text)
    {
        if (text is null) return null;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public static JsonElement ParseRequiredJson(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    public static DateTimeOffset? Utc(DateTime? value) => value is { } v ? Utc(v) : null;

    public static bool Blank(string? value) => string.IsNullOrWhiteSpace(value);

    /// <summary>Postgres refuses NUL in text, and a control character never belongs in these values; both are refused here first.</summary>
    public static bool HasControl(string value) => value.Any(char.IsControl);

    /// <summary>A worker's lock id: present, at most 64 characters (the column's width), and plain text.</summary>
    public static string? LockProblem(string? lockId)
    {
        if (Blank(lockId)) return "A lock id is required.";
        if (lockId!.Length > 64) return "A lock id is at most 64 characters.";
        if (HasControl(lockId)) return "A lock id cannot hold control characters.";
        return null;
    }

    public static string? LeaseProblem(int leaseSeconds) =>
        leaseSeconds is < StoreLimits.MinLeaseSeconds or > StoreLimits.MaxLeaseSeconds
            ? $"A lease is {StoreLimits.MinLeaseSeconds} to {StoreLimits.MaxLeaseSeconds} seconds."
            : null;

    /// <summary>A list's size. Zero or less is refused, never read as "the default": a caller that sent nothing meant something.</summary>
    public static string? LimitProblem(int limit) =>
        limit is < 1 or > StoreLimits.MaxListLimit ? $"A list is 1 to {StoreLimits.MaxListLimit} rows." : null;

    public static bool IsStep(string? step) => step is not null && AgentRunSteps.All.Contains(step);

    /// <summary>
    /// What a guarded write's zero rows meant, read after it: the run is not there, the caller's lock is not the run's, or
    /// the run is in another state or step than the caller expected.
    /// </summary>
    public sealed class RunState
    {
        public Guid WorkspaceId { get; init; }
        public string Status { get; init; } = "";
        public string CurrentStep { get; init; } = "";
        public string? WorkerLockId { get; init; }
        public DateTime? LockedUntil { get; init; }
    }

    public const string RunStateColumns = """
        workspace_id AS WorkspaceId,
        status AS Status,
        current_step AS CurrentStep,
        worker_lock_id AS WorkerLockId,
        locked_until AS LockedUntil
        """;

    /// <summary>The refusal for a lock-guarded write that changed nothing.</summary>
    public static Result<T> Unwritten<T>(RunState? state, string lockId, string expectation)
    {
        if (state is null) return NotFound<T>("No run has that id.");
        if (state.Status != AgentRunStatuses.InProgress || !string.Equals(state.WorkerLockId, lockId, StringComparison.Ordinal))
            return LockLost<T>();
        return Conflict<T>($"The run is at {state.CurrentStep}, not {expectation}. Nothing was written.");
    }
}

using System.Text.Json;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

namespace GeekRepository.Repositories.Repurposing;

/// <summary>
/// What the four geek_repurposing repositories share: opening a connection, the refusals they answer with (written once so they
/// carry the same codes), and the conversions between the database's values and the models'. JSON columns are read as text and
/// parsed here, because Dapper has no mapping for jsonb; timestamps are read as UTC and returned as offsets.
/// </summary>
internal static class RepurposingDb
{
    public static async Task<NpgsqlConnection> OpenAsync(IDbConnectionFactory db, CancellationToken ct)
    {
        var created = db.CreateConnection();
        if (created is not NpgsqlConnection connection)
        {
            created.Dispose();
            throw new InvalidOperationException("geek_repurposing needs a PostgreSQL connection.");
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

    public static Result<T> Invalid<T>(string message) => Result<T>.Failure(message, RepurposingFailureCodes.InvalidRequest);

    public static Result<T> NotFound<T>(string message) => Result<T>.Failure(message, RepurposingFailureCodes.NotFound);

    public static Result<T> Conflict<T>(string message) => Result<T>.Failure(message, RepurposingFailureCodes.Conflict);

    public static Result<T> LockLost<T>() => Result<T>.Failure(
        "This worker no longer holds the workflow: its lease lapsed and another worker claimed it, or it was released. Nothing was written.",
        RepurposingFailureCodes.LockLost);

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
        leaseSeconds is < RepurposingLimits.MinLeaseSeconds or > RepurposingLimits.MaxLeaseSeconds
            ? $"A lease is {RepurposingLimits.MinLeaseSeconds} to {RepurposingLimits.MaxLeaseSeconds} seconds."
            : null;

    /// <summary>A list's size. Zero or less is refused, never read as "the default": a caller that sent nothing meant something.</summary>
    public static string? LimitProblem(int limit) =>
        limit is < 1 or > RepurposingLimits.MaxListLimit ? $"A list is 1 to {RepurposingLimits.MaxListLimit} rows." : null;

    public static bool IsStep(string? step) => step is not null && RepurposeWorkflowSteps.All.Contains(step);

    /// <summary>
    /// What a guarded write's zero rows meant, read after it: the workflow is not there, the caller's lock is not the workflow's, or
    /// the workflow is in another state or step than the caller expected.
    /// </summary>
    public sealed class WorkflowState
    {
        public Guid TenantId { get; init; }
        public string Status { get; init; } = "";
        public string CurrentStep { get; init; } = "";
        public string? WorkerLockId { get; init; }
        public DateTime? LockedUntil { get; init; }
    }

    public const string WorkflowStateColumns = """
        tenant_id AS TenantId,
        status AS Status,
        current_step AS CurrentStep,
        worker_lock_id AS WorkerLockId,
        locked_until AS LockedUntil
        """;

    /// <summary>The refusal for a lock-guarded write that changed nothing.</summary>
    public static Result<T> Unwritten<T>(WorkflowState? state, string lockId, string expectation)
    {
        if (state is null) return NotFound<T>("No workflow has that id.");
        if (state.Status != RepurposeWorkflowStatuses.InProgress || !string.Equals(state.WorkerLockId, lockId, StringComparison.Ordinal))
            return LockLost<T>();
        return Conflict<T>($"The workflow is at {state.CurrentStep}, not {expectation}. Nothing was written.");
    }
}

using System.Collections.Concurrent;
using System.Text.Json;

namespace GeekAPI.Services.ContentCreator;

/// <summary>v1 in-memory job store.</summary>
public class GccJobStore
{
    private readonly ConcurrentDictionary<Guid, GccJob> _jobs = new();

    /// <summary>One signal for each running job something is waiting on. Removed when it is given.</summary>
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _waiting = new();

    /// <summary>
    /// How long a finished job stays readable. The terminal hub event carries the result, and nothing
    /// reads a job back afterwards except a late JoinGccGenerate from a reconnecting client, which
    /// happens within minutes, not hours.
    /// </summary>
    private static readonly TimeSpan FinishedJobRetention = TimeSpan.FromHours(6);

    /// <param name="id">The job's id when it already has one -- a project run's row id, so the hub, the
    /// row and this entry are one job. Null mints one.</param>
    /// <param name="projectId">Set on a project run: the event names the project, never the create.</param>
    public GccJob Create(string kind, Guid createId, string ownerUserId, Guid? id = null, Guid? projectId = null)
    {
        EvictFinished();
        var job = new GccJob(
            id ?? Guid.NewGuid(), kind, createId, ownerUserId, "running", null, null, DateTime.UtcNow, null,
            projectId);
        _jobs[job.Id] = job;
        return job;
    }

    /// <summary>
    /// Finished jobs older than <see cref="FinishedJobRetention"/> are dropped. Complete() stores the
    /// whole generate result -- every artifact body -- as ResultJson, and this dictionary is a
    /// singleton that never evicted, so the process held every page it had ever generated until a
    /// redeploy. Running jobs are never touched.
    /// </summary>
    private void EvictFinished()
    {
        var cutoff = DateTime.UtcNow - FinishedJobRetention;
        foreach (var (id, job) in _jobs)
        {
            if (job.CompletedAtUtc is { } completed && completed < cutoff)
                _jobs.TryRemove(id, out _);
        }
    }

    public void Complete(Guid id, object? result) =>
        Update(id, j => j with { Status = "ready", ResultJson = JsonSerializer.Serialize(result), CompletedAtUtc = DateTime.UtcNow });

    public void Fail(Guid id, string error) =>
        Update(id, j => j with { Status = "failed", Error = error, CompletedAtUtc = DateTime.UtcNow });

    public GccJob? Get(Guid id) => _jobs.TryGetValue(id, out var j) ? j : null;

    /// <summary>Ends when the job does, and at once for a job that has ended or is not here. Nothing asks again and again.</summary>
    public Task WhenEndedAsync(Guid id)
    {
        var signal = _waiting.GetOrAdd(id, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        // Read after the signal is kept, so a job that ends between the two still gives it.
        if (Get(id) is not { CompletedAtUtc: null }) Signal(id);
        return signal.Task;
    }

    private void Signal(Guid id)
    {
        if (_waiting.TryRemove(id, out var signal)) signal.TrySetResult();
    }

    private void Update(Guid id, Func<GccJob, GccJob> mutator)
    {
        var job = _jobs.AddOrUpdate(id, _ => throw new KeyNotFoundException(), (_, cur) => mutator(cur));
        if (job.CompletedAtUtc is not null) Signal(id);
    }
}

public sealed record GccJob(
    Guid Id,
    string Kind,
    Guid CreateId,
    /// <summary>Token subject that started this job. The hub authorises a join against this rather
    /// than re-reading the create, so joining costs no repository round trip.</summary>
    string OwnerUserId,
    string Status,
    string? ResultJson,
    string? Error,
    DateTime CreatedAtUtc,
    DateTime? CompletedAtUtc,
    /// <summary>The project, on a project run. The create it writes under is then internal: the
    /// browser addresses the project and never sees the create's id.</summary>
    Guid? ProjectId = null);

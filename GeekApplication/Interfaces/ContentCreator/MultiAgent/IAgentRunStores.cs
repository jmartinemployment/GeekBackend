using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.ContentCreator.MultiAgent;

/// <summary>
/// content_creator.agent_runs. Workspace-scoped calls read and write only the given workspace's rows. Worker calls name the run by id
/// and are guarded by the worker's lock id: a write whose lock is no longer the run's writes nothing and is refused lock_lost. Every
/// method answers a Result: a request that cannot be right is refused (invalid_request) before the database is touched, a missing row
/// is not_found, and a database fault that is not one of those is raised, not hidden.
/// </summary>
public interface IAgentRunStore
{
    /// <summary>Stores a queued run at the first step its source type runs.</summary>
    Task<Result<AgentRun>> CreateAsync(Guid workspaceId, CreateAgentRunCommand command, CancellationToken ct = default);

    Task<Result<AgentRun>> GetAsync(Guid workspaceId, Guid runId, CancellationToken ct = default);

    /// <summary>The workspace's runs, newest first.</summary>
    Task<Result<IReadOnlyList<AgentRun>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default);

    /// <summary>Every run a worker should claim or watch after a start: queued, or held (with when the hold lapses).</summary>
    Task<Result<IReadOnlyList<RecoverableAgentRun>>> ListRecoverableAsync(CancellationToken ct = default);

    /// <summary>
    /// One atomic claim. A held row whose lease has lapsed is claimed too (its worker stopped), and its open steps are closed as
    /// interrupted in the same transaction.
    /// </summary>
    Task<Result<AgentRunClaim>> ClaimAsync(Guid runId, ClaimAgentRunCommand command, CancellationToken ct = default);

    Task<Result<AgentRun>> AdvanceAsync(Guid runId, AdvanceAgentRunCommand command, CancellationToken ct = default);

    Task<Result<AgentRun>> WaitForVpsAsync(Guid runId, WaitForVpsCommand command, CancellationToken ct = default);

    /// <summary>Gives a held run back as queued and closes its open steps as interrupted.</summary>
    Task<Result<AgentRun>> ReleaseAsync(Guid runId, ReleaseAgentRunCommand command, CancellationToken ct = default);

    Task<Result<AgentRun>> FailAsync(Guid runId, FailAgentRunCommand command, CancellationToken ct = default);

    Task<Result<AgentRun>> ResumeAfterVpsAsync(Guid workspaceId, Guid runId, ResumeAfterVpsCommand command, CancellationToken ct = default);

    Task<Result<AgentRun>> FailAfterVpsAsync(Guid workspaceId, Guid runId, FailAfterVpsCommand command, CancellationToken ct = default);

    /// <summary>Every run waiting for the media server, oldest wait first.</summary>
    Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default);

    /// <summary>
    /// Fails a run whose wait for the media server went on too long, and closes the step's open records as failed, in one transaction. A
    /// run that has moved on (no longer waiting, at another step, or written since the wait began) is a conflict: nothing is written.
    /// </summary>
    Task<Result<AgentRun>> ExpireVpsWaitAsync(Guid runId, ExpireVpsWaitCommand command, CancellationToken ct = default);

    /// <summary>
    /// Writes the drafts and completes the run in one transaction; answers the drafts written. A carousel's draft names its PDF, which
    /// GeekAPI drew and recorded not yet stored for this run; the same transaction marks it stored, and a PDF not waiting so is a conflict
    /// with nothing written.
    /// </summary>
    Task<Result<IReadOnlyList<AgentRunDraft>>> CompleteWithDraftsAsync(Guid runId, CompleteAgentRunCommand command, CancellationToken ct = default);
}

/// <summary>content_creator.agent_run_steps. A step's record is started and finished only by the worker holding its run.</summary>
public interface IAgentRunStepStore
{
    Task<Result<AgentRunStep>> StartAsync(Guid runId, StartAgentRunStepCommand command, CancellationToken ct = default);

    Task<Result<AgentRunStep>> FinishAsync(Guid runId, Guid stepId, FinishAgentRunStepCommand command, CancellationToken ct = default);

    /// <summary>One workspace's records for a run, in order; only those after <paramref name="afterSeq"/> when it is given.</summary>
    Task<Result<IReadOnlyList<AgentRunStep>>> ListAsync(Guid workspaceId, Guid runId, long? afterSeq, int limit, CancellationToken ct = default);
}

/// <summary>
/// content_creator.agent_run_drafts, one workspace at a time: the pieces runs wrote. Publishing reads a draft to copy it into a post;
/// it never writes one.
/// </summary>
public interface IAgentRunDraftStore
{
    /// <summary>The workspace's drafts, newest first.</summary>
    Task<Result<IReadOnlyList<AgentRunDraft>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default);

    Task<Result<AgentRunDraft>> GetAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default);

    /// <summary>
    /// Edits the draft. Editing content on an approved draft atomically stores validation_report/hash, reverts review_state to waiting,
    /// appends an approval_events audit row, and deletes any linked un-sent scheduled posts.
    /// </summary>
    Task<Result<AgentRunDraft>> UpdateAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default);

    /// <summary>
    /// Edits the draft and returns both the updated draft and any un-sent scheduled post ids removed by edit-invalidates-approval.
    /// </summary>
    async Task<Result<EditedDraft>> UpdateWithAuditAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default)
    {
        var updated = await UpdateAsync(workspaceId, draftId, command, ct).ConfigureAwait(false);
        return updated.IsSuccess
            ? Result<EditedDraft>.Success(new EditedDraft(updated.Value!, null))
            : Result<EditedDraft>.Failure(updated.Error ?? "Draft edit failed.", updated.ErrorCode ?? "store_unavailable");
    }

    /// <summary>
    /// Deletes the draft and answers it as it was; a conflict while one of its posts is scheduled or being sent. Its other posts keep
    /// their copy.
    /// </summary>
    Task<Result<AgentRunDraft>> DeleteAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default);

    /// <summary>Creates a standalone <c>repurpose</c> draft outside an agent run (for Geek-Video projects and Shorts).</summary>
    Task<Result<AgentRunDraft>> CreateStandaloneAsync(Guid workspaceId, CreateStandaloneDraftCommand command, CancellationToken ct = default) =>
        Task.FromResult(Result<AgentRunDraft>.Failure("Standalone draft creation is not supported by this store.", GeekApplication.Models.Workspaces.StoreFailureCodes.NotConfigured));

    /// <summary>Lists all drafts in <paramref name="workspaceId"/> linked to <paramref name="videoProjectId"/>.</summary>
    async Task<Result<IReadOnlyList<AgentRunDraft>>> ListByVideoProjectAsync(Guid workspaceId, Guid videoProjectId, CancellationToken ct = default)
    {
        var listed = await ListAsync(workspaceId, GeekApplication.Models.Workspaces.StoreLimits.MaxListLimit, ct).ConfigureAwait(false);
        if (!listed.IsSuccess) return listed;
        return Result<IReadOnlyList<AgentRunDraft>>.Success(
            listed.Value!.Where(d => d.SourceVideoProjectId == videoProjectId).ToList());
    }

    /// <summary>
    /// Populates a dependent video draft's resolved YouTube URL fields and clears <c>awaiting_youtube_url</c> without reverting review state.
    /// </summary>
    Task<Result<AgentRunDraft>> ResolveVideoYouTubeUrlAsync(Guid workspaceId, Guid draftId, ResolveDraftYouTubeUrlCommand command, CancellationToken ct = default) =>
        Task.FromResult(Result<AgentRunDraft>.Failure("YouTube URL draft resolution is not supported by this store.", GeekApplication.Models.Workspaces.StoreFailureCodes.NotConfigured));
}

/// <summary>content_creator.ctas: one workspace's CTA library, the addresses a long-form article may link to.</summary>
public interface ICtaStore
{
    /// <summary>The workspace's CTAs by label; only those offered now when <paramref name="activeOnly"/>.</summary>
    Task<Result<IReadOnlyList<Cta>>> ListAsync(Guid workspaceId, bool activeOnly, int limit, CancellationToken ct = default);

    Task<Result<Cta>> GetAsync(Guid workspaceId, Guid ctaId, CancellationToken ct = default);

    Task<Result<Cta>> CreateAsync(Guid workspaceId, SaveCtaCommand command, CancellationToken ct = default);

    /// <summary>Replaces the CTA whole. not_found for another workspace's.</summary>
    Task<Result<Cta>> UpdateAsync(Guid workspaceId, Guid ctaId, SaveCtaCommand command, CancellationToken ct = default);

    /// <summary>Deletes it. Nothing references a CTA by id, so an article that carries its address keeps it.</summary>
    Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid ctaId, CancellationToken ct = default);
}

/// <summary>
/// content_creator.project_marks: the wordmark each project's graphics carry when its site has no logo here, made once and kept. Every
/// call names the workspace the project belongs to, and another workspace's project answers not found.
/// </summary>
public interface IProjectMarkStore
{
    /// <summary>The project's mark; not_found when none has been made.</summary>
    Task<Result<ProjectMark>> GetAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default);

    /// <summary>
    /// Keeps a mark just made for the project and answers the project's mark: this one, or, when another was kept first, that one, so a
    /// project has one mark however many runs make one at once.
    /// </summary>
    Task<Result<ProjectMark>> SaveAsync(Guid workspaceId, Guid projectId, SaveProjectMarkCommand command, CancellationToken ct = default);
}

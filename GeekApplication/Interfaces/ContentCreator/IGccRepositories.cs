using GeekApplication.Models.ContentCreator;

namespace GeekApplication.Interfaces.ContentCreator;

public interface IGccCreateRepository
{
    Task<GccCreateDto?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<GccCreateDto>> GetByClientIdAsync(Guid clientId, CancellationToken ct = default);
    Task<IReadOnlyList<GccCreateDto>> ListAsync(Guid? clientId, string? ownerUserId, CancellationToken ct = default);
    Task<GccCreateDto> CreateAsync(CreateGccCreateCommand command, CancellationToken ct = default);
    Task<GccCreateDto> UpdateStatusAsync(Guid id, string status, CancellationToken ct = default);
    Task<GccCreateUpdateResult> UpdateBriefResearchAsync(Guid id, UpdateGccCreateBriefResearchCommand command, CancellationToken ct = default);

    /// <summary>
    /// Delete a create and everything beneath it: artifacts, their versions, the approval events on
    /// those versions, and the generate runs that wrote under it. Returns false when no such create
    /// exists.
    /// </summary>
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
}

/// <summary>
/// The bank of partner extractions: one row per (partner host, pages digest).
/// </summary>
public interface IGccPartnerExtractionBankRepository
{
    Task<GccBankedPartnerExtractionDto?> FindAsync(string partnerHost, string pagesDigest, CancellationToken ct = default);

    /// <summary>Insert, or replace the row already holding this host and digest.</summary>
    Task<GccBankedPartnerExtractionDto> UpsertAsync(BankGccPartnerExtractionCommand command, CancellationToken ct = default);
}

public interface IGccArtifactRepository
{
    Task<GccArtifactDto?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<GccArtifactDto>> GetByCreateIdAsync(Guid createId, CancellationToken ct = default);

    /// <summary>Every draft on a project, across every create it is stored under, newest first.</summary>
    Task<IReadOnlyList<GccArtifactDto>> GetByProjectIdAsync(Guid projectId, CancellationToken ct = default);
    Task<GccArtifactDto> CreateAsync(CreateGccArtifactCommand command, CancellationToken ct = default);
    Task<GccArtifactDto> UpdateStatusAsync(Guid id, string status, CancellationToken ct = default);
}

/// <summary>
/// A project's pages: one per content type and name, each replaced by a Generate. Nothing older is
/// kept (Jeff, 2026-10-06: "no history is required ... the old created content should be deleted").
/// </summary>
public interface IGccProjectPageRepository
{
    /// <summary>
    /// Save every piece of one Generate in one write. A piece whose page exists replaces that page's
    /// content; one whose page does not creates it. All of them, or none.
    /// </summary>
    Task<GccGeneratedPiecesSaveResult> SaveGeneratedAsync(
        Guid projectId, SaveGccGeneratedPiecesCommand command, CancellationToken ct = default);

    /// <summary>
    /// Delete the project's pages of the given types, with their content and the pages derived from
    /// them. A Generate calls this first (Jeff, 2026-10-06: "delete should happen first"), so a run that
    /// is refused leaves no old page behind to be read as the new one.
    /// </summary>
    /// <param name="names">Null is every page of those types. A list is only the pages with one of
    /// these names, compared as a page's name is: without regard to case or surrounding spaces. An
    /// empty list deletes nothing. A run for some of a project's tool pages names the ones it writes,
    /// so the others stand.</param>
    Task<GccPagesDeleteResult> DeletePagesAsync(
        Guid projectId, IReadOnlyList<string> types, IReadOnlyList<string>? names = null, CancellationToken ct = default);

    /// <summary>
    /// Delete the pieces of the given types that were written from one page of the project, with their
    /// content. A Repurpose calls this first, as a Generate deletes its pages first. The page itself and
    /// its pieces of other types stand.
    /// </summary>
    Task<GccPiecesDeleteResult> DeletePiecesAsync(
        Guid projectId, Guid pageId, IReadOnlyList<string> types, CancellationToken ct = default);

    /// <summary>
    /// Delete every piece of the given types on the project, with its content: the ones saved under a
    /// page, whichever page, and the ones saved under none. A Generate that writes short pieces calls
    /// this first, so the project has one piece of each type when the run ends, written by that run.
    /// The pages themselves stand.
    /// </summary>
    Task<GccProjectPiecesDeleteResult> DeleteProjectPiecesAsync(
        Guid projectId, IReadOnlyList<string> types, CancellationToken ct = default);
}

public interface IGccArtifactVersionRepository
{
    Task<GccArtifactVersionDto?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<GccArtifactVersionDto>> GetByArtifactIdAsync(Guid artifactId, CancellationToken ct = default);

    /// <summary>
    /// Write a page's text, deleting the text it had. Null when the page does not exist: a version
    /// belongs to a page, and there is none to put it on.
    /// </summary>
    Task<GccArtifactVersionDto?> CreateAsync(CreateGccArtifactVersionCommand command, CancellationToken ct = default);
}

public interface IGccApprovalEventRepository
{
    Task<GccApprovalEventDto?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<GccApprovalEventDto>> GetByArtifactVersionIdAsync(Guid artifactVersionId, CancellationToken ct = default);
    Task<GccApprovalEventDto> CreateAsync(CreateGccApprovalEventCommand command, CancellationToken ct = default);
}

public interface IGccClientRepository
{
    /// <summary>
    /// The client by its id, whoever owns it. Content Creator's routes ask <see cref="IGccTenancy"/> first and answer 404 for a
    /// client the caller does not see.
    /// </summary>
    Task<GccClientDto?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// The clients the viewer sees with this name, ignoring case and surrounding spaces. A create and a rename refuse a name the
    /// person already sees, so more than one means two writes raced.
    /// </summary>
    Task<IReadOnlyList<GccClientDto>> NamedAsync(string name, GccViewer viewer, CancellationToken ct = default);

    /// <summary>The clients the viewer sees, by name (<see cref="GccViewer"/>). This is the list a person picks from.</summary>
    Task<IReadOnlyList<GccClientDto>> ListAsync(GccViewer viewer, CancellationToken ct = default);

    /// <summary>A new client, owned by <paramref name="ownerUserId"/>: the person who made it, from their token.</summary>
    Task<GccClientDto> CreateAsync(CreateGccClientCommand command, Guid ownerUserId, CancellationToken ct = default);

    /// <summary>Null when the client does not exist.</summary>
    Task<GccClientDto?> UpdateAsync(UpdateGccClientCommand command, CancellationToken ct = default);

    /// <summary>
    /// False when the client does not exist. A client with projects is refused by the database
    /// rather than deleted along with its record of work.
    /// </summary>
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IGccSiteAnalysisRepository
{
    Task<GccSiteAnalysisDto?> GetByIdAsync(Guid id, CancellationToken ct = default);
    /// <summary>Most recent (by CreatedAtUtc) site analysis for a normalized domain, or null if
    /// this domain has never been analyzed — the anchor for "has this domain been analyzed" /
    /// re-analyze checks, so a create's ProjectSiteRunId can point at one continuously-refreshed
    /// row per domain instead of accumulating orphaned duplicates.</summary>
    Task<GccSiteAnalysisDto?> GetLatestByDomainAsync(string domain, CancellationToken ct = default);
    /// <summary>True when any site analysis row is status <c>ready</c> (Workflow unlock gate).</summary>
    Task<bool> HasReadyAsync(CancellationToken ct = default);
    Task<GccSiteAnalysisDto> CreateAsync(CreateGccSiteAnalysisCommand command, CancellationToken ct = default);
    Task<GccSiteAnalysisDto?> UpdateAsync(Guid id, UpdateGccSiteAnalysisCommand command, CancellationToken ct = default);
    Task<IReadOnlyList<GccSiteFindingDto>> ReplaceFindingsAsync(
        Guid analysisId,
        CreateGccSiteFindingsCommand command,
        CancellationToken ct = default);
    Task<IReadOnlyList<GccSiteFindingDto>> ListByAnalysisIdAsync(Guid analysisId, CancellationToken ct = default);
}

/// <summary>
/// Projects and their log.
/// </summary>
/// <remarks>
/// Every write here also writes the log entry for what it did, in the same transaction. There is no
/// method that changes a project without recording the change, and none that records a change
/// without making it.
///
/// Not-found is null, never an exception: the caller turns that into a 404, which is the only
/// thing it could mean.
/// </remarks>
public interface IGccProjectRepository
{
    Task<GccProjectDto?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>Projects for one client, newest start date first.</summary>
    Task<IReadOnlyList<GccProjectDto>> ListByClientIdAsync(Guid clientId, CancellationToken ct = default);

    /// <summary>
    /// Create, or return what this idempotency key already created.
    /// </summary>
    Task<GccProjectCreateResult> CreateAsync(CreateGccProjectCommand command, CancellationToken ct = default);

    /// <summary>
    /// Update the profile and schedule -- those columns only; the brief is the brief route's. Not
    /// found, or stale when the row changed between this write's read and its save.
    /// </summary>
    Task<GccProjectWriteResult> UpdateAsync(UpdateGccProjectCommand command, CancellationToken ct = default);

    /// <summary>
    /// Move to a new status. Not found, or stale as for <see cref="UpdateAsync"/>; the database refuses
    /// a finished status without its date, and a date on any other status.
    /// </summary>
    Task<GccProjectWriteResult> ChangeStatusAsync(ChangeGccProjectStatusCommand command, CancellationToken ct = default);

    /// <summary>
    /// Set the crawl of its own site the project is grounded on, and log the change. Only that column
    /// changes. Writes nothing when it is already that crawl.
    /// </summary>
    Task<GccProjectWriteResult> SetSiteRunAsync(SetGccProjectSiteRunCommand command, CancellationToken ct = default);

    /// <summary>
    /// Save the project's brief and keyword, and the revision that records it, in one write. Only the
    /// brief columns change. Refused as stale when <c>ExpectedVersion</c> is not the brief's version or
    /// the brief is saved again before the write lands. An incomplete brief saves (decision J3); a blank topic
    /// leaves the keyword as it is; a save identical to the newest revision writes nothing.
    /// </summary>
    Task<GccProjectBriefSaveResult> SaveBriefAsync(SaveGccProjectBriefCommand command, CancellationToken ct = default);

    /// <summary>The project's log, oldest first. Empty only when the project does not exist.</summary>
    Task<IReadOnlyList<GccProjectLogEntryDto>> ListLogAsync(Guid projectId, CancellationToken ct = default);

    /// <summary>
    /// Soft-delete: sets DeletedAtUtc and logs it, in one transaction. Not found when the project
    /// does not exist or is already deleted; stale as for <see cref="UpdateAsync"/>. Never a real
    /// DELETE — see DeletedAtUtc on GccProject.
    /// </summary>
    Task<GccProjectWriteResult> DeleteAsync(Guid id, string actorUserId, CancellationToken ct = default);

    /// <summary>
    /// Remove one log entry, for real — a genuine DELETE, not a soft one. False when the project or
    /// the entry does not exist, or the entry belongs to a different project. Records a
    /// log_entry_deleted entry for the deletion itself, in the same transaction, so the log still
    /// shows that a removal happened even though the removed row's content does not survive it.
    /// </summary>
    Task<bool> DeleteLogEntryAsync(
        Guid projectId,
        long logEntryId,
        string actorUserId,
        CancellationToken ct = default);
}

/// <summary>
/// Tasks and logged time under a project.
/// </summary>
/// <remarks>
/// Every write records a project log entry in the same transaction. Rate and currency on a time
/// entry come from the client row inside that transaction and are never accepted from a caller.
/// </remarks>
public interface IGccTaskRepository
{
    Task<IReadOnlyList<GccTaskDto>> ListByProjectAsync(Guid projectId, CancellationToken ct = default);

    /// <summary>Null when the project does not exist.</summary>
    Task<GccTaskDto?> CreateTaskAsync(CreateGccTaskCommand command, CancellationToken ct = default);

    /// <summary>Null when the task does not exist.</summary>
    Task<GccTaskDto?> UpdateTaskAsync(UpdateGccTaskCommand command, CancellationToken ct = default);

    Task<IReadOnlyList<GccTimeEntryDto>> ListTimeByProjectAsync(Guid projectId, CancellationToken ct = default);

    /// <summary>
    /// Log time. Carries its refusal as a reason rather than an exception — "that client has no
    /// rate" is something the operator has to read.
    /// </summary>
    Task<GccTimeEntryResult> LogTimeAsync(CreateGccTimeEntryCommand command, CancellationToken ct = default);

    /// <summary>Totals for a project, with billable money grouped per currency.</summary>
    Task<GccProjectTimeTotals> TotalsForProjectAsync(Guid projectId, CancellationToken ct = default);
}

/// <summary>
/// What each project has promised to hand over.
/// </summary>
/// <remarks>
/// A deliverable is the project-side record of a create. Creating one is refused rather than
/// thrown when the create belongs to another client or is already listed elsewhere — both are
/// sentences the operator has to read.
/// </remarks>
public interface IGccDeliverableRepository
{
    Task<IReadOnlyList<GccDeliverableDto>> ListByProjectAsync(Guid projectId, CancellationToken ct = default);
    Task<GccDeliverableResult> CreateAsync(CreateGccDeliverableCommand command, CancellationToken ct = default);

    /// <summary>Null when the deliverable does not exist.</summary>
    Task<GccDeliverableDto?> ChangeStatusAsync(ChangeGccDeliverableStatusCommand command, CancellationToken ct = default);
}

/// <summary>Generate runs on a project. At most one running per project.</summary>
public interface IGccGenerateJobRepository
{
    Task<GccGenerateJobDto?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// The project's newest Generate: the one going now, or the last to end. Null when it has never run.
    /// What the page reads when it opens, so a run started before a reload is still shown as running
    /// and the last run's result is still there to read. A Repurpose is not a Generate and is never
    /// returned here: the last Generate's result, with what it left unwritten, stays readable after one.
    /// </summary>
    Task<GccGenerateJobDto?> GetLatestForProjectAsync(Guid projectId, CancellationToken ct = default);

    /// <summary>
    /// The newest Repurpose of one page of the project, going or ended. Null when the page has never
    /// been repurposed.
    /// </summary>
    Task<GccGenerateJobDto?> GetLatestForPageAsync(Guid projectId, Guid pageId, CancellationToken ct = default);

    /// <summary>The create a project's drafts are stored under: its newest. Null when it has none.</summary>
    Task<GccCreateDto?> GetBackingCreateAsync(Guid projectId, CancellationToken ct = default);

    /// <summary>
    /// Append to a run's record (<see cref="GccGenerateJobEventDto"/>). Null when the job does not exist.
    /// Each event takes the next place in the run and the time it was written.
    /// </summary>
    Task<IReadOnlyList<GccGenerateJobEventDto>?> AppendEventsAsync(
        Guid jobId, IReadOnlyList<GccGenerateJobEventWrite> events, CancellationToken ct = default);

    /// <summary>A run's record, in order. Null when the job does not exist; empty when nothing was recorded.</summary>
    Task<IReadOnlyList<GccGenerateJobEventDto>?> ListEventsAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>
    /// Start a run: record it as running, with the newest brief revision, under the given create or a
    /// create minted for the project when none is given. Refused, writing nothing, when the project is
    /// missing, its brief has moved past <c>ExpectedBriefVersion</c>, its brief was never saved, or a
    /// run is already running on it.
    /// </summary>
    Task<GccGenerateJobStartResult> StartAsync(StartGccGenerateJobCommand command, CancellationToken ct = default);

    /// <summary>Null when the job does not exist or is no longer running: a run finishes once.</summary>
    Task<GccGenerateJobDto?> CompleteAsync(Guid id, string resultJson, CancellationToken ct = default);

    /// <summary>Null when the job does not exist or is no longer running.</summary>
    Task<GccGenerateJobDto?> FailAsync(Guid id, string error, CancellationToken ct = default);

    /// <summary>Fail every running job with <paramref name="error"/>. Called once when GeekAPI starts:
    /// a job still running then was running in a process that no longer exists.</summary>
    Task<int> FailInterruptedAsync(string error, CancellationToken ct = default);
}

/// <summary>The brief backfill (GR3): its report, and the copy for one project at a time.</summary>
public interface IGccBriefBackfillRepository
{
    /// <summary>What the backfill would do, read from the database and changing nothing.</summary>
    Task<GccBriefBackfillReport> GetReportAsync(CancellationToken ct = default);

    /// <summary>
    /// Copy one project's brief, keyword, research and site section onto it from its one create, and
    /// record it as a <c>backfill</c> revision carrying that create's date and author. Refused, writing
    /// nothing, unless the project has no brief of its own and exactly one create, which carries a brief.
    /// </summary>
    Task<GccBriefCopyResult> CopyOntoProjectAsync(Guid projectId, CancellationToken ct = default);
}

/// <summary>One evidence row per artifact version. See <see cref="GccVersionEvidenceDto"/>.</summary>
public interface IGccVersionEvidenceRepository
{
    Task<GccVersionEvidenceDto?> GetByVersionIdAsync(Guid versionId, CancellationToken ct = default);

    /// <summary>
    /// Write the row for a version. Refused, not overwritten, when the version already has one --
    /// evidence is a record of how a version was made, and a version is made once -- and when the
    /// version does not exist or its draft is not on a project.
    /// </summary>
    Task<GccVersionEvidenceResult> CreateAsync(CreateGccVersionEvidenceCommand command, CancellationToken ct = default);
}

using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Publishing.Accounts;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using SocialAccount = GeekApplication.Models.Publishing.SocialAccount;

namespace GeekAPI.Services.Workspaces;

/// <summary>
/// The demo's data (Geek-Social-v2 plans/screens.md, "The demo's data"; Jeff, 5 Dec 2026: "demo@geekatyourspot.com is tenant for this
/// data"). The demo account owns a copy of the RAG owner's (<see cref="RepurposingRagAccess"/>) and never reads theirs live.
/// </summary>
public interface IDemoData
{
    /// <summary>
    /// The demo's workspace once it holds its copy, made now when it does not yet. Any other workspace is refused (forbidden), and one
    /// already filled is answered as it is, with nothing copied. A copy that cannot be finished is answered with its reason and code, never
    /// not_found, and nothing is recorded, so the next read tries again.
    /// </summary>
    Task<Result<Workspace>> FillAsync(Workspace workspace, CancellationToken ct);
}

/// <summary>
/// One fill at a time in this GeekAPI: a second read of the demo's workspace waits for the first and then finds it done, instead of copying
/// beside it.
/// </summary>
public sealed class DemoFillGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Task WaitAsync(CancellationToken ct) => _gate.WaitAsync(ct);

    public void Release() => _gate.Release();
}

/// <summary>
/// Makes the demo's copy the first time its workspace is read (GET api/workspace), in three parts, each skipping what it already copied by
/// a natural key, so a copy that fails partway finishes on the next read without making doubles:
/// <list type="number">
/// <item>the RAG owner's live Content Creator projects, with their briefs and long-form pages, under clients the demo owns
/// (<see cref="DemoProjects"/>; a client by the demo and its name, a project by its name and site under that client, a page by its type
/// and name);</item>
/// <item>the RAG owner's workspace's CTA library, each CTA by its <b>address and label</b> (as stored, compared exactly);</item>
/// <item>one demo connection (no sign-in, no tokens) per account connected in the RAG owner's workspace, whatever its status, made through
/// the demo connection's own route (<see cref="AccountConnectService.ConnectDemoAsync"/>), each by its <b>platform and name</b> (the name
/// trimmed, compared exactly).</item>
/// </list>
/// A key held twice is matched as many times as it is held, so the demo ends with as many of each as the RAG owner has. When all three are
/// done, <c>workspaces.demo_filled_at</c> records it and the copy is never made again. Every read is of the RAG owner's data and every
/// write names the demo's: its account, its projects, its workspace.
/// </summary>
public sealed class DemoData(
    IWorkspaceStore workspaces,
    RepurposingRagAccess rag,
    DemoProjects projects,
    ICtaStore ctas,
    ISocialAccountStore accounts,
    AccountConnectService connect,
    DemoFillGate gate,
    ILogger<DemoData> logger) : IDemoData
{
    public async Task<Result<Workspace>> FillAsync(Workspace workspace, CancellationToken ct)
    {
        if (!workspace.Demo)
            return Result<Workspace>.Failure(
                "Only the demo account's workspace holds a copy of the RAG owner's data.", StoreFailureCodes.Forbidden);
        if (workspace.DemoFilledAt is not null) return Result<Workspace>.Success(workspace);
        if (rag.Owner is not { } ragOwner)
            return Failed(workspace.Id, $"{RepurposingRagAccess.OwnerVariable} is not set, so there is no one whose data the demo copies.",
                StoreFailureCodes.NotConfigured);
        if (ragOwner == workspace.OwnerUserId)
            return Failed(workspace.Id, $"{RepurposingRagAccess.OwnerVariable} names the demo account itself; the demo's data is a copy of another person's.",
                StoreFailureCodes.NotConfigured);

        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await FillOnceAsync(workspace.Id, ragOwner, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Result<Workspace>> FillOnceAsync(Guid workspaceId, Guid ragOwner, CancellationToken ct)
    {
        // Read again inside the gate: a fill that finished while this one waited is not made a second time.
        var current = await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false);
        if (!current.IsSuccess) return Failed(workspaceId, $"The demo's workspace could not be read: {current.Error}", current.ErrorCode);
        var demo = current.Value!;
        if (demo.DemoFilledAt is not null) return current;

        var theirs = await workspaces.GetByOwnerAsync(ragOwner, ct).ConfigureAwait(false);
        if (!theirs.IsSuccess)
        {
            return theirs.ErrorCode == StoreFailureCodes.NotFound
                ? Failed(workspaceId, $"The RAG owner ({RepurposingRagAccess.OwnerVariable}) has no workspace, so there is no CTA library or account to copy.",
                    StoreFailureCodes.NotConfigured)
                : Failed(workspaceId, $"The RAG owner's workspace could not be read: {theirs.Error}", theirs.ErrorCode);
        }
        var source = theirs.Value!;
        if (source.Id == demo.Id)
            return Failed(workspaceId, "The RAG owner's workspace is the demo's own; the demo's data is a copy of another person's.",
                StoreFailureCodes.NotConfigured);

        var projectsMade = await projects.CopyAsync(ragOwner, demo.OwnerUserId, ct).ConfigureAwait(false);
        if (!projectsMade.IsSuccess) return Failed(workspaceId, $"Its projects: {projectsMade.Error}", projectsMade.ErrorCode);

        var ctasMade = await CopyCtasAsync(source.Id, demo.Id, ct).ConfigureAwait(false);
        if (!ctasMade.IsSuccess) return Failed(workspaceId, $"Its CTA library: {ctasMade.Error}", ctasMade.ErrorCode);

        var accountsMade = await CopyAccountsAsync(source.Id, demo, ct).ConfigureAwait(false);
        if (!accountsMade.IsSuccess) return Failed(workspaceId, $"Its accounts: {accountsMade.Error}", accountsMade.ErrorCode);

        var marked = await workspaces.MarkDemoFilledAsync(demo.Id, ct).ConfigureAwait(false);
        if (!marked.IsSuccess) return Failed(workspaceId, $"Everything was copied, but it could not be recorded as done: {marked.Error}", marked.ErrorCode);

        logger.LogInformation(
            "Workspace {WorkspaceId} holds the demo's copy of the RAG owner's data; this read made {Projects} project(s), {Ctas} CTA(s) and {Accounts} demo connection(s).",
            demo.Id, projectsMade.Value, ctasMade.Value, accountsMade.Value);
        return marked;
    }

    /// <summary>The RAG owner's CTAs the demo's library does not hold yet, by address and label, each made in the demo's workspace.</summary>
    private async Task<Result<int>> CopyCtasAsync(Guid sourceWorkspace, Guid demoWorkspace, CancellationToken ct)
    {
        var theirs = await LibraryAsync(sourceWorkspace, "The RAG owner's CTA library", ct).ConfigureAwait(false);
        if (!theirs.IsSuccess) return Result<int>.Failure(theirs.Error!, theirs.ErrorCode!);
        var ours = await LibraryAsync(demoWorkspace, "The demo's CTA library", ct).ConfigureAwait(false);
        if (!ours.IsSuccess) return Result<int>.Failure(ours.Error!, ours.ErrorCode!);

        var held = Held(ours.Value!.Select(CtaKeyOf));
        var made = 0;
        foreach (var cta in theirs.Value!)
        {
            if (TakeHeld(held, CtaKeyOf(cta))) continue;
            var created = await ctas.CreateAsync(demoWorkspace, new SaveCtaCommand(cta.Label, cta.Purpose, cta.TargetUrl, cta.IsActive), ct)
                .ConfigureAwait(false);
            if (!created.IsSuccess)
                return Result<int>.Failure($"The CTA \"{cta.Label}\" could not be copied: {created.Error}", created.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
            made++;
        }
        return Result<int>.Success(made);
    }

    /// <summary>A whole CTA library in one read; one that fills the read cannot be known to be whole, and is refused rather than cut.</summary>
    private async Task<Result<IReadOnlyList<Cta>>> LibraryAsync(Guid workspaceId, string whose, CancellationToken ct)
    {
        var listed = await ctas.ListAsync(workspaceId, activeOnly: false, StoreLimits.MaxListLimit, ct).ConfigureAwait(false);
        if (!listed.IsSuccess)
            return Result<IReadOnlyList<Cta>>.Failure($"{whose} could not be read: {listed.Error}", listed.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
        if (listed.Value!.Count >= StoreLimits.MaxListLimit)
            return Result<IReadOnlyList<Cta>>.Failure(
                $"{whose} holds {StoreLimits.MaxListLimit} CTAs or more, more than one read of it answers, so it cannot be known to be copied whole.",
                StoreFailureCodes.Conflict);
        return listed;
    }

    /// <summary>A demo connection for each of the RAG owner's accounts the demo does not hold yet, by platform and name.</summary>
    private async Task<Result<int>> CopyAccountsAsync(Guid sourceWorkspace, Workspace demo, CancellationToken ct)
    {
        var theirs = await accounts.ListAsync(sourceWorkspace, ct).ConfigureAwait(false);
        if (!theirs.IsSuccess)
            return Result<int>.Failure($"The RAG owner's accounts could not be read: {theirs.Error}", theirs.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
        var ours = await accounts.ListAsync(demo.Id, ct).ConfigureAwait(false);
        if (!ours.IsSuccess)
            return Result<int>.Failure($"The demo's accounts could not be read: {ours.Error}", ours.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

        var held = Held(ours.Value!.Select(AccountKeyOf));
        var made = 0;
        foreach (var account in theirs.Value!)
        {
            if (TakeHeld(held, AccountKeyOf(account))) continue;
            var connected = await connect.ConnectDemoAsync(demo, account.Platform, account.DisplayName, ct).ConfigureAwait(false);
            if (!connected.IsSuccess)
                return Result<int>.Failure(
                    $"The {account.Platform} account \"{account.DisplayName}\" could not be given a demo connection: {connected.Error}",
                    connected.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
            made++;
        }
        return Result<int>.Success(made);
    }

    /// <summary>A CTA's natural key: its address and its label, as the store keeps them.</summary>
    public static (string Address, string Label) CtaKeyOf(Cta cta) => (cta.TargetUrl, cta.Label);

    /// <summary>An account's natural key: its platform and the name it is shown by.</summary>
    public static (string Platform, string Name) AccountKeyOf(SocialAccount account) => (account.Platform, account.DisplayName.Trim());

    private static Dictionary<T, int> Held<T>(IEnumerable<T> keys) where T : notnull =>
        keys.GroupBy(k => k).ToDictionary(g => g.Key, g => g.Count());

    /// <summary>True, and one fewer held, when the demo already holds one more of this key than has been matched.</summary>
    private static bool TakeHeld<T>(Dictionary<T, int> held, T key) where T : notnull
    {
        if (!held.TryGetValue(key, out var count) || count == 0) return false;
        held[key] = count - 1;
        return true;
    }

    /// <summary>
    /// A copy that could not be finished, said whole: the step and its reason, and the code it is answered with (<see cref="AnsweredCode"/>).
    /// </summary>
    private Result<Workspace> Failed(Guid workspaceId, string reason, string? code)
    {
        var answered = AnsweredCode(code);
        logger.LogError("The demo's copy of the RAG owner's data was not finished in workspace {WorkspaceId} ({Code}).", workspaceId, answered);
        var said = reason.TrimEnd();
        if (!said.EndsWith('.')) said += ".";
        return Result<Workspace>.Failure(
            $"The demo's copy of the RAG owner's data is not finished. {said} Nothing is recorded as done, so the next read of the workspace tries again.",
            answered);
    }

    /// <summary>
    /// The code a step's failure is answered with: its own, except not_found, and a code for one that named none. GET api/workspace answers
    /// not_found only for a person with no workspace yet, which the site takes as "sign up"; a row the copy needed and did not find (a
    /// workspace or a project gone while it ran) is a conflict instead. A failure that named no code is store_unavailable, 503, never a
    /// quiet success.
    /// </summary>
    public static string AnsweredCode(string? code) => code switch
    {
        null => StoreFailureCodes.StoreUnavailable,
        StoreFailureCodes.NotFound => StoreFailureCodes.Conflict,
        _ => code,
    };
}

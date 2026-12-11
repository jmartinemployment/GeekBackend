using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using SocialAccount = GeekApplication.Models.Publishing.SocialAccount;
using SocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;
using ConnectSocialAccountCommand = GeekApplication.Models.Publishing.ConnectSocialAccountCommand;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>An account a login offered, as the person sees it while choosing: never its tokens.</summary>
public sealed record ConnectChoiceView(string PlatformAccountId, string DisplayName);

/// <summary>
/// What a finished sign-in or a choice answers: the accounts connected, or, when the login offered several, the accounts to choose
/// from and the <see cref="ChoiceId"/> of the offer GeekRepository holds for the choice. <see cref="Notices"/> says what the login
/// left out.
/// </summary>
public sealed record ConnectOutcome(
    IReadOnlyList<SocialAccount> Connected,
    IReadOnlyList<ConnectChoiceView> Choices,
    Guid? ChoiceId,
    DateTimeOffset? ChoiceExpiresAt,
    IReadOnlyList<string> Notices);

/// <summary>
/// A sign-in finished at a callback page (<see cref="PublishingPlatformSettings.CallbackOf"/>): the platform its signed state was started
/// for, which the web app keeps for the choice, and what the sign-in came to.
/// </summary>
public sealed record CallbackOutcome(string Platform, ConnectOutcome Outcome);

/// <summary>A held choice as the person sees it: the platform, the accounts offered (never their tokens), and when it lapses.</summary>
public sealed record ConnectChoiceOffer(Guid ChoiceId, string Platform, DateTimeOffset ExpiresAt, IReadOnlyList<ConnectChoiceView> Accounts);

/// <summary>
/// A disconnected account: its scheduled posts deleted with it (their drafts stay), and whether the platform was told to withdraw Geek-Social-v2's
/// access. <see cref="AccessRevoked"/> is null where the platform has nothing to withdraw (a demo connection never has anything),
/// false with <see cref="AccessNote"/> saying why when the account is gone here but the platform was not told, and true when the
/// platform confirmed it.
/// <see cref="RemovedMediaIds"/> are the staged files the deleted posts named, for the staging rule.
/// </summary>
public sealed record DisconnectOutcome(
    Guid AccountId, string Platform, string DisplayName, IReadOnlyList<Guid> RemovedPostIds, bool? AccessRevoked, string? AccessNote,
    IReadOnlyList<Guid> RemovedMediaIds);

/// <summary>
/// Connecting a workspace's own accounts (plan, Step 6 "Connecting"), copied from GeekSocial's <c>SocialConnectService</c> and wired to
/// Geek-Social-v2's store: start (the platform's sign-in address, with a state only this workspace can finish), complete (the code traded
/// for the accounts the login reaches; one is connected at once, several are offered to choose from), choose, and disconnect. A token
/// leaves this class only sealed: to the accounts store by <see cref="PublishingTokenProtector"/>, or, while the person chooses, to
/// the choices store inside the <see cref="ConnectChoiceSealer"/>'s ciphertext. The browser is given a choice's id, never the offer.
/// Nothing here logs a token, a code, a state or a sign-in address.
/// </summary>
public sealed class AccountConnectService(
    PublishingPlatformSettings settings,
    PlatformConnectors connectors,
    ConnectStateSigner states,
    ConnectChoiceSealer choices,
    PublishingTokenProtector protector,
    ISocialAccountStore accounts,
    IConnectChoiceStore heldChoices,
    ILogger<AccountConnectService> logger)
{
    /// <summary>Why <paramref name="platform"/> cannot be connected now, with the failure code, or null when it can.</summary>
    public (string Error, string Code)? Unavailable(string? platform)
    {
        if (!settings.Configured)
            return (PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        if (connectors.For(platform) is not { } connector)
            return ($"Geek-Social-v2 connects {string.Join(", ", SocialAccountPlatforms.All)} accounts.", StoreFailureCodes.InvalidRequest);
        return connector.Missing() is { } missing ? (missing, StoreFailureCodes.NotConfigured) : null;
    }

    /// <summary>The platform's sign-in address for <paramref name="workspaceId"/>, returning to the web app's callback page for it.</summary>
    public Result<Uri> Start(Guid workspaceId, string platform)
    {
        if (Unavailable(platform) is { } unavailable)
            return Result<Uri>.Failure(unavailable.Error, unavailable.Code);

        var connector = connectors.For(platform)!;
        var issued = states.Issue(workspaceId, platform, connector.UsesPkce);
        if (!issued.IsSuccess)
            return Result<Uri>.Failure(issued.Error!, issued.ErrorCode!);

        var url = connector.AuthorizationUrl(issued.Value!.State, settings.RedirectFor(platform), issued.Value.CodeChallenge);
        if (!url.IsSuccess)
            logger.LogError("A {Platform} connect could not start: {Code}. {Error}", platform, url.ErrorCode, url.Error);
        return url;
    }

    /// <summary>
    /// Finishes a sign-in. The state must be one <see cref="Start"/> issued to this workspace for this platform, within its lifetime. A
    /// login that offers one account connects it; one that offers several is sealed and held in GeekRepository, and answered as the
    /// accounts to choose from and the held choice's id.
    /// </summary>
    public async Task<Result<ConnectOutcome>> CompleteAsync(Guid workspaceId, string platform, string? code, string? state, CancellationToken ct)
    {
        if (Unavailable(platform) is { } unavailable)
            return Result<ConnectOutcome>.Failure(unavailable.Error, unavailable.Code);
        if (string.IsNullOrWhiteSpace(code))
            return Result<ConnectOutcome>.Failure("The platform sent no code, so nothing was connected. Start the connection again.", StoreFailureCodes.InvalidRequest);

        var connector = connectors.For(platform)!;
        var verifier = states.Open(state, workspaceId, platform, connector.UsesPkce);
        if (!verifier.IsSuccess)
        {
            logger.LogWarning("A {Platform} connect was refused at its state: {Code}.", platform, verifier.ErrorCode);
            return Result<ConnectOutcome>.Failure(verifier.Error!, verifier.ErrorCode!);
        }

        var exchanged = await connector.ExchangeAsync(code.Trim(), settings.RedirectFor(platform), verifier.Value, ct).ConfigureAwait(false);
        if (!exchanged.IsSuccess)
        {
            logger.LogError("A {Platform} connect failed at the platform: {Code}. {Error}", platform, exchanged.ErrorCode, exchanged.Error);
            return Result<ConnectOutcome>.Failure(exchanged.Error!, exchanged.ErrorCode!);
        }

        var (offers, notices) = (exchanged.Value!.Offers, exchanged.Value.Notices);
        if (offers.Count == 0 || offers.Any(o => o.Platform != platform))
        {
            // A connector answers its own platform's accounts and at least one, or a failure; anything else is a fault in it.
            throw new InvalidOperationException($"The {platform} connector answered {offers.Count} account(s), not all of them {platform}'s.");
        }

        if (offers.Count == 1)
        {
            var connected = await ConnectAllAsync(workspaceId, offers, ct).ConfigureAwait(false);
            return connected.IsSuccess
                ? Result<ConnectOutcome>.Success(new ConnectOutcome(connected.Value!, [], null, null, notices))
                : Result<ConnectOutcome>.Failure(connected.Error!, connected.ErrorCode!);
        }

        var sealedChoice = choices.Seal(workspaceId, platform, offers);
        if (!sealedChoice.IsSuccess)
            return Result<ConnectOutcome>.Failure(sealedChoice.Error!, sealedChoice.ErrorCode!);

        var held = await heldChoices.HoldAsync(workspaceId, new HoldConnectChoiceCommand(platform, sealedChoice.Value!.Ticket, sealedChoice.Value.ExpiresAt), ct)
            .ConfigureAwait(false);
        if (!held.IsSuccess)
        {
            logger.LogError("A {Platform} login's {Count} accounts could not be held for the choice: {Code}. {Error}", platform, offers.Count, held.ErrorCode, held.Error);
            return Result<ConnectOutcome>.Failure(
                $"The {offers.Count} accounts the sign-in offered could not be kept for you to choose from, so nothing was connected. Connect again. {held.Error}",
                held.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
        }

        logger.LogInformation("A {Platform} login offered {Count} accounts to choose from.", platform, offers.Count);
        return Result<ConnectOutcome>.Success(new ConnectOutcome([], Views(offers), held.Value!.Id, held.Value.ExpiresAt, notices));
    }

    /// <summary>
    /// Finishes a sign-in that returned to the web app's callback page <paramref name="callback"/> (<see cref="PublishingPlatformSettings.CallbackOf"/>).
    /// The platform is read from the state GeekAPI signed at the start (<see cref="ConnectStateSigner.PlatformOf"/>), so Meta's one
    /// callback finishes a Facebook or an Instagram connect as it was started, and it must be a platform that returns to this callback:
    /// a state started for another platform is refused and nothing is exchanged. Then <see cref="CompleteAsync"/> reads the same state
    /// again, with every check, and the code is exchanged with the address the sign-in was sent to.
    /// </summary>
    public async Task<Result<CallbackOutcome>> CompleteAtCallbackAsync(
        Guid workspaceId, string? callback, string? code, string? state, CancellationToken ct)
    {
        if (!settings.Configured)
            return Result<CallbackOutcome>.Failure(PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        if (callback is null || !PublishingPlatformSettings.Callbacks.Contains(callback, StringComparer.Ordinal))
        {
            return Result<CallbackOutcome>.Failure(
                $"Geek-Social-v2's sign-ins return to the {string.Join(", ", PublishingPlatformSettings.Callbacks)} callbacks, not \"{callback}\".",
                StoreFailureCodes.InvalidRequest);
        }

        var platform = states.PlatformOf(state, workspaceId);
        if (!platform.IsSuccess)
        {
            logger.LogWarning("A connect returning to the {Callback} callback was refused at its state: {Code}.", callback, platform.ErrorCode);
            return Result<CallbackOutcome>.Failure(platform.Error!, platform.ErrorCode!);
        }

        var started = platform.Value!;
        if (!string.Equals(PublishingPlatformSettings.CallbackOf.GetValueOrDefault(started), callback, StringComparison.Ordinal))
        {
            logger.LogWarning("A {Platform} connect came back to the {Callback} callback, which is not its own, and was refused.", started, callback);
            return Result<CallbackOutcome>.Failure(
                $"This connection was started for {started}, which does not return to this address. Start it again.", StoreFailureCodes.InvalidRequest);
        }

        var completed = await CompleteAsync(workspaceId, started, code, state, ct).ConfigureAwait(false);
        return completed.IsSuccess
            ? Result<CallbackOutcome>.Success(new CallbackOutcome(started, completed.Value!))
            : Result<CallbackOutcome>.Failure(completed.Error!, completed.ErrorCode!);
    }

    /// <summary>
    /// A held choice of the workspace's, as the person sees it while choosing: its accounts' names and ids, never their tokens. Not found
    /// once it is made or has lapsed.
    /// </summary>
    public async Task<Result<ConnectChoiceOffer>> ChoiceAsync(Guid workspaceId, Guid choiceId, CancellationToken ct)
    {
        if (!settings.Configured)
            return Result<ConnectChoiceOffer>.Failure(PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);

        var opened = await OpenHeldAsync(workspaceId, choiceId, null, ct).ConfigureAwait(false);
        return opened.IsSuccess
            ? Result<ConnectChoiceOffer>.Success(new ConnectChoiceOffer(choiceId, opened.Value!.Held.Platform, opened.Value.Held.ExpiresAt, Views(opened.Value.Offers)))
            : Result<ConnectChoiceOffer>.Failure(opened.Error!, opened.ErrorCode!);
    }

    /// <summary>
    /// Connects the accounts the person chose from a login's held offer. Each chosen id must be one the offer holds, and a choice naming
    /// any other connects nothing and leaves the offer waiting. The offer is then taken, so a choice is made once: a second one, or one
    /// racing it, finds nothing. The accounts are connected in the order the platform listed them.
    /// </summary>
    public async Task<Result<ConnectOutcome>> ChooseAsync(
        Guid workspaceId, string platform, Guid? choiceId, IReadOnlyList<string>? chosenIds, CancellationToken ct)
    {
        if (Unavailable(platform) is { } unavailable)
            return Result<ConnectOutcome>.Failure(unavailable.Error, unavailable.Code);
        if (choiceId is not { } id || id == Guid.Empty)
            return Result<ConnectOutcome>.Failure("The choice of accounts is required.", StoreFailureCodes.InvalidRequest);

        var chosen = (chosenIds ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (chosen.Count == 0)
            return Result<ConnectOutcome>.Failure("Choose at least one account to connect.", StoreFailureCodes.InvalidRequest);

        var opened = await OpenHeldAsync(workspaceId, id, platform, ct).ConfigureAwait(false);
        if (!opened.IsSuccess)
            return Result<ConnectOutcome>.Failure(opened.Error!, opened.ErrorCode!);

        var offers = opened.Value!.Offers;
        var unknown = chosen.Where(c => !offers.Any(o => o.PlatformAccountId == c)).ToList();
        if (unknown.Count > 0)
        {
            return Result<ConnectOutcome>.Failure(
                $"{string.Join(", ", unknown)} {(unknown.Count == 1 ? "was" : "were")} not among the accounts this login offered, so nothing was connected.",
                StoreFailureCodes.InvalidRequest);
        }

        var taken = await heldChoices.TakeAsync(workspaceId, id, ct).ConfigureAwait(false);
        if (!taken.IsSuccess)
            return Result<ConnectOutcome>.Failure(taken.Error!, taken.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

        var connected = await ConnectAllAsync(workspaceId, offers.Where(o => chosen.Contains(o.PlatformAccountId)).ToList(), ct).ConfigureAwait(false);
        return connected.IsSuccess
            ? Result<ConnectOutcome>.Success(new ConnectOutcome(connected.Value!, [], null, null, []))
            : Result<ConnectOutcome>.Failure(connected.Error!, connected.ErrorCode!);
    }

    /// <summary>
    /// A held choice and its offers, opened. When <paramref name="platform"/> is named the choice must have been offered for it. Not
    /// found as the store answers it; an offer GeekAPI cannot open (sealed under another key, or altered) is refused with the reason.
    /// </summary>
    private async Task<Result<(HeldConnectChoice Held, IReadOnlyList<ConnectOffer> Offers)>> OpenHeldAsync(
        Guid workspaceId, Guid choiceId, string? platform, CancellationToken ct)
    {
        var held = await heldChoices.GetAsync(workspaceId, choiceId, ct).ConfigureAwait(false);
        if (!held.IsSuccess)
            return Result<(HeldConnectChoice, IReadOnlyList<ConnectOffer>)>.Failure(held.Error!, held.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

        var choice = held.Value!;
        if (platform is not null && !string.Equals(choice.Platform, platform, StringComparison.Ordinal))
        {
            return Result<(HeldConnectChoice, IReadOnlyList<ConnectOffer>)>.Failure(
                $"This choice of accounts was offered for {choice.Platform}, not {platform}. Connect again.", StoreFailureCodes.InvalidRequest);
        }

        var opened = choices.Open(choice.SealedOffers, workspaceId, choice.Platform);
        if (!opened.IsSuccess)
        {
            logger.LogWarning("A held {Platform} choice of accounts could not be opened: {Code}.", choice.Platform, opened.ErrorCode);
            return Result<(HeldConnectChoice, IReadOnlyList<ConnectOffer>)>.Failure(opened.Error!, opened.ErrorCode!);
        }

        return Result<(HeldConnectChoice, IReadOnlyList<ConnectOffer>)>.Success((choice, opened.Value!));
    }

    private static List<ConnectChoiceView> Views(IReadOnlyList<ConnectOffer> offers) =>
        offers.Select(o => new ConnectChoiceView(o.PlatformAccountId, o.DisplayName)).ToList();

    /// <summary>
    /// A demo connection for the demo account's workspace: a network and a name, no sign-in and no tokens, shown as never sending. Any
    /// other workspace is refused (403), and the store refuses it again on its own. The name is checked by the store's rule for an
    /// account's name; a platform must be one Geek-Social-v2 connects.
    /// </summary>
    public async Task<Result<SocialAccount>> ConnectDemoAsync(Workspace workspace, string platform, string? displayName, CancellationToken ct)
    {
        if (!workspace.Demo)
            return Result<SocialAccount>.Failure(
                "Demo connections are for the demo account's workspace only. Connect a real account with its network's sign-in.", StoreFailureCodes.Forbidden);
        if (!SocialAccountPlatforms.All.Contains(platform))
            return Result<SocialAccount>.Failure($"Geek-Social-v2 connects {string.Join(", ", SocialAccountPlatforms.All)} accounts.", StoreFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(displayName))
            return Result<SocialAccount>.Failure("A demo connection needs the name it is shown by.", StoreFailureCodes.InvalidRequest);

        var connected = await accounts.ConnectDemoAsync(workspace.Id, new ConnectDemoAccountCommand(platform, displayName), ct).ConfigureAwait(false);
        if (connected.IsSuccess) logger.LogInformation("The demo workspace added a {Platform} demo connection.", platform);
        return connected;
    }

    /// <summary>
    /// Disconnects one of the workspace's accounts: its tokens are read first, then the store deletes it with its scheduled posts,
    /// their drafts kept (a conflict while one of its posts is being sent, and then nothing is revoked), and only then is the platform
    /// told to withdraw Geek-Social-v2's access, where it has a way (Google). A platform that cannot be told does not undo the
    /// disconnect; the outcome says the account is gone here and the platform was not told, and why. A demo connection has no sign-in:
    /// none is opened, no platform is asked, and the outcome says there was nothing to withdraw.
    /// </summary>
    public async Task<Result<DisconnectOutcome>> DisconnectAsync(Guid workspaceId, Guid accountId, CancellationToken ct)
    {
        if (!settings.Configured)
            return Result<DisconnectOutcome>.Failure(PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);

        var tokens = await accounts.GetTokensAsync(workspaceId, accountId, ct).ConfigureAwait(false);
        if (!tokens.IsSuccess)
            return Result<DisconnectOutcome>.Failure(tokens.Error!, tokens.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

        var disconnected = await accounts.DisconnectAsync(workspaceId, accountId, ct).ConfigureAwait(false);
        if (!disconnected.IsSuccess)
            return Result<DisconnectOutcome>.Failure(disconnected.Error!, disconnected.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

        var account = tokens.Value!;
        var (revoked, note) = account.Demo ? (null, null) : await RevokeAsync(workspaceId, account, ct).ConfigureAwait(false);
        logger.LogInformation(
            "Account {AccountId} ({Platform}) was disconnected; {Count} scheduled post(s) were deleted with it, their drafts kept; access withdrawn at the platform: {Revoked}.",
            accountId, account.Platform, disconnected.Value!.RemovedPostIds.Count, revoked?.ToString() ?? "nothing to withdraw");
        return Result<DisconnectOutcome>.Success(new DisconnectOutcome(
            accountId, account.Platform, account.DisplayName, disconnected.Value.RemovedPostIds, revoked, note, disconnected.Value.RemovedMediaIds));
    }

    /// <summary>
    /// Seals and stores each offer in turn. A refused one stops the rest, and the failure says which account it was, how many were
    /// stored before it and how many after it were not tried, so a partial connect never reads as one that did nothing.
    /// </summary>
    private async Task<Result<IReadOnlyList<SocialAccount>>> ConnectAllAsync(Guid workspaceId, IReadOnlyList<ConnectOffer> offers, CancellationToken ct)
    {
        var stored = new List<SocialAccount>();
        for (var i = 0; i < offers.Count; i++)
        {
            var offer = offers[i];
            var accountId = offer.PlatformAccountId.Trim();
            var owner = new TokenOwner(workspaceId, offer.Platform, accountId);
            var access = protector.SealWithVersion(offer.AccessToken, owner);
            if (!access.IsSuccess)
                return Stopped(access.Error!, access.ErrorCode!, offer, stored.Count, offers.Count - i - 1);

            string? refresh = null;
            if (offer.RefreshToken is { } refreshToken)
            {
                var sealedRefresh = protector.SealWithVersion(refreshToken, owner);
                if (!sealedRefresh.IsSuccess)
                    return Stopped(sealedRefresh.Error!, sealedRefresh.ErrorCode!, offer, stored.Count, offers.Count - i - 1);
                refresh = sealedRefresh.Value!.Ciphertext;
            }

            var connected = await accounts.ConnectAsync(workspaceId, new ConnectSocialAccountCommand(
                offer.Platform,
                accountId,
                offer.DisplayName,
                access.Value!.Ciphertext,
                refresh,
                Utc(offer.AccessToken.ExpiresAt),
                offer.RefreshToken is null ? null : Utc(offer.RefreshToken.ExpiresAt),
                access.Value.KeyVersion,
                offer.PlatformUserId), ct).ConfigureAwait(false);
            if (!connected.IsSuccess)
            {
                logger.LogError("A connected {Platform} account could not be stored: {Code}. {Error}", offer.Platform, connected.ErrorCode, connected.Error);
                return Stopped(connected.Error!, connected.ErrorCode ?? StoreFailureCodes.StoreUnavailable, offer, stored.Count, offers.Count - i - 1);
            }

            stored.Add(connected.Value!);
        }

        logger.LogInformation("Geek-Social-v2 connected {Count} {Platform} account(s).", stored.Count, offers[0].Platform);
        return Result<IReadOnlyList<SocialAccount>>.Success(stored);

        static Result<IReadOnlyList<SocialAccount>> Stopped(string refusal, string code, ConnectOffer refused, int storedBefore, int notTried) =>
            Result<IReadOnlyList<SocialAccount>>.Failure(
                storedBefore == 0 && notTried == 0
                    ? refusal
                    : $"{refusal} \"{refused.DisplayName}\" was not connected; {storedBefore} account(s) were connected before it and {notTried} after it were not tried.",
                code);
    }

    /// <summary>
    /// Withdraws Geek-Social-v2's access at the platform where it has a way. One Google sign-in can be stored for several channels the
    /// workspace connected from the same login, so while another of them holds the same sign-in it is kept, and the note names that
    /// account: withdrawing it would cut that one off too. Null where there is nothing to withdraw.
    /// </summary>
    private async Task<(bool? Revoked, string? Note)> RevokeAsync(Guid workspaceId, SocialAccountTokens account, CancellationToken ct)
    {
        if (connectors.RevokerFor(account.Platform) is not { } revoker)
            return (null, null);
        if (account.Status != SocialAccountStatuses.Connected)
        {
            return (false,
                "The account needed connecting again, so there was no working sign-in to withdraw. Remove Geek-Social-v2 in the account's own settings.");
        }

        if ((account.RefreshToken ?? account.AccessToken) is not { } sealedToken)
            return (false, "The account holds no sign-in to withdraw. Remove Geek-Social-v2 in the account's own settings.");

        var token = protector.Open(sealedToken, TokenOwner.Of(account), null, account.TokenKeyVersion);
        if (!token.IsSuccess)
        {
            logger.LogError("Account {AccountId}'s sign-in could not be opened to withdraw it: {Code}.", account.Id, token.ErrorCode);
            return (false, $"The account's sign-in could not be opened to withdraw it at the platform. {token.Error}");
        }

        var others = await accounts.ListAsync(workspaceId, ct).ConfigureAwait(false);
        if (!others.IsSuccess)
            return (false, $"Whether another account uses the same sign-in could not be checked, so access was not withdrawn. {others.Error}");

        // A YouTube channel and a Google Business Profile location sign in through the same Google OAuth client, and Google's revocation
        // removes every scope a person granted that client, so while one of the other kind is connected the access is kept.
        var sameClient = others.Value!
            .Where(o => o.Id != account.Id && !o.Demo && o.Status == SocialAccountStatuses.Connected && SharesGoogleClient(o.Platform, account.Platform))
            .Select(o => o.DisplayName)
            .ToList();
        if (sameClient.Count > 0)
        {
            return (false,
                $"Access was kept at Google because {string.Join(" and ", sameClient)} {(sameClient.Count == 1 ? "signs" : "sign")} in through the same Google app, "
                + $"and withdrawing it could end that sign-in too. Disconnect {(sameClient.Count == 1 ? "it" : "them")} too to withdraw it.");
        }

        var sharing = new List<string>();
        foreach (var other in others.Value!.Where(o => o.Id != account.Id && !o.Demo && o.Platform == account.Platform && o.Status == SocialAccountStatuses.Connected))
        {
            var otherTokens = await accounts.GetTokensAsync(workspaceId, other.Id, ct).ConfigureAwait(false);
            if (!otherTokens.IsSuccess)
                return (false, $"Whether {other.DisplayName} uses the same sign-in could not be checked, so access was not withdrawn. {otherTokens.Error}");
            if ((otherTokens.Value!.RefreshToken ?? otherTokens.Value.AccessToken) is not { } otherSealed)
                return (false, $"{other.DisplayName} holds no sign-in, so whether it uses the same one could not be checked and access was not withdrawn.");

            var otherToken = protector.Open(otherSealed, TokenOwner.Of(otherTokens.Value), null, otherTokens.Value.TokenKeyVersion);
            if (!otherToken.IsSuccess)
                return (false, $"Whether {other.DisplayName} uses the same sign-in could not be checked, so access was not withdrawn. {otherToken.Error}");
            if (otherToken.Value!.HasSameValueAs(token.Value!))
                sharing.Add(other.DisplayName);
        }

        if (sharing.Count > 0)
        {
            return (false,
                $"Access was kept at the platform because {string.Join(" and ", sharing)} {(sharing.Count == 1 ? "uses" : "use")} the same sign-in. "
                + $"Disconnect {(sharing.Count == 1 ? "it" : "them")} too to withdraw it.");
        }

        var revoked = await revoker.RevokeAsync(token.Value!, ct).ConfigureAwait(false);
        if (!revoked.IsSuccess)
        {
            logger.LogWarning("The platform did not confirm withdrawing access for account {AccountId}: {Code}.", account.Id, revoked.ErrorCode);
            return (false, revoked.Error);
        }

        return (true, null);
    }

    private static DateTimeOffset? Utc(DateTime? at) => at is { } value ? new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)) : null;

    /// <summary>The kinds of account that sign in through GeekSocial's one Google OAuth client.</summary>
    private static readonly string[] GoogleClientPlatforms = [SocialAccountPlatforms.YouTube, SocialAccountPlatforms.GoogleBusiness];

    /// <summary>Whether two different kinds of account sign in through the same Google OAuth client (YouTube and Google Business Profile).</summary>
    internal static bool SharesGoogleClient(string platform, string other) =>
        platform != other && GoogleClientPlatforms.Contains(platform) && GoogleClientPlatforms.Contains(other);
}

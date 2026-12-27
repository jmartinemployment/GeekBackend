using System.Net;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using SocialAccount = GeekApplication.Models.Publishing.SocialAccount;
using SocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;
using ConnectSocialAccountCommand = GeekApplication.Models.Publishing.ConnectSocialAccountCommand;

namespace GeekBackend.Tests.Repurposing;

/// <summary>Settings, a clock and an account store for the tests of connecting accounts.</summary>
internal static class PlatformTestKit
{
    public static readonly byte[] KeyA = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    public static readonly byte[] KeyB = Enumerable.Range(101, 32).Select(i => (byte)i).ToArray();
    public static readonly byte[] StateKey = Enumerable.Range(7, 48).Select(i => (byte)i).ToArray();

    public const string AppUrl = "https://geek-social-v2.site.test";

    public const string MetaAppId = "META-APP";
    public const string MetaSecret = "PRIVATE-META-SECRET";
    public const string MetaConfig = "V2-CONFIG";
    public const string ThreadsAppId = "THREADS-APP";
    public const string ThreadsSecret = "PRIVATE-THREADS-SECRET";
    public const string InstagramDirectAppId = "IG-DIRECT-APP";
    public const string InstagramDirectSecret = "PRIVATE-IG-DIRECT-SECRET";
    public const string LinkedInId = "LI-CLIENT";
    public const string LinkedInSecret = "PRIVATE-LI-SECRET";
    public const string LinkedInMemberId = "LI-MEMBER-CLIENT";
    public const string LinkedInMemberSecret = "PRIVATE-LI-MEMBER-SECRET";
    public const string GoogleId = "YT-CLIENT.apps.googleusercontent.com";
    public const string GoogleSecret = "PRIVATE-YT-SECRET";

    public static Func<string, string?> Env(params (string Name, string? Value)[] values) =>
        name => values.LastOrDefault(v => v.Name == name).Value;

    /// <summary>Every variable set: Geek-Social-v2's three, Meta's configuration, Threads, Instagram Direct, and GeekSocial's four apps.</summary>
    public static (string Name, string? Value)[] Everything(string encryptionKey = "") =>
    [
        (PublishingPlatformSettings.EncryptionKeyVariable, encryptionKey.Length > 0 ? encryptionKey : $"a:{Convert.ToBase64String(KeyA)}"),
        (PublishingPlatformSettings.StateKeyVariable, Convert.ToBase64String(StateKey)),
        (PublishingPlatformSettings.AppUrlVariable, AppUrl),
        (PublishingPlatformSettings.MetaLoginConfigVariable, MetaConfig),
        (MetaOptions.AppIdVariable, MetaAppId),
        (MetaOptions.AppSecretVariable, MetaSecret),
        (ThreadsOptions.AppIdVariable, ThreadsAppId),
        (ThreadsOptions.AppSecretVariable, ThreadsSecret),
        (InstagramDirectOptions.AppIdVariable, InstagramDirectAppId),
        (InstagramDirectOptions.AppSecretVariable, InstagramDirectSecret),
        (LinkedInOptions.ClientIdVariable, LinkedInId),
        (LinkedInOptions.ClientSecretVariable, LinkedInSecret),
        (LinkedInMemberOptions.ClientIdVariable, LinkedInMemberId),
        (LinkedInMemberOptions.ClientSecretVariable, LinkedInMemberSecret),
        (YouTubeOptions.ClientIdVariable, GoogleId),
        (YouTubeOptions.ClientSecretVariable, GoogleSecret),
    ];

    public static PublishingPlatformSettings Configured(string encryptionKey = "") => PublishingPlatformSettings.From(Env(Everything(encryptionKey)));

    public static PublishingPlatformSettings Unconfigured() => PublishingPlatformSettings.From(_ => null);

    public sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>An HTTP handler that records each call (method, address, body, Authorization) and answers what the test scripts.</summary>
    public sealed class Recorder(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Address, string? Body, string? Auth)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.Method, request.RequestUri!.ToString(), body, request.Headers.Authorization?.ToString()));
            return respond(request);
        }

        public static Recorder Never() => new(r => throw new InvalidOperationException($"No call expected: {r.RequestUri}"));
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    /// <summary>
    /// geek_publishing.social_accounts in memory, as SocialAccountRepository behaves: one platform account per workspace (a second
    /// workspace's connect is a conflict), a reconnect replaces the tokens and clears the problem, a renewal compares the time the tokens
    /// were read at, and a disconnect can be scripted to meet a post being sent.
    /// </summary>
    public sealed class AccountStore(TimeProvider clock) : ISocialAccountStore
    {
        public List<SocialAccountTokens> Rows { get; } = [];
        public List<(Guid AccountId, string Reason)> Marked { get; } = [];
        public List<RenewSocialAccountCommand> Renewals { get; } = [];
        public List<string> Calls { get; } = [];
        public string? DisconnectConflict { get; set; }
        public string? ListFailure { get; set; }

        /// <summary>The demo account's workspaces, the only ones whose demo connections the store takes.</summary>
        public HashSet<Guid> DemoWorkspaces { get; } = [];
        public Dictionary<Guid, IReadOnlyList<Guid>> Unscheduled { get; } = [];

        /// <summary>The files the deleted scheduled posts named, by account.</summary>
        public Dictionary<Guid, IReadOnlyList<Guid>> UnscheduledMedia { get; } = [];

        /// <summary>Runs inside RenewAsync before the comparison, so a test can change the row as another writer would.</summary>
        public Action<Guid>? BeforeRenew { get; set; }

        private DateTimeOffset Tick() => clock.GetUtcNow().AddTicks(Rows.Count + Calls.Count);

        public Task<Result<IReadOnlyList<SocialAccount>>> ListAsync(Guid workspaceId, CancellationToken ct = default)
        {
            Calls.Add("list");
            return Task.FromResult(ListFailure is { } failure
                ? Result<IReadOnlyList<SocialAccount>>.Failure(failure, StoreFailureCodes.StoreUnavailable)
                : Result<IReadOnlyList<SocialAccount>>.Success(Rows.Where(r => r.WorkspaceId == workspaceId).Select(View).ToList()));
        }

        public Task<Result<SocialAccount>> ConnectAsync(Guid workspaceId, ConnectSocialAccountCommand command, CancellationToken ct = default)
        {
            Calls.Add($"connect {command.PlatformAccountId}");
            var existing = Rows.FindIndex(r => r.Platform == command.Platform && r.PlatformAccountId == command.PlatformAccountId);
            if (existing >= 0 && Rows[existing].WorkspaceId != workspaceId)
                return Task.FromResult(Result<SocialAccount>.Failure("That account is connected to another workspace. Disconnect it there first.", StoreFailureCodes.Conflict));

            var row = new SocialAccountTokens(
                existing >= 0 ? Rows[existing].Id : Guid.NewGuid(), workspaceId, command.Platform, command.PlatformAccountId, command.DisplayName, false,
                command.AccessToken, command.RefreshToken, command.AccessExpiresAt, command.RefreshExpiresAt, SocialAccountStatuses.Connected, null,
                Tick(), Tick(), command.TokenKeyVersion, command.PlatformUserId ?? (existing >= 0 ? Rows[existing].PlatformUserId : null));
            if (existing >= 0) Rows[existing] = row;
            else Rows.Add(row);
            return Task.FromResult(Result<SocialAccount>.Success(View(row)));
        }

        public Task<Result<SocialAccount>> ConnectDemoAsync(Guid workspaceId, ConnectDemoAccountCommand command, CancellationToken ct = default)
        {
            Calls.Add($"connect demo {command.Platform}");
            if (!DemoWorkspaces.Contains(workspaceId))
                return Task.FromResult(Result<SocialAccount>.Failure("Only the demo account's workspace takes demo connections.", StoreFailureCodes.Conflict));

            var row = new SocialAccountTokens(
                Guid.NewGuid(), workspaceId, command.Platform, $"demo-{Guid.NewGuid()}", command.DisplayName.Trim(), true, null, null, null, null,
                SocialAccountStatuses.Connected, null, Tick(), Tick());
            Rows.Add(row);
            return Task.FromResult(Result<SocialAccount>.Success(View(row)));
        }

        public Task<Result<DisconnectedSocialAccount>> DisconnectAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default)
        {
            Calls.Add($"disconnect {accountId}");
            if (DisconnectConflict is { } conflict)
                return Task.FromResult(Result<DisconnectedSocialAccount>.Failure(conflict, StoreFailureCodes.Conflict));
            var removed = Rows.RemoveAll(r => r.Id == accountId && r.WorkspaceId == workspaceId);
            return Task.FromResult(removed == 0
                ? Result<DisconnectedSocialAccount>.Failure("No connected account has that id.", StoreFailureCodes.NotFound)
                : Result<DisconnectedSocialAccount>.Success(new DisconnectedSocialAccount(
                    accountId, Unscheduled.GetValueOrDefault(accountId, []), UnscheduledMedia.GetValueOrDefault(accountId, []))));
        }

        public Task<Result<SocialAccountTokens>> GetTokensAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default)
        {
            Calls.Add($"tokens {accountId}");
            var row = Rows.FirstOrDefault(r => r.Id == accountId && r.WorkspaceId == workspaceId);
            return Task.FromResult(row is null
                ? Result<SocialAccountTokens>.Failure("No connected account has that id.", StoreFailureCodes.NotFound)
                : Result<SocialAccountTokens>.Success(row));
        }

        public Task<Result<SocialAccountTokens>> GetTokensForSenderAsync(Guid accountId, CancellationToken ct = default)
        {
            Calls.Add($"sender tokens {accountId}");
            var row = Rows.FirstOrDefault(r => r.Id == accountId);
            return Task.FromResult(row is null
                ? Result<SocialAccountTokens>.Failure("No connected account has that id.", StoreFailureCodes.NotFound)
                : Result<SocialAccountTokens>.Success(row));
        }

        public Task<Result<SocialAccountTokens>> RenewAsync(Guid accountId, RenewSocialAccountCommand command, CancellationToken ct = default)
        {
            Calls.Add($"renew {accountId}");
            Renewals.Add(command);
            BeforeRenew?.Invoke(accountId);
            var index = Rows.FindIndex(r => r.Id == accountId);
            if (index < 0)
                return Task.FromResult(Result<SocialAccountTokens>.Failure("No connected account has that id.", StoreFailureCodes.NotFound));
            var row = Rows[index];
            if (row.Status != SocialAccountStatuses.Connected)
                return Task.FromResult(Result<SocialAccountTokens>.Failure("The account must be connected again. Nothing was written.", StoreFailureCodes.Conflict));
            if (row.UpdatedAt != command.ReadAt)
                return Task.FromResult(Result<SocialAccountTokens>.Failure("The account's tokens changed since they were read. Nothing was written.", StoreFailureCodes.Conflict));

            var renewed = row with
            {
                AccessToken = command.AccessToken,
                AccessExpiresAt = command.AccessExpiresAt,
                RefreshToken = command.RefreshToken ?? row.RefreshToken,
                RefreshExpiresAt = command.RefreshToken is null ? row.RefreshExpiresAt : command.RefreshExpiresAt,
                TokenKeyVersion = command.TokenKeyVersion ?? row.TokenKeyVersion,
                UpdatedAt = Tick(),
            };
            Rows[index] = renewed;
            return Task.FromResult(Result<SocialAccountTokens>.Success(renewed));
        }

        public Task<Result<SocialAccount>> MarkNeedsReconnectAsync(Guid accountId, SocialAccountProblemCommand command, CancellationToken ct = default)
        {
            Calls.Add($"mark {accountId}");
            Marked.Add((accountId, command.Reason));
            var index = Rows.FindIndex(r => r.Id == accountId);
            if (index < 0)
                return Task.FromResult(Result<SocialAccount>.Failure("No connected account has that id.", StoreFailureCodes.NotFound));
            Rows[index] = Rows[index] with { Status = SocialAccountStatuses.NeedsReconnect, StatusReason = command.Reason, UpdatedAt = Tick() };
            return Task.FromResult(Result<SocialAccount>.Success(View(Rows[index])));
        }

        public Task<Result<RemovedPublishingAccounts>> RemoveByPlatformUserAsync(RemovePublishingAccountsByPlatformUserCommand command, CancellationToken ct = default)
        {
            Calls.Add($"remove-by-platform-user {command.PlatformUserId}");
            var matched = Rows.Where(r => !r.Demo && command.Platforms.Contains(r.Platform) && r.PlatformUserId == command.PlatformUserId).ToList();
            var removedPosts = matched.SelectMany(m => Unscheduled.GetValueOrDefault(m.Id, [])).ToList();
            var removedMedia = matched.SelectMany(m => UnscheduledMedia.GetValueOrDefault(m.Id, [])).Distinct().ToList();
            Rows.RemoveAll(r => matched.Contains(r));
            return Task.FromResult(Result<RemovedPublishingAccounts>.Success(new RemovedPublishingAccounts(matched.Count, removedPosts, removedMedia)));
        }

        public static SocialAccount View(SocialAccountTokens row) => new(
            row.Id, row.WorkspaceId, row.Platform, row.PlatformAccountId, row.DisplayName, row.Demo, row.RefreshToken is not null,
            row.AccessExpiresAt, row.RefreshExpiresAt, row.Status, row.StatusReason, row.ConnectedAt, row.UpdatedAt);
    }

    /// <summary>
    /// The held choices as GeekRepository keeps them: per workspace, gone once lapsed on the clock, and deleted when taken. A test can
    /// make holding fail as an unreachable store would.
    /// </summary>
    public sealed class ChoiceStore(TimeProvider clock) : IConnectChoiceStore
    {
        private const string Gone = "No choice of accounts has that id: it was made already, or it lapsed 15 minutes after the sign-in. Connect again.";

        public List<HeldConnectChoice> Rows { get; } = [];
        public List<string> Calls { get; } = [];
        public string? HoldFailure { get; set; }

        private void DeleteLapsed() => Rows.RemoveAll(r => r.ExpiresAt <= clock.GetUtcNow());

        public Task<Result<HeldConnectChoice>> HoldAsync(Guid workspaceId, HoldConnectChoiceCommand command, CancellationToken ct = default)
        {
            Calls.Add($"hold {command.Platform}");
            if (HoldFailure is { } failure)
                return Task.FromResult(Result<HeldConnectChoice>.Failure(failure, StoreFailureCodes.StoreUnavailable));
            DeleteLapsed();
            var row = new HeldConnectChoice(Guid.NewGuid(), workspaceId, command.Platform, command.SealedOffers, command.ExpiresAt, clock.GetUtcNow());
            Rows.Add(row);
            return Task.FromResult(Result<HeldConnectChoice>.Success(row));
        }

        public Task<Result<HeldConnectChoice>> GetAsync(Guid workspaceId, Guid choiceId, CancellationToken ct = default)
        {
            Calls.Add($"get {choiceId}");
            DeleteLapsed();
            var row = Rows.FirstOrDefault(r => r.Id == choiceId && r.WorkspaceId == workspaceId);
            return Task.FromResult(row is null
                ? Result<HeldConnectChoice>.Failure(Gone, StoreFailureCodes.NotFound)
                : Result<HeldConnectChoice>.Success(row));
        }

        public Task<Result<HeldConnectChoice>> TakeAsync(Guid workspaceId, Guid choiceId, CancellationToken ct = default)
        {
            Calls.Add($"take {choiceId}");
            DeleteLapsed();
            var row = Rows.FirstOrDefault(r => r.Id == choiceId && r.WorkspaceId == workspaceId);
            if (row is null) return Task.FromResult(Result<HeldConnectChoice>.Failure(Gone, StoreFailureCodes.NotFound));
            Rows.Remove(row);
            return Task.FromResult(Result<HeldConnectChoice>.Success(row));
        }
    }
}

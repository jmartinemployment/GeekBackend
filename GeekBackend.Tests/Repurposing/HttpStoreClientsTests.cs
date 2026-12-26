using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.HttpClients;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.Extensions.Logging;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// repo/workspaces, repo/media, repo/content-creator/* and repo/publishing/* over HTTP: a refusal GeekRepository names becomes that code,
/// everything else is store_unavailable (never an empty list or a quiet success), workspace-scoped calls carry the workspace header and
/// the worker's and the sender's calls do not, and no log line carries a body.
/// </summary>
public class HttpStoreClientsTests
{
    private static readonly Guid Workspace = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string PathAndQuery, string? Workspace)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery,
                request.Headers.TryGetValues(HttpStoreClient.WorkspaceHeader, out var values) ? values.Single() : null));
            return Task.FromResult(respond(request));
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }

    private sealed class CapturingLogger<T>(List<string> lines) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Add(formatter(state, exception));
    }

    private sealed record Rig(HttpWorkspaceStores Workspaces, HttpAgentRunStores Runs, HttpPublishingStores Publishing, StubHandler Handler, List<string> Log);

    private static Rig Build(Func<HttpRequestMessage, HttpResponseMessage> respond) => Build(new StubHandler(respond));

    private static Rig Build(StubHandler handler) => Build(handler, handler);

    private static Rig Build(HttpMessageHandler sending, StubHandler handler)
    {
        var lines = new List<string>();
        HttpClient Client() => new(sending, disposeHandler: false) { BaseAddress = new Uri("http://geek-repository.test/") };
        return new Rig(
            new HttpWorkspaceStores(Client(), new CapturingLogger<HttpWorkspaceStores>(lines)),
            new HttpAgentRunStores(Client(), new CapturingLogger<HttpAgentRunStores>(lines)),
            new HttpPublishingStores(Client(), new CapturingLogger<HttpPublishingStores>(lines)),
            handler,
            lines);
    }

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(value, WebJson), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Refusal(HttpStatusCode status, string code, string message) => Json(new { code, message }, status);

    private static AgentRun Run(Guid id) => new(
        id, Workspace, AgentRunMethods.Repurpose, AgentRunSourceTypes.Text, null, null, null, null, "text", null, AgentRunStatuses.Queued,
        AgentRunSteps.IngestionAgent, null, null, null, null, [], null, null, null, null,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    public static TheoryData<HttpStatusCode, string, string> NamedRefusals => new()
    {
        { HttpStatusCode.BadRequest, StoreFailureCodes.InvalidRequest, StoreFailureCodes.InvalidRequest },
        { HttpStatusCode.NotFound, StoreFailureCodes.NotFound, StoreFailureCodes.NotFound },
        { HttpStatusCode.Conflict, StoreFailureCodes.Conflict, StoreFailureCodes.Conflict },
        { HttpStatusCode.Conflict, StoreFailureCodes.LockLost, StoreFailureCodes.LockLost },
        // A code that does not go with its status is not trusted.
        { HttpStatusCode.BadRequest, StoreFailureCodes.NotFound, StoreFailureCodes.StoreUnavailable },
        { HttpStatusCode.Conflict, StoreFailureCodes.InvalidRequest, StoreFailureCodes.StoreUnavailable },
        { HttpStatusCode.InternalServerError, "unnamed", StoreFailureCodes.StoreUnavailable },
    };

    [Theory]
    [MemberData(nameof(NamedRefusals))]
    public async Task A_refusal_is_answered_with_its_code_only_when_the_status_matches(HttpStatusCode status, string sent, string expected)
    {
        var rig = Build(_ => Refusal(status, sent, "Said by GeekRepository."));

        var result = await ((IAgentRunStore)rig.Runs).GetAsync(Workspace, Guid.NewGuid());

        Assert.False(result.IsSuccess);
        Assert.Equal(expected, result.ErrorCode);
    }

    [Fact]
    public async Task A_404_with_no_refusal_is_a_missing_route_not_a_missing_row()
    {
        var rig = Build(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await ((IAgentRunStore)rig.Runs).GetAsync(Workspace, Guid.NewGuid());

        Assert.Equal(StoreFailureCodes.StoreUnavailable, result.ErrorCode);
        Assert.Contains(rig.Log, line => line.Contains("404", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_unreachable_store_is_a_failure_and_never_an_empty_list()
    {
        var rig = Build(new ThrowingHandler(), new StubHandler(_ => throw new InvalidOperationException("Not sent here.")));

        var runs = await ((IAgentRunStore)rig.Runs).ListAsync(Workspace, 50);
        var posts = await ((IPostStore)rig.Publishing).ListAsync(Workspace, null, 50);

        Assert.Equal((StoreFailureCodes.StoreUnavailable, StoreFailureCodes.StoreUnavailable), (runs.ErrorCode, posts.ErrorCode));
    }

    [Fact]
    public async Task A_body_that_does_not_parse_is_a_failure()
    {
        var rig = Build(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>", Encoding.UTF8, "text/html") });

        var result = await rig.Runs.ListRecoverableAsync();

        Assert.Equal(StoreFailureCodes.StoreUnavailable, result.ErrorCode);
    }

    [Fact]
    public async Task An_empty_list_is_a_success()
    {
        var rig = Build(_ => Json(Array.Empty<object>()));

        var result = await ((IPostStore)rig.Publishing).ListAsync(Workspace, null, 50);

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value!);
    }

    [Fact]
    public async Task A_run_reads_back_whole_with_its_method()
    {
        var id = Guid.NewGuid();
        var rig = Build(_ => Json(Run(id)));

        var result = await ((IAgentRunStore)rig.Runs).GetAsync(Workspace, id);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal((id, Workspace, AgentRunMethods.Repurpose, AgentRunSteps.IngestionAgent),
            (result.Value!.Id, result.Value.WorkspaceId, result.Value.Method, result.Value.CurrentStep));
    }

    [Fact]
    public async Task Workspace_calls_carry_the_workspace_and_worker_calls_do_not()
    {
        var runId = Guid.NewGuid();
        var rig = Build(request => request.RequestUri!.AbsolutePath.EndsWith("/claim", StringComparison.Ordinal)
            ? Json(new AgentRunClaim(AgentRunClaimOutcomes.Claimed, Run(runId), null, AgentRunStatuses.InProgress))
            : Json(Array.Empty<object>()));

        await ((ICtaStore)rig.Runs).ListAsync(Workspace, activeOnly: true, 200);
        await rig.Runs.ClaimAsync(runId, new ClaimAgentRunCommand("lock-1", 90));
        await rig.Runs.CompleteWithDraftsAsync(runId, new CompleteAgentRunCommand("lock-1", []));

        Assert.Equal(
            [
                (HttpMethod.Get, "/repo/content-creator/ctas?activeOnly=true&limit=200", (string?)Workspace.ToString()),
                (HttpMethod.Post, $"/repo/content-creator/worker/runs/{runId}/claim", (string?)null),
                (HttpMethod.Post, $"/repo/content-creator/worker/runs/{runId}/complete", (string?)null),
            ],
            rig.Handler.Requests);
    }

    [Fact]
    public async Task The_watchdog_reads_and_expires_waits_on_worker_routes_with_no_workspace()
    {
        var runId = Guid.NewGuid();
        var rig = Build(request => request.Method == HttpMethod.Get ? Json(Array.Empty<object>()) : Json(Run(runId)));

        var waits = await rig.Runs.ListVpsWaitsAsync();
        var expired = await rig.Runs.ExpireVpsWaitAsync(runId, new ExpireVpsWaitCommand(AgentRunSteps.VpsTranscription, DateTimeOffset.Parse("2026-12-01T09:00:00Z"), "Too long."));

        Assert.True(waits.IsSuccess);
        Assert.True(expired.IsSuccess);
        Assert.Equal(
            [
                (HttpMethod.Get, "/repo/content-creator/worker/vps-waits", (string?)null),
                (HttpMethod.Post, $"/repo/content-creator/worker/runs/{runId}/expire-vps-wait", (string?)null),
            ],
            rig.Handler.Requests);
    }

    [Fact]
    public async Task Drafts_are_read_edited_and_deleted_on_their_workspaces_routes()
    {
        var draft = Guid.NewGuid();
        var rig = Build(_ => Json(new { }));
        var drafts = (IAgentRunDraftStore)rig.Runs;

        await drafts.ListAsync(Workspace, 50);
        await drafts.GetAsync(Workspace, draft);
        await drafts.UpdateAsync(Workspace, draft, new UpdateDraftCommand(null, "Words.", null));
        await drafts.DeleteAsync(Workspace, draft);

        var workspace = (string?)Workspace.ToString();
        Assert.Equal(
            [
                (HttpMethod.Get, "/repo/content-creator/drafts?limit=50", workspace),
                (HttpMethod.Get, $"/repo/content-creator/drafts/{draft}", workspace),
                (HttpMethod.Patch, $"/repo/content-creator/drafts/{draft}", workspace),
                (HttpMethod.Delete, $"/repo/content-creator/drafts/{draft}", workspace),
            ],
            rig.Handler.Requests);
    }

    [Fact]
    public async Task A_projects_mark_is_read_and_kept_on_its_workspaces_routes_and_a_missing_one_keeps_its_not_found()
    {
        var project = Guid.NewGuid();
        var mark = new ProjectMark(project, Workspace, [0x52, 0x49, 0x46, 0x46], "image/webp", "A wordmark.", DateTimeOffset.UnixEpoch);
        var rig = Build(request => request.Method == HttpMethod.Get
            ? Refusal(HttpStatusCode.NotFound, StoreFailureCodes.NotFound, "This project has no mark yet.")
            : Json(mark));
        var marks = (IProjectMarkStore)rig.Runs;

        var missing = await marks.GetAsync(Workspace, project);
        var kept = await marks.SaveAsync(Workspace, project, new SaveProjectMarkCommand(mark.Image, mark.ContentType, mark.Prompt));

        Assert.Equal(StoreFailureCodes.NotFound, missing.ErrorCode);
        Assert.Equal(mark.Image, kept.Value!.Image);
        var workspace = (string?)Workspace.ToString();
        Assert.Equal(
            [
                (HttpMethod.Get, $"/repo/content-creator/project-marks/{project}", workspace),
                (HttpMethod.Put, $"/repo/content-creator/project-marks/{project}", workspace),
            ],
            rig.Handler.Requests);
    }

    [Fact]
    public async Task The_workspace_is_found_by_its_owner_and_a_files_use_is_asked_with_its_workspace()
    {
        var owner = Guid.NewGuid();
        var media = Guid.NewGuid();
        var rig = Build(request => request.RequestUri!.AbsolutePath.EndsWith("/referenced", StringComparison.Ordinal)
            ? Json(new MediaReference(media, true, true))
            : Json(new Workspace(Workspace, owner, "Geek", 1, DateTimeOffset.UtcNow, false)));

        var found = await rig.Workspaces.GetByOwnerAsync(owner);
        var referenced = await rig.Workspaces.IsMediaReferencedAsync(Workspace, media);
        await rig.Workspaces.MarkDemoAsync(Workspace);
        await rig.Workspaces.MarkDemoFilledAsync(Workspace);

        Assert.Equal((Workspace, true, true), (found.Value!.Id, referenced.Value!.Referenced, referenced.Value.Used));
        Assert.Equal(
            [
                (HttpMethod.Get, $"/repo/workspaces/by-owner/{owner}", (string?)null),
                (HttpMethod.Get, $"/repo/media/{media}/referenced", (string?)Workspace.ToString()),
                (HttpMethod.Post, $"/repo/workspaces/{Workspace}/demo", (string?)null),
                (HttpMethod.Post, $"/repo/workspaces/{Workspace}/demo-filled", (string?)null),
            ],
            rig.Handler.Requests);
    }

    [Fact]
    public async Task What_still_needs_each_staged_file_is_asked_with_its_workspace_and_read_whole()
    {
        var run = new MediaRunUse(Guid.NewGuid(), AgentRunStatuses.InProgress);
        var draft = new MediaDraftUse(Guid.NewGuid(), PostPlatforms.LinkedIn, "carousel_pdf", null, Done: false);
        var post = new MediaPostUse(Guid.NewGuid(), PostPlatforms.LinkedIn, "carousel_pdf", PostStatuses.Scheduled, new DateTimeOffset(2027, 5, 1, 9, 0, 0, TimeSpan.Zero));
        var use = new StagedMediaUse(Guid.NewGuid(), "Documents/Spring.pdf", Used: true, [run], [draft], [post], [WorkspaceLogoColours.White]);
        var rig = Build(_ => Json(new[] { use }));

        var answer = await rig.Workspaces.ListStagedUsesAsync(Workspace);

        var read = Assert.Single(answer.Value!);
        Assert.Equal((use.MediaId, "Documents/Spring.pdf", true, true), (read.MediaId, read.LibraryName, read.Used, read.Needed));
        Assert.Equal([run], read.Runs);
        Assert.Equal([draft], read.Drafts);
        Assert.Equal([post], read.Posts);
        Assert.Equal([(HttpMethod.Get, "/repo/media/staged-uses", (string?)Workspace.ToString())], rig.Handler.Requests);
    }

    [Fact]
    public async Task The_media_librarys_calls_carry_the_workspace_and_the_start_pass_reads_every_workspaces_files_without_one()
    {
        var media = Guid.NewGuid();
        var run = Guid.NewGuid();
        var file = new StagedMedia(media, Workspace, MediaFileKinds.Video, MediaOrigins.Ai, run, "Talk.mp4 (clip 1)", "video/mp4",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null, null);
        var rig = Build(request => request.RequestUri!.AbsolutePath switch
        {
            "/repo/media/library" => Json(new MediaLibrary(Workspace, "/Volumes/Seagate/library", "vol", DateTimeOffset.UtcNow)),
            "/repo/media/made" or "/repo/media/unsaved" or "/repo/media/worker/saved-on-staging" => Json(new[] { file }),
            _ => Json(file),
        });
        var libraries = (IMediaLibraryStore)rig.Workspaces;
        var staged = (IStagedMediaStore)rig.Workspaces;

        Assert.Equal("/Volumes/Seagate/library", (await libraries.GetAsync(Workspace)).Value!.Location);
        Assert.True((await libraries.SetAsync(Workspace, new SetMediaLibraryCommand("/Volumes/Seagate/library", "vol"))).IsSuccess);
        Assert.Equal(media, (await staged.GetAsync(Workspace, media)).Value!.Id);
        Assert.True((await staged.RecordUploadAsync(Workspace, new RecordUploadCommand(media, MediaFileKinds.Video, "talk.mp4", "video/mp4", null))).IsSuccess);
        Assert.Equal(run, Assert.Single((await staged.RecordMadeAsync(Workspace, new RecordMadeMediaCommand(run, [new MadeMedia(media, MediaFileKinds.Video, "Talk.mp4 (clip 1)", "video/mp4")]))).Value!).RunId);
        Assert.True((await staged.RecordDrawnAsync(Workspace, new RecordDrawnMediaCommand(media, run, MediaFileKinds.Pdf, "Shorter close.pdf", "application/pdf"))).IsSuccess);
        Assert.True((await staged.DiscardDrawnAsync(Workspace, media)).IsSuccess);
        Assert.True((await staged.MarkStoredAsync(Workspace, media)).IsSuccess);
        Assert.True((await staged.MarkSavedAsync(Workspace, media, new MarkSavedCommand("video/shorts/Talk.mp4 (clip 1)"))).IsSuccess);
        Assert.True((await staged.MarkStagingDeletedAsync(Workspace, media)).IsSuccess);
        Assert.Single((await staged.ListUnsavedAsync(Workspace)).Value!);
        Assert.Single((await staged.ListSavedOnStagingAsync()).Value!);

        var workspace = (string?)Workspace.ToString();
        Assert.Equal(
            [
                (HttpMethod.Get, "/repo/media/library", workspace),
                (HttpMethod.Put, "/repo/media/library", workspace),
                (HttpMethod.Get, $"/repo/media/{media}", workspace),
                (HttpMethod.Post, "/repo/media/uploads", workspace),
                (HttpMethod.Post, "/repo/media/made", workspace),
                (HttpMethod.Post, "/repo/media/drawn", workspace),
                (HttpMethod.Delete, $"/repo/media/drawn/{media}", workspace),
                (HttpMethod.Post, $"/repo/media/{media}/stored", workspace),
                (HttpMethod.Post, $"/repo/media/{media}/saved", workspace),
                (HttpMethod.Post, $"/repo/media/{media}/staging-deleted", workspace),
                (HttpMethod.Get, "/repo/media/unsaved", workspace),
                (HttpMethod.Get, "/repo/media/worker/saved-on-staging", (string?)null),
            ],
            rig.Handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "not_found")]
    [InlineData(HttpStatusCode.Conflict, "conflict")]
    public async Task A_media_librarys_refusal_keeps_its_code(HttpStatusCode status, string code)
    {
        var rig = Build(_ => Refusal(status, code, "Refused."));

        var saved = await ((IStagedMediaStore)rig.Workspaces).MarkSavedAsync(Workspace, Guid.NewGuid(), new MarkSavedCommand("video/talk.mp4"));
        var library = await ((IMediaLibraryStore)rig.Workspaces).GetAsync(Workspace);

        Assert.Equal((code, code), (saved.ErrorCode, library.ErrorCode));
    }

    [Fact]
    public async Task Posts_and_accounts_carry_the_workspace_and_the_senders_calls_do_not()
    {
        var post = Guid.NewGuid();
        var account = Guid.NewGuid();
        var at = DateTimeOffset.Parse("2026-12-03T15:00:00Z");
        var rig = Build(_ => Json(new { }));
        var store = rig.Publishing;

        await ((IPostStore)store).CreateAsync(Workspace, new NewPostCommand(
            Guid.NewGuid(), PostPlatforms.LinkedIn, PostTypes.AuthorityPost, null, "Words.", null, null, null, account, at));
        await ((IPostStore)store).DeleteAsync(Workspace, post);
        await ((ISocialAccountStore)store).ConnectAsync(Workspace, new ConnectSocialAccountCommand(SocialAccountPlatforms.YouTube, "UC1", "A channel", "cipher", null, null, null));
        await ((ISocialAccountStore)store).ConnectDemoAsync(Workspace, new ConnectDemoAccountCommand(SocialAccountPlatforms.Facebook, "Juniper Ledger"));
        await ((ISocialAccountStore)store).GetTokensAsync(Workspace, account);
        await ((ISocialAccountStore)store).DisconnectAsync(Workspace, account);
        await ((IPostSendingStore)store).ReadScheduledAsync(post, new ReadScheduledPostCommand(at));
        await ((IPostSendingStore)store).PrepareAsync(post, new PreparePostCommand(at, "17900000000000001"));
        await ((IPostSendingStore)store).ClaimAsync(post, new ClaimPostCommand("sender-1", at, 90));
        await ((IPostSendingStore)store).FinishAsync(post, new FinishPostCommand("sender-1", PostStatuses.Failed, null, "Refused."));
        await ((ISocialAccountStore)store).GetTokensForSenderAsync(account);
        await ((ISocialAccountStore)store).RenewAsync(account, new RenewSocialAccountCommand(at, "cipher", null, null, null));
        await ((ISocialAccountStore)store).MarkNeedsReconnectAsync(account, new SocialAccountProblemCommand("Refused."));

        var workspace = (string?)Workspace.ToString();
        Assert.Equal(
            [
                (HttpMethod.Post, "/repo/publishing/posts", workspace),
                (HttpMethod.Delete, $"/repo/publishing/posts/{post}", workspace),
                (HttpMethod.Post, "/repo/publishing/accounts", workspace),
                (HttpMethod.Post, "/repo/publishing/accounts/demo", workspace),
                (HttpMethod.Get, $"/repo/publishing/accounts/{account}/tokens", workspace),
                (HttpMethod.Delete, $"/repo/publishing/accounts/{account}", workspace),
                (HttpMethod.Post, $"/repo/publishing/sender/posts/{post}/read", (string?)null),
                (HttpMethod.Post, $"/repo/publishing/sender/posts/{post}/prepare", (string?)null),
                (HttpMethod.Post, $"/repo/publishing/sender/posts/{post}/claim", (string?)null),
                (HttpMethod.Post, $"/repo/publishing/sender/posts/{post}/finish", (string?)null),
                (HttpMethod.Get, $"/repo/publishing/sender/accounts/{account}/tokens", (string?)null),
                (HttpMethod.Post, $"/repo/publishing/sender/accounts/{account}/renew", (string?)null),
                (HttpMethod.Post, $"/repo/publishing/sender/accounts/{account}/needs-reconnect", (string?)null),
            ],
            rig.Handler.Requests);
    }

    [Fact]
    public async Task The_senders_lists_are_read_on_their_own_routes()
    {
        var rig = Build(_ => Json(Array.Empty<object>()));

        Assert.True((await ((IPostSendingStore)rig.Publishing).ListForSenderAsync()).IsSuccess);
        Assert.True((await ((IPostSendingStore)rig.Publishing).FailStaleAsync(new FailStalePostsCommand("Stopped."))).IsSuccess);
        Assert.True((await ((ISocialAccountStore)rig.Publishing).ListAsync(Workspace)).IsSuccess);
        Assert.True((await ((IPostStore)rig.Publishing).ListAsync(Workspace, PostStatuses.Failed, 50)).IsSuccess);

        Assert.Equal(
            [
                (HttpMethod.Get, "/repo/publishing/sender/posts", (string?)null),
                (HttpMethod.Post, "/repo/publishing/sender/posts/fail-stale", (string?)null),
                (HttpMethod.Get, "/repo/publishing/accounts", (string?)Workspace.ToString()),
                (HttpMethod.Get, "/repo/publishing/posts?status=failed&limit=50", (string?)Workspace.ToString()),
            ],
            rig.Handler.Requests);
    }

    [Fact]
    public async Task A_held_choice_is_held_read_and_taken_on_workspace_routes()
    {
        var choice = Guid.NewGuid();
        var at = DateTimeOffset.Parse("2026-12-03T15:15:00Z");
        var rig = Build(_ => Json(new HeldConnectChoice(choice, Workspace, SocialAccountPlatforms.Facebook, "sealed", at, at.AddMinutes(-15))));
        var store = (IConnectChoiceStore)rig.Publishing;

        var held = await store.HoldAsync(Workspace, new HoldConnectChoiceCommand(SocialAccountPlatforms.Facebook, "sealed", at));
        Assert.True((await store.GetAsync(Workspace, choice)).IsSuccess);
        Assert.True((await store.TakeAsync(Workspace, choice)).IsSuccess);

        Assert.Equal((choice, "sealed", at), (held.Value!.Id, held.Value.SealedOffers, held.Value.ExpiresAt));
        var workspace = (string?)Workspace.ToString();
        Assert.Equal(
            [
                (HttpMethod.Post, "/repo/publishing/connect-choices", workspace),
                (HttpMethod.Get, $"/repo/publishing/connect-choices/{choice}", workspace),
                (HttpMethod.Post, $"/repo/publishing/connect-choices/{choice}/take", workspace),
            ],
            rig.Handler.Requests);
    }

    [Fact]
    public async Task A_catch_up_read_asks_only_after_the_last_step_seen()
    {
        var runId = Guid.NewGuid();
        var rig = Build(_ => Json(Array.Empty<object>()));

        await ((IAgentRunStepStore)rig.Runs).ListAsync(Workspace, runId, 41, 200);

        Assert.Equal($"/repo/content-creator/agent-runs/{runId}/steps?after=41&limit=200", rig.Handler.Requests.Single().PathAndQuery);
    }

    [Fact]
    public async Task An_empty_workspace_is_refused_before_any_call()
    {
        var rig = Build(_ => Json(Array.Empty<object>()));

        var posts = await ((IPostStore)rig.Publishing).ListAsync(Guid.Empty, null, 50);
        var drafts = await ((IAgentRunDraftStore)rig.Runs).ListAsync(Guid.Empty, 50);

        Assert.Equal((StoreFailureCodes.InvalidRequest, StoreFailureCodes.InvalidRequest), (posts.ErrorCode, drafts.ErrorCode));
        Assert.Empty(rig.Handler.Requests);
    }

    [Fact]
    public async Task No_log_line_carries_a_body_or_a_query()
    {
        const string Secret = "the person's own words";
        var rig = Build(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(Secret) });

        await ((IPostStore)rig.Publishing).ListAsync(Workspace, PostStatuses.Published, 50);

        Assert.NotEmpty(rig.Log);
        Assert.DoesNotContain(rig.Log, line => line.Contains(Secret, StringComparison.Ordinal) || line.Contains("published", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_youtube_shorts_answers_go_with_its_new_post_and_come_back_on_it()
    {
        var post = Guid.NewGuid();
        var draft = Guid.NewGuid();
        var clip = Guid.NewGuid();
        var at = DateTimeOffset.Parse("2026-12-03T15:00:00Z");
        string? sent = null;
        var rig = Build(request =>
        {
            sent = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json(new Post(post, Workspace, draft, PostPlatforms.YouTube, PostTypes.ShortVideo, "A Short", "Its text.", clip, null, null,
                PostStatuses.Scheduled, at, null, null, at, at, Guid.NewGuid(), YouTubePrivacy: YouTubePrivacies.Private, YouTubeMadeForKids: false,
                YouTubeAlteredContent: true));
        });

        var scheduled = await ((IPostStore)rig.Publishing).CreateAsync(Workspace, new NewPostCommand(
            draft, PostPlatforms.YouTube, PostTypes.ShortVideo, "A Short", "Its text.", clip, null, null, Guid.NewGuid(), at,
            new YouTubeSettings(YouTubePrivacies.Private, false, true)));

        using var body = JsonDocument.Parse(sent!);
        Assert.Equal(draft, body.RootElement.GetProperty("draftId").GetGuid());
        var youTube = body.RootElement.GetProperty("youTube");
        Assert.Equal(("private", false, true), (youTube.GetProperty("privacy").GetString(), youTube.GetProperty("madeForKids").GetBoolean(), youTube.GetProperty("alteredContent").GetBoolean()));
        Assert.True(scheduled.IsSuccess, scheduled.Error);
        Assert.Equal((draft, YouTubePrivacies.Private, (bool?)false, (bool?)true),
            (scheduled.Value!.DraftId, scheduled.Value.YouTubePrivacy, scheduled.Value.YouTubeMadeForKids, scheduled.Value.YouTubeAlteredContent));
    }

    private sealed class FlakyHandler(int failuresBeforeSuccess, Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts += 1;
            if (Attempts <= failuresBeforeSuccess)
                throw new HttpRequestException("connection reset by peer");
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public async Task A_transient_network_drop_on_a_get_retries_and_succeeds()
    {
        var flaky = new FlakyHandler(2, _ => Json(new MediaLibrary(
            Workspace, "/Volumes/Seagate/library", "VOL-1", DateTimeOffset.UnixEpoch, "Logos")));
        var rig = Build(flaky, new StubHandler(_ => throw new InvalidOperationException("Not sent here.")));

        var result = await ((IMediaLibraryStore)rig.Workspaces).GetAsync(Workspace);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal("/Volumes/Seagate/library", result.Value!.Location);
        Assert.Equal(3, flaky.Attempts);
    }

    [Fact]
    public async Task A_get_that_stays_unreachable_stops_after_bounded_retries_and_reports_unavailable()
    {
        var flaky = new FlakyHandler(10, _ => Json(Array.Empty<object>()));
        var rig = Build(flaky, new StubHandler(_ => throw new InvalidOperationException("Not sent here.")));

        var result = await ((IMediaLibraryStore)rig.Workspaces).GetAsync(Workspace);

        Assert.False(result.IsSuccess);
        Assert.Equal(StoreFailureCodes.StoreUnavailable, result.ErrorCode);
        Assert.Equal("GeekRepository could not be reached.", result.Error);
        Assert.Equal(3, flaky.Attempts);
    }

    [Fact]
    public async Task A_write_is_never_retried_when_the_network_drops()
    {
        var flaky = new FlakyHandler(1, _ => Json(new MediaLibrary(
            Workspace, "/Volumes/Seagate/library", "VOL-1", DateTimeOffset.UnixEpoch, null)));
        var rig = Build(flaky, new StubHandler(_ => throw new InvalidOperationException("Not sent here.")));

        var result = await ((IMediaLibraryStore)rig.Workspaces).SetAsync(
            Workspace, new SetMediaLibraryCommand("/Volumes/Seagate/library", "VOL-1"));

        Assert.False(result.IsSuccess);
        Assert.Equal(StoreFailureCodes.StoreUnavailable, result.ErrorCode);
        Assert.Equal(1, flaky.Attempts);
    }
}

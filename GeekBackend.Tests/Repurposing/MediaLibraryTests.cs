using System.Security.Claims;
using System.Security.Cryptography;
using GeekAPI.Auth;
using GeekAPI.Controllers.ContentCreator.MultiAgent;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The Media Library's GeekAPI side (Geek-Social-v2/plans/media-library.md, 1a): the staging rule and its one pass at GeekAPI's start;
/// an upload token for every kind staging takes, each file recorded as its token is issued; the files not yet saved, with where the
/// app puts each; a file saved into the library; a delete refused until the file is there; and where the library is. Every store is in
/// memory: no test here reaches a database.
/// </summary>
public sealed class MediaLibraryTests
{
    private static readonly Guid Owner = Guid.Parse("aaaaaaaa-0000-0000-0000-0000000000d1");
    private static readonly Guid Workspace = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000d1");
    private static readonly Guid OtherWorkspace = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000d2");
    private const long Quota = 50_000_000_000;

    private static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    private static RepurposingMediaSettings Configured() => RepurposingMediaSettings.From(
        name => name switch
        {
            RepurposingMediaSettings.UrlVariable => "https://media.site.test",
            RepurposingMediaSettings.ApiKeyVariable => "media-key",
            RepurposingMediaSettings.SigningKeyVariable => Convert.ToBase64String(Key.ExportPkcs8PrivateKey()),
            _ => null,
        },
        () => [RepurposingMediaSettings.Caller]);

    private static RepurposingMediaSettings Unconfigured() => RepurposingMediaSettings.From(_ => null, () => []);

    // ----- The staging rule -----

    private sealed record Rule(MediaStagingRule Staging, StagedFiles Files, NeededFiles Needed, StagingServer Server, LoggedLines<MediaStagingRule> Log);

    private static Rule RuleOver(params Guid[] needed)
    {
        var files = new StagedFiles();
        var references = new NeededFiles(needed);
        var server = new StagingServer();
        var log = new LoggedLines<MediaStagingRule>();
        return new Rule(new MediaStagingRule(files, references, server, log), files, references, server, log);
    }

    /// <summary>A person's file, stored and saved in the library, that a run or a post has used and no longer needs.</summary>
    private static Guid UsedFile(Rule r)
    {
        var file = r.Files.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4")).Id;
        r.Needed.Used.Add(file);
        return file;
    }

    [Fact]
    public async Task A_stored_file_saved_in_the_library_that_was_used_and_nothing_needs_now_is_deleted_from_staging_and_recorded_so()
    {
        var r = RuleOver();
        var file = UsedFile(r);

        var outcome = await r.Staging.ClearIfDoneAsync(Workspace, file, CancellationToken.None);

        Assert.Equal(MediaStagingOutcome.Deleted, outcome);
        Assert.Equal([(Workspace, file)], r.Server.Deleted);
        Assert.Equal(StagedFiles.Noon, r.Files.Row(file)!.StagingDeletedAt);
        Assert.DoesNotContain(r.Log.Lines, line => line.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_file_not_yet_saved_in_the_library_is_kept_without_asking_whether_it_is_needed()
    {
        var r = RuleOver();
        var unsaved = r.Files.Put(StagedFiles.File(Workspace)).Id;
        var arriving = r.Files.Put(StagedFiles.File(Workspace, stored: false)).Id;

        Assert.Equal(MediaStagingOutcome.Kept, await r.Staging.ClearIfDoneAsync(Workspace, unsaved, CancellationToken.None));
        Assert.Equal(MediaStagingOutcome.Kept, await r.Staging.ClearIfDoneAsync(Workspace, arriving, CancellationToken.None));

        Assert.Empty(r.Needed.Asked);
        Assert.Empty(r.Server.Deleted);
        Assert.All(r.Files.Rows, row => Assert.Null(row.StagingDeletedAt));
    }

    [Fact]
    public async Task A_saved_file_a_run_or_a_post_still_needs_is_kept()
    {
        var needed = Guid.NewGuid();
        var r = RuleOver(needed);
        r.Files.Put(StagedFiles.File(Workspace, needed, savedAs: "video/talk.mp4"));

        var outcome = await r.Staging.ClearIfDoneAsync(Workspace, needed, CancellationToken.None);

        Assert.Equal(MediaStagingOutcome.Kept, outcome);
        Assert.Equal([needed], r.Needed.Asked);
        Assert.Empty(r.Server.Deleted);
        Assert.Null(r.Files.Row(needed)!.StagingDeletedAt);
    }

    [Fact]
    public async Task A_saved_file_no_run_draft_or_post_has_ever_used_is_kept_until_the_person_deletes_it()
    {
        var r = RuleOver();
        var unused = r.Files.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4")).Id;
        var ad = r.Files.Put(StagedFiles.File(Workspace, kind: MediaFileKinds.Image, savedAs: "Images/ad.png", name: "ad.png", contentType: "image/png")).Id;

        Assert.Equal(MediaStagingOutcome.Kept, await r.Staging.ClearIfDoneAsync(Workspace, unused, CancellationToken.None));
        Assert.Equal(MediaStagingOutcome.Kept, await r.Staging.ClearIfDoneAsync(Workspace, ad, CancellationToken.None));

        Assert.Equal([unused, ad], r.Needed.Asked);
        Assert.Empty(r.Server.Deleted);
        Assert.All(r.Files.Rows, row => Assert.Null(row.StagingDeletedAt));
    }

    [Fact]
    public async Task A_clip_ai_made_counts_as_used_from_the_start_so_once_saved_and_unneeded_it_is_cleared()
    {
        var r = RuleOver();
        var clip = r.Files.Put(StagedFiles.File(Workspace, origin: MediaOrigins.Ai, runId: Guid.NewGuid(), savedAs: "video/shorts/Talk.mp4 (clip 1)")).Id;

        Assert.Equal(MediaStagingOutcome.Deleted, await r.Staging.ClearIfDoneAsync(Workspace, clip, CancellationToken.None));

        Assert.Equal([(Workspace, clip)], r.Server.Deleted);
    }

    [Fact]
    public async Task A_file_already_gone_from_staging_asks_the_media_server_nothing()
    {
        var r = RuleOver();
        var gone = r.Files.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4", stagingDeleted: true)).Id;

        Assert.Equal(MediaStagingOutcome.Kept, await r.Staging.ClearIfDoneAsync(Workspace, gone, CancellationToken.None));

        Assert.Empty(r.Needed.Asked);
        Assert.Empty(r.Server.Deleted);
    }

    [Theory]
    [InlineData(StoreFailureCodes.MediaUnavailable)]
    [InlineData(StoreFailureCodes.NotConfigured)]
    public async Task A_media_server_that_does_not_delete_keeps_the_file_recorded_as_staged_and_the_failure_is_logged_as_an_error(string failure)
    {
        var r = RuleOver();
        r.Server.DeleteFailure = failure;
        var file = UsedFile(r);

        var outcome = await r.Staging.ClearIfDoneAsync(Workspace, file, CancellationToken.None);

        Assert.Equal(MediaStagingOutcome.Failed, outcome);
        Assert.Equal([(Workspace, file)], r.Server.Deleted);
        Assert.Null(r.Files.Row(file)!.StagingDeletedAt);
        Assert.DoesNotContain("staging-deleted", r.Files.Calls);
        var error = Assert.Single(r.Log.Lines, line => line.Level == LogLevel.Error);
        Assert.Contains(file.ToString(), error.Text, StringComparison.Ordinal);
        Assert.Contains(failure, error.Text, StringComparison.Ordinal);
        Assert.Contains("tried again at its next event", error.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_the_media_server_no_longer_has_is_recorded_as_deleted_and_said_as_a_warning()
    {
        var r = RuleOver();
        r.Server.DeleteFailure = StoreFailureCodes.NotFound;
        var file = UsedFile(r);

        Assert.Equal(MediaStagingOutcome.Deleted, await r.Staging.ClearIfDoneAsync(Workspace, file, CancellationToken.None));

        Assert.NotNull(r.Files.Row(file)!.StagingDeletedAt);
        Assert.Single(r.Log.Lines, line => line.Level == LogLevel.Warning);
        Assert.DoesNotContain(r.Log.Lines, line => line.Level == LogLevel.Error);
    }

    [Fact]
    public async Task A_file_with_no_record_is_kept_because_geekapi_cannot_know_it_is_in_the_library()
    {
        var r = RuleOver();
        var unknown = Guid.NewGuid();

        Assert.Equal(MediaStagingOutcome.NotRecorded, await r.Staging.ClearIfDoneAsync(Workspace, unknown, CancellationToken.None));

        Assert.Empty(r.Server.Deleted);
        Assert.Single(r.Log.Lines, line => line.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task A_rule_that_cannot_read_whether_a_file_is_needed_keeps_it_and_logs_an_error()
    {
        var r = RuleOver();
        r.Needed.Failure = StoreFailureCodes.StoreUnavailable;
        var file = r.Files.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4")).Id;

        Assert.Equal(MediaStagingOutcome.Failed, await r.Staging.ClearIfDoneAsync(Workspace, file, CancellationToken.None));

        Assert.Empty(r.Server.Deleted);
        Assert.Single(r.Log.Lines, line => line.Level == LogLevel.Error);
    }

    [Fact]
    public async Task A_record_that_cannot_be_read_keeps_the_file_and_logs_an_error()
    {
        var r = RuleOver();
        r.Files.ReadRefusal = StoreFailureCodes.StoreUnavailable;

        Assert.Equal(MediaStagingOutcome.Failed, await r.Staging.ClearIfDoneAsync(Workspace, Guid.NewGuid(), CancellationToken.None));

        Assert.Empty(r.Server.Deleted);
        Assert.Single(r.Log.Lines, line => line.Level == LogLevel.Error);
    }

    [Fact]
    public async Task A_delete_that_cannot_be_recorded_is_logged_as_an_error_and_the_next_event_records_it()
    {
        var r = RuleOver();
        var file = UsedFile(r);
        r.Files.WriteRefusal = StoreFailureCodes.StoreUnavailable;

        Assert.Equal(MediaStagingOutcome.Failed, await r.Staging.ClearIfDoneAsync(Workspace, file, CancellationToken.None));
        Assert.Single(r.Log.Lines, line => line.Level == LogLevel.Error);

        // The media server answers the next delete 404, since the file is gone; the record then says so.
        r.Files.WriteRefusal = null;
        r.Server.DeleteFailure = StoreFailureCodes.NotFound;
        Assert.Equal(MediaStagingOutcome.Deleted, await r.Staging.ClearIfDoneAsync(Workspace, file, CancellationToken.None));
        Assert.NotNull(r.Files.Row(file)!.StagingDeletedAt);
    }

    /// <summary>A reference store that throws, as a client fault would.</summary>
    private sealed class Throwing : IMediaReferenceStore
    {
        public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) =>
            throw new HttpRequestException("The connection was reset.");

        public Task<Result<IReadOnlyList<StagedMediaUse>>> ListStagedUsesAsync(Guid workspaceId, CancellationToken ct = default) =>
            throw new HttpRequestException("The connection was reset.");
    }

    [Fact]
    public async Task A_fault_inside_the_rule_never_reaches_the_event_that_ran_it()
    {
        var files = new StagedFiles();
        var file = files.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4")).Id;
        var server = new StagingServer();
        var log = new LoggedLines<MediaStagingRule>();

        var outcome = await new MediaStagingRule(files, new Throwing(), server, log).ClearIfDoneAsync(Workspace, file, CancellationToken.None);

        Assert.Equal(MediaStagingOutcome.Failed, outcome);
        Assert.Empty(server.Deleted);
        Assert.Contains("HttpRequestException", Assert.Single(log.Lines, line => line.Level == LogLevel.Error).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_finished_run_puts_its_source_and_each_clip_to_the_rule_once()
    {
        var staging = new StagingCalls();
        var source = Guid.NewGuid();
        var clips = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var run = new AgentRun(
            Guid.NewGuid(), Workspace, AgentRunMethods.Repurpose, AgentRunSourceTypes.Video, null, null, null, source, null, "Closing faster",
            AgentRunStatuses.Completed, AgentRunSteps.Done, null, null, null, null, [.. clips, clips[0]], null, null, null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

        await staging.ClearRunAsync(run, CancellationToken.None);

        Assert.Equal([(Workspace, source), (Workspace, clips[0]), (Workspace, clips[1])], staging.Asked);
    }

    // ----- The pass at GeekAPI's start -----

    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _started = new();
        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => throw new NotSupportedException();
        public void Start() => _started.Cancel();
        public void Dispose() => _started.Dispose();
    }

    private static (MediaStagingStartPass Pass, Lifetime Lifetime, LoggedLines<MediaStagingStartPass> Log) StartPass(
        StagedFiles files, IMediaStaging staging, RepurposingMediaSettings? settings = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IStagedMediaStore>(files);
        services.AddSingleton<IMediaStaging>(staging);
        var provider = services.BuildServiceProvider();
        var lifetime = new Lifetime();
        var log = new LoggedLines<MediaStagingStartPass>();
        return (new MediaStagingStartPass(lifetime, settings ?? Configured(), provider.GetRequiredService<IServiceScopeFactory>(), log), lifetime, log);
    }

    [Fact]
    public async Task Once_geekapi_has_started_every_saved_file_still_on_staging_is_put_to_the_rule_once()
    {
        var files = new StagedFiles();
        var saved = files.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4")).Id;
        var elsewhere = files.Put(StagedFiles.File(OtherWorkspace, savedAs: "Images/ad.png", kind: MediaFileKinds.Image)).Id;
        files.Put(StagedFiles.File(Workspace));
        files.Put(StagedFiles.File(Workspace, savedAs: "video/old.mp4", stagingDeleted: true));
        var staging = new StagingCalls();
        var (pass, lifetime, log) = StartPass(files, staging);
        using (pass)
        {
            await pass.StartAsync(CancellationToken.None);
            Assert.Empty(staging.Asked);

            lifetime.Start();
            await pass.ExecuteTask!;
        }

        Assert.Equal([(Workspace, saved), (OtherWorkspace, elsewhere)], staging.Asked.OrderBy(a => a.Workspace == OtherWorkspace).ToList());
        Assert.Single(files.Calls, call => call == "saved-on-staging");
        Assert.DoesNotContain(log.Lines, line => line.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task With_no_media_server_set_up_the_start_pass_reads_nothing()
    {
        var files = new StagedFiles();
        var staging = new StagingCalls();
        var (pass, lifetime, log) = StartPass(files, staging, Unconfigured());
        using (pass)
        {
            await pass.StartAsync(CancellationToken.None);
            await pass.ExecuteTask!;
            lifetime.Start();
        }

        Assert.Empty(files.Calls);
        Assert.Empty(staging.Asked);
        Assert.Contains(log.Lines, line => line.Level == LogLevel.Information && line.Text.Contains("No media server is set up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_start_pass_that_cannot_read_the_files_logs_an_error_and_ends()
    {
        var files = new StagedFiles { ListRefusal = StoreFailureCodes.StoreUnavailable };
        var staging = new StagingCalls();
        var (pass, lifetime, log) = StartPass(files, staging);
        using (pass)
        {
            await pass.StartAsync(CancellationToken.None);
            lifetime.Start();
            await pass.ExecuteTask!;
        }

        Assert.Empty(staging.Asked);
        Assert.Contains(StoreFailureCodes.StoreUnavailable, Assert.Single(log.Lines, line => line.Level == LogLevel.Error).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Geekapi_stopping_before_it_started_runs_no_start_pass()
    {
        var files = new StagedFiles();
        files.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4"));
        var staging = new StagingCalls();
        var (pass, _, _) = StartPass(files, staging);
        using (pass)
        {
            await pass.StartAsync(CancellationToken.None);
            await pass.StopAsync(CancellationToken.None);
            Assert.True(pass.ExecuteTask!.IsCompleted);
        }

        Assert.Empty(files.Calls);
        Assert.Empty(staging.Asked);
    }

    // ----- Cleared only once used -----

    /// <summary>
    /// GeekAPI's media routes and the media server's reports over one staged-file store and the real staging rule. The runs, drafts and
    /// posts that use a file are stood in for by <see cref="NeededFiles"/>, moved on as each test says.
    /// </summary>
    private sealed record RealStaging(
        MultiAgentMediaController Routes, MediaServerInternalController Reports, MediaStagingRule Rule, StagedFiles Files, NeededFiles Uses,
        StagingServer Server);

    private static RealStaging Staged()
    {
        var files = new StagedFiles();
        var uses = new NeededFiles();
        var server = new StagingServer();
        var rule = new MediaStagingRule(files, uses, server, new LoggedLines<MediaStagingRule>());
        var settings = Configured();
        var routes = new MultiAgentMediaController(new OwnWorkspace(), uses, files, rule, server, new MediaUploadTokenSigner(settings, TimeProvider.System), settings)
        {
            ControllerContext = SignedIn(),
        };
        var context = new DefaultHttpContext();
        context.Items[ApiCallerKeys.CallerItem] = RepurposingMediaSettings.Caller;
        var reports = new MediaServerInternalController(
            files, null!, new RepurposingMediaTests.Heard(), new RepurposeWorkQueue(), server, rule, NullLogger<MediaServerInternalController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
        return new RealStaging(routes, reports, rule, files, uses, server);
    }

    /// <summary>A person's upload, from its token to the media server's report that it is stored.</summary>
    private static async Task<Guid> UploadAsync(RealStaging s, string name, string type, string? libraryName = null)
    {
        var token = Assert.IsType<MultiAgentMediaController.UploadTokenView>(Assert.IsType<OkObjectResult>(
            await s.Routes.CreateUploadToken(new(name, type, 1_000, libraryName), CancellationToken.None)).Value);
        Assert.IsType<AcceptedResult>(await s.Reports.MediaEvents(
            new(MediaServerInternalController.MediaStoredEvent, Workspace, token.MediaId), CancellationToken.None));
        return token.MediaId;
    }

    /// <summary>GeekAPI's start, with its one pass of the real rule.</summary>
    private static async Task GeekApiStartsAsync(RealStaging s)
    {
        var (pass, lifetime, _) = StartPass(s.Files, s.Rule);
        using (lifetime)
        using (pass)
        {
            await pass.StartAsync(CancellationToken.None);
            lifetime.Start();
            await pass.ExecuteTask!;
        }
    }

    private static AgentRun FinishedRun(Guid source) => new(
        Guid.NewGuid(), Workspace, AgentRunMethods.Repurpose, AgentRunSourceTypes.Video, null, null, null, source, null, "Closing faster",
        AgentRunStatuses.Completed, AgentRunSteps.Done, null, null, null, null, [], null, null, null, null,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    [Fact]
    public async Task An_upload_saved_but_not_yet_used_is_kept_at_the_saved_event_and_at_the_start_and_cleared_once_its_run_has_finished()
    {
        var s = Staged();
        var talk = await UploadAsync(s, "talk.mp4", "video/mp4");

        Assert.IsType<NoContentResult>(await s.Routes.Saved(talk, new("video/talk.mp4"), CancellationToken.None));
        await GeekApiStartsAsync(s);
        Assert.Empty(s.Server.Deleted);
        Assert.Null(s.Files.Row(talk)!.StagingDeletedAt);

        // A run starts from it, and needs it while it runs.
        s.Uses.Needed.Add(talk);
        await GeekApiStartsAsync(s);
        Assert.Empty(s.Server.Deleted);

        // The run finishes: the file was used and nothing needs it now.
        s.Uses.Done(talk);
        await s.Rule.ClearRunAsync(FinishedRun(talk), CancellationToken.None);

        Assert.Equal([(Workspace, talk)], s.Server.Deleted);
        Assert.NotNull(s.Files.Row(talk)!.StagingDeletedAt);
    }

    [Fact]
    public async Task A_file_a_post_uses_is_kept_while_the_post_is_scheduled_and_cleared_once_it_is_published()
    {
        var s = Staged();
        var ad = await UploadAsync(s, "ad.png", "image/png");
        Assert.IsType<NoContentResult>(await s.Routes.Saved(ad, new("Images/ad.png"), CancellationToken.None));

        // A post is scheduled with it: needed until it is published.
        s.Uses.Needed.Add(ad);
        Assert.Equal(MediaStagingOutcome.Kept, await s.Rule.ClearIfDoneAsync(Workspace, ad, CancellationToken.None));

        // Published, as PostSendWork tells the rule.
        s.Uses.Done(ad);
        Assert.Equal(MediaStagingOutcome.Deleted, await s.Rule.ClearIfDoneAsync(Workspace, ad, CancellationToken.None));
        Assert.Equal([(Workspace, ad)], s.Server.Deleted);
    }

    [Fact]
    public async Task A_file_staged_from_the_library_is_saved_at_its_token_and_kept_until_used()
    {
        var s = Staged();
        var talk = await UploadAsync(s, "talk.mp4", "video/mp4", libraryName: "video/2026/talk.mp4");
        Assert.Equal("video/2026/talk.mp4", s.Files.Row(talk)!.LibraryName);

        await GeekApiStartsAsync(s);
        Assert.Equal(MediaStagingOutcome.Kept, await s.Rule.ClearIfDoneAsync(Workspace, talk, CancellationToken.None));
        Assert.Empty(s.Server.Deleted);

        // Its run finishes while the media server cannot be reached: kept, and the next start clears it.
        s.Uses.Done(talk);
        s.Server.DeleteFailure = StoreFailureCodes.MediaUnavailable;
        await s.Rule.ClearRunAsync(FinishedRun(talk), CancellationToken.None);
        Assert.Null(s.Files.Row(talk)!.StagingDeletedAt);

        s.Server.DeleteFailure = null;
        await GeekApiStartsAsync(s);
        Assert.Equal([(Workspace, talk), (Workspace, talk)], s.Server.Deleted);
        Assert.NotNull(s.Files.Row(talk)!.StagingDeletedAt);
    }

    [Fact]
    public async Task A_file_never_used_may_still_be_deleted_by_the_person_once_it_is_in_the_library()
    {
        var s = Staged();
        var talk = await UploadAsync(s, "talk.mp4", "video/mp4", libraryName: "video/talk.mp4");

        Assert.IsType<NoContentResult>(await s.Routes.Delete(talk, CancellationToken.None));

        Assert.Equal([(Workspace, talk)], s.Server.Deleted);
        Assert.NotNull(s.Files.Row(talk)!.StagingDeletedAt);
    }

    // ----- The media routes -----

    private sealed class OwnWorkspace : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(Result<Workspace>.Success(new Workspace(Workspace, ownerUserId, "Geek", Quota, DateTimeOffset.UtcNow, false)));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static ControllerContext SignedIn() => new()
    {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Owner.ToString())], "test")) },
    };

    private sealed record MediaRig(MultiAgentMediaController Routes, StagedFiles Files, StagingServer Server, NeededFiles Needed, StagingCalls Staging);

    private static MediaRig Media(StagedFiles? files = null, params Guid[] needed)
    {
        files ??= new StagedFiles();
        var server = new StagingServer();
        var references = new NeededFiles(needed);
        var staging = new StagingCalls();
        var settings = Configured();
        var routes = new MultiAgentMediaController(new OwnWorkspace(), references, files, staging, server, new MediaUploadTokenSigner(settings, TimeProvider.System), settings)
        {
            ControllerContext = SignedIn(),
        };
        return new MediaRig(routes, files, server, references, staging);
    }

    private static (int Status, string? Code) Refusal(IActionResult result)
    {
        var refused = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.IsNotType<OkObjectResult>(refused);
        var code = refused.Value!.GetType().GetProperty("code")!.GetValue(refused.Value) as string;
        return (refused.StatusCode ?? 200, code);
    }

    [Theory]
    [InlineData("talk.mp4", "video/mp4", MediaFileKinds.Video)]
    [InlineData("talk.mov", "video/quicktime", MediaFileKinds.Video)]
    [InlineData("talk.webm", "video/webm", MediaFileKinds.Video)]
    [InlineData("ad.png", "image/png", MediaFileKinds.Image)]
    [InlineData("ad.jpg", "image/jpeg", MediaFileKinds.Image)]
    [InlineData("photo.webp", "image/webp", MediaFileKinds.Image)]
    [InlineData("photo.avif", "image/avif", MediaFileKinds.Image)]
    [InlineData("loop.gif", "image/gif", MediaFileKinds.Image)]
    [InlineData("carousel.pdf", "application/pdf", MediaFileKinds.Pdf)]
    public async Task A_token_is_issued_for_every_kind_staging_takes_and_the_file_is_recorded_as_the_persons(string name, string type, string kind)
    {
        var rig = Media();

        var answer = await rig.Routes.CreateUploadToken(new(name, type, 1_000), CancellationToken.None);

        var view = Assert.IsType<MultiAgentMediaController.UploadTokenView>(Assert.IsType<OkObjectResult>(answer).Value);
        Assert.Equal(type, new JsonWebToken(view.Token).GetClaim(MediaUploadToken.ContentTypeClaim).Value);
        var row = Assert.Single(rig.Files.Rows);
        Assert.Equal((view.MediaId, Workspace, kind, MediaOrigins.Person, (Guid?)null), (row.Id, row.WorkspaceId, row.Kind, row.Origin, row.RunId));
        Assert.Equal((name, type), (row.Name, row.ContentType));
        Assert.Null(row.StoredAt);
        Assert.Null(row.LibraryName);
        Assert.Null(row.SavedToLibraryAt);
    }

    [Theory]
    [InlineData("video/mp4", MediaUploadToken.MaxUploadBytes)]
    [InlineData("image/png", MediaUploadToken.MaxImageBytes)]
    [InlineData("application/pdf", MediaUploadToken.MaxPdfBytes)]
    public async Task Each_kind_has_its_own_most_one_upload_may_be(string type, long most)
    {
        Assert.IsType<OkObjectResult>(await Media().Routes.CreateUploadToken(new("file", type, most), CancellationToken.None));

        var rig = Media();
        var refused = await rig.Routes.CreateUploadToken(new("file", type, most + 1), CancellationToken.None);

        Assert.Equal((StatusCodes.Status400BadRequest, StoreFailureCodes.InvalidRequest), Refusal(refused));
        Assert.Empty(rig.Files.Rows);
        Assert.Empty(rig.Server.Listed);
    }

    [Fact]
    public void The_limits_are_10_GB_for_a_video_50_MB_for_an_image_and_100_MB_for_a_PDF()
    {
        Assert.Equal(
            (10_000_000_000L, 50_000_000L, 100_000_000L),
            (MediaUploadToken.MaxBytesFor(MediaFileKinds.Video), MediaUploadToken.MaxBytesFor(MediaFileKinds.Image), MediaUploadToken.MaxBytesFor(MediaFileKinds.Pdf)));
    }

    [Fact]
    public async Task A_file_staged_from_the_library_is_recorded_as_saved_under_its_library_name_at_once()
    {
        var rig = Media();

        var answer = await rig.Routes.CreateUploadToken(new("talk.mp4", "video/mp4", 1_000, "video/2026/talk.mp4"), CancellationToken.None);

        Assert.IsType<OkObjectResult>(answer);
        var row = Assert.Single(rig.Files.Rows);
        Assert.Equal("video/2026/talk.mp4", row.LibraryName);
        Assert.NotNull(row.SavedToLibraryAt);
        Assert.Null(row.StoredAt);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/Volumes/Seagate/library/video/talk.mp4")]
    [InlineData("\\video\\talk.mp4")]
    [InlineData("C:\\library\\video\\talk.mp4")]
    [InlineData("C:video\\talk.mp4")]
    [InlineData("../talk.mp4")]
    [InlineData("video/../../talk.mp4")]
    [InlineData("video\\..\\..\\talk.mp4")]
    [InlineData("video/.../talk.mp4")]
    [InlineData("video/.. /talk.mp4")]
    [InlineData("video/talk\u0001.mp4")]
    [InlineData("video/")]
    public async Task A_library_name_that_is_not_a_file_inside_the_library_is_refused_before_anything_is_recorded(string libraryName)
    {
        var rig = Media();

        var answer = await rig.Routes.CreateUploadToken(new("talk.mp4", "video/mp4", 1_000, libraryName), CancellationToken.None);

        Assert.Equal((StatusCodes.Status400BadRequest, StoreFailureCodes.InvalidRequest), Refusal(answer));
        Assert.Empty(rig.Files.Calls);
    }

    [Fact]
    public async Task A_record_that_cannot_be_written_means_no_token_is_issued()
    {
        var rig = Media(new StagedFiles { WriteRefusal = StoreFailureCodes.StoreUnavailable });

        var answer = await rig.Routes.CreateUploadToken(new("talk.mp4", "video/mp4", 1_000), CancellationToken.None);

        Assert.Equal((StatusCodes.Status503ServiceUnavailable, StoreFailureCodes.StoreUnavailable), Refusal(answer));
        Assert.Empty(rig.Files.Rows);
    }

    [Fact]
    public async Task The_unsaved_list_is_each_stored_file_not_yet_in_the_library_with_its_folder_and_a_one_hour_fetch_address()
    {
        var files = new StagedFiles();
        var run = Guid.NewGuid();
        var clip = files.Put(StagedFiles.File(Workspace, origin: MediaOrigins.Ai, runId: run, name: "Talk.mp4 (clip 1)")).Id;
        var talk = files.Put(StagedFiles.File(Workspace, name: "talk.mov", contentType: "video/quicktime")).Id;
        var ad = files.Put(StagedFiles.File(Workspace, kind: MediaFileKinds.Image, name: "ad.png", contentType: "image/png")).Id;
        var deck = files.Put(StagedFiles.File(Workspace, kind: MediaFileKinds.Pdf, origin: MediaOrigins.Ai, runId: run, name: "carousel.pdf", contentType: "application/pdf")).Id;
        var graphic = files.Put(StagedFiles.File(Workspace, kind: MediaFileKinds.Image, origin: MediaOrigins.Ai, runId: run, name: "graphic.png", contentType: "image/png")).Id;
        var brochure = files.Put(StagedFiles.File(Workspace, kind: MediaFileKinds.Pdf, name: "brochure.pdf", contentType: "application/pdf")).Id;
        files.Put(StagedFiles.File(Workspace, stored: false));
        files.Put(StagedFiles.File(Workspace, savedAs: "video/saved.mp4"));
        files.Put(StagedFiles.File(OtherWorkspace));
        var before = DateTimeOffset.UtcNow;

        var answer = await Media(files).Routes.Unsaved(CancellationToken.None);

        var view = Assert.IsType<MultiAgentMediaController.UnsavedView>(Assert.IsType<OkObjectResult>(answer).Value);
        var byId = view.Media.ToDictionary(m => m.MediaId);
        Assert.Equal(new[] { clip, talk, ad, deck, graphic, brochure }.Order(), byId.Keys.Order());
        Assert.Equal((MediaFileKinds.Video, MediaOrigins.Ai, "video/shorts", "Talk.mp4 (clip 1)", "video/mp4"),
            (byId[clip].Kind, byId[clip].Origin, byId[clip].Folder, byId[clip].Name, byId[clip].ContentType));
        Assert.Equal((MediaOrigins.Person, "video", "video/quicktime"), (byId[talk].Origin, byId[talk].Folder, byId[talk].ContentType));
        Assert.Equal((MediaFileKinds.Image, "Images"), (byId[ad].Kind, byId[ad].Folder));
        Assert.Equal((MediaFileKinds.Pdf, "Documents/Carousels"), (byId[deck].Kind, byId[deck].Folder));
        Assert.Equal((MediaFileKinds.Image, "Images/Post graphics"), (byId[graphic].Kind, byId[graphic].Folder));
        Assert.Equal((MediaFileKinds.Pdf, "Documents"), (byId[brochure].Kind, byId[brochure].Folder));
        Assert.All(view.Media, m =>
        {
            Assert.StartsWith("https://media.site.test/m/", m.FetchUrl, StringComparison.Ordinal);
            Assert.InRange(m.FetchExpiresAt, before.AddMinutes(59), DateTimeOffset.UtcNow.AddMinutes(61));
            var token = new JsonWebToken(new Uri(m.FetchUrl).AbsolutePath["/m/".Length..]);
            Assert.Equal(m.MediaId.ToString("D"), token.GetClaim(MediaUploadToken.MediaClaim).Value);
            Assert.Equal(Workspace.ToString("D"), token.GetClaim(MediaUploadToken.WorkspaceClaim).Value);
        });
    }

    [Fact]
    public async Task An_unsaved_list_the_store_cannot_read_is_its_failure_never_an_empty_list()
    {
        var answer = await Media(new StagedFiles { ListRefusal = StoreFailureCodes.StoreUnavailable }).Routes.Unsaved(CancellationToken.None);

        Assert.Equal((StatusCodes.Status503ServiceUnavailable, StoreFailureCodes.StoreUnavailable), Refusal(answer));
    }

    [Fact]
    public async Task The_staged_list_says_what_still_needs_each_file_of_the_signed_in_workspace()
    {
        var rig = Media();
        var post = new MediaPostUse(Guid.NewGuid(), PostPlatforms.LinkedIn, "carousel_pdf", PostStatuses.Scheduled, new DateTimeOffset(2027, 5, 1, 9, 0, 0, TimeSpan.Zero));
        var deck = new StagedMediaUse(Guid.NewGuid(), "Documents/Spring.pdf", Used: true, [], [], [post], []);
        var talk = new StagedMediaUse(Guid.NewGuid(), LibraryName: null, Used: false, [], [], [], []);
        rig.Needed.Staged.AddRange([deck, talk]);

        var answer = await rig.Routes.Staged(CancellationToken.None);

        var view = Assert.IsType<MultiAgentMediaController.StagedView>(Assert.IsType<OkObjectResult>(answer).Value);
        Assert.Equal([deck, talk], view.Media);
        Assert.Equal([Workspace], rig.Needed.StagedAskedFor);
    }

    [Fact]
    public async Task A_staged_list_the_store_cannot_read_is_its_failure_never_an_empty_list()
    {
        var rig = Media();
        rig.Needed.Failure = StoreFailureCodes.StoreUnavailable;

        var answer = await rig.Routes.Staged(CancellationToken.None);

        Assert.Equal((StatusCodes.Status503ServiceUnavailable, StoreFailureCodes.StoreUnavailable), Refusal(answer));
    }

    [Fact]
    public async Task A_saved_file_is_recorded_under_its_library_name_and_then_put_to_the_staging_rule()
    {
        var rig = Media();
        var file = rig.Files.Put(StagedFiles.File(Workspace)).Id;

        var answer = await rig.Routes.Saved(file, new("video/talk.mp4"), CancellationToken.None);

        Assert.IsType<NoContentResult>(answer);
        Assert.Equal("video/talk.mp4", rig.Files.Row(file)!.LibraryName);
        Assert.NotNull(rig.Files.Row(file)!.SavedToLibraryAt);
        Assert.Equal([(Workspace, file)], rig.Staging.Asked);
    }

    [Fact]
    public async Task The_same_name_again_is_204_and_another_name_is_409()
    {
        var rig = Media();
        var file = rig.Files.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4")).Id;

        Assert.IsType<NoContentResult>(await rig.Routes.Saved(file, new("video/talk.mp4"), CancellationToken.None));
        var other = await rig.Routes.Saved(file, new("video/other.mp4"), CancellationToken.None);

        Assert.Equal((StatusCodes.Status409Conflict, StoreFailureCodes.Conflict), Refusal(other));
        Assert.Equal("video/talk.mp4", rig.Files.Row(file)!.LibraryName);
        Assert.Equal([(Workspace, file)], rig.Staging.Asked);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/video/talk.mp4")]
    [InlineData("\\video\\talk.mp4")]
    [InlineData("D:\\video\\talk.mp4")]
    [InlineData("video/../../outside.mp4")]
    [InlineData("..")]
    [InlineData("video/talk\n.mp4")]
    [InlineData("video\\")]
    public async Task A_saved_name_that_is_not_a_file_inside_the_library_is_400_and_nothing_is_recorded(string? libraryName)
    {
        var rig = Media();
        var file = rig.Files.Put(StagedFiles.File(Workspace)).Id;

        var answer = await rig.Routes.Saved(file, new(libraryName), CancellationToken.None);

        Assert.Equal((StatusCodes.Status400BadRequest, StoreFailureCodes.InvalidRequest), Refusal(answer));
        Assert.Null(rig.Files.Row(file)!.LibraryName);
        Assert.Empty(rig.Staging.Asked);
    }

    [Fact]
    public async Task A_saved_name_longer_than_1024_characters_is_400_and_one_of_1024_is_taken()
    {
        var rig = Media();
        var file = rig.Files.Put(StagedFiles.File(Workspace)).Id;
        var longest = "video/" + new string('a', MediaLibraryLimits.MaxLibraryNameCharacters - "video/".Length);

        Assert.Equal(StatusCodes.Status400BadRequest, Refusal(await rig.Routes.Saved(file, new(longest + "a"), CancellationToken.None)).Status);
        Assert.IsType<NoContentResult>(await rig.Routes.Saved(file, new(longest), CancellationToken.None));
    }

    [Fact]
    public async Task A_saved_report_for_a_file_with_no_record_is_404_and_asks_the_rule_nothing()
    {
        var rig = Media();

        var answer = await rig.Routes.Saved(Guid.NewGuid(), new("video/talk.mp4"), CancellationToken.None);

        Assert.Equal((StatusCodes.Status404NotFound, StoreFailureCodes.NotFound), Refusal(answer));
        Assert.Empty(rig.Staging.Asked);
    }

    [Fact]
    public async Task A_rule_that_fails_never_changes_the_saved_answer()
    {
        var rig = Media();
        rig.Staging.Answer = MediaStagingOutcome.Failed;
        var file = rig.Files.Put(StagedFiles.File(Workspace)).Id;

        Assert.IsType<NoContentResult>(await rig.Routes.Saved(file, new("video/talk.mp4"), CancellationToken.None));
    }

    [Fact]
    public async Task A_delete_is_refused_while_the_file_is_not_in_the_library()
    {
        var rig = Media();
        var unsaved = rig.Files.Put(StagedFiles.File(Workspace)).Id;
        var arriving = rig.Files.Put(StagedFiles.File(Workspace, stored: false, savedAs: "video/arriving.mp4")).Id;

        Assert.Equal((StatusCodes.Status409Conflict, StoreFailureCodes.Conflict), Refusal(await rig.Routes.Delete(unsaved, CancellationToken.None)));
        Assert.Equal((StatusCodes.Status409Conflict, StoreFailureCodes.Conflict), Refusal(await rig.Routes.Delete(arriving, CancellationToken.None)));

        Assert.Empty(rig.Needed.Asked);
        Assert.Empty(rig.Server.Deleted);
        Assert.All(rig.Files.Rows, row => Assert.Null(row.StagingDeletedAt));
    }

    [Fact]
    public async Task A_delete_of_a_file_with_no_record_or_already_gone_from_staging_is_404()
    {
        var rig = Media();
        var gone = rig.Files.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4", stagingDeleted: true)).Id;
        var elsewhere = rig.Files.Put(StagedFiles.File(OtherWorkspace, savedAs: "video/talk.mp4")).Id;

        foreach (var media in new[] { Guid.NewGuid(), gone, elsewhere })
            Assert.Equal((StatusCodes.Status404NotFound, StoreFailureCodes.NotFound), Refusal(await rig.Routes.Delete(media, CancellationToken.None)));

        Assert.Empty(rig.Server.Deleted);
    }

    [Fact]
    public async Task A_delete_the_media_server_refuses_leaves_the_file_recorded_as_staged()
    {
        var rig = Media();
        rig.Server.DeleteFailure = StoreFailureCodes.MediaUnavailable;
        var file = rig.Files.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4")).Id;

        var answer = await rig.Routes.Delete(file, CancellationToken.None);

        Assert.Equal((StatusCodes.Status503ServiceUnavailable, StoreFailureCodes.MediaUnavailable), Refusal(answer));
        Assert.Null(rig.Files.Row(file)!.StagingDeletedAt);
    }

    [Fact]
    public async Task A_delete_of_a_file_the_media_server_no_longer_has_is_recorded_and_answered_204()
    {
        var rig = Media();
        rig.Server.DeleteFailure = StoreFailureCodes.NotFound;
        var file = rig.Files.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4")).Id;

        Assert.IsType<NoContentResult>(await rig.Routes.Delete(file, CancellationToken.None));
        Assert.NotNull(rig.Files.Row(file)!.StagingDeletedAt);
    }

    // ----- Where the library is -----

    private static (WorkspaceController Routes, Libraries Libraries) Library()
    {
        var libraries = new Libraries();
        return (new WorkspaceController(new OwnWorkspace(), new NoOperatorWorkspaces(), libraries, new NoDemoData()) { ControllerContext = SignedIn() }, libraries);
    }

    /// <summary>The library's routes never fill a demo's workspace.</summary>
    private sealed class NoDemoData : GeekAPI.Services.Workspaces.IDemoData
    {
        public Task<Result<Workspace>> FillAsync(Workspace workspace, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_workspace_with_no_library_set_is_404_not_found()
    {
        var (routes, _) = Library();

        Assert.Equal((StatusCodes.Status404NotFound, StoreFailureCodes.NotFound), Refusal(await routes.Library(CancellationToken.None)));
    }

    [Fact]
    public async Task A_library_set_is_answered_and_read_back_and_a_second_set_replaces_it()
    {
        var (routes, _) = Library();

        var set = Assert.IsType<WorkspaceController.MediaLibraryView>(Assert.IsType<OkObjectResult>(
            await routes.SetLibrary(new("/Volumes/Seagate/library", "6C1E4F2A-0B6D-4D8E-9F1A-2B3C4D5E6F70"), CancellationToken.None)).Value);
        Assert.Equal(("/Volumes/Seagate/library", "6C1E4F2A-0B6D-4D8E-9F1A-2B3C4D5E6F70"), (set.Location, set.VolumeId));

        var read = Assert.IsType<WorkspaceController.MediaLibraryView>(Assert.IsType<OkObjectResult>(await routes.Library(CancellationToken.None)).Value);
        Assert.Equal(set, read);

        await routes.SetLibrary(new("D:\\library", "1234-ABCD"), CancellationToken.None);
        var replaced = Assert.IsType<WorkspaceController.MediaLibraryView>(Assert.IsType<OkObjectResult>(await routes.Library(CancellationToken.None)).Value);
        Assert.Equal(("D:\\library", "1234-ABCD"), (replaced.Location, replaced.VolumeId));
        Assert.True(replaced.SetAt > set.SetAt);
    }

    [Fact]
    public async Task The_logos_folder_is_chosen_inside_the_library_kept_with_it_and_stays_when_the_library_is_set_again()
    {
        var (routes, _) = Library();
        Assert.Equal((StatusCodes.Status404NotFound, StoreFailureCodes.NotFound), Refusal(await routes.SetLogosFolder(new("Images/Logos"), CancellationToken.None)));

        await routes.SetLibrary(new("/Volumes/Seagate/library", "6C1E4F2A-0B6D-4D8E-9F1A-2B3C4D5E6F70"), CancellationToken.None);
        var chosen = Assert.IsType<WorkspaceController.MediaLibraryView>(Assert.IsType<OkObjectResult>(
            await routes.SetLogosFolder(new("Images/Logos"), CancellationToken.None)).Value);
        Assert.Equal("Images/Logos", chosen.LogosFolder);

        await routes.SetLibrary(new("/Volumes/Seagate/library", "6C1E4F2A-0B6D-4D8E-9F1A-2B3C4D5E6F70"), CancellationToken.None);
        var read = Assert.IsType<WorkspaceController.MediaLibraryView>(Assert.IsType<OkObjectResult>(await routes.Library(CancellationToken.None)).Value);
        Assert.Equal("Images/Logos", read.LogosFolder);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/Images/Logos")]
    [InlineData("Images/../..")]
    [InlineData("Images/.hidden")]
    [InlineData("Post-History/Logos")]
    [InlineData("Brand")]
    [InlineData("Images//Logos")]
    [InlineData("Images\\Logos")]
    public async Task A_logos_folder_outside_the_folders_the_app_reads_or_that_is_not_a_plain_path_is_refused(string? folder)
    {
        var (routes, _) = Library();
        await routes.SetLibrary(new("/Volumes/Seagate/library", "6C1E4F2A-0B6D-4D8E-9F1A-2B3C4D5E6F70"), CancellationToken.None);

        Assert.Equal((StatusCodes.Status400BadRequest, StoreFailureCodes.InvalidRequest), Refusal(await routes.SetLogosFolder(new(folder), CancellationToken.None)));
        Assert.Null(MediaLibraryLimits.FolderProblem("Images/Logos"));
        Assert.Null(MediaLibraryLimits.FolderProblem("Logos"));
    }

    public static TheoryData<string?, string?> RefusedLocations() => new()
    {
        { null, "vol" },
        { "", "vol" },
        { "   ", "vol" },
        { new string('a', MediaLibraryLimits.MaxLocationCharacters + 1), "vol" },
        { "/Volumes/Seagate\u0000/library", "vol" },
        { "/Volumes/Seagate/library", null },
        { "/Volumes/Seagate/library", "" },
        { "/Volumes/Seagate/library", new string('v', MediaLibraryLimits.MaxVolumeIdCharacters + 1) },
        { "/Volumes/Seagate/library", "vol\u0007" },
    };

    [Theory]
    [MemberData(nameof(RefusedLocations))]
    public async Task A_location_or_drive_out_of_bounds_is_400_and_nothing_is_stored(string? location, string? volumeId)
    {
        var (routes, libraries) = Library();

        var answer = await routes.SetLibrary(new(location, volumeId), CancellationToken.None);

        Assert.Equal((StatusCodes.Status400BadRequest, StoreFailureCodes.InvalidRequest), Refusal(answer));
        Assert.Equal(0, libraries.Sets);
    }

    [Fact]
    public async Task A_location_of_the_longest_lengths_is_stored_and_a_missing_body_is_400()
    {
        var (routes, libraries) = Library();

        Assert.IsType<OkObjectResult>(await routes.SetLibrary(
            new(new string('a', MediaLibraryLimits.MaxLocationCharacters), new string('v', MediaLibraryLimits.MaxVolumeIdCharacters)), CancellationToken.None));
        Assert.Equal(StatusCodes.Status400BadRequest, Refusal(await routes.SetLibrary(null, CancellationToken.None)).Status);
        Assert.Equal(1, libraries.Sets);
    }

    [Fact]
    public async Task A_library_the_store_cannot_read_is_its_failure()
    {
        var (routes, libraries) = Library();
        libraries.Refusal = StoreFailureCodes.StoreUnavailable;

        Assert.Equal((StatusCodes.Status503ServiceUnavailable, StoreFailureCodes.StoreUnavailable), Refusal(await routes.Library(CancellationToken.None)));
    }
}

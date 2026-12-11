using System.Security.Claims;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.GeekCrawler.Hubs;
using GeekAPI.HttpClients;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Workspaces;
using GeekApplication.Models.GeekCrawler;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.GeekCrawler;

public sealed class CrawlRunDiffTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ComputeBlockHash_is_deterministic_across_all_8_typed_block_kinds_and_collapses_whitespace()
    {
        var b1 = new TypedCrawlBlock("paragraph", "  Hello   small   business\nworld! ");
        var b2 = new TypedCrawlBlock("paragraph", "Hello small business world!");
        Assert.Equal(CrawlRunDiffEngine.ComputeBlockHash(b1), CrawlRunDiffEngine.ComputeBlockHash(b2));

        // Same text under different kind produces a distinct hash.
        var h1 = new TypedCrawlBlock("heading", "Hello small business world!", Level: 2);
        Assert.NotEqual(CrawlRunDiffEngine.ComputeBlockHash(b1), CrawlRunDiffEngine.ComputeBlockHash(h1));

        // Row blocks hash normalized cells.
        var r1 = new TypedCrawlBlock("row", null, Cells: ["  Plan ", " $99/mo "]);
        var r2 = new TypedCrawlBlock("row", null, Cells: ["Plan", "$99/mo"]);
        var r3 = new TypedCrawlBlock("row", null, Cells: ["Plan", "$129/mo"]);
        Assert.Equal(CrawlRunDiffEngine.ComputeBlockHash(r1), CrawlRunDiffEngine.ComputeBlockHash(r2));
        Assert.NotEqual(CrawlRunDiffEngine.ComputeBlockHash(r1), CrawlRunDiffEngine.ComputeBlockHash(r3));

        // All 8 known typed block kinds are recognized.
        foreach (var kind in new[] { "heading", "paragraph", "listItem", "quote", "code", "row", "term", "definition" })
            Assert.Contains(kind, CrawlRunDiffEngine.KnownBlockKinds);
    }

    [Fact]
    public void Compute_detects_added_removed_urls_changed_blocks_headings_and_unchanged_pages()
    {
        var prevRunId = Guid.NewGuid();
        var currRunId = Guid.NewGuid();
        var homePageId = Guid.NewGuid();
        var pricingPageId = Guid.NewGuid();
        var newBlogPageId = Guid.NewGuid();

        var previousPages = new List<CrawlPageBlocksSnapshot>
        {
            new(Guid.NewGuid(), "https://geekatyourspot.com/", "https://geekatyourspot.com/", [
                new TypedCrawlBlock("heading", "Managed IT Support", Level: 1),
                new TypedCrawlBlock("paragraph", "Fast local IT support for small businesses."),
            ]),
            new(Guid.NewGuid(), "https://geekatyourspot.com/pricing", null, [
                new TypedCrawlBlock("heading", "2025 Pricing", Level: 1),
                new TypedCrawlBlock("row", null, Cells: ["Starter", "$99/mo"]),
            ]),
            new(Guid.NewGuid(), "https://geekatyourspot.com/retired", null, [
                new TypedCrawlBlock("paragraph", "Legacy page."),
            ]),
        };

        var currentPages = new List<CrawlPageBlocksSnapshot>
        {
            // Identical content (even with trailing slash / whitespace variance) -> unchanged
            new(homePageId, "https://geekatyourspot.com/", "https://geekatyourspot.com", [
                new TypedCrawlBlock("heading", "Managed   IT Support", Level: 1),
                new TypedCrawlBlock("paragraph", "Fast local IT support for small businesses."),
            ]),
            // Changed heading and table row -> changed
            new(pricingPageId, "https://geekatyourspot.com/pricing/", null, [
                new TypedCrawlBlock("heading", "2026 Pricing", Level: 1),
                new TypedCrawlBlock("row", null, Cells: ["Starter", "$129/mo"]),
            ]),
            // Added URL
            new(newBlogPageId, "https://geekatyourspot.com/blog/security", null, [
                new TypedCrawlBlock("heading", "Security Checklist", Level: 1),
            ]),
        };

        var diff = CrawlRunDiffEngine.Compute(
            prevRunId, currRunId, "owner-1", CrawlTypes.Partner, "seedkey-1", "https://geekatyourspot.com",
            previousPages, currentPages, Now);

        Assert.True(diff.HasMaterialChanges);
        Assert.Equal(prevRunId, diff.PreviousRunId);
        Assert.Equal(currRunId, diff.CurrentRunId);
        Assert.Equal(1, diff.UnchangedPageCount);
        Assert.Equal(["https://geekatyourspot.com/blog/security"], diff.AddedUrls);
        Assert.Equal(["https://geekatyourspot.com/retired"], diff.RemovedUrls);

        var changed = Assert.Single(diff.ChangedPages);
        Assert.Equal("https://geekatyourspot.com/pricing", changed.Url);
        Assert.Equal(pricingPageId, changed.PageId);
        Assert.Equal(2, changed.AddedBlockHashes.Count);
        Assert.Equal(2, changed.RemovedBlockHashes.Count);
        Assert.Contains("2025 Pricing", changed.ChangedHeadings);
        Assert.Contains("2026 Pricing", changed.ChangedHeadings);

        // Identical runs produce HasMaterialChanges = false.
        var noChange = CrawlRunDiffEngine.Compute(
            prevRunId, currRunId, "owner-1", CrawlTypes.Partner, "seedkey-1", "https://geekatyourspot.com",
            previousPages, previousPages, Now);
        Assert.False(noChange.HasMaterialChanges);
        Assert.Equal(3, noChange.UnchangedPageCount);
        Assert.Empty(noChange.AddedUrls);
        Assert.Empty(noChange.RemovedUrls);
        Assert.Empty(noChange.ChangedPages);
    }

    [Fact]
    public void ParseJsonBlocks_and_Mongo_diff_collection_read_typed_blocks_without_markdown_or_postgres()
    {
        using var doc = JsonDocument.Parse("""
            [
              {"kind": "heading", "level": 2, "text": "Services"},
              {"kind": "row", "header": false, "cells": ["Tier", "Price"]}
            ]
            """);

        var blocks = BrandStylometricProfiler.ParseJsonBlocks(doc.RootElement);
        Assert.Equal(2, blocks.Count);
        Assert.Equal("heading", blocks[0].Kind);
        Assert.Equal(2, blocks[0].Level);
        Assert.Equal("Services", blocks[0].Text);
        Assert.Equal("row", blocks[1].Kind);
        Assert.Equal(["Tier", "Price"], blocks[1].Cells);

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GeekAPI", "GeekAPI.csproj")))
            dir = dir.Parent;
        var mongoSource = File.ReadAllText(Path.Combine(dir!.FullName, "GeekRepository", "Services", "MongoGeekCrawlerService.cs"));
        Assert.Contains("\"crawl_run_diffs\"", mongoSource, StringComparison.Ordinal);
        Assert.Contains("ix_crawl_run_diffs_owner_type_computed", mongoSource, StringComparison.Ordinal);
        Assert.Contains("ix_crawl_run_diffs_current_run_unique", mongoSource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProgressNotifier_pushes_CrawlDiffComputed_and_WakeCrawlSchedule_on_expected_hub_targets()
    {
        var hubContext = new RecordingHubContext();
        var notifier = new GeekCrawlerProgressNotifier(hubContext);

        var diff = new CrawlRunDiff(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "user-123", CrawlTypes.Partner, "k1",
            "https://geekatyourspot.com", ["https://geekatyourspot.com/new"], [], [], 4, true, Now);
        await notifier.PushDiffComputedAsync(diff);

        Assert.Contains(hubContext.Sent, s =>
            s.Target == $"group:{GeekCrawlerRealtimeHub.RunGroup(diff.CurrentRunId)}" && s.Method == "CrawlDiffComputed");
        Assert.Contains(hubContext.Sent, s =>
            s.Target == "user:user-123" && s.Method == "CrawlDiffComputed");

        var wake = new WakeCrawlScheduleEvent(Guid.NewGuid(), "user-123", CrawlTypes.Partner, "https://geekatyourspot.com", 250, Now);
        await notifier.PushScheduleWakeAsync(wake);

        Assert.Contains(hubContext.Sent, s =>
            s.Target == $"group:{GeekCrawlerRealtimeHub.ScheduleWakeGroup}" && s.Method == "WakeCrawlSchedule");
    }

    [Fact]
    public async Task JoinScheduleWake_allows_crawler_service_and_refuses_regular_user_tokens()
    {
        var groups = new RecordingGroupManager();
        var repo = new HttpGeekCrawlerRepository(new HttpClient { BaseAddress = new Uri("http://localhost:9/") }, NullLogger<HttpGeekCrawlerRepository>.Instance);
        var hub = new GeekCrawlerRealtimeHub(repo, NullLogger<GeekCrawlerRealtimeHub>.Instance)
        {
            Groups = groups,
        };

        // Regular JWT user without crawler_service claim -> HubException("Forbidden")
        hub.Context = new FakeHubCallerContext("conn-user", new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString("D"))], "Bearer")));
        await Assert.ThrowsAsync<HubException>(() => hub.JoinScheduleWake());
        Assert.Empty(groups.Added);

        // Authenticated external Geek-Crawler-v2 service key -> joins ScheduleWakeGroup
        hub.Context = new FakeHubCallerContext("conn-crawler", new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(CrawlerApiKeyAuthHandler.CallerClaimType, CrawlerApiKeyAuthHandler.CrawlerServiceCaller)],
            CrawlerApiKeyAuthHandler.SchemeName)));
        await hub.JoinScheduleWake();
        Assert.Contains(("conn-crawler", GeekCrawlerRealtimeHub.ScheduleWakeGroup), groups.Added);
    }

    // ----- Minimal SignalR test fakes -----

    private sealed class RecordingHubContext : IHubContext<GeekCrawlerRealtimeHub>
    {
        public List<(string Target, string Method, object?[] Args)> Sent { get; } = [];
        public IHubClients Clients => new RecordingHubClients(Sent);
        public IGroupManager Groups => new RecordingGroupManager();
    }

    private sealed class RecordingHubClients(List<(string Target, string Method, object?[] Args)> sent) : IHubClients
    {
        public IClientProxy All => new RecordingProxy("all", sent);
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new RecordingProxy("all-except", sent);
        public IClientProxy Client(string connectionId) => new RecordingProxy($"client:{connectionId}", sent);
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => new RecordingProxy("clients", sent);
        public IClientProxy Group(string groupName) => new RecordingProxy($"group:{groupName}", sent);
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new RecordingProxy($"group:{groupName}", sent);
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => new RecordingProxy("groups", sent);
        public IClientProxy User(string userId) => new RecordingProxy($"user:{userId}", sent);
        public IClientProxy Users(IReadOnlyList<string> userIds) => new RecordingProxy("users", sent);
    }

    private sealed class RecordingProxy(string target, List<(string Target, string Method, object?[] Args)> sent) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            sent.Add((target, method, args));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingGroupManager : IGroupManager
    {
        public List<(string ConnectionId, string GroupName)> Added { get; } = [];
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Added.Add((connectionId, groupName));
            return Task.CompletedTask;
        }
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeHubCallerContext(string connectionId, ClaimsPrincipal user) : HubCallerContext
    {
        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => user.FindFirst("sub")?.Value;
        public override ClaimsPrincipal? User => user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features => new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }
}

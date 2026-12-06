namespace GeekBackend.Tests.Scheduling;

/// <summary>
/// GeekBackend/AGENTS.md, "Realtime progress (no polling)", and plans/remove-polling.md step 2: no timer in GeekAPI, GeekRepository,
/// GeekApplication or GeekMcpGateway ticks on a clock to check a status. A timer in a file that is not on the approved list fails here.
/// The list is exact in both directions: a listed file that no longer holds a timer fails too, so the list can only shrink. Each entry
/// names the plan step that removes its timer.
/// </summary>
public sealed class NoTimerTicksSourceTests
{
    private static readonly string Root = FindRoot();

    private static readonly string[] BannedTimers =
    [
        "PeriodicTimer",
        "System.Threading.Timer",
        "new Timer(",
        "System.Timers.Timer",
    ];

    /// <summary>
    /// The files that still hold a timer, each with the plan step that removes it. Empty means no timer ticks anywhere in the scanned code.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ApprovedTimers = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Path.Combine("GeekAPI", "Services", "GeekCrawler", "GeekCrawlerScheduleHostedService.cs")] = "step 3: one timer per schedule",
        [Path.Combine("GeekAPI", "Services", "GeekCrawler", "GeekCrawlerStallRecoveryHostedService.cs")] = "step 5: a deadline per run",
        [Path.Combine("GeekAPI", "Services", "Voice", "Billing", "OverageBillingHostedService.cs")] = "step 4: one timer per cycle end",
        [Path.Combine("GeekAPI", "Services", "Visitors", "VisitorDailyReportHostedService.cs")] = "step 4: one timer per report day",
    };

    private static readonly string[] ScannedProjects = ["GeekAPI", "GeekRepository", "GeekApplication", "GeekMcpGateway"];

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GeekAPI", "GeekAPI.csproj")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName
            ?? throw new InvalidOperationException("GeekAPI/GeekAPI.csproj was not found above the test output directory.");
    }

    /// <summary>The production C# files in the scanned projects, by path relative to the solution root.</summary>
    private static IReadOnlyList<(string Path, string Text)> ProductionSources()
    {
        var files = ScannedProjects
            .Where(project => Directory.Exists(Path.Combine(Root, project)))
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(Root, project), "*.cs", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(files);
        return files.Select(path => (Path.GetRelativePath(Root, path), File.ReadAllText(path))).ToList();
    }

    private static IReadOnlyList<string> FilesHoldingATimer() =>
        ProductionSources()
            .Where(source => BannedTimers.Any(banned => source.Text.Contains(banned, StringComparison.Ordinal)))
            .Select(source => source.Path)
            .ToList();

    [Fact]
    public void A_timer_outside_the_approved_list_is_refused()
    {
        var unapproved = FilesHoldingATimer().Where(path => !ApprovedTimers.ContainsKey(path)).ToList();

        Assert.Empty(unapproved);
    }

    [Fact]
    public void The_approved_list_is_exactly_the_files_that_still_hold_a_timer()
    {
        var holding = FilesHoldingATimer();
        var stale = ApprovedTimers.Keys.Where(path => !holding.Contains(path)).ToList();

        Assert.Empty(stale);
        Assert.Equal(ApprovedTimers.Keys.Order(StringComparer.Ordinal), holding.Order(StringComparer.Ordinal));
    }
}

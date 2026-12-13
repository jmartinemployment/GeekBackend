namespace GeekBackend.Tests.Scheduling;

/// <summary>
/// GeekBackend/AGENTS.md, "Realtime progress (no polling)": the scheduler, Publishing and the multi-agent run keep no ticker, renew
/// nothing, and retry nothing on a timer. The only delays are the scheduler's and the run worker's one wait past the deploy overlap at
/// start.
/// </summary>
public sealed class NoPollingSourceTests
{
    private static readonly string Root = FindRoot();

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

    private static IReadOnlyList<(string Path, string Text)> Sources()
    {
        var folders = new[]
        {
            Path.Combine("GeekAPI", "Services", "Scheduling"),
            Path.Combine("GeekAPI", "Services", "Publishing"),
            Path.Combine("GeekAPI", "Services", "ContentCreator", "MultiAgent"),
        };
        var files = folders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(Root, folder), "*.cs", SearchOption.AllDirectories))
            .ToList();
        Assert.NotEmpty(files);
        return files.Select(path => (Path.GetRelativePath(Root, path), File.ReadAllText(path))).ToList();
    }

    [Theory]
    [InlineData("PeriodicTimer")]
    [InlineData("RetryAfter")]
    [InlineData("RenewClaim")]
    [InlineData("RenewWhile")]
    [InlineData("RenewLock")]
    [InlineData("while (true)")]
    public void Nothing_ticks_renews_or_retries(string banned)
    {
        Assert.Empty(Sources().Where(source => source.Text.Contains(banned, StringComparison.Ordinal)).Select(source => source.Path));
    }

    [Fact]
    public void The_only_delays_are_the_waits_past_the_deploy_overlap()
    {
        var delays = Sources()
            .SelectMany(source => Enumerable.Repeat(source.Path, source.Text.Split("Task.Delay(").Length - 1))
            .Order(StringComparer.Ordinal)
            .ToList();

        // Approved delays:
        // 1. RepurposeOrchestratorWorker.cs & Scheduler.cs: one-shot startup deploy-overlap waits.
        // 2. InstagramContainerReadiness.cs: sole approved external exception (bounded max-5-check Meta container status_code check,
        //    shared by the Instagram graphic and carousel sends).
        Assert.Equal(
            [
                Path.Combine("GeekAPI", "Services", "ContentCreator", "MultiAgent", "RepurposeOrchestratorWorker.cs"),
                Path.Combine("GeekAPI", "Services", "Publishing", "Sending", "InstagramContainerReadiness.cs"),
                Path.Combine("GeekAPI", "Services", "Scheduling", "Scheduler.cs"),
            ],
            delays);
    }
}

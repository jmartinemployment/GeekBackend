namespace GeekBackend.Tests.Scheduling;

/// <summary>
/// GeekBackend/AGENTS.md, "Realtime progress (no polling)": the scheduler, the publishing schedule and the media watchdog keep no
/// ticker, renew nothing, and retry nothing on a timer. The only delay is the scheduler's one wait past the deploy overlap at start.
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
        var folders = new[] { Path.Combine("GeekAPI", "Services", "Scheduling"), Path.Combine("GeekAPI", "Services", "Repurposing", "Publishing") };
        var files = folders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(Root, folder), "*.cs", SearchOption.AllDirectories))
            .Append(Path.Combine(Root, "GeekAPI", "Services", "Repurposing", "RepurposeVpsWatchdog.cs"))
            .ToList();
        Assert.NotEmpty(files);
        return files.Select(path => (Path.GetRelativePath(Root, path), File.ReadAllText(path))).ToList();
    }

    [Theory]
    [InlineData("PeriodicTimer")]
    [InlineData("RetryAfter")]
    [InlineData("RenewClaim")]
    [InlineData("RenewWhile")]
    [InlineData("while (true)")]
    public void Nothing_ticks_renews_or_retries(string banned)
    {
        Assert.Empty(Sources().Where(source => source.Text.Contains(banned, StringComparison.Ordinal)).Select(source => source.Path));
    }

    [Fact]
    public void The_only_delay_is_the_schedulers_wait_past_the_deploy_overlap()
    {
        var delays = Sources()
            .SelectMany(source => Enumerable.Repeat(source.Path, source.Text.Split("Task.Delay(").Length - 1))
            .ToList();

        Assert.Equal([Path.Combine("GeekAPI", "Services", "Scheduling", "Scheduler.cs")], delays);
    }
}

using GeekAPI.Auth;
using Xunit;

namespace GeekBackend.Tests.Middleware;

[Collection(ApiKeyEnvironmentCollection.Name)]
public sealed class GeekVideoCallerKeyTests : IDisposable
{
    private static readonly string[] Managed =
    [
        "GEEK_API_CALLERS",
        "GEEK_BACKEND_API_KEY",
        "GEEK_API_KEY_GEEK_VIDEO_MCP",
        "GEEK_API_KEY_GEEK_VIDEO_WORKER",
    ];

    private readonly Dictionary<string, string?> _saved =
        Managed.ToDictionary(name => name, Environment.GetEnvironmentVariable);

    public GeekVideoCallerKeyTests()
    {
        foreach (var name in Managed)
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    public void Dispose()
    {
        foreach (var (name, value) in _saved)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public void Geek_video_caller_names_map_to_expected_key_variables()
    {
        Assert.Equal("GEEK_API_KEY_GEEK_VIDEO_MCP", ApiCallerKeys.KeyVariableFor("geek-video-mcp"));
        Assert.Equal("GEEK_API_KEY_GEEK_VIDEO_WORKER", ApiCallerKeys.KeyVariableFor("geek-video-worker"));
    }

    [Fact]
    public void Distinct_keys_for_mcp_and_worker_authenticate_with_no_problems()
    {
        Environment.SetEnvironmentVariable("GEEK_API_CALLERS", "geek-video-mcp,geek-video-worker");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_VIDEO_MCP", "mcp-caller-secret-key");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_VIDEO_WORKER", "worker-caller-secret-key");

        Assert.Empty(ApiCallerKeys.Problems());
        Assert.Equal("geek-video-mcp", ApiCallerKeys.Authenticate("mcp-caller-secret-key"));
        Assert.Equal("geek-video-worker", ApiCallerKeys.Authenticate("worker-caller-secret-key"));
    }

    [Fact]
    public void Shared_key_between_mcp_and_worker_is_refused_by_problems()
    {
        Environment.SetEnvironmentVariable("GEEK_API_CALLERS", "geek-video-mcp,geek-video-worker");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_VIDEO_MCP", "shared-secret-value");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_VIDEO_WORKER", "shared-secret-value");

        var problems = ApiCallerKeys.Problems();
        Assert.Contains(problems, p => p.Contains("geek-video-mcp, geek-video-worker") && p.Contains("same key"));
    }

    [Fact]
    public void Missing_worker_key_reports_exact_variable_name()
    {
        Environment.SetEnvironmentVariable("GEEK_API_CALLERS", "geek-video-mcp,geek-video-worker");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_VIDEO_MCP", "mcp-caller-secret-key");

        var problems = ApiCallerKeys.Problems();
        Assert.Contains(problems, p => p.Contains("GEEK_API_KEY_GEEK_VIDEO_WORKER") && p.Contains("not set"));
    }
}

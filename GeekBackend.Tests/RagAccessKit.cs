using System.Security.Claims;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekBackend.Tests;

/// <summary>
/// GeekAPI's RAG access as a request sees it: signed in as a person who holds GeekOAuth's operator role or does not
/// (<see cref="RepurposingRagAccess"/>), in place of the sealed setting it replaced on 7 Dec 2026.
/// </summary>
internal static class RagAccessKit
{
    /// <summary>The access of a request made by <paramref name="person"/>; nobody signed in when null.</summary>
    public static RepurposingRagAccess Of(Guid? person, bool isOperator)
    {
        var user = Principal(person, isOperator);
        return new RepurposingRagAccess(() => user);
    }

    /// <summary>Outside any request, as the run worker is.</summary>
    public static RepurposingRagAccess Nobody() => new(() => null);

    /// <summary>A token's person: its subject, the operator role when held, and any other claims.</summary>
    public static ClaimsPrincipal Principal(Guid? person, bool isOperator, params Claim[] more)
    {
        var claims = new List<Claim>();
        if (person is { } id) claims.Add(new Claim("sub", id.ToString()));
        if (isOperator) claims.Add(new Claim("role", RepurposingRagAccess.OperatorRole));
        claims.AddRange(more);
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }
}

/// <summary>An operator store for routes that never mark or look up an operator's workspace: any call fails the test.</summary>
internal sealed class NoOperatorWorkspaces : IOperatorWorkspaces
{
    public Task<Result<Workspace>> SetOperatorAsync(Guid workspaceId, bool isOperator, CancellationToken ct = default) =>
        throw new NotSupportedException("This route does not mark an operator's workspace.");

    public Task<Result<Workspace>> GetOperatorAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("This route does not look up the operator's workspace.");
}

using GeekAPI.Auth;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace GeekAPI.Services.ContentCreator;

/// <summary>What the person making this request sees in Content Creator, asked of GeekRepository (<see cref="IGccTenancy"/>).</summary>
public sealed class GccSight(ICurrentUserContext user, RepurposingRagAccess rag, IGccTenancy tenancy)
{
    /// <summary>Whether the request carries a person: a token whose subject is a user id.</summary>
    public bool HasViewer => user.IsAuthenticated;

    /// <summary>
    /// The person making this request, with the operator (<see cref="RepurposingRagAccess.ViewerOf"/>). Throws when there is none; ask
    /// <see cref="HasViewer"/> first.
    /// </summary>
    public GccViewer Viewer => rag.ViewerOf(user.UserId);

    /// <summary>Whether this person sees the thing: false when there is none or its client is not theirs.</summary>
    public Task<bool> SeesAsync(GccHeld held, Guid id, CancellationToken ct) => tenancy.SeesAsync(Viewer, held, id, ct);
}

/// <summary>
/// A route that names a client, project, create, page or version answers 404 when the caller does not see it, before the action
/// runs: the same answer as for one that does not exist, so a person cannot learn that another's exists.
/// </summary>
/// <remarks>
/// <paramref name="argument"/> is the action's parameter holding the id: "id" for the route's own, or a query parameter such as
/// "clientId". An absent or empty id is left to the action, which refuses it as missing (400) or finds nothing (404); a test
/// holds every attribute to a parameter of that name and type, so an absent one is never a misspelled one. An id carried in a
/// request body is checked by the action itself, with <see cref="GccSight"/>.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class GccSeesAttribute : TypeFilterAttribute
{
    public GccSeesAttribute(GccHeld held, string argument = "id") : base(typeof(GccSeesFilter))
    {
        Held = held;
        Argument = argument;
        Arguments = [held, argument];
    }

    public GccHeld Held { get; }

    public string Argument { get; }
}

/// <summary>The check <see cref="GccSeesAttribute"/> puts in front of an action.</summary>
public sealed class GccSeesFilter(GccHeld held, string argument, GccSight sight) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!sight.HasViewer)
        {
            context.Result = new UnauthorizedResult();
            return;
        }

        context.ActionArguments.TryGetValue(argument, out var value);
        if (value is Guid id && id != Guid.Empty
            && !await sight.SeesAsync(held, id, context.HttpContext.RequestAborted))
        {
            context.Result = new NotFoundResult();
            return;
        }

        await next();
    }
}

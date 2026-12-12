using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace GeekAPI.Controllers.Catering;

/// <summary>Where the changed job's id is read from after the action succeeds.</summary>
public enum JobIdFrom { None, Route, Result }

/// <summary>
/// After a catering write answers 2xx, tells the business's live screens on <paramref name="channels"/> that something changed (P1.4).
/// The event carries the job id when known, never content. A failed write publishes nothing.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class PublishCateringChangeAttribute(string name, JobIdFrom jobId, params string[] channels) : Attribute, IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var executed = await next();
        if (executed.Exception is not null && !executed.ExceptionHandled) return;
        var status = executed.Result switch
        {
            ObjectResult o => o.StatusCode ?? StatusCodes.Status200OK,
            StatusCodeResult s => s.StatusCode,
            _ => executed.HttpContext.Response.StatusCode,
        };
        if (status is < 200 or > 299) return;

        var services = context.HttpContext.RequestServices;
        if (services.GetService<CateringBusinessContext>()?.BusinessId is not { } business) return;
        Guid? job = jobId switch
        {
            JobIdFrom.Route => context.RouteData.Values.TryGetValue("id", out var raw) && Guid.TryParse(raw?.ToString(), out var r) ? r : null,
            JobIdFrom.Result => (executed.Result as ObjectResult)?.Value?.GetType().GetProperty("Id")?.GetValue((executed.Result as ObjectResult)!.Value) as Guid?,
            _ => null,
        };
        await services.GetRequiredService<CateringLiveEvents>().PublishAsync(business, name, job, channels);
    }
}

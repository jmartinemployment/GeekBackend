using System.Data;
using GeekRepository.Data;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Infrastructure.Video;

/// <summary>A geek_video row scoped to one workspace. VideoDbContext filters and stamps it.</summary>
public interface IVideoTenantRow
{
    Guid WorkspaceId { get; set; }
}

/// <summary>The workspace the current request acts for. One per request scope; set by <see cref="VideoTenantMiddleware"/>.</summary>
public interface IVideoTenant
{
    Guid? WorkspaceId { get; }
}

public sealed class VideoTenant : IVideoTenant
{
    public Guid? WorkspaceId { get; set; }

    public static VideoTenant For(Guid workspaceId) => new() { WorkspaceId = workspaceId };
}

/// <summary>
/// One unit of work per /repo/video request. Reads <c>X-Video-Workspace</c> (GeekRepository is internal and trusts GeekAPI),
/// opens a transaction, runs <c>SET LOCAL ROLE geek_video_app</c>, and sets <c>set_config('app.workspace_id', id, true)</c>
/// (0152_geek_video_schema.sql). Both are transaction-local and end with commit/rollback. Public host lookup and worker
/// routes do not require <c>X-Video-Workspace</c> and execute exclusively through narrow SECURITY DEFINER SQL functions.
/// </summary>
public sealed class VideoTenantMiddleware(RequestDelegate next)
{
    public const string Header = "X-Video-Workspace";

    public async Task InvokeAsync(HttpContext context, VideoTenant tenant, VideoDbContext db)
    {
        if (!context.Request.Path.StartsWithSegments("/repo/video", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        var isPublic = context.Request.Path.StartsWithSegments("/repo/video/public", StringComparison.OrdinalIgnoreCase);
        var isWorker = context.Request.Path.StartsWithSegments("/repo/video/worker", StringComparison.OrdinalIgnoreCase);
        var isBillingOutbox = context.Request.Path.StartsWithSegments("/repo/video/billing-outbox", StringComparison.OrdinalIgnoreCase);
        var requiresWorkspace = !isPublic && !isWorker && !isBillingOutbox;

        var hasWorkspace = false;
        var workspaceId = Guid.Empty;
        if (requiresWorkspace)
        {
            hasWorkspace = context.Request.Headers.TryGetValue(Header, out var value)
                && Guid.TryParse(value.ToString(), out workspaceId)
                && workspaceId != Guid.Empty;
            if (!hasWorkspace)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync($"{Header} is required.");
                return;
            }

            tenant.WorkspaceId = workspaceId;
        }
        else
        {
            tenant.WorkspaceId = null;
        }

        if (!db.Database.IsRelational())
        {
            await next(context);
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, context.RequestAborted);
        if (hasWorkspace)
            await db.UseWorkspaceAsync(tenant.WorkspaceId!.Value, context.RequestAborted);
        else
            await db.SetAppRoleAsync(context.RequestAborted);

        try
        {
            await next(context);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }

        if (context.Response.StatusCode < 400)
            await transaction.CommitAsync(context.RequestAborted);
        else
            await transaction.RollbackAsync(CancellationToken.None);
    }
}

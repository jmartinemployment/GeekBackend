using System.Data;
using GeekRepository.Data;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Infrastructure.Catering;

/// <summary>A catering row that belongs to one business. CateringDbContext filters and stamps it.</summary>
public interface ICateringTenantRow
{
    Guid BusinessId { get; set; }
}

/// <summary>The business the current request acts for. One per request scope; set by <see cref="CateringTenantMiddleware"/>.</summary>
public interface ICateringTenant
{
    Guid? BusinessId { get; }

    /// <summary>The signed-in person GeekAPI acts for (Sprint 3.1): GeekOAuth subject and display name. Null for a guest or the system.</summary>
    string? AuthorId { get; }

    string? AuthorName { get; }
}

public sealed class CateringTenant : ICateringTenant
{
    public Guid? BusinessId { get; set; }

    public string? AuthorId { get; set; }

    public string? AuthorName { get; set; }

    public static CateringTenant For(Guid businessId) => new() { BusinessId = businessId };
}

/// <summary>
/// One unit of work per /repo/catering request. It reads X-Catering-Business (GeekRepository is internal and trusts GeekAPI,
/// which verified the caller's membership), then opens a transaction that runs <c>SET LOCAL ROLE geek_catering_app</c> and
/// <c>set_config('app.business_id', id, true)</c> (0148_geek_catering_tenancy.sql). Both are transaction-local, so they end
/// with the transaction and never reach the next use of a pooled connection. A response below 400 commits; anything else,
/// or an exception, rolls back. A request without a business is refused, except provisioning, which activates the business
/// it creates inside its own transaction.
/// </summary>
public sealed class CateringTenantMiddleware(RequestDelegate next)
{
    public const string Header = "X-Catering-Business";
    public const string AuthorIdHeader = "X-Catering-Author-Id";
    /// <summary>URL-encoded, so a name outside ASCII survives a header.</summary>
    public const string AuthorNameHeader = "X-Catering-Author-Name";

    public async Task InvokeAsync(HttpContext context, CateringTenant tenant, CateringDbContext db)
    {
        if (!context.Request.Path.StartsWithSegments("/repo/catering", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        var hasBusiness = context.Request.Headers.TryGetValue(Header, out var value)
            && Guid.TryParse(value.ToString(), out var id) && id != Guid.Empty;
        if (hasBusiness) tenant.BusinessId = Guid.Parse(value.ToString());
        if (context.Request.Headers.TryGetValue(AuthorIdHeader, out var author) && author.ToString() is { Length: > 0 and <= 200 } authorId)
        {
            tenant.AuthorId = authorId;
            var name = context.Request.Headers.TryGetValue(AuthorNameHeader, out var raw) ? Uri.UnescapeDataString(raw.ToString()).Trim() : "";
            tenant.AuthorName = name.Length == 0 ? null : name.Length > 160 ? name[..160] : name;
        }

        var provisioning = context.Request.Path.StartsWithSegments("/repo/catering/businesses", StringComparison.OrdinalIgnoreCase);
        if (!hasBusiness && !provisioning)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync($"{Header} is required.");
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, context.RequestAborted);
        if (hasBusiness) await db.UseBusinessAsync(tenant.BusinessId!.Value, context.RequestAborted);
        try
        {
            await next(context);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
        if (context.Response.StatusCode < 400) await transaction.CommitAsync(context.RequestAborted);
        else await transaction.RollbackAsync(CancellationToken.None);
    }
}

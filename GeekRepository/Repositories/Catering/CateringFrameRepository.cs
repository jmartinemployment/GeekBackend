using System.Text.RegularExpressions;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

/// <summary>
/// The staff frame (Sprint 2.1). Search reads the event-fed copy of Geek-Accounting's customers and contacts (P2.3) with catering's own
/// jobs and quotes; a phone matches by its digits, however it was typed. Notifications are one feed per business with a read mark per
/// person.
/// </summary>
public sealed partial class CateringFrameRepository(CateringDbContext db, ICateringTenant tenant, TimeProvider clock) : ICateringFrameStore
{
    private const int PerGroup = 5;

    public async Task<Result<CateringSearchResults>> SearchAsync(string query, CancellationToken ct = default)
    {
        if (tenant.BusinessId is not { } business)
            return Result<CateringSearchResults>.Failure("No business is active.", CateringFailureCodes.InvalidRequest);
        var text = (query ?? "").Trim();
        if (text.Length < 2) return Result<CateringSearchResults>.Success(CateringSearchResults.Empty);
        if (text.Length > 100) text = text[..100];

        var like = "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var digitsOnly = NotDigit().Replace(text, "");
        // A phone is matched by its digits from four of them; "" turns the phone test off.
        var digits = digitsOnly.Length >= 4 ? "%" + digitsOnly + "%" : "";
        // A job number is the start of its id: hex digits, from four.
        var jobPrefix = JobNumber().IsMatch(text) ? text.ToLowerInvariant() + "%" : "";

        var accounts = await db.Database.SqlQuery<HitRow>($"""
            SELECT c.customer_id AS "Id", c.name AS "Title",
                   (SELECT concat_ws(' · ', k.name, k.phone) FROM geek_catering.books_contacts k
                    WHERE k.business_id = c.business_id AND k.customer_id = c.customer_id AND NOT k.deleted
                    ORDER BY k.is_primary DESC, k.name LIMIT 1) AS "Detail",
                   NULL::timestamptz AS "When"
            FROM geek_catering.books_customers c
            WHERE c.business_id = {business} AND NOT c.archived AND (
                c.name ILIKE {like} OR c.email ILIKE {like}
                OR ({digits} <> '' AND regexp_replace(coalesce(c.phone, ''), '\D', '', 'g') LIKE {digits})
                OR EXISTS (SELECT 1 FROM geek_catering.books_contacts k
                           WHERE k.business_id = c.business_id AND k.customer_id = c.customer_id AND NOT k.deleted
                             AND (k.name ILIKE {like} OR k.email ILIKE {like}
                                  OR ({digits} <> '' AND regexp_replace(coalesce(k.phone, ''), '\D', '', 'g') LIKE {digits}))))
            ORDER BY c.name
            LIMIT {PerGroup}
            """).ToListAsync(ct);

        var contacts = await db.Database.SqlQuery<HitRow>($"""
            SELECT k.customer_id AS "Id", k.name AS "Title", concat_ws(' · ', c.name, k.phone) AS "Detail", NULL::timestamptz AS "When"
            FROM geek_catering.books_contacts k
            JOIN geek_catering.books_customers c ON c.business_id = k.business_id AND c.customer_id = k.customer_id
            WHERE k.business_id = {business} AND NOT k.deleted AND (
                k.name ILIKE {like} OR k.email ILIKE {like}
                OR ({digits} <> '' AND regexp_replace(coalesce(k.phone, ''), '\D', '', 'g') LIKE {digits}))
            ORDER BY k.name
            LIMIT {PerGroup}
            """).ToListAsync(ct);

        var jobs = await db.Database.SqlQuery<HitRow>($"""
            SELECT f.id::text AS "Id",
                   coalesce(c.name, k.name, 'Job ' || left(f.id::text, 8)) AS "Title",
                   concat_ws(' · ', 'Job ' || left(f.id::text, 8), f.guest_count || ' guests', replace(f.status, '_', ' ')) AS "Detail",
                   f.deliver_by_at AS "When"
            FROM geek_catering.fulfillments f
            LEFT JOIN geek_catering.books_customers c ON c.business_id = f.business_id AND c.customer_id = f.account_go_customer_id
            LEFT JOIN geek_catering.books_contacts k ON k.business_id = f.business_id AND k.contact_id = f.account_go_contact_id
            WHERE f.business_id = {business} AND (
                ({jobPrefix} <> '' AND f.id::text LIKE {jobPrefix})
                OR c.name ILIKE {like} OR c.email ILIKE {like} OR k.name ILIKE {like} OR k.email ILIKE {like}
                OR ({digits} <> '' AND (regexp_replace(coalesce(c.phone, ''), '\D', '', 'g') LIKE {digits}
                                         OR regexp_replace(coalesce(k.phone, ''), '\D', '', 'g') LIKE {digits}))
                OR EXISTS (SELECT 1 FROM geek_catering.books_contacts o
                           WHERE o.business_id = f.business_id AND o.customer_id = f.account_go_customer_id AND NOT o.deleted
                             AND (o.name ILIKE {like} OR o.email ILIKE {like}
                                  OR ({digits} <> '' AND regexp_replace(coalesce(o.phone, ''), '\D', '', 'g') LIKE {digits}))))
            ORDER BY f.deliver_by_at DESC
            LIMIT {PerGroup}
            """).ToListAsync(ct);

        var quotes = await db.Database.SqlQuery<HitRow>($"""
            SELECT l.id::text AS "Id",
                   coalesce(c.name, l.requester_company, k.name, l.requester_name, 'Quote') AS "Title",
                   concat_ws(' · ', coalesce(k.name, l.requester_name), coalesce(k.phone, l.requester_phone)) AS "Detail",
                   coalesce(pv.deliver_by_at, l.event_date::timestamptz) AS "When"
            FROM geek_catering.leads l
            JOIN geek_catering.bookings b ON b.business_id = l.business_id AND b.id = l.booking_id
            LEFT JOIN geek_catering.books_customers c ON c.business_id = b.business_id AND c.customer_id = b.account_go_customer_id
            LEFT JOIN geek_catering.books_contacts k ON k.business_id = b.business_id AND k.contact_id = b.account_go_contact_id
            LEFT JOIN LATERAL (SELECT v.deliver_by_at FROM geek_catering.proposal_versions v
                               WHERE v.business_id = b.business_id AND v.booking_id = b.id
                               ORDER BY v.version_number DESC LIMIT 1) pv ON true
            WHERE l.business_id = {business} AND (
                c.name ILIKE {like} OR c.email ILIKE {like} OR k.name ILIKE {like} OR k.email ILIKE {like}
                OR l.requester_name ILIKE {like} OR l.requester_company ILIKE {like} OR l.requester_email ILIKE {like}
                OR ({digits} <> '' AND (regexp_replace(coalesce(c.phone, ''), '\D', '', 'g') LIKE {digits}
                                         OR regexp_replace(coalesce(k.phone, ''), '\D', '', 'g') LIKE {digits}
                                         OR regexp_replace(coalesce(l.requester_phone, ''), '\D', '', 'g') LIKE {digits})))
            ORDER BY l.created_at DESC
            LIMIT {PerGroup}
            """).ToListAsync(ct);

        return Result<CateringSearchResults>.Success(new CateringSearchResults(Hits(accounts), Hits(contacts), Hits(jobs), Hits(quotes)));
    }

    public async Task<Result<CateringNotification>> AddNotificationAsync(AddCateringNotificationCommand command, CancellationToken ct = default)
    {
        if (command.Type is not (CateringNotificationTypes.PaymentRecorded or CateringNotificationTypes.StorefrontOrder))
            return Result<CateringNotification>.Failure("That notification type is unknown.", CateringFailureCodes.InvalidRequest);
        var title = (command.Title ?? "").Trim();
        if (title.Length is 0 or > 200)
            return Result<CateringNotification>.Failure("A notification needs a title of at most 200 characters.", CateringFailureCodes.InvalidRequest);
        var now = clock.GetUtcNow().UtcDateTime;
        var row = new CateringNotificationRow
        {
            Id = Guid.NewGuid(),
            Type = command.Type,
            Title = title,
            Detail = string.IsNullOrWhiteSpace(command.Detail) ? null : command.Detail.Trim(),
            JobId = command.JobId,
            CreatedBy = string.IsNullOrWhiteSpace(command.CreatedBy) ? null : command.CreatedBy,
            CreatedAt = now,
        };
        db.Notifications.Add(row);
        // The person who caused it has seen it.
        if (row.CreatedBy is { } person)
            db.NotificationReads.Add(new CateringNotificationReadRow { NotificationId = row.Id, Person = person, ReadAt = now });
        await db.SaveChangesAsync(ct);
        return Result<CateringNotification>.Success(Map(row, row.CreatedBy is not null));
    }

    public async Task<Result<CateringNotificationFeed>> NotificationsAsync(string person, int limit, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(person))
            return Result<CateringNotificationFeed>.Failure("Notifications are per person.", CateringFailureCodes.InvalidRequest);
        var rows = await db.Notifications.AsNoTracking().OrderByDescending(x => x.CreatedAt).Take(Math.Clamp(limit, 1, 100)).ToListAsync(ct);
        var ids = rows.Select(x => x.Id).ToArray();
        var read = (await db.NotificationReads.AsNoTracking()
            .Where(x => x.Person == person && ids.Contains(x.NotificationId))
            .Select(x => x.NotificationId)
            .ToListAsync(ct)).ToHashSet();
        var unread = await db.Notifications.AsNoTracking()
            .CountAsync(n => !db.NotificationReads.Any(r => r.NotificationId == n.Id && r.Person == person), ct);
        return Result<CateringNotificationFeed>.Success(new CateringNotificationFeed(unread, rows.Select(x => Map(x, read.Contains(x.Id))).ToList()));
    }

    public async Task<Result<CateringNotificationFeed>> MarkReadAsync(MarkCateringNotificationsReadCommand command, CancellationToken ct = default)
    {
        var person = command.Person;
        if (string.IsNullOrWhiteSpace(person))
            return Result<CateringNotificationFeed>.Failure("Notifications are per person.", CateringFailureCodes.InvalidRequest);
        var unread = db.Notifications.Where(n => !db.NotificationReads.Any(r => r.NotificationId == n.Id && r.Person == person));
        if (command.NotificationId is Guid one)
        {
            if (!await db.Notifications.AnyAsync(n => n.Id == one, ct))
                return Result<CateringNotificationFeed>.Failure("That notification does not exist.", CateringFailureCodes.NotFound);
            unread = unread.Where(n => n.Id == one);
        }
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var id in await unread.Select(n => n.Id).ToListAsync(ct))
            db.NotificationReads.Add(new CateringNotificationReadRow { NotificationId = id, Person = person, ReadAt = now });
        await db.SaveChangesAsync(ct);
        return await NotificationsAsync(person, 20, ct);
    }

    private static CateringNotification Map(CateringNotificationRow row, bool read) =>
        new(row.Id, row.Type, row.Title, row.Detail, row.JobId, row.CreatedAt, read);

    private static IReadOnlyList<CateringSearchHit> Hits(IEnumerable<HitRow> rows) =>
        rows.Select(r => new CateringSearchHit(r.Id, r.Title, string.IsNullOrWhiteSpace(r.Detail) ? null : r.Detail, r.When)).ToList();

    private sealed record HitRow(string Id, string Title, string? Detail, DateTime? When);

    [GeneratedRegex(@"\D")]
    private static partial Regex NotDigit();

    [GeneratedRegex("^[0-9a-fA-F]{4,32}$")]
    private static partial Regex JobNumber();
}
